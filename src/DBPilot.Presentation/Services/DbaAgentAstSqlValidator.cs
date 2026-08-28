using DBPilot.AI.Services;
using DBPilot.Application.AI;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Sql.Semantics;

namespace DBPilot.Presentation.Services;

/// <summary>
/// Reutiliza exactamente el AST PostgreSQL/PLpgSQL del editor antes de habilitar una propuesta
/// del agente. El contrato vive en Application para no acoplar el módulo de IA a WPF.
/// </summary>
public sealed class DbaAgentAstSqlValidator(
    StructuralAgentSqlValidator structural,
    IConnectionSessionManager sessions) : IAgentSqlValidator
{
    public async Task<AgentSqlValidation> ValidateAsync(
        SqlAssistantRequest request,
        string sql,
        CancellationToken cancellationToken = default)
    {
        var baseline = await structural.ValidateAsync(request, sql, cancellationToken);
        var errors = baseline.Errors.ToList();
        var warnings = baseline.Warnings.ToList();
        var procedural = PlPgSqlAstParser.Parse(sql).Diagnostics;

        if (request.Connection is null || string.IsNullOrWhiteSpace(request.Database))
        {
            AddDiagnostics(sql, procedural, errors, warnings);
            return new AgentSqlValidation(errors.Count == 0, errors.Distinct().ToArray(),
                warnings.Distinct().ToArray(), "AST PostgreSQL/PLpgSQL local");
        }

        var sessionId = Guid.NewGuid();
        try
        {
            var provider = await sessions.GetOrConnectDedicatedAsync(request.Connection, request.Database,
                sessionId, "engineering", cancellationToken);
            var tables = (await provider.GetTablesAsync(null, cancellationToken)).ToList();
            var views = (await provider.GetViewsAsync(null, cancellationToken)).ToList();
            var functions = (await provider.GetFunctionsAsync(null, cancellationToken)).ToList();
            var procedures = (await provider.GetProceduresAsync(null, cancellationToken)).ToList();
            var catalog = new SqlSchemaCatalog(tables, views, functions, procedures);
            var metadata = provider as IMetadataProvider;
            var searchPath = metadata is null
                ? (IReadOnlyList<string>)["public"]
                : await metadata.GetSearchPathAsync(cancellationToken);
            async Task<DatabaseTable?> LoadDetail(string schema, string relation, CancellationToken token)
            {
                if (metadata is null) return null;
                try { return await metadata.GetRelationColumnsAsync(schema, relation, token); }
                catch (OperationCanceledException) { throw; }
                catch { return null; }
            }

            var model = await SqlDatabaseSemanticAnalyzer.AnalyzeAsync(sql, catalog, [],
                LoadDetail, searchPath, cancellationToken);
            AddDiagnostics(sql, model.Diagnostics.Concat(procedural), errors, warnings);
            await AddRoutineSafetyDiagnosticsAsync(provider, sql, errors, warnings, cancellationToken);
            return new AgentSqlValidation(errors.Count == 0, errors.Distinct().ToArray(),
                warnings.Distinct().ToArray(),
                "AST PostgreSQL/PLpgSQL + catálogo real + planificador PostgreSQL");
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception exception)
        {
            AddDiagnostics(sql, procedural, errors, warnings);
            warnings.Add($"El catálogo semántico no estuvo disponible: {Limit(exception.Message, 300)}");
            return new AgentSqlValidation(errors.Count == 0, errors.Distinct().ToArray(),
                warnings.Distinct().ToArray(), "AST local + validación estructural");
        }
        finally
        {
            await sessions.CloseDedicatedAsync(request.Connection.Id, sessionId, CancellationToken.None);
        }
    }

    private static void AddDiagnostics(string sql, IEnumerable<SqlSemanticDiagnostic> diagnostics,
        ICollection<string> errors, ICollection<string> warnings)
    {
        foreach (var diagnostic in diagnostics)
        {
            var location = Location(sql, diagnostic.Span.Start);
            var message = $"[{diagnostic.Code}] {location}: {diagnostic.Message}";
            if (diagnostic.Severity == SqlSemanticDiagnosticSeverity.Error) errors.Add(message);
            else warnings.Add(message);
        }
    }

    private static string Location(string sql, int offset)
    {
        offset = Math.Clamp(offset, 0, sql.Length);
        var line = 1;
        var column = 1;
        for (var index = 0; index < offset; index++)
        {
            if (sql[index] == '\n') { line++; column = 1; }
            else column++;
        }
        return $"línea {line}, columna {column}";
    }

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length];

    private static async Task AddRoutineSafetyDiagnosticsAsync(IDatabaseProvider provider, string sql,
        ICollection<string> errors, ICollection<string> warnings, CancellationToken cancellationToken)
    {
        var calls = ExtractRoutineCalls(sql);
        if (calls.Count == 0) return;
        var names = string.Join(',', calls.Select(call => call.Name).Distinct(StringComparer.OrdinalIgnoreCase));
        var result = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT n.nspname, p.proname, p.provolatile::text, p.prosecdef,
                   l.lanpltrusted, pg_catalog.pg_function_is_visible(p.oid)
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
            JOIN pg_catalog.pg_language l ON l.oid=p.prolang
            WHERE p.proname = ANY(pg_catalog.string_to_array(@function_names, ','))
              AND n.nspname <> 'pg_catalog'
              AND (p.provolatile='v' OR p.prosecdef OR NOT l.lanpltrusted)
            LIMIT 100
            """), cancellationToken, maxRows: 100, parameters:
        [new SqlQueryParameter("function_names", names, SqlQueryParameterType.Text)]);
        if (result.Status != QueryExecutionStatus.Completed)
        {
            warnings.Add("No se pudo comprobar la volatilidad y privilegios de las rutinas invocadas.");
            return;
        }
        foreach (var row in result.Rows)
        {
            if (row.Count < 6) continue;
            var schema = Convert.ToString(row[0]) ?? string.Empty;
            var name = Convert.ToString(row[1]) ?? string.Empty;
            var visible = row[5] is bool value && value;
            if (!calls.Any(call => call.Name.Equals(name, StringComparison.OrdinalIgnoreCase) &&
                                   (call.Schema is null ? visible : call.Schema.Equals(schema, StringComparison.OrdinalIgnoreCase))))
                continue;
            var volatility = Convert.ToString(row[2]) == "v" ? "VOLATILE" : "estable";
            var securityDefiner = row[3] is bool secured && secured;
            var trusted = row[4] is bool languageTrusted && languageTrusted;
            errors.Add($"La rutina {schema}.{name} es {volatility}" +
                       (securityDefiner ? ", SECURITY DEFINER" : string.Empty) +
                       (!trusted ? ", usa un lenguaje no confiable" : string.Empty) +
                       "; el agente no puede ejecutarla automáticamente.");
        }
    }

    private static IReadOnlyList<(string? Schema, string Name)> ExtractRoutineCalls(string sql)
    {
        var ignored = new HashSet<string>(StringComparer.OrdinalIgnoreCase)
        {
            "select", "from", "where", "case", "when", "values", "in", "exists", "over",
            "filter", "within", "array", "row", "table", "cast", "extract", "substring",
            "trim", "position", "overlay", "nullif", "coalesce", "greatest", "least"
        };
        var scrubbed = System.Text.RegularExpressions.Regex.Replace(sql,
            "'(?:''|[^'])*'|--[^\\r\\n]*|/\\*[\\s\\S]*?\\*/", " ",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant);
        return System.Text.RegularExpressions.Regex.Matches(scrubbed,
                "(?:(?<schema>[A-Za-z_][A-Za-z0-9_$]*)\\s*\\.\\s*)?(?<name>[A-Za-z_][A-Za-z0-9_$]*)\\s*\\(",
                System.Text.RegularExpressions.RegexOptions.CultureInvariant)
            .Select(match => (Schema: match.Groups["schema"].Success ? match.Groups["schema"].Value : null,
                Name: match.Groups["name"].Value))
            .Where(call => !ignored.Contains(call.Name)).Distinct().Take(40).ToArray();
    }
}
