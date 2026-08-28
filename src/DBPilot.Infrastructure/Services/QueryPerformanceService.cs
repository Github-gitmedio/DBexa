using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Infrastructure.Services;

/// <summary>
/// Telemetría PostgreSQL ejecutada por un canal de monitorización separado. Nunca consulta
/// pg_stat_* sobre la conexión que está ejecutando el SQL, por lo que el botón Detener y la UI
/// siguen respondiendo aun con una consulta larga o una transacción abierta.
/// </summary>
public sealed class QueryPerformanceService(IConnectionSessionManager sessions) : IQueryPerformanceService
{
    private readonly ConcurrentDictionary<string, IReadOnlyDictionary<string, string>> _extensionCache = new();
    private readonly ConcurrentDictionary<string, string[]> _progressViewCache = new();

    public async Task<QuerySessionSnapshot> GetLiveSnapshotAsync(DatabaseConnection connection, Guid sessionId,
        string? database = null, CancellationToken cancellationToken = default)
    {
        var provider = await MonitorProviderAsync(connection, database, sessionId, cancellationToken);
        var applicationName = $"DBexa/Editor/{sessionId:N}";
        var activity = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT pid, state, wait_event_type, wait_event,
                   GREATEST(0, EXTRACT(EPOCH FROM (clock_timestamp() - query_start)) * 1000.0) AS elapsed_ms
            FROM pg_catalog.pg_stat_activity
            WHERE application_name = @application_name
              AND datname = current_database()
            ORDER BY backend_start DESC
            LIMIT 1
            """), cancellationToken, parameters:
            [new SqlQueryParameter("application_name", applicationName)]);

        if (activity.Status != QueryExecutionStatus.Completed)
            return new QuerySessionSnapshot(false, null, "desconocido", null, null, 0,
                "Telemetría no disponible", null,
                activity.ErrorMessage ?? "PostgreSQL no permitió consultar pg_stat_activity.");

        var set = Tabular(activity);
        if (set.Rows.Count == 0)
            return new QuerySessionSnapshot(true, null, "conectando", null, null, 0,
                "Preparando sesión dedicada", null,
                "La conexión exclusiva del editor todavía se está abriendo.");

        var row = set.Rows[0];
        var pid = AsNullableInt(Value(set, row, "pid"));
        var state = AsString(Value(set, row, "state")) ?? "desconocido";
        var waitType = AsString(Value(set, row, "wait_event_type"));
        var wait = AsString(Value(set, row, "wait_event"));
        var elapsed = AsDouble(Value(set, row, "elapsed_ms"));
        var phase = state.Equals("active", StringComparison.OrdinalIgnoreCase)
            ? "Ejecutando en PostgreSQL"
            : $"Sesión {state}";
        double? progress = null;
        var detail = wait is null ? $"Backend PID {pid}" : $"Espera: {waitType}/{wait} · PID {pid}";

        if (pid is not null)
        {
            var progressSnapshot = await TryReadProgressAsync(provider, connection, database, pid.Value,
                cancellationToken);
            if (progressSnapshot is not null)
            {
                phase = progressSnapshot.Value.Phase;
                progress = progressSnapshot.Value.Percentage;
                detail = progressSnapshot.Value.Detail;
            }
        }

        return new QuerySessionSnapshot(true, pid, state, waitType, wait, elapsed, phase, progress, detail);
    }

    public async Task<QueryPerformanceAnalysis> AnalyzeAsync(DatabaseConnection connection, Guid sessionId,
        string sql, string? executionPlanJson = null, string? database = null,
        CancellationToken cancellationToken = default)
    {
        var provider = await MonitorProviderAsync(connection, database, sessionId, cancellationToken);
        var extensions = await LoadExtensionsAsync(provider, connection, database, cancellationToken);
        var hasStatements = extensions.TryGetValue("pg_stat_statements", out var statementsSchema);
        var hasHypoPg = extensions.TryGetValue("hypopg", out var hypoPgSchema);
        var recommendations = new List<string>();
        StatementPerformanceStatistics? statementStatistics = null;

        if (hasStatements)
        {
            statementStatistics = await TryReadStatementStatisticsAsync(provider, sql, statementsSchema!, cancellationToken);
            if (statementStatistics is not null)
                AddStatementRecommendations(statementStatistics, recommendations);
            else
                recommendations.Add("pg_stat_statements está activo, pero todavía no existe una entrada comparable para esta sentencia.");
        }
        else
        {
            recommendations.Add("Instale y precargue pg_stat_statements para comparar llamadas, bloques, tiempo medio y filas reales.");
        }

        var relations = ParsePlanRelations(executionPlanJson);
        if (relations.Count > 0)
            await AddTableStatisticsRecommendationsAsync(provider, relations, recommendations, cancellationToken);

        var hypothetical = hasHypoPg && !string.IsNullOrWhiteSpace(executionPlanJson)
            ? await TryHypotheticalIndexesAsync(provider, sql, executionPlanJson!, relations, hypoPgSchema!, cancellationToken)
            : [];
        foreach (var finding in hypothetical)
            recommendations.Add($"HypoPG confirma {finding.ImprovementPercentage:N1}% menos costo con {finding.Definition}.");
        if (!hasHypoPg)
            recommendations.Add("HypoPG no está instalado; las recomendaciones de índices no pueden validarse con índices hipotéticos.");

        var status = hasStatements || hasHypoPg
            ? $"Análisis real: pg_stat_statements {(hasStatements ? "disponible" : "no disponible")} · " +
              $"HypoPG {(hasHypoPg ? "disponible" : "no disponible")}."
            : "Análisis estadístico básico; las extensiones pg_stat_statements e HypoPG no están instaladas.";
        var operatorStatistics = ParseOperatorStatistics(executionPlanJson);
        foreach (var statistic in operatorStatistics.Where(item => item.Problems.Count > 0).Take(8))
            recommendations.Add($"Operador {statistic.NodeType} ({statistic.Path}): {string.Join("; ", statistic.Problems)}");
        var advanced = hypothetical.Select(item => new AdvancedIndexRecommendation(
            item.Table, [item.Column], [], null, item.Definition, item.OriginalCost,
            item.HypotheticalCost, item.ImprovementPercentage,
            "HypoPG comparó el costo del mismo SQL con y sin el índice.", true)).ToArray();
        return new QueryPerformanceAnalysis(hasStatements, hasHypoPg, statementStatistics,
            recommendations.Distinct(StringComparer.Ordinal).ToArray(), hypothetical, status,
            operatorStatistics, advanced);
    }

    /// <summary>
    /// Descompone el JSON de EXPLAIN nodo por nodo. ExclusiveTime resta los hijos para evitar
    /// atribuir al padre el trabajo ya contabilizado y EstimationFactor detecta estadísticas
    /// desactualizadas o predicados correlacionados.
    /// </summary>
    public static IReadOnlyList<PlanOperatorStatistic> ParseOperatorStatistics(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            var envelope = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                ? document.RootElement[0] : document.RootElement;
            if (!envelope.TryGetProperty("Plan", out var plan)) return [];
            var result = new List<PlanOperatorStatistic>();
            Walk(plan, "0");
            return result;

            double Walk(JsonElement node, string path)
            {
                var childrenTime = 0d;
                if (node.TryGetProperty("Plans", out var children) && children.ValueKind == JsonValueKind.Array)
                {
                    var childIndex = 0;
                    foreach (var child in children.EnumerateArray())
                        childrenTime += Walk(child, $"{path}.{childIndex++}");
                }
                var loops = Math.Max(1d, JsonDouble(node, "Actual Loops"));
                var actualTime = JsonDouble(node, "Actual Total Time") * loops;
                var exclusive = Math.Max(0, actualTime - childrenTime);
                var estimated = JsonDouble(node, "Plan Rows");
                var actual = JsonDouble(node, "Actual Rows") * loops;
                var factor = estimated <= 0 || actual <= 0 ? 1 : Math.Max(actual / estimated, estimated / actual);
                var problems = new List<string>();
                var nodeType = JsonString(node, "Node Type") ?? "Operador";
                if (factor >= 10) problems.Add($"estimación desviada {factor:N1}×");
                if (nodeType.Contains("Seq Scan", StringComparison.OrdinalIgnoreCase) && actual >= 10_000)
                    problems.Add("escaneo secuencial de muchas filas");
                var tempWritten = JsonLong(node, "Temp Written Blocks");
                var tempRead = JsonLong(node, "Temp Read Blocks");
                if (tempWritten + tempRead > 0) problems.Add("derrame a disco temporal");
                if (JsonLong(node, "Rows Removed by Filter") > actual)
                    problems.Add("el filtro descarta más filas de las que devuelve");
                var relation = JsonString(node, "Relation Name") ?? string.Empty;
                var schema = JsonString(node, "Schema");
                if (!string.IsNullOrWhiteSpace(schema) && !string.IsNullOrWhiteSpace(relation)) relation = $"{schema}.{relation}";
                result.Add(new PlanOperatorStatistic(path, nodeType, relation, estimated, actual,
                    actualTime, exclusive, JsonLong(node, "Shared Hit Blocks"),
                    JsonLong(node, "Shared Read Blocks"), tempRead, tempWritten, factor, problems));
                return actualTime;
            }
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private Task<IDatabaseProvider> MonitorProviderAsync(DatabaseConnection connection, string? database,
        Guid sessionId, CancellationToken cancellationToken) =>
        sessions.GetOrConnectDedicatedAsync(connection, database, sessionId, "monitor", cancellationToken);

    private async Task<IReadOnlyDictionary<string, string>> LoadExtensionsAsync(IDatabaseProvider provider,
        DatabaseConnection connection, string? database, CancellationToken cancellationToken)
    {
        var key = $"{connection.Id}:{database ?? connection.Database}";
        if (_extensionCache.TryGetValue(key, out var cached))
            return cached;

        var result = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT e.extname, n.nspname
            FROM pg_catalog.pg_extension e
            JOIN pg_catalog.pg_namespace n ON n.oid=e.extnamespace
            WHERE extname IN ('pg_stat_statements', 'hypopg')
            """), cancellationToken);
        var extensions = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        if (result.Status == QueryExecutionStatus.Completed)
        {
            foreach (var row in Tabular(result).Rows.Where(row => row.Count >= 2))
            {
                var name = Convert.ToString(row[0], CultureInfo.InvariantCulture);
                var schema = Convert.ToString(row[1], CultureInfo.InvariantCulture);
                if (!string.IsNullOrWhiteSpace(name) && !string.IsNullOrWhiteSpace(schema))
                    extensions[name] = schema;
            }
        }
        _extensionCache[key] = extensions;
        return extensions;
    }

    private async Task<StatementPerformanceStatistics?> TryReadStatementStatisticsAsync(
        IDatabaseProvider provider, string sourceSql, string extensionSchema, CancellationToken cancellationToken)
    {
        var versionResult = await provider.ExecuteQueryAsync(new QueryText("SHOW server_version_num;"), cancellationToken);
        var versionText = Tabular(versionResult).Rows.FirstOrDefault()?.FirstOrDefault()?.ToString();
        _ = int.TryParse(versionText, NumberStyles.Integer, CultureInfo.InvariantCulture, out var version);
        var timingColumns = version >= 130000
            ? "total_plan_time, total_exec_time, mean_exec_time"
            : "0::double precision AS total_plan_time, total_time AS total_exec_time, mean_time AS mean_exec_time";
        var result = await provider.ExecuteQueryAsync(new QueryText($"""
            SELECT queryid::text, calls, {timingColumns}, rows,
                   shared_blks_hit, shared_blks_read, temp_blks_written,
                   blk_read_time, blk_write_time, query
            FROM {QuoteIdentifier(extensionSchema)}.pg_stat_statements
            WHERE dbid = (SELECT oid FROM pg_catalog.pg_database WHERE datname = current_database())
              AND userid = (SELECT usesysid FROM pg_catalog.pg_user WHERE usename = current_user)
            ORDER BY total_exec_time DESC
            LIMIT 250
            """), cancellationToken);
        if (result.Status != QueryExecutionStatus.Completed)
            return null;

        var target = NormalizeSql(sourceSql);
        QueryResult? set = Tabular(result);
        IReadOnlyList<object?>? best = null;
        var bestScore = 0;
        foreach (var row in set.Rows)
        {
            var candidate = NormalizeSql(AsString(Value(set, row, "query")) ?? string.Empty);
            var score = Similarity(target, candidate);
            if (score <= bestScore) continue;
            best = row;
            bestScore = score;
        }
        if (best is null || bestScore < 55)
            return null;

        return new StatementPerformanceStatistics(
            AsString(Value(set, best, "queryid")) ?? "0",
            AsLong(Value(set, best, "calls")),
            AsDouble(Value(set, best, "total_plan_time")),
            AsDouble(Value(set, best, "total_exec_time")),
            AsDouble(Value(set, best, "mean_exec_time")),
            AsLong(Value(set, best, "rows")),
            AsLong(Value(set, best, "shared_blks_hit")),
            AsLong(Value(set, best, "shared_blks_read")),
            AsLong(Value(set, best, "temp_blks_written")),
            AsDouble(Value(set, best, "blk_read_time")),
            AsDouble(Value(set, best, "blk_write_time")));
    }

    private static void AddStatementRecommendations(StatementPerformanceStatistics statistics,
        ICollection<string> recommendations)
    {
        if (statistics.MeanExecutionTime >= 1000)
            recommendations.Add($"pg_stat_statements registra {statistics.MeanExecutionTime:N1} ms de tiempo medio en {statistics.Calls:N0} llamada(s).");
        if (statistics.SharedBlocksRead >= 100 && statistics.CacheHitPercentage < 90)
            recommendations.Add($"El hit ratio real es {statistics.CacheHitPercentage:N1}%; revise memoria, localidad de acceso e índices.");
        if (statistics.TempBlocksWritten > 0)
            recommendations.Add($"La sentencia escribió {statistics.TempBlocksWritten:N0} bloques temporales; revise sorts/hashes y work_mem.");
        if (statistics.BlockReadTime > statistics.TotalExecutionTime * 0.35)
            recommendations.Add("La lectura física representa una parte importante del tiempo; el cuello de botella es I/O, no solamente CPU.");
        if (statistics.Calls > 0 && statistics.Rows / statistics.Calls > 100_000)
            recommendations.Add("La cantidad real de filas por llamada es alta; confirme que filtros y paginación se aplican en el servidor.");
    }

    private async Task AddTableStatisticsRecommendationsAsync(IDatabaseProvider provider,
        IReadOnlyList<PlanRelation> relations, ICollection<string> recommendations,
        CancellationToken cancellationToken)
    {
        var unique = relations.DistinctBy(item => $"{item.Schema}.{item.Table}", StringComparer.OrdinalIgnoreCase)
            .Take(20).ToArray();
        if (unique.Length == 0) return;
        var values = new List<string>();
        var parameters = new List<SqlQueryParameter>();
        for (var index = 0; index < unique.Length; index++)
        {
            values.Add($"(@schema_{index}, @table_{index})");
            parameters.Add(new SqlQueryParameter($"schema_{index}", unique[index].Schema));
            parameters.Add(new SqlQueryParameter($"table_{index}", unique[index].Table));
        }
        var result = await provider.ExecuteQueryAsync(new QueryText($"""
            WITH targets(schema_name, table_name) AS (VALUES {string.Join(",", values)})
            SELECT t.schema_name, t.table_name, COALESCE(s.seq_scan,0) AS seq_scan,
                   COALESCE(s.idx_scan,0) AS idx_scan, COALESCE(s.n_live_tup,0) AS n_live_tup,
                   COALESCE(s.n_dead_tup,0) AS n_dead_tup, s.last_analyze, s.last_autoanalyze
            FROM targets t
            LEFT JOIN pg_catalog.pg_stat_user_tables s
              ON s.schemaname=t.schema_name AND s.relname=t.table_name
            """), cancellationToken, parameters: parameters);
        if (result.Status != QueryExecutionStatus.Completed) return;
        var set = Tabular(result);
        foreach (var row in set.Rows)
        {
            var table = $"{AsString(Value(set, row, "schema_name"))}.{AsString(Value(set, row, "table_name"))}";
            var seq = AsLong(Value(set, row, "seq_scan"));
            var index = AsLong(Value(set, row, "idx_scan"));
            var live = AsLong(Value(set, row, "n_live_tup"));
            var dead = AsLong(Value(set, row, "n_dead_tup"));
            if (live >= 10_000 && seq > Math.Max(25, index * 2))
                recommendations.Add($"Estadísticas reales: {table} acumula {seq:N0} escaneos secuenciales frente a {index:N0} por índice.");
            if (live > 0 && dead * 100d / live >= 20)
                recommendations.Add($"{table} tiene aproximadamente {dead * 100d / live:N1}% de tuplas muertas; revise VACUUM/ANALYZE.");
            if (Value(set, row, "last_analyze") is null or DBNull &&
                Value(set, row, "last_autoanalyze") is null or DBNull)
                recommendations.Add($"{table} no registra ANALYZE; las estimaciones del optimizador pueden estar desactualizadas.");
        }
    }

    private async Task<IReadOnlyList<HypotheticalIndexFinding>> TryHypotheticalIndexesAsync(
        IDatabaseProvider provider, string sql, string planJson, IReadOnlyList<PlanRelation> relations,
        string extensionSchema, CancellationToken cancellationToken)
    {
        if (!Regex.IsMatch(sql, @"^\s*(?:SELECT|WITH)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant) ||
            Regex.IsMatch(sql, @"@[A-Za-z_]|:[A-Za-z_]|\?(?!\?)", RegexOptions.CultureInvariant))
            return [];
        var originalCost = PlanTotalCost(planJson);
        if (originalCost <= 0) return [];

        var candidates = relations.Where(item => item.NodeType.Contains("Seq Scan", StringComparison.OrdinalIgnoreCase))
            .Select(item => (Relation: item, Column: CandidateColumn(item.Filter)))
            .Where(item => item.Column is not null)
            .DistinctBy(item => $"{item.Relation.Schema}.{item.Relation.Table}:{item.Column}", StringComparer.OrdinalIgnoreCase)
            .Take(8).ToArray();
        if (candidates.Length == 0)
            return [];

        var qualifiedExtension = QuoteIdentifier(extensionSchema);
        var findings = new List<HypotheticalIndexFinding>();
        foreach (var candidate in candidates)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var definition = $"CREATE INDEX ON {QuoteIdentifier(candidate.Relation.Schema)}.{QuoteIdentifier(candidate.Relation.Table)} " +
                             $"({QuoteIdentifier(candidate.Column!)})";
            var created = await provider.ExecuteQueryAsync(new QueryText(
                    $"SELECT * FROM {qualifiedExtension}.hypopg_create_index('{definition.Replace("'", "''", StringComparison.Ordinal)}');"),
                cancellationToken);
            if (created.Status != QueryExecutionStatus.Completed) continue;
            try
            {
                var explain = await provider.ExecuteQueryAsync(new QueryText(
                    $"EXPLAIN (COSTS TRUE, FORMAT JSON) {sql.Trim().TrimEnd(';')};"), cancellationToken, maxRows: 1);
                var planValue = Tabular(explain).Rows.FirstOrDefault()?.FirstOrDefault();
                var hypotheticalJson = planValue switch
                {
                    JsonDocument document => document.RootElement.GetRawText(),
                    JsonElement element => element.GetRawText(),
                    _ => Convert.ToString(planValue, CultureInfo.InvariantCulture)
                };
                var hypotheticalCost = PlanTotalCost(hypotheticalJson);
                if (hypotheticalCost <= 0 || hypotheticalCost >= originalCost * 0.95) continue;
                var improvement = (originalCost - hypotheticalCost) * 100d / originalCost;
                findings.Add(new HypotheticalIndexFinding(
                    $"{candidate.Relation.Schema}.{candidate.Relation.Table}", candidate.Column!,
                    definition, originalCost, hypotheticalCost, improvement));
            }
            finally
            {
                await provider.ExecuteQueryAsync(new QueryText($"SELECT {qualifiedExtension}.hypopg_reset();"), CancellationToken.None);
            }
        }
        return findings.OrderByDescending(item => item.ImprovementPercentage).ToArray();
    }

    private async Task<(string Phase, double? Percentage, string Detail)?> TryReadProgressAsync(
        IDatabaseProvider provider, DatabaseConnection connection, string? database, int pid,
        CancellationToken cancellationToken)
    {
        var key = $"{connection.Id}:{database ?? connection.Database}";
        if (!_progressViewCache.TryGetValue(key, out var views))
        {
            var available = await provider.ExecuteQueryAsync(new QueryText("""
                SELECT relname FROM pg_catalog.pg_class
                WHERE relnamespace='pg_catalog'::regnamespace
                  AND relname IN ('pg_stat_progress_vacuum','pg_stat_progress_create_index',
                                  'pg_stat_progress_cluster','pg_stat_progress_analyze',
                                  'pg_stat_progress_basebackup','pg_stat_progress_copy')
                """), cancellationToken);
            views = available.Status == QueryExecutionStatus.Completed
                ? Tabular(available).Rows.Select(row => Convert.ToString(row[0], CultureInfo.InvariantCulture)!)
                    .Where(value => !string.IsNullOrWhiteSpace(value)).ToArray()
                : [];
            _progressViewCache[key] = views;
        }
        if (views.Length == 0) return null;

        var unions = views.Select(view =>
            $"SELECT '{view}' AS kind, to_jsonb(progress)::text AS payload FROM pg_catalog.{view} progress WHERE pid={pid}");
        var result = await provider.ExecuteQueryAsync(new QueryText(string.Join(" UNION ALL ", unions)), cancellationToken);
        var payload = Tabular(result).Rows.FirstOrDefault();
        if (payload is null) return null;
        var kind = Convert.ToString(payload[0], CultureInfo.InvariantCulture) ?? "progreso";
        var json = Convert.ToString(payload[1], CultureInfo.InvariantCulture);
        if (string.IsNullOrWhiteSpace(json)) return null;
        using var document = JsonDocument.Parse(json);
        var root = document.RootElement;
        var phase = root.TryGetProperty("phase", out var phaseValue)
            ? phaseValue.GetString() ?? kind
            : kind.Replace("pg_stat_progress_", string.Empty, StringComparison.Ordinal).Replace('_', ' ');
        var pairs = new[]
        {
            ("blocks_done", "blocks_total"), ("blocks_processed", "blocks_total"),
            ("heap_blks_scanned", "heap_blks_total"), ("sample_blks_scanned", "sample_blks_total"),
            ("tuples_done", "tuples_total"), ("bytes_processed", "bytes_total"),
            ("partitions_done", "partitions_total"), ("lockers_done", "lockers_total")
        };
        foreach (var (doneName, totalName) in pairs)
        {
            if (!root.TryGetProperty(doneName, out var done) || !root.TryGetProperty(totalName, out var total) ||
                !done.TryGetDouble(out var completed) || !total.TryGetDouble(out var count) || count <= 0)
                continue;
            var percentage = Math.Clamp(completed * 100d / count, 0, 100);
            return (phase, percentage, $"{completed:N0} de {count:N0} · {percentage:N1}%");
        }
        return (phase, null, "PostgreSQL informa la fase actual, pero no un total cuantificable.");
    }

    private static IReadOnlyList<PlanRelation> ParsePlanRelations(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return [];
        try
        {
            using var document = JsonDocument.Parse(json);
            var envelope = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                ? document.RootElement[0]
                : document.RootElement;
            if (!envelope.TryGetProperty("Plan", out var plan)) return [];
            var results = new List<PlanRelation>();
            Walk(plan);
            return results;

            void Walk(JsonElement node)
            {
                var relation = JsonString(node, "Relation Name");
                if (!string.IsNullOrWhiteSpace(relation))
                    results.Add(new PlanRelation(JsonString(node, "Schema") ?? "public", relation!,
                        JsonString(node, "Node Type") ?? "Operador", JsonString(node, "Filter") ??
                        JsonString(node, "Index Cond") ?? string.Empty));
                if (node.TryGetProperty("Plans", out var children) && children.ValueKind == JsonValueKind.Array)
                    foreach (var child in children.EnumerateArray()) Walk(child);
            }
        }
        catch (JsonException)
        {
            return [];
        }
    }

    private static string? CandidateColumn(string filter)
    {
        if (string.IsNullOrWhiteSpace(filter)) return null;
        var excluded = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "and", "or", "not", "null", "true", "false", "any", "all", "array", "is",
            "distinct", "from", "like", "ilike", "similar", "between", "in"
        };
        foreach (Match match in Regex.Matches(filter, "\\\"(?<quoted>(?:\\\"\\\"|[^\\\"])*)\\\"|\\b(?<plain>[A-Za-z_][A-Za-z0-9_$]*)\\b",
                     RegexOptions.CultureInvariant))
        {
            var value = match.Groups["quoted"].Success
                ? match.Groups["quoted"].Value.Replace("\"\"", "\"", StringComparison.Ordinal)
                : match.Groups["plain"].Value;
            if (!excluded.Contains(value) && !value.StartsWith("pg_", StringComparison.OrdinalIgnoreCase))
                return value;
        }
        return null;
    }

    private static double PlanTotalCost(string? json)
    {
        if (string.IsNullOrWhiteSpace(json)) return 0;
        try
        {
            using var document = JsonDocument.Parse(json);
            var root = document.RootElement.ValueKind == JsonValueKind.Array && document.RootElement.GetArrayLength() > 0
                ? document.RootElement[0]
                : document.RootElement;
            return root.TryGetProperty("Plan", out var plan) && plan.TryGetProperty("Total Cost", out var cost) && cost.TryGetDouble(out var value)
                ? value : 0;
        }
        catch (JsonException) { return 0; }
    }

    public static string NormalizeSql(string sql)
    {
        var normalized = Regex.Replace(sql.Trim(), @"^EXPLAIN\s*(?:\([^)]*\))?\s*", string.Empty,
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"'(?:''|[^'])*'", "?", RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"\$\d+|@[A-Za-z_][A-Za-z0-9_]*|:[A-Za-z_][A-Za-z0-9_]*", "?",
            RegexOptions.CultureInvariant);
        normalized = Regex.Replace(normalized, @"\b\d+(?:\.\d+)?\b", "?", RegexOptions.CultureInvariant);
        return Regex.Replace(normalized.Trim().TrimEnd(';'), @"\s+", " ", RegexOptions.CultureInvariant)
            .ToLowerInvariant();
    }

    private static int Similarity(string target, string candidate)
    {
        if (target.Length == 0 || candidate.Length == 0) return 0;
        if (target.Equals(candidate, StringComparison.Ordinal)) return 100;
        if (target.Contains(candidate, StringComparison.Ordinal) || candidate.Contains(target, StringComparison.Ordinal)) return 90;
        var targetTokens = target.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        var candidateTokens = candidate.Split(' ', StringSplitOptions.RemoveEmptyEntries).ToHashSet(StringComparer.Ordinal);
        if (targetTokens.Count == 0) return 0;
        return targetTokens.Intersect(candidateTokens).Count() * 100 / Math.Max(targetTokens.Count, candidateTokens.Count);
    }

    private static QueryResult Tabular(QueryResult result) =>
        result.ResultSets.LastOrDefault(set => set.ColumnNames.Count > 0) ?? result;

    private static object? Value(QueryResult set, IReadOnlyList<object?> row, string column)
    {
        var index = set.ColumnNames.FindIndex(name => name.Equals(column, StringComparison.OrdinalIgnoreCase));
        return index >= 0 && index < row.Count ? row[index] : null;
    }

    private static string? AsString(object? value) => value is null or DBNull
        ? null : Convert.ToString(value, CultureInfo.InvariantCulture);
    private static double AsDouble(object? value) => value is null or DBNull
        ? 0 : Convert.ToDouble(value, CultureInfo.InvariantCulture);
    private static long AsLong(object? value) => value is null or DBNull
        ? 0 : Convert.ToInt64(value, CultureInfo.InvariantCulture);
    private static int? AsNullableInt(object? value) => value is null or DBNull
        ? null : Convert.ToInt32(value, CultureInfo.InvariantCulture);
    private static string? JsonString(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String ? value.GetString() : null;
    private static double JsonDouble(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetDouble(out var number) ? number : 0;
    private static long JsonLong(JsonElement element, string property) =>
        element.TryGetProperty(property, out var value) && value.TryGetInt64(out var number) ? number : 0;
    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";

    private sealed record PlanRelation(string Schema, string Table, string NodeType, string Filter);
}
