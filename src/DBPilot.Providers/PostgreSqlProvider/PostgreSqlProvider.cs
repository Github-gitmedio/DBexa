using System.Diagnostics;
using System.Data;
using System.Net.Sockets;
using System.Text;
using System.Text.RegularExpressions;
using Microsoft.Win32;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Exceptions;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using Npgsql;
using NpgsqlTypes;

namespace DBPilot.Providers.Postgres;

public class PostgreSqlProvider : IDatabaseProvider, IMetadataProvider, IDatabaseBackupProvider,
    IPostgreSqlDebuggerTransport, IAsyncDisposable
{
    private NpgsqlConnection? _connection;
    private NpgsqlTransaction? _transaction;
    private ConnectionStringInfo? _connectionInfo;

    // Npgsql NO admite comandos simultáneos sobre una misma conexión: lanza
    // NpgsqlOperationInProgressException ("A command is already in progress"). Esta única
    // conexión se reutiliza para TODO (explorador, metadatos, grilla de Datos, edición), así que
    // varias cargas async pueden superponerse. El semáforo serializa TODA ejecución de comandos
    // en este provider, sea quien sea el llamador. Es reentrante (AsyncLocal) para que los
    // métodos que delegan en otros (GetRolesAsync → GetRolesCoreAsync, GetDatabasesAsync →
    // QueryColumnAsync) no se autobloqueen.
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private static readonly AsyncLocal<bool> _holdsGate = new();

    /// <summary>Ejecuta <paramref name="action"/> bajo el semáforo de comandos, salvo que el flujo
    /// actual ya lo tenga (reentrancia), en cuyo caso lo ejecuta directamente.</summary>
    private async Task<T> GateAsync<T>(Func<Task<T>> action)
    {
        if (_holdsGate.Value)
            return await action();

        await _commandGate.WaitAsync();
        _holdsGate.Value = true;
        try { return await action(); }
        finally
        {
            _holdsGate.Value = false;
            _commandGate.Release();
        }
    }

    public DatabaseProviderType ProviderType => DatabaseProviderType.PostgreSql;

    public async Task ConnectAsync(ConnectionStringInfo connectionInfo, CancellationToken cancellationToken = default)
    {
        var host = connectionInfo.Host;
        var port = connectionInfo.Port == 0 ? 5432 : connectionInfo.Port;

        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = host,
            Port = port,
            Database = connectionInfo.Database,
            Username = connectionInfo.Username,
            Password = connectionInfo.Password,
            // Una herramienta DBA no debe cancelar silenciosamente una consulta larga
            // por el valor predeterminado de 30 segundos de Npgsql. El usuario conserva
            // el botón Detener y puede declarar "Command Timeout" explícitamente en los
            // parámetros avanzados de la conexión cuando necesite un límite del cliente.
            CommandTimeout = 0
        };

        foreach (var (key, value) in connectionInfo.AdditionalParameters)
            builder[key] = value;

        _connection = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await _connection.OpenAsync(cancellationToken);
            _connectionInfo = connectionInfo;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            await _connection.DisposeAsync();
            _connection = null;
            _connectionInfo = null;
            throw new DatabaseConnectionException(host, port, ex);
        }
    }

    public async Task DisconnectAsync(CancellationToken cancellationToken = default)
    {
        if (_connection is not null)
        {
            await _connection.CloseAsync();
            await _connection.DisposeAsync();
            _connection = null;
            _connectionInfo = null;
        }
    }

    public async Task<IEnumerable<string>> GetDatabasesAsync(CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = "SELECT datname FROM pg_database WHERE datistemplate = false ORDER BY datname";
            return await QueryColumnAsync(sql, cancellationToken);
        });
    }

    public async Task<IEnumerable<string>> GetSchemasAsync(CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT schema_name FROM information_schema.schemata
                WHERE schema_name NOT IN ('pg_catalog', 'information_schema')
                ORDER BY schema_name
                """;
            return await QueryColumnAsync(sql, cancellationToken);
        });
    }

    public async Task<IEnumerable<TableInfo>> GetTablesAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT n.nspname, c.relname, c.reltuples::bigint,
                       CASE c.relkind WHEN 'p' THEN 'PartitionedTable'
                                      WHEN 'f' THEN 'ForeignTable'
                                      ELSE CASE WHEN c.relpersistence='u' THEN 'UnloggedTable' ELSE 'Table' END END,
                       c.relispartition,
                       pn.nspname, pc.relname,
                       CASE WHEN c.relispartition THEN pg_get_expr(c.relpartbound, c.oid, true)
                            WHEN c.relkind='p' THEN pg_get_partkeydef(c.oid) END,
                       owner.rolname,
                       CASE WHEN c.reltablespace=0 THEN NULL ELSE ts.spcname END,
                       pg_total_relation_size(c.oid)
                FROM pg_class c
                JOIN pg_namespace n ON n.oid=c.relnamespace
                JOIN pg_roles owner ON owner.oid=c.relowner
                LEFT JOIN pg_tablespace ts ON ts.oid=c.reltablespace
                LEFT JOIN pg_inherits inh ON inh.inhrelid=c.oid
                LEFT JOIN pg_class pc ON pc.oid=inh.inhparent
                LEFT JOIN pg_namespace pn ON pn.oid=pc.relnamespace
                WHERE c.relkind IN ('r','p','f')
                  AND n.nspname NOT IN ('pg_catalog','information_schema')
                  AND n.nspname !~ '^pg_toast'
                  AND (@schema IS NULL OR n.nspname=@schema)
                ORDER BY n.nspname, c.relispartition, c.relname
                """;

            await using var command = CreateCommand(sql);
            AddNullableTextParameter(command, "schema", schema);

            var results = new List<TableInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                results.Add(new TableInfo(
                    reader.GetString(0), reader.GetString(1), reader.GetInt64(2), reader.GetString(3), reader.GetBoolean(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5), reader.IsDBNull(6) ? null : reader.GetString(6),
                    reader.IsDBNull(7) ? null : reader.GetString(7), reader.GetString(8),
                    reader.IsDBNull(9) ? null : reader.GetString(9), reader.GetInt64(10)));

            return results;
        });
    }

    public async Task<IEnumerable<ViewInfo>> GetViewsAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT table_schema, table_name FROM information_schema.views
                WHERE table_schema NOT IN ('pg_catalog', 'information_schema')
                  AND (@schema IS NULL OR table_schema = @schema)
                ORDER BY table_schema, table_name
                """;

            await using var command = CreateCommand(sql);
            AddNullableTextParameter(command, "schema", schema);

            var results = new List<ViewInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                results.Add(new ViewInfo(reader.GetString(0), reader.GetString(1)));

            return results;
        });
    }

    public async Task<IEnumerable<FunctionInfo>> GetFunctionsAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT n.nspname, p.proname, pg_get_function_result(p.oid),
                       pg_get_function_identity_arguments(p.oid), l.lanname,
                       ARRAY(SELECT format_type(arg_oid, NULL)
                             FROM unnest(p.proargtypes::oid[]) WITH ORDINALITY AS args(arg_oid, ord)
                             ORDER BY ord),
                       p.pronargdefaults::int, p.provariadic <> 0
                FROM pg_proc p
                JOIN pg_namespace n ON n.oid=p.pronamespace
                JOIN pg_language l ON l.oid=p.prolang
                WHERE p.prokind IN ('f','a','w')
                  AND n.nspname <> 'information_schema'
                  AND (@schema IS NULL OR n.nspname=@schema)
                ORDER BY n.nspname,p.proname,pg_get_function_identity_arguments(p.oid)
                """;

            await using var command = CreateCommand(sql);
            AddNullableTextParameter(command, "schema", schema);

            var results = new List<FunctionInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(1);
                var args = reader.GetString(3);
                results.Add(new FunctionInfo(
                    reader.GetString(0), name, reader.GetString(2), args, reader.GetString(4), $"{name}({args})",
                    reader.GetFieldValue<string[]>(5), reader.GetInt32(6), reader.GetBoolean(7)));
            }

            return results;
        });
    }

    public async Task<IEnumerable<ProcedureInfo>> GetProceduresAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT n.nspname,p.proname,pg_get_function_identity_arguments(p.oid),l.lanname
                FROM pg_proc p
                JOIN pg_namespace n ON n.oid=p.pronamespace
                JOIN pg_language l ON l.oid=p.prolang
                WHERE p.prokind='p'
                  AND n.nspname NOT IN ('pg_catalog','information_schema')
                  AND (@schema IS NULL OR n.nspname=@schema)
                ORDER BY n.nspname,p.proname,pg_get_function_identity_arguments(p.oid)
                """;

            await using var command = CreateCommand(sql);
            AddNullableTextParameter(command, "schema", schema);

            var results = new List<ProcedureInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var name = reader.GetString(1);
                var args = reader.GetString(2);
                results.Add(new ProcedureInfo(reader.GetString(0), name, args, reader.GetString(3), $"{name}({args})"));
            }

            return results;
        });
    }

    public async Task<QueryResult> ExecuteQueryAsync(QueryText query, CancellationToken cancellationToken = default,
        int? maxRows = null, long rowOffset = 0, IReadOnlyList<SqlQueryParameter>? parameters = null)
    {
        return await GateAsync(async () =>
        {
            var result = new QueryResult { Status = QueryExecutionStatus.Running };
            var startedAt = DateTime.UtcNow;
            var serverMessages = new List<string>();
            NpgsqlConnection? noticeConnection = null;

            void CaptureNotice(object? _, NpgsqlNoticeEventArgs args)
            {
                lock (serverMessages)
                    serverMessages.Add(FormatServerNotice(args.Notice));
            }

            try
            {
                await EnsureConnectionOpenAsync(cancellationToken).ConfigureAwait(false);
                var commandText = ApplyResultRowLimit(query.Value, maxRows, rowOffset);
                await using var command = CreateCommand(commandText);
                AddQueryParameters(command, parameters);
                // Npgsql no incluye los mensajes asincrónicos del servidor (RAISE NOTICE,
                // WARNING, INFO, LOG, etc.) en ExecuteReader. Se reciben exclusivamente por
                // el evento Notice de la conexión, por lo que se suscribe sólo durante esta
                // ejecución. El gate del provider evita mezclar avisos de otras consultas.
                noticeConnection = _connection!;
                noticeConnection.Notice += CaptureNotice;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);

                // Un comando PostgreSQL puede producir varios conjuntos de resultados. Es el
                // caso típico de una función que devuelve refcursor:
                // BEGIN; SELECT abrir_cursor(...); FETCH ALL IN cursor; COMMIT;
                // El SELECT devuelve únicamente el nombre del cursor y FETCH devuelve las filas.
                // Antes solo se leía el primer conjunto y la grilla mostraba "micursor". Recorremos
                // todos los resultados y conservamos el último conjunto tabular para la grilla.
                var tabularResultCount = 0;
                do
                {
                    if (reader.FieldCount <= 0)
                        continue;

                    tabularResultCount++;
                    var columnNames = new List<string>(reader.FieldCount);
                    var rows = new List<IReadOnlyList<object?>>();

                    var columnTypes = new List<string?>();
                    var columnNullable = new List<bool?>();
                    var schema = reader.GetColumnSchema();
                    for (var i = 0; i < reader.FieldCount; i++)
                    {
                        columnNames.Add(reader.GetName(i));
                        columnTypes.Add(reader.GetDataTypeName(i));
                        columnNullable.Add(i < schema.Count ? schema[i].AllowDBNull : null);
                    }

                    var resultWasTruncated = false;
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        // La consulta limitada devuelve una fila adicional para poder informar
                        // con certeza que existen más datos, sin conservarla ni renderizarla.
                        if (maxRows is > 0 && rows.Count >= maxRows.Value)
                        {
                            resultWasTruncated = true;
                            continue;
                        }

                        var row = new object?[reader.FieldCount];
                        // Lectura campo a campo y tolerante: si Npgsql no tiene mapeo nativo para algún
                        // tipo (p. ej. txid_snapshot/pg_snapshot), GetValue lanza InvalidCastException.
                        // Si usáramos GetValues aquí, una sola columna sin mapeo volcaría TODA la
                        // consulta y la grilla quedaría vacía. Aquí esa columna queda null y el resto se
                        // lee con normalidad (la pestaña Datos añade ::text para mostrar su valor).
                        for (var i = 0; i < reader.FieldCount; i++)
                        {
                            if (reader.IsDBNull(i))
                            {
                                row[i] = null;
                                continue;
                            }
                            try
                            {
                                row[i] = reader.GetValue(i);
                            }
                            catch (Exception)
                            {
                                row[i] = null;
                            }
                        }
                        rows.Add(row);
                    }

                    result.ColumnNames.Clear();
                    result.ColumnNames.AddRange(columnNames);
                    result.ColumnDataTypes.Clear();
                    result.ColumnDataTypes.AddRange(columnTypes);
                    result.ColumnNullable.Clear();
                    result.ColumnNullable.AddRange(columnNullable);
                    result.Rows.Clear();
                    result.Rows.AddRange(rows);
                    var resultSet = new QueryResult
                    {
                        Title = $"Resultado {tabularResultCount}",
                        ColumnNames = columnNames,
                        ColumnDataTypes = columnTypes,
                        ColumnNullable = columnNullable,
                        Rows = rows,
                        RowsAffected = rows.Count,
                        Status = QueryExecutionStatus.Completed,
                        IsTruncated = resultWasTruncated,
                        ResultOffset = rowOffset,
                        ResultPageSize = maxRows,
                        HasMoreRows = resultWasTruncated
                    };
                    if (resultWasTruncated)
                    {
                        var message = $"Resultado limitado a {maxRows!.Value:N0} filas. Hay más registros disponibles.";
                        resultSet.Messages.Add(message);
                        result.Messages.Add(message);
                        result.IsTruncated = true;
                    }
                    result.ResultSets.Add(resultSet);
                }
                while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));

                if (tabularResultCount > 1)
                    result.Messages.Add($"Se procesaron {tabularResultCount} conjuntos de resultados; se muestra el último.");

                result.RowsAffected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : result.Rows.Count;
                result.ResultOffset = rowOffset;
                result.ResultPageSize = maxRows;
                result.HasMoreRows = result.IsTruncated;
                result.Status = QueryExecutionStatus.Completed;
            }
            catch (OperationCanceledException)
            {
                result.Status = QueryExecutionStatus.Cancelled;
            }
            catch (Exception ex)
            {
                result.Status = QueryExecutionStatus.Failed;
                result.ErrorMessage = FormatQueryException(ex);
            }
            finally
            {
                if (noticeConnection is not null)
                    noticeConnection.Notice -= CaptureNotice;
                lock (serverMessages)
                    result.Messages.AddRange(serverMessages);
                result.Duration = DateTime.UtcNow - startedAt;
            }

            return result;
        });
    }

    /// <summary>
    /// Ejecuta el destino conservando el NOTICE que anuncia el puerto del depurador. El método
    /// normal sólo entrega notices al finalizar, pero aquí el controlador debe adjuntarse mientras
    /// la rutina sigue detenida; por eso la notificación se publica en tiempo real.
    /// </summary>
    public async Task<QueryResult> ExecuteDebugTargetAsync(QueryText invocation,
        Func<int, ValueTask> breakpointPortAvailable, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(breakpointPortAvailable);
        return await GateAsync(async () =>
        {
            var result = new QueryResult { Status = QueryExecutionStatus.Running };
            var startedAt = DateTime.UtcNow;
            var messages = new List<string>();
            NpgsqlConnection? noticeConnection = null;

            void CaptureNotice(object? _, NpgsqlNoticeEventArgs args)
            {
                var formatted = FormatServerNotice(args.Notice);
                lock (messages) messages.Add(formatted);
                var match = Regex.Match(args.Notice.MessageText,
                    @"\bPLDBGBREAK\s*:\s*(?<port>\d+)\b",
                    RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
                if (match.Success && int.TryParse(match.Groups["port"].Value, out var port))
                    _ = breakpointPortAvailable(port);
            }

            try
            {
                await using var command = CreateCommand(invocation.Value);
                noticeConnection = _connection!;
                noticeConnection.Notice += CaptureNotice;
                await using var reader = await command.ExecuteReaderAsync(cancellationToken).ConfigureAwait(false);
                var setNumber = 0;
                do
                {
                    if (reader.FieldCount <= 0) continue;
                    setNumber++;
                    var names = Enumerable.Range(0, reader.FieldCount).Select(reader.GetName).ToList();
                    var types = Enumerable.Range(0, reader.FieldCount).Select(index => (string?)reader.GetDataTypeName(index)).ToList();
                    var schema = reader.GetColumnSchema();
                    var nullable = Enumerable.Range(0, reader.FieldCount)
                        .Select(index => index < schema.Count ? schema[index].AllowDBNull : null).ToList();
                    var rows = new List<IReadOnlyList<object?>>();
                    while (await reader.ReadAsync(cancellationToken).ConfigureAwait(false))
                    {
                        var row = new object?[reader.FieldCount];
                        for (var index = 0; index < reader.FieldCount; index++)
                        {
                            if (reader.IsDBNull(index)) continue;
                            try { row[index] = reader.GetValue(index); }
                            catch (Exception) { row[index] = null; }
                        }
                        rows.Add(row);
                    }
                    result.ColumnNames = names;
                    result.ColumnDataTypes = types;
                    result.ColumnNullable = nullable;
                    result.Rows = rows;
                    result.ResultSets.Add(new QueryResult
                    {
                        Title = $"Resultado {setNumber}", ColumnNames = names, ColumnDataTypes = types,
                        ColumnNullable = nullable, Rows = rows,
                        RowsAffected = rows.Count, Status = QueryExecutionStatus.Completed
                    });
                } while (await reader.NextResultAsync(cancellationToken).ConfigureAwait(false));
                result.RowsAffected = reader.RecordsAffected >= 0 ? reader.RecordsAffected : result.Rows.Count;
                result.Status = QueryExecutionStatus.Completed;
            }
            catch (OperationCanceledException)
            {
                result.Status = QueryExecutionStatus.Cancelled;
            }
            catch (Exception ex)
            {
                result.Status = QueryExecutionStatus.Failed;
                result.ErrorMessage = ex.Message;
            }
            finally
            {
                if (noticeConnection is not null) noticeConnection.Notice -= CaptureNotice;
                lock (messages) result.Messages.AddRange(messages);
                result.Duration = DateTime.UtcNow - startedAt;
            }
            return result;
        });
    }

    private static string FormatServerNotice(PostgresNotice notice)
    {
        var severity = string.IsNullOrWhiteSpace(notice.InvariantSeverity)
            ? notice.Severity
            : notice.InvariantSeverity;
        var message = new StringBuilder($"[{severity}] {notice.MessageText}");
        if (!string.IsNullOrWhiteSpace(notice.Detail))
            message.AppendLine().Append("DETAIL: ").Append(notice.Detail);
        if (!string.IsNullOrWhiteSpace(notice.Hint))
            message.AppendLine().Append("HINT: ").Append(notice.Hint);
        return message.ToString();
    }

    /// <summary>
    /// Aplica el límite en el servidor para que PostgreSQL no envíe millones de filas que la
    /// grilla no mostrará. Se solicita una fila adicional para detectar truncamiento. Las
    /// sentencias no tabulares se conservan exactamente como fueron escritas.
    /// </summary>
    private static string ApplyResultRowLimit(string sql, int? maxRows, long rowOffset)
    {
        if (maxRows is not > 0)
            return sql;

        var trimmed = sql.Trim().TrimEnd(';').TrimEnd();
        if (trimmed.Length == 0)
            return sql;

        var fetch = Regex.Match(trimmed,
            """^FETCH\s+ALL\s+(?:IN|FROM)\s+(?<cursor>(?:"(?:""|[^"])+"|[A-Za-z_][A-Za-z0-9_$]*))$""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (fetch.Success && rowOffset == 0)
            return $"FETCH FORWARD {(long)maxRows.Value + 1} FROM {fetch.Groups["cursor"].Value};";

        // El editor divide previamente los scripts. Si llega una sentencia compuesta o SELECT
        // INTO, no se reescribe para no alterar su semántica; la lectura sigue limitada en memoria.
        if (trimmed.Contains(';') || Regex.IsMatch(trimmed, @"\bINTO\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return sql;

        if (Regex.IsMatch(trimmed, @"^(SELECT|WITH|VALUES|TABLE)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return $"SELECT * FROM ({trimmed}) AS __dbpilot_limited_result LIMIT {(long)maxRows.Value + 1} OFFSET {Math.Max(0, rowOffset)};";

        return sql;
    }

    public async Task BeginTransactionAsync(CancellationToken cancellationToken = default)
    {
        EnsureConnected();
        _transaction = await _connection!.BeginTransactionAsync(cancellationToken);
    }

    public async Task CommitTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is null) return;
        await _transaction.CommitAsync(cancellationToken);
        await _transaction.DisposeAsync();
        _transaction = null;
    }

    public async Task RollbackTransactionAsync(CancellationToken cancellationToken = default)
    {
        if (_transaction is null) return;
        await _transaction.RollbackAsync(cancellationToken);
        await _transaction.DisposeAsync();
        _transaction = null;
    }

    public async Task<DatabaseTable> GetTableDetailAsync(string schema, string tableName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        var table = new DatabaseTable
        {
            Name = new ObjectName(tableName),
            Schema = new SchemaName(schema)
        };

        const string columnsSql = """
            SELECT a.attname,format_type(a.atttypid,a.atttypmod),NOT a.attnotnull,
                   info.character_maximum_length,info.numeric_precision,info.numeric_scale,
                   pg_get_expr(ad.adbin,ad.adrelid,true),a.attnum::int,a.attidentity<>'',d.description,
                   CASE WHEN a.attgenerated<>'' THEN pg_get_expr(ad.adbin,ad.adrelid,true) END,
                   CASE a.attidentity WHEN 'a' THEN 'ALWAYS' WHEN 'd' THEN 'BY DEFAULT' END,
                   CASE WHEN coll.oid IS NULL THEN NULL ELSE format('%I.%I',collnsp.nspname,coll.collname) END,
                   CASE a.attgenerated WHEN 's' THEN 'STORED' WHEN 'v' THEN 'VIRTUAL' END,
                   (SELECT string_agg(format('%I %L',option_name,option_value),', ')
                    FROM pg_options_to_table(a.attfdwoptions)),
                   CASE a.attstorage WHEN 'p' THEN 'PLAIN' WHEN 'e' THEN 'EXTERNAL'
                                     WHEN 'm' THEN 'MAIN' WHEN 'x' THEN 'EXTENDED' END
            FROM pg_attribute a
            JOIN pg_class cl ON cl.oid=a.attrelid
            JOIN pg_namespace n ON n.oid=cl.relnamespace
            LEFT JOIN pg_attrdef ad ON ad.adrelid=a.attrelid AND ad.adnum=a.attnum
            LEFT JOIN pg_description d ON d.objoid=cl.oid AND d.objsubid=a.attnum
            LEFT JOIN pg_collation coll ON coll.oid=a.attcollation AND a.attcollation<>0
            LEFT JOIN pg_namespace collnsp ON collnsp.oid=coll.collnamespace
            LEFT JOIN information_schema.columns info ON info.table_schema=n.nspname AND info.table_name=cl.relname AND info.column_name=a.attname
            WHERE n.nspname=@schema AND cl.relname=@table AND a.attnum>0 AND NOT a.attisdropped
            ORDER BY a.attnum
            """;

        await using (var command = CreateCommand(columnsSql))
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", tableName);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                table.Columns.Add(new DatabaseColumn
                {
                    Name = reader.GetString(0),
                    DataType = reader.GetString(1),
                    IsNullable = reader.GetBoolean(2),
                    MaxLength = reader.IsDBNull(3) ? null : reader.GetInt32(3),
                    NumericPrecision = reader.IsDBNull(4) ? null : reader.GetInt32(4),
                    NumericScale = reader.IsDBNull(5) ? null : reader.GetInt32(5),
                    DefaultValue = reader.IsDBNull(6) ? null : reader.GetString(6),
                    OrdinalPosition = reader.GetInt32(7),
                    IsIdentity = reader.GetBoolean(8),
                    Comment = reader.IsDBNull(9) ? null : reader.GetString(9),
                    GeneratedExpression=reader.IsDBNull(10)?null:reader.GetString(10),
                    IdentityGeneration=reader.IsDBNull(11)?null:reader.GetString(11),
                    Collation=reader.IsDBNull(12)?null:reader.GetString(12),
                    GeneratedKind=reader.IsDBNull(13)?null:reader.GetString(13),
                    ForeignOptionsDefinition=reader.IsDBNull(14)?null:reader.GetString(14),
                    Storage=reader.IsDBNull(15)?null:reader.GetString(15)
                });
            }
        }

        // pg_constraint + pg_get_constraintdef is the authoritative source: it covers
        // CHECK/EXCLUDE (which information_schema barely exposes) and FK update/delete actions in one pass.
        const string constraintsSql = """
            SELECT
                con.conname,
                con.contype,
                pg_get_constraintdef(con.oid, true),
                (SELECT array_agg(a.attname ORDER BY x.ord)
                 FROM unnest(con.conkey) WITH ORDINALITY AS x(attnum, ord)
                 JOIN pg_attribute a ON a.attrelid = con.conrelid AND a.attnum = x.attnum),
                CASE WHEN con.confrelid <> 0 THEN format('%I.%I', ref_n.nspname, ref_cl.relname) END,
                (SELECT array_agg(a.attname ORDER BY x.ord)
                 FROM unnest(con.confkey) WITH ORDINALITY AS x(attnum, ord)
                 JOIN pg_attribute a ON a.attrelid = con.confrelid AND a.attnum = x.attnum),
                con.confupdtype,
                con.confdeltype,
                con.convalidated,
                con.condeferrable,
                con.condeferred,
                con.confmatchtype,
                con.conislocal = false,
                obj_description(con.oid, 'pg_constraint')
            FROM pg_constraint con
            JOIN pg_class cl ON cl.oid = con.conrelid
            JOIN pg_namespace n ON n.oid = cl.relnamespace
            LEFT JOIN pg_class ref_cl ON ref_cl.oid = con.confrelid
            LEFT JOIN pg_namespace ref_n ON ref_n.oid = ref_cl.relnamespace
            WHERE n.nspname = @schema AND cl.relname = @table
            ORDER BY con.conname
            """;

        await using (var command = CreateCommand(constraintsSql))
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", tableName);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                var type = MapConstraintType(reader.GetChar(1));
                var definition = reader.GetString(2);

                var constraint = new DatabaseConstraint
                {
                    Name = reader.GetString(0),
                    Type = type,
                    Definition = definition,
                    CheckExpression = type == ConstraintType.Check ? definition : null,
                    Columns = reader.IsDBNull(3) ? [] : reader.GetFieldValue<string[]>(3).ToList(),
                    ReferencedTable = reader.IsDBNull(4) ? null : reader.GetString(4),
                    ReferencedColumns = reader.IsDBNull(5) ? null : reader.GetFieldValue<string[]>(5).ToList(),
                    UpdateAction = MapAction(reader.GetChar(6)),
                    DeleteAction = MapAction(reader.GetChar(7)),
                    IsValidated = reader.GetBoolean(8),
                    IsDeferrable = reader.GetBoolean(9),
                    IsInitiallyDeferred = reader.GetBoolean(10),
                    MatchType = MapMatchType(reader.GetChar(11)),
                    IsInherited = reader.GetBoolean(12),
                    Comment = reader.IsDBNull(13) ? null : reader.GetString(13)
                };
                table.Constraints.Add(constraint);

                if (constraint.Type == ConstraintType.PrimaryKey)
                {
                    foreach (var columnName in constraint.Columns)
                    {
                        var column = table.Columns.FirstOrDefault(c => c.Name == columnName);
                        if (column is not null) column.IsPrimaryKey = true;
                    }
                }
            }
        }

        const string indexesSql = """
            SELECT i.relname,ix.indisunique,
                   (SELECT array_agg(a.attname ORDER BY x.ord)
                    FROM unnest(ix.indkey) WITH ORDINALITY AS x(attnum, ord)
                    JOIN pg_attribute a ON a.attrelid=ix.indrelid AND a.attnum=x.attnum
                    WHERE x.attnum>0),
                   am.amname,pg_get_indexdef(i.oid),pg_get_expr(ix.indpred,ix.indrelid,true),
                   ix.indisprimary,ix.indisvalid,CASE WHEN i.reltablespace=0 THEN NULL ELSE ts.spcname END,pg_relation_size(i.oid),
                   obj_description(i.oid, 'pg_class')
            FROM pg_index ix
            JOIN pg_class i ON i.oid = ix.indexrelid
            JOIN pg_class t ON t.oid = ix.indrelid
            JOIN pg_namespace n ON n.oid = t.relnamespace
            JOIN pg_am am ON am.oid=i.relam
            LEFT JOIN pg_tablespace ts ON ts.oid=i.reltablespace
            WHERE n.nspname = @schema AND t.relname = @table
            ORDER BY i.relname
            """;

        await using (var command = CreateCommand(indexesSql))
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", tableName);

            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                table.Indexes.Add(new DatabaseIndex
                {
                    Name = reader.GetString(0),
                    IsUnique = reader.GetBoolean(1),
                    Columns = reader.IsDBNull(2) ? [] : reader.GetFieldValue<string[]>(2).ToList(),
                    AccessMethod=reader.GetString(3),Definition=reader.GetString(4),
                    Predicate=reader.IsDBNull(5)?null:reader.GetString(5),IsPrimary=reader.GetBoolean(6),
                    IsValid=reader.GetBoolean(7),Tablespace=reader.IsDBNull(8)?null:reader.GetString(8),SizeBytes=reader.GetInt64(9),
                    Comment=reader.IsDBNull(10)?null:reader.GetString(10)
                });
            }
        }

        const string commentSql = """
            SELECT obj_description(cl.oid),owner.rolname,
                   CASE cl.relkind WHEN 'p' THEN 'PartitionedTable' WHEN 'f' THEN 'ForeignTable' ELSE 'Table' END,
                   CASE cl.relpersistence WHEN 'u' THEN 'Unlogged' WHEN 't' THEN 'Temporary' ELSE 'Permanent' END,
                   CASE WHEN cl.reltablespace=0 THEN NULL ELSE ts.spcname END,pg_total_relation_size(cl.oid),
                   cl.relrowsecurity,cl.relforcerowsecurity,
                   CASE WHEN cl.relkind='p' THEN pg_get_partkeydef(cl.oid) END,
                   CASE WHEN cl.relispartition THEN pg_get_expr(cl.relpartbound,cl.oid,true) END,
                   parent_ns.nspname,parent.relname,fs.srvname,
                   (SELECT string_agg(format('%I %L',option_name,option_value),', ')
                    FROM pg_options_to_table(ft.ftoptions))
            FROM pg_class cl
            JOIN pg_namespace n ON n.oid = cl.relnamespace
            JOIN pg_roles owner ON owner.oid=cl.relowner
            LEFT JOIN pg_tablespace ts ON ts.oid=cl.reltablespace
            LEFT JOIN pg_inherits inh ON inh.inhrelid=cl.oid
            LEFT JOIN pg_class parent ON parent.oid=inh.inhparent
            LEFT JOIN pg_namespace parent_ns ON parent_ns.oid=parent.relnamespace
            LEFT JOIN pg_foreign_table ft ON ft.ftrelid=cl.oid
            LEFT JOIN pg_foreign_server fs ON fs.oid=ft.ftserver
            WHERE n.nspname = @schema AND cl.relname = @table
            """;

        await using (var command = CreateCommand(commentSql))
        {
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("table", tableName);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            if(await reader.ReadAsync(cancellationToken))
            {
                table.Comment=reader.IsDBNull(0)?null:reader.GetString(0);table.Owner=reader.GetString(1);table.Kind=reader.GetString(2);
                table.Persistence=reader.GetString(3);table.Tablespace=reader.IsDBNull(4)?null:reader.GetString(4);table.SizeBytes=reader.GetInt64(5);
                table.RowSecurityEnabled=reader.GetBoolean(6);table.RowSecurityForced=reader.GetBoolean(7);
                table.PartitionKeyDefinition=reader.IsDBNull(8)?null:reader.GetString(8);table.PartitionBoundDefinition=reader.IsDBNull(9)?null:reader.GetString(9);
                table.ParentSchema=reader.IsDBNull(10)?null:reader.GetString(10);table.ParentTable=reader.IsDBNull(11)?null:reader.GetString(11);
                table.ForeignServer=reader.IsDBNull(12)?null:reader.GetString(12);table.ForeignOptionsDefinition=reader.IsDBNull(13)?null:reader.GetString(13);
            }
        }

        // reltuples es una estimación O(1): no hace COUNT(*) ni bloquea la pestaña Data sobre
        // tablas de millones de filas. En tablas particionadas, el padre suele tener reltuples=0;
        // por eso se suman recursivamente solo las particiones hoja.
        const string rowCountSql = """
            WITH RECURSIVE relation_tree AS (
                SELECT c.oid, c.relkind, c.reltuples
                FROM pg_class c
                WHERE c.oid = to_regclass(@qualified)
                UNION ALL
                SELECT child.oid, child.relkind, child.reltuples
                FROM relation_tree parent
                JOIN pg_inherits inheritance ON inheritance.inhparent = parent.oid
                JOIN pg_class child ON child.oid = inheritance.inhrelid
            )
            SELECT COALESCE(SUM(GREATEST(reltuples, 0)) FILTER (WHERE relkind <> 'p'), 0)::BIGINT
            FROM relation_tree
            """;
        await using (var command = CreateCommand(rowCountSql))
        {
            command.Parameters.AddWithValue("qualified", $"{schema}.{tableName}");
            var result = await command.ExecuteScalarAsync(cancellationToken);
            table.RowCount = result is long l ? l : null;
        }

        return table;
        });
    }

    /// <summary>
    /// Ruta O(columnas) usada por diagnósticos en segundo plano. Evita cargar
    /// constraints, índices, triggers y estadísticas en cada tabla referenciada.
    /// También funciona para vistas porque consulta pg_attribute/pg_class.
    /// </summary>
    public async Task<DatabaseTable> GetRelationColumnsAsync(
        string schema,
        string relationName,
        CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            var relation = new DatabaseTable
            {
                Name = new ObjectName(relationName),
                Schema = new SchemaName(schema)
            };

            const string sql = """
                SELECT a.attname, format_type(a.atttypid,a.atttypmod), NOT a.attnotnull,
                       a.attnum::int, a.attidentity<>'', d.description
                FROM pg_attribute a
                JOIN pg_class cl ON cl.oid=a.attrelid
                JOIN pg_namespace n ON n.oid=cl.relnamespace
                LEFT JOIN pg_description d ON d.objoid=cl.oid AND d.objsubid=a.attnum
                WHERE n.nspname=@schema AND cl.relname=@relation
                  AND a.attnum>0 AND NOT a.attisdropped
                ORDER BY a.attnum
                """;

            await using var command = CreateCommand(sql);
            command.Parameters.AddWithValue("schema", schema);
            command.Parameters.AddWithValue("relation", relationName);
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                relation.Columns.Add(new DatabaseColumn
                {
                    Name = reader.GetString(0),
                    DataType = reader.GetString(1),
                    IsNullable = reader.GetBoolean(2),
                    OrdinalPosition = reader.GetInt32(3),
                    IsIdentity = reader.GetBoolean(4),
                    Comment = reader.IsDBNull(5) ? null : reader.GetString(5)
                });
            }
            return relation;
        });
    }

    public async Task<IReadOnlyList<string>> GetSearchPathAsync(CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            await using var command = CreateCommand("SELECT current_schemas(false)");
            var value = await command.ExecuteScalarAsync(cancellationToken);
            return value is string[] schemas && schemas.Length > 0 ? schemas : ["public"];
        });
    }

    public async Task<DatabaseView> GetViewDetailAsync(string schema, string viewName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        var view = new DatabaseView
        {
            Name = new ObjectName(viewName),
            Schema = new SchemaName(schema)
        };

        const string sql = "SELECT view_definition FROM information_schema.views WHERE table_schema = @schema AND table_name = @view";
        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("view", viewName);

        var definition = await command.ExecuteScalarAsync(cancellationToken);
        view.Definition = definition as string ?? string.Empty;

        const string columnsSql = """
            SELECT column_name, data_type, is_nullable, ordinal_position
            FROM information_schema.columns
            WHERE table_schema = @schema AND table_name = @view
            ORDER BY ordinal_position
            """;

        await using var columnsCommand = CreateCommand(columnsSql);
        columnsCommand.Parameters.AddWithValue("schema", schema);
        columnsCommand.Parameters.AddWithValue("view", viewName);

        await using var reader = await columnsCommand.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            view.Columns.Add(new DatabaseColumn
            {
                Name = reader.GetString(0),
                DataType = reader.GetString(1),
                IsNullable = reader.GetString(2) == "YES",
                OrdinalPosition = reader.GetInt32(3)
            });
        }

        return view;
        });
    }

    public async Task<DatabaseFunction> GetFunctionDetailAsync(string schema, string functionName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        var function = new DatabaseFunction
        {
            Name = new ObjectName(functionName),
            Schema = new SchemaName(schema)
        };

        const string sql = """
            SELECT data_type, routine_definition FROM information_schema.routines
            WHERE routine_schema = @schema AND routine_name = @name AND routine_type = 'FUNCTION'
            """;

        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("name", functionName);

        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        if (await reader.ReadAsync(cancellationToken))
        {
            function.ReturnType = reader.IsDBNull(0) ? "void" : reader.GetString(0);
            function.Definition = reader.IsDBNull(1) ? string.Empty : reader.GetString(1);
        }

        return function;
        });
    }

    public async Task<DatabaseProcedure> GetProcedureDetailAsync(string schema, string procedureName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        var procedure = new DatabaseProcedure
        {
            Name = new ObjectName(procedureName),
            Schema = new SchemaName(schema)
        };

        const string sql = """
            SELECT routine_definition FROM information_schema.routines
            WHERE routine_schema = @schema AND routine_name = @name AND routine_type = 'PROCEDURE'
            """;

        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("name", procedureName);

        var definition = await command.ExecuteScalarAsync(cancellationToken);
        procedure.Definition = definition as string ?? string.Empty;

        return procedure;
        });
    }

    public async Task<IEnumerable<DatabaseTrigger>> GetTriggersAsync(string schema, string? tableName = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = """
            SELECT t.tgname,c.relname,
                   concat_ws(', ',
                       CASE WHEN (t.tgtype::int & 4)  <> 0 THEN 'INSERT' END,
                       CASE WHEN (t.tgtype::int & 8)  <> 0 THEN 'DELETE' END,
                       CASE WHEN (t.tgtype::int & 16) <> 0 THEN 'UPDATE' END,
                       CASE WHEN (t.tgtype::int & 32) <> 0 THEN 'TRUNCATE' END),
                   pg_get_triggerdef(t.oid,true)||';',
                   obj_description(t.oid,'pg_trigger'),
                   t.tgenabled <> 'D'
            FROM pg_trigger t
            JOIN pg_class c ON c.oid=t.tgrelid
            JOIN pg_namespace n ON n.oid=c.relnamespace
            WHERE n.nspname=@schema AND NOT t.tgisinternal
              AND (@table IS NULL OR c.relname=@table)
            ORDER BY c.relname,t.tgname
            """;

        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("schema", schema);
        AddNullableTextParameter(command, "table", tableName);

        var triggers = new List<DatabaseTrigger>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            triggers.Add(new DatabaseTrigger
            {
                Name = new ObjectName(reader.GetString(0)),
                Schema = new SchemaName(schema),
                TableName = reader.GetString(1),
                TriggerEvent = reader.GetString(2),
                Definition = reader.IsDBNull(3) ? string.Empty : reader.GetString(3),
                Comment = reader.IsDBNull(4) ? null : reader.GetString(4),
                IsEnabled = reader.GetBoolean(5)
            });
        }

        return triggers;
        });
    }

    public async Task<IEnumerable<TablePrivilege>> GetTablePrivilegesAsync(string schema, string tableName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        // information_schema.role_table_grants expone, por (grantee, privilegio), los GRANT
        // vigentes sobre la tabla. Se excluye al owner implícito (grantee vacío = PUBLIC se
        // conserva; el owner real aparece como el rol propietario).
        const string sql = """
            SELECT grantee, privilege_type, is_grantable
            FROM information_schema.role_table_grants
            WHERE table_schema = @schema AND table_name = @table
              AND grantee <> ''
            ORDER BY grantee, privilege_type
            """;

        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("schema", schema);
        command.Parameters.AddWithValue("table", tableName);

        var privileges = new List<TablePrivilege>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            privileges.Add(new TablePrivilege
            {
                Grantee = reader.GetString(0),
                Privilege = reader.GetString(1),
                IsGrantable = !reader.IsDBNull(2) && reader.GetString(2) == "YES"
            });
        }

        return privileges;
        });
    }

    public async Task<IEnumerable<TableDependency>> GetTableDependenciesAsync(string schema, string tableName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        // Catálogo enriquecido para construir un árbol al estilo EMS: cada fila incluye
        // dirección, carpeta visual, objeto padre y definición DDL seleccionable.
        var qualified = $"{QuoteIdentifier(schema)}.{QuoteIdentifier(tableName)}";
        const string sql = """
            WITH target AS (SELECT to_regclass(@qualified)::oid AS oid),
            dependencies AS (
                -- Tablas hijas/particiones: dependen estructuralmente de la tabla actual.
                SELECT cn.nspname AS object_schema, child.relname AS object_name,
                       CASE child.relkind WHEN 'p' THEN 'Tabla particionada' ELSE 'Tabla' END AS object_kind,
                       'Dependen de esta tabla' AS direction, 'Tablas' AS category,
                       NULL::text AS parent_name,
                       CASE WHEN child.relispartition
                            THEN format(E'-- Partición de %s\n-- Límite: %s', @qualified,
                                        pg_get_expr(child.relpartbound, child.oid, true))
                            ELSE format('ALTER TABLE %I.%I INHERIT %s;', cn.nspname, child.relname, @qualified)
                       END AS definition
                FROM pg_inherits i
                JOIN target t ON t.oid = i.inhparent
                JOIN pg_class child ON child.oid = i.inhrelid
                JOIN pg_namespace cn ON cn.oid = child.relnamespace

                UNION ALL
                -- Vistas y vistas materializadas cuya regla SELECT referencia la tabla.
                SELECT vn.nspname, view_class.relname,
                       CASE view_class.relkind WHEN 'm' THEN 'Vista materializada' ELSE 'Vista' END,
                       'Dependen de esta tabla',
                       CASE view_class.relkind WHEN 'm' THEN 'Vistas materializadas' ELSE 'Vistas' END,
                       NULL::text,
                       format(E'CREATE %sVIEW %I.%I AS\n%s;',
                              CASE view_class.relkind WHEN 'm' THEN 'MATERIALIZED ' ELSE '' END,
                              vn.nspname, view_class.relname, pg_get_viewdef(view_class.oid, true))
                FROM pg_depend d
                JOIN target t ON t.oid = d.refobjid
                JOIN pg_rewrite rw ON rw.oid = d.objid AND d.classid = 'pg_rewrite'::regclass
                JOIN pg_class view_class ON view_class.oid = rw.ev_class AND view_class.relkind IN ('v', 'm')
                JOIN pg_namespace vn ON vn.oid = view_class.relnamespace
                WHERE view_class.oid <> t.oid

                UNION ALL
                -- FK entrantes bajo la tabla que contiene cada constraint.
                SELECT n.nspname, con.conname, 'Clave foránea', 'Dependen de esta tabla',
                       'Tablas', cl.relname,
                       format('ALTER TABLE %I.%I ADD CONSTRAINT %I %s;',
                              n.nspname, cl.relname, con.conname, pg_get_constraintdef(con.oid, true))
                FROM pg_constraint con
                JOIN target t ON t.oid = con.confrelid
                JOIN pg_class cl ON cl.oid = con.conrelid
                JOIN pg_namespace n ON n.oid = cl.relnamespace
                WHERE con.contype = 'f'

                UNION ALL
                -- Triggers de la tabla y de sus particiones directas.
                SELECT n.nspname, trg.tgname, 'Trigger', 'Dependen de esta tabla',
                       'Triggers', rel.relname, pg_get_triggerdef(trg.oid, true) || ';'
                FROM pg_trigger trg
                JOIN pg_class rel ON rel.oid = trg.tgrelid
                JOIN pg_namespace n ON n.oid = rel.relnamespace
                JOIN target t ON trg.tgrelid = t.oid OR trg.tgrelid IN
                    (SELECT inhrelid FROM pg_inherits WHERE inhparent = t.oid)
                WHERE NOT trg.tgisinternal

                UNION ALL
                -- Secuencias SERIAL/IDENTITY propiedad de columnas de la tabla.
                SELECT sn.nspname, seq.relname, 'Secuencia', 'Dependen de esta tabla',
                       'Secuencias', NULL::text,
                       format('CREATE SEQUENCE %I.%I AS %s INCREMENT BY %s MINVALUE %s MAXVALUE %s START WITH %s CACHE %s%s;',
                              sn.nspname, seq.relname, format_type(s.seqtypid, NULL), s.seqincrement,
                              s.seqmin, s.seqmax, s.seqstart, s.seqcache,
                              CASE WHEN s.seqcycle THEN ' CYCLE' ELSE ' NO CYCLE' END)
                FROM pg_depend d
                JOIN target t ON t.oid = d.refobjid
                JOIN pg_class seq ON seq.oid = d.objid AND seq.relkind = 'S'
                JOIN pg_namespace sn ON sn.oid = seq.relnamespace
                JOIN pg_sequence s ON s.seqrelid = seq.oid
                WHERE d.classid = 'pg_class'::regclass AND d.deptype IN ('a', 'i')

                UNION ALL
                -- Columnas de tablas referenciadas por FK salientes.
                SELECT refn.nspname, refatt.attname, 'Columna referenciada', 'Esta tabla depende de',
                       'Tablas', refcl.relname,
                       format(E'-- Relación mediante %I\nALTER TABLE %s ADD CONSTRAINT %I %s;',
                              con.conname, @qualified, con.conname, pg_get_constraintdef(con.oid, true))
                FROM pg_constraint con
                JOIN target t ON t.oid = con.conrelid
                JOIN pg_class refcl ON refcl.oid = con.confrelid
                JOIN pg_namespace refn ON refn.oid = refcl.relnamespace
                JOIN LATERAL unnest(con.confkey) WITH ORDINALITY AS key(attnum, ord) ON true
                JOIN pg_attribute refatt ON refatt.attrelid = refcl.oid AND refatt.attnum = key.attnum
                WHERE con.contype = 'f'

                UNION ALL
                -- Funciones ejecutadas por triggers de la tabla/particiones.
                SELECT pn.nspname, proc.proname || '()', 'Función', 'Esta tabla depende de',
                       'Funciones', NULL::text, pg_get_functiondef(proc.oid)
                FROM pg_trigger trg
                JOIN pg_proc proc ON proc.oid = trg.tgfoid
                JOIN pg_namespace pn ON pn.oid = proc.pronamespace
                JOIN target t ON trg.tgrelid = t.oid OR trg.tgrelid IN
                    (SELECT inhrelid FROM pg_inherits WHERE inhparent = t.oid)
                WHERE NOT trg.tgisinternal

                UNION ALL
                -- Índices que materializan PK/UNIQUE/orden sobre la tabla.
                SELECT n.nspname, idx.relname, 'Índice', 'Esta tabla depende de',
                       'Índices', NULL::text, pg_get_indexdef(idx.oid) || ';'
                FROM pg_index ix
                JOIN target t ON t.oid = ix.indrelid
                JOIN pg_class idx ON idx.oid = ix.indexrelid
                JOIN pg_namespace n ON n.oid = idx.relnamespace

                UNION ALL
                -- Tipos ENUM usados directamente por columnas.
                SELECT tn.nspname, typ.typname, 'Tipo enumerado', 'Esta tabla depende de',
                       'Tipos enumerados', NULL::text,
                       format('CREATE TYPE %I.%I AS ENUM (%s);', tn.nspname, typ.typname,
                              string_agg(quote_literal(en.enumlabel), ', ' ORDER BY en.enumsortorder))
                FROM pg_attribute att
                JOIN target t ON t.oid = att.attrelid
                JOIN pg_type typ ON typ.oid = att.atttypid AND typ.typtype = 'e'
                JOIN pg_namespace tn ON tn.oid = typ.typnamespace
                JOIN pg_enum en ON en.enumtypid = typ.oid
                WHERE att.attnum > 0 AND NOT att.attisdropped
                GROUP BY tn.nspname, typ.typname

                UNION ALL
                -- Tabla padre de la que hereda/particiona la tabla actual.
                SELECT pn.nspname, parent.relname,
                       CASE parent.relkind WHEN 'p' THEN 'Tabla particionada' ELSE 'Tabla' END,
                       'Esta tabla depende de', 'Tablas', NULL::text,
                       format('-- %s hereda o es partición de %I.%I', @qualified, pn.nspname, parent.relname)
                FROM pg_inherits i
                JOIN target t ON t.oid = i.inhrelid
                JOIN pg_class parent ON parent.oid = i.inhparent
                JOIN pg_namespace pn ON pn.oid = parent.relnamespace
            )
            SELECT DISTINCT object_schema, object_name, object_kind, direction,
                            category, parent_name, definition
            FROM dependencies
            WHERE object_schema IS NOT NULL AND object_name IS NOT NULL
            ORDER BY direction, object_schema, category, parent_name NULLS FIRST, object_kind, object_name;
            """;

        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("qualified", qualified);

        var dependencies = new List<TableDependency>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
        {
            dependencies.Add(new TableDependency
            {
                Schema = reader.GetString(0),
                Name = reader.GetString(1),
                Kind = reader.GetString(2),
                Direction = reader.GetString(3),
                Category = reader.GetString(4),
                ParentName = reader.IsDBNull(5) ? null : reader.GetString(5),
                Definition = reader.IsDBNull(6) ? null : reader.GetString(6)
            });
        }

        return dependencies;
        });
    }

    public async Task<IEnumerable<MaterializedViewInfo>> GetMaterializedViewsAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = """
            SELECT schemaname, matviewname FROM pg_matviews
            WHERE (@schema IS NULL OR schemaname = @schema)
            ORDER BY schemaname, matviewname
            """;

        await using var command = CreateCommand(sql);
        AddNullableTextParameter(command, "schema", schema);

        var results = new List<MaterializedViewInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new MaterializedViewInfo(reader.GetString(0), reader.GetString(1)));

        return results;
        });
    }

    public async Task<IEnumerable<SequenceInfo>> GetSequencesAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = """
            SELECT n.nspname,c.relname,format_type(s.seqtypid,NULL),s.seqstart,s.seqincrement,
                   s.seqmin,s.seqmax,s.seqcache,s.seqcycle,
                   CASE WHEN owned.oid IS NULL THEN NULL
                        ELSE format('%I.%I.%I',onsp.nspname,oc.relname,oa.attname) END
            FROM pg_class c
            JOIN pg_namespace n ON n.oid=c.relnamespace
            JOIN pg_sequence s ON s.seqrelid=c.oid
            LEFT JOIN pg_depend d ON d.classid='pg_class'::regclass AND d.objid=c.oid AND d.deptype IN ('a','i')
            LEFT JOIN pg_class owned ON owned.oid=d.refobjid
            LEFT JOIN pg_class oc ON oc.oid=d.refobjid
            LEFT JOIN pg_namespace onsp ON onsp.oid=oc.relnamespace
            LEFT JOIN pg_attribute oa ON oa.attrelid=d.refobjid AND oa.attnum=d.refobjsubid
            WHERE c.relkind='S' AND n.nspname NOT IN ('pg_catalog','information_schema')
              AND (@schema IS NULL OR n.nspname=@schema)
            ORDER BY n.nspname,c.relname
            """;

        await using var command = CreateCommand(sql);
        AddNullableTextParameter(command, "schema", schema);

        var results = new List<SequenceInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new SequenceInfo(reader.GetString(0),reader.GetString(1),reader.GetString(2),
                reader.GetInt64(3),reader.GetInt64(4),reader.GetInt64(5),reader.GetInt64(6),reader.GetInt64(7),
                reader.GetBoolean(8),reader.IsDBNull(9)?null:reader.GetString(9)));

        return results;
        });
    }

    public async Task<IEnumerable<UserTypeInfo>> GetTypesAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = """
            SELECT n.nspname,t.typname,
                   CASE t.typtype WHEN 'c' THEN 'Composite' WHEN 'e' THEN 'Enum' WHEN 'r' THEN 'Range' ELSE 'Base' END,
                   CASE t.typtype
                     WHEN 'e' THEN (SELECT string_agg(quote_literal(e.enumlabel),', ' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid=t.oid)
                     WHEN 'c' THEN (SELECT string_agg(format('%I %s',a.attname,format_type(a.atttypid,a.atttypmod)),', ' ORDER BY a.attnum) FROM pg_attribute a WHERE a.attrelid=t.typrelid AND a.attnum>0 AND NOT a.attisdropped)
                     WHEN 'r' THEN format_type(r.rngsubtype,NULL)
                   END,
                   owner.rolname
            FROM pg_type t
            JOIN pg_namespace n ON n.oid = t.typnamespace
            JOIN pg_roles owner ON owner.oid=t.typowner
            LEFT JOIN pg_class c ON c.oid = t.typrelid
            LEFT JOIN pg_range r ON r.rngtypid=t.oid
            WHERE n.nspname NOT IN ('pg_catalog', 'information_schema')
              AND t.typtype IN ('c', 'e', 'r')
              AND (t.typrelid = 0 OR c.relkind = 'c')
              AND (@schema IS NULL OR n.nspname = @schema)
            ORDER BY n.nspname, t.typname
            """;

        await using var command = CreateCommand(sql);
        AddNullableTextParameter(command, "schema", schema);

        var results = new List<UserTypeInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new UserTypeInfo(reader.GetString(0),reader.GetString(1),reader.GetString(2),
                reader.IsDBNull(3)?null:reader.GetString(3),reader.GetString(4)));

        return results;
        });
    }

    public async Task<IEnumerable<DomainInfo>> GetDomainsAsync(string? schema = null, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = """
            SELECT n.nspname,t.typname,format_type(t.typbasetype,t.typtypmod),NOT t.typnotnull,
                   pg_get_expr(t.typdefaultbin,0),
                   (SELECT string_agg(pg_get_constraintdef(c.oid,true),'; ' ORDER BY c.conname) FROM pg_constraint c WHERE c.contypid=t.oid),
                   owner.rolname
            FROM pg_type t
            JOIN pg_namespace n ON n.oid=t.typnamespace
            JOIN pg_roles owner ON owner.oid=t.typowner
            WHERE t.typtype='d' AND n.nspname NOT IN ('pg_catalog','information_schema')
              AND (@schema IS NULL OR n.nspname=@schema)
            ORDER BY n.nspname,t.typname
            """;

        await using var command = CreateCommand(sql);
        AddNullableTextParameter(command, "schema", schema);

        var results = new List<DomainInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new DomainInfo(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),
                reader.IsDBNull(4)?null:reader.GetString(4),reader.IsDBNull(5)?null:reader.GetString(5),reader.GetString(6)));

        return results;
        });
    }

    public async Task<IEnumerable<ExtensionInfo>> GetExtensionsAsync(CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = """
            SELECT e.extname, e.extversion, n.nspname
            FROM pg_extension e
            JOIN pg_namespace n ON n.oid = e.extnamespace
            ORDER BY e.extname
            """;

        await using var command = CreateCommand(sql);
        var results = new List<ExtensionInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new ExtensionInfo(reader.GetString(0), reader.GetString(1), reader.GetString(2)));

        return results;
        });
    }

    public async Task<IEnumerable<LanguageInfo>> GetLanguagesAsync(CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
        const string sql = "SELECT lanname, lanpltrusted FROM pg_language ORDER BY lanname";

        await using var command = CreateCommand(sql);
        var results = new List<LanguageInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new LanguageInfo(reader.GetString(0), reader.GetBoolean(1)));

        return results;
        });
    }

    public async Task<IEnumerable<RoleInfo>> GetRolesAsync(CancellationToken cancellationToken = default) =>
        await GateAsync(() => GetRolesCoreAsync(canLogin: false, cancellationToken));

    public async Task<IEnumerable<RoleInfo>> GetUsersAsync(CancellationToken cancellationToken = default) =>
        await GateAsync(() => GetRolesCoreAsync(canLogin: true, cancellationToken));

    private async Task<IEnumerable<RoleInfo>> GetRolesCoreAsync(bool canLogin, CancellationToken cancellationToken)
    {
        const string sql = """
            SELECT r.rolname,r.rolcanlogin,r.rolsuper,r.rolcreatedb,r.rolcreaterole,
                   r.rolreplication,r.rolbypassrls,r.rolinherit,r.rolconnlimit,r.rolvaliduntil,
                   COALESCE(array_agg(parent.rolname ORDER BY parent.rolname) FILTER (WHERE parent.oid IS NOT NULL),'{}')
            FROM pg_roles r
            LEFT JOIN pg_auth_members m ON m.member=r.oid
            LEFT JOIN pg_roles parent ON parent.oid=m.roleid
            WHERE r.rolcanlogin=@canLogin
            GROUP BY r.oid,r.rolname,r.rolcanlogin,r.rolsuper,r.rolcreatedb,r.rolcreaterole,
                     r.rolreplication,r.rolbypassrls,r.rolinherit,r.rolconnlimit,r.rolvaliduntil
            ORDER BY r.rolname
            """;

        await using var command = CreateCommand(sql);
        command.Parameters.AddWithValue("canLogin", canLogin);

        var results = new List<RoleInfo>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(new RoleInfo(reader.GetString(0),reader.GetBoolean(1),reader.GetBoolean(2),reader.GetBoolean(3),
                reader.GetBoolean(4),reader.GetBoolean(5),reader.GetBoolean(6),reader.GetBoolean(7),reader.GetInt32(8),
                reader.IsDBNull(9)?null:reader.GetDateTime(9),reader.GetFieldValue<string[]>(10)));

        return results;
    }

    public async Task<IEnumerable<DatabaseIndexInfo>> GetIndexesAsync(string schema, string tableName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT n.nspname,t.relname,i.relname,am.amname,ix.indisunique,ix.indisprimary,ix.indisvalid,
                       pg_get_indexdef(i.oid),pg_get_expr(ix.indpred,ix.indrelid,true),
                       CASE WHEN i.reltablespace=0 THEN NULL ELSE ts.spcname END,pg_relation_size(i.oid)
                FROM pg_index ix
                JOIN pg_class i ON i.oid=ix.indexrelid
                JOIN pg_class t ON t.oid=ix.indrelid
                JOIN pg_namespace n ON n.oid=t.relnamespace
                JOIN pg_am am ON am.oid=i.relam
                LEFT JOIN pg_tablespace ts ON ts.oid=i.reltablespace
                WHERE n.nspname=@schema AND t.relname=@table
                ORDER BY i.relname
                """;
            await using var command = CreateCommand(sql);
            command.Parameters.AddWithValue("schema",schema);
            command.Parameters.AddWithValue("table",tableName);
            var results = new List<DatabaseIndexInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                results.Add(new DatabaseIndexInfo(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),
                    reader.GetBoolean(4),reader.GetBoolean(5),reader.GetBoolean(6),reader.GetString(7),
                    reader.IsDBNull(8)?null:reader.GetString(8),reader.IsDBNull(9)?null:reader.GetString(9),reader.GetInt64(10)));
            return results;
        });
    }

    public async Task<IEnumerable<TablePartitionInfo>> GetPartitionsAsync(string schema, string tableName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT cn.nspname,c.relname,pn.nspname,p.relname,
                       pg_get_expr(c.relpartbound,c.oid,true),c.relkind='p',c.reltuples::bigint,pg_total_relation_size(c.oid)
                FROM pg_inherits inh
                JOIN pg_class p ON p.oid=inh.inhparent
                JOIN pg_namespace pn ON pn.oid=p.relnamespace
                JOIN pg_class c ON c.oid=inh.inhrelid
                JOIN pg_namespace cn ON cn.oid=c.relnamespace
                WHERE pn.nspname=@schema AND p.relname=@table AND c.relispartition
                ORDER BY cn.nspname,c.relname
                """;
            await using var command = CreateCommand(sql);
            command.Parameters.AddWithValue("schema",schema);
            command.Parameters.AddWithValue("table",tableName);
            var results = new List<TablePartitionInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                results.Add(new TablePartitionInfo(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetString(3),
                    reader.GetString(4),reader.GetBoolean(5),reader.GetInt64(6),reader.GetInt64(7)));
            return results;
        });
    }

    public async Task<IEnumerable<RowSecurityPolicyInfo>> GetPoliciesAsync(string schema, string tableName, CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT n.nspname,c.relname,p.polname,p.polpermissive,
                       CASE p.polcmd WHEN 'r' THEN 'SELECT' WHEN 'a' THEN 'INSERT' WHEN 'w' THEN 'UPDATE'
                                     WHEN 'd' THEN 'DELETE' ELSE 'ALL' END,
                       ARRAY(SELECT CASE WHEN policy_role.role_oid=0 THEN 'PUBLIC' ELSE r.rolname END
                             FROM unnest(p.polroles) AS policy_role(role_oid)
                             LEFT JOIN pg_roles r ON r.oid=policy_role.role_oid
                             ORDER BY CASE WHEN policy_role.role_oid=0 THEN 'PUBLIC' ELSE r.rolname END),
                       pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true)
                FROM pg_policy p
                JOIN pg_class c ON c.oid=p.polrelid
                JOIN pg_namespace n ON n.oid=c.relnamespace
                WHERE n.nspname=@schema AND c.relname=@table
                ORDER BY p.polname
                """;
            await using var command = CreateCommand(sql);
            command.Parameters.AddWithValue("schema",schema);
            command.Parameters.AddWithValue("table",tableName);
            var results = new List<RowSecurityPolicyInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
                results.Add(new RowSecurityPolicyInfo(reader.GetString(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),
                    reader.GetString(4),reader.GetFieldValue<string[]>(5),reader.IsDBNull(6)?null:reader.GetString(6),reader.IsDBNull(7)?null:reader.GetString(7)));
            return results;
        });
    }

    public async Task<DatabaseObjectDefinition?> GetObjectDefinitionAsync(
        string objectKind,string schema,string name,string? identityArguments=null,string? parentName=null,
        CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            var sql = objectKind switch
            {
                "View" => """
                    SELECT format('CREATE OR REPLACE VIEW %I.%I%s AS%s%s;',n.nspname,c.relname,
                                  CASE WHEN c.reloptions IS NULL THEN '' ELSE format(' WITH (%s)',array_to_string(c.reloptions,', ')) END,
                                  chr(10),pg_get_viewdef(c.oid,true)),
                           owner.rolname,obj_description(c.oid),pg_total_relation_size(c.oid),'Vista convencional'
                    FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_roles owner ON owner.oid=c.relowner
                    WHERE n.nspname=@schema AND c.relname=@name AND c.relkind='v'
                    """,
                "MaterializedView" => """
                    SELECT format('CREATE MATERIALIZED VIEW %I.%I AS%s%s%s;',n.nspname,c.relname,chr(10),pg_get_viewdef(c.oid,true),
                                  CASE WHEN c.relispopulated THEN '' ELSE ' WITH NO DATA' END),
                           owner.rolname,obj_description(c.oid),pg_total_relation_size(c.oid),'Vista materializada'
                    FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_roles owner ON owner.oid=c.relowner
                    WHERE n.nspname=@schema AND c.relname=@name AND c.relkind='m'
                    """,
                "Function" or "Procedure" => """
                    SELECT pg_get_functiondef(p.oid),owner.rolname,obj_description(p.oid,'pg_proc'),NULL::bigint,
                           format('Lenguaje: %s | Retorno: %s | Argumentos: %s',l.lanname,pg_get_function_result(p.oid),pg_get_function_arguments(p.oid))
                    FROM pg_proc p JOIN pg_namespace n ON n.oid=p.pronamespace
                    JOIN pg_roles owner ON owner.oid=p.proowner JOIN pg_language l ON l.oid=p.prolang
                    WHERE n.nspname=@schema AND p.proname=@name
                      AND (@args IS NULL OR pg_get_function_identity_arguments(p.oid)=@args)
                      AND p.prokind=CASE WHEN @kind='Procedure' THEN 'p'::char ELSE 'f'::char END
                    LIMIT 1
                    """,
                "Trigger" => """
                    SELECT pg_get_triggerdef(t.oid,true)||';',owner.rolname,obj_description(t.oid,'pg_trigger'),NULL::bigint,
                           format('Tabla: %I.%I | Estado: %s',n.nspname,c.relname,t.tgenabled)
                    FROM pg_trigger t JOIN pg_class c ON c.oid=t.tgrelid JOIN pg_namespace n ON n.oid=c.relnamespace
                    JOIN pg_roles owner ON owner.oid=c.relowner
                    WHERE n.nspname=@schema AND t.tgname=@name AND NOT t.tgisinternal
                      AND (@parent IS NULL OR c.relname=@parent) LIMIT 1
                    """,
                "Sequence" => """
                    SELECT format('CREATE SEQUENCE %I.%I AS %s INCREMENT BY %s MINVALUE %s MAXVALUE %s START WITH %s CACHE %s %s;',
                                  n.nspname,c.relname,format_type(s.seqtypid,NULL),s.seqincrement,s.seqmin,s.seqmax,s.seqstart,s.seqcache,
                                  CASE WHEN s.seqcycle THEN 'CYCLE' ELSE 'NO CYCLE' END),
                           owner.rolname,obj_description(c.oid),pg_relation_size(c.oid),format('Tipo: %s',format_type(s.seqtypid,NULL))
                    FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_sequence s ON s.seqrelid=c.oid
                    JOIN pg_roles owner ON owner.oid=c.relowner WHERE n.nspname=@schema AND c.relname=@name
                    """,
                "UserType" => """
                    SELECT CASE t.typtype
                             WHEN 'e' THEN format('CREATE TYPE %I.%I AS ENUM (%s);',n.nspname,t.typname,
                                  (SELECT string_agg(quote_literal(e.enumlabel),', ' ORDER BY e.enumsortorder) FROM pg_enum e WHERE e.enumtypid=t.oid))
                             WHEN 'c' THEN format('CREATE TYPE %I.%I AS (%s);',n.nspname,t.typname,
                                  (SELECT string_agg(format('%I %s',a.attname,format_type(a.atttypid,a.atttypmod)),', ' ORDER BY a.attnum) FROM pg_attribute a WHERE a.attrelid=t.typrelid AND a.attnum>0 AND NOT a.attisdropped))
                             WHEN 'r' THEN format('CREATE TYPE %I.%I AS RANGE (SUBTYPE = %s);',n.nspname,t.typname,format_type(r.rngsubtype,NULL)) END,
                           owner.rolname,obj_description(t.oid,'pg_type'),NULL::bigint,format('Categoría: %s',t.typtype)
                    FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace JOIN pg_roles owner ON owner.oid=t.typowner
                    LEFT JOIN pg_range r ON r.rngtypid=t.oid WHERE n.nspname=@schema AND t.typname=@name
                    """,
                "Domain" => """
                    SELECT format('CREATE DOMAIN %I.%I AS %s%s%s%s;',n.nspname,t.typname,format_type(t.typbasetype,t.typtypmod),
                                  CASE WHEN t.typdefaultbin IS NULL THEN '' ELSE ' DEFAULT '||pg_get_expr(t.typdefaultbin,0) END,
                                  CASE WHEN t.typnotnull THEN ' NOT NULL' ELSE '' END,
                                  COALESCE((SELECT string_agg(format(' CONSTRAINT %I %s',c.conname,pg_get_constraintdef(c.oid,true)),' ' ORDER BY c.conname)
                                            FROM pg_constraint c WHERE c.contypid=t.oid),'')),
                           owner.rolname,obj_description(t.oid,'pg_type'),NULL::bigint,
                           COALESCE((SELECT string_agg(pg_get_constraintdef(c.oid,true),'; ') FROM pg_constraint c WHERE c.contypid=t.oid),'Sin constraints')
                    FROM pg_type t JOIN pg_namespace n ON n.oid=t.typnamespace JOIN pg_roles owner ON owner.oid=t.typowner
                    WHERE n.nspname=@schema AND t.typname=@name AND t.typtype='d'
                    """,
                "Extension" => """
                    SELECT format('CREATE EXTENSION IF NOT EXISTS %I WITH SCHEMA %I;',e.extname,n.nspname),
                           owner.rolname,obj_description(e.oid,'pg_extension'),NULL::bigint,format('Versión: %s',e.extversion)
                    FROM pg_extension e JOIN pg_namespace n ON n.oid=e.extnamespace JOIN pg_roles owner ON owner.oid=e.extowner
                    WHERE e.extname=@name
                    """,
                "Language" => """
                    SELECT CASE WHEN l.lanispl THEN
                               format('CREATE %s LANGUAGE %I;',CASE WHEN l.lanpltrusted THEN 'TRUSTED PROCEDURAL' ELSE 'PROCEDURAL' END,l.lanname)
                           ELSE format('-- %I es un lenguaje interno de PostgreSQL y no se recrea mediante CREATE LANGUAGE.',l.lanname) END,
                           owner.rolname,obj_description(l.oid,'pg_language'),NULL::bigint,format('Confiable: %s',l.lanpltrusted)
                    FROM pg_language l JOIN pg_roles owner ON owner.oid=l.lanowner WHERE l.lanname=@name
                    """,
                "Role" or "User" => """
                    SELECT format('CREATE ROLE %I WITH %s %s %s %s CONNECTION LIMIT %s;',r.rolname,
                                  CASE WHEN r.rolcanlogin THEN 'LOGIN' ELSE 'NOLOGIN' END,
                                  CASE WHEN r.rolsuper THEN 'SUPERUSER' ELSE 'NOSUPERUSER' END,
                                  CASE WHEN r.rolcreatedb THEN 'CREATEDB' ELSE 'NOCREATEDB' END,
                                  CASE WHEN r.rolcreaterole THEN 'CREATEROLE' ELSE 'NOCREATEROLE' END,r.rolconnlimit),
                           NULL::text,NULL::text,NULL::bigint,
                           format('Replicación: %s | Bypass RLS: %s | Hereda: %s',r.rolreplication,r.rolbypassrls,r.rolinherit)
                    FROM pg_roles r WHERE r.rolname=@name
                    """,
                "Index" => """
                    SELECT pg_get_indexdef(i.oid)||';',owner.rolname,obj_description(i.oid),pg_relation_size(i.oid),
                           format('Método: %s | Válido: %s',am.amname,ix.indisvalid)
                    FROM pg_class i JOIN pg_namespace n ON n.oid=i.relnamespace JOIN pg_index ix ON ix.indexrelid=i.oid
                    JOIN pg_am am ON am.oid=i.relam JOIN pg_roles owner ON owner.oid=i.relowner
                    WHERE n.nspname=@schema AND i.relname=@name
                    """,
                "Policy" => """
                    SELECT format('CREATE POLICY %I ON %I.%I AS %s FOR %s TO %s%s%s;',p.polname,n.nspname,c.relname,
                                  CASE WHEN p.polpermissive THEN 'PERMISSIVE' ELSE 'RESTRICTIVE' END,
                                  CASE p.polcmd WHEN 'r' THEN 'SELECT' WHEN 'a' THEN 'INSERT' WHEN 'w' THEN 'UPDATE' WHEN 'd' THEN 'DELETE' ELSE 'ALL' END,
                                  (SELECT string_agg(CASE WHEN role_oid=0 THEN 'PUBLIC' ELSE quote_ident(r.rolname) END,', ')
                                   FROM unnest(p.polroles) role_oid LEFT JOIN pg_roles r ON r.oid=role_oid),
                                  CASE WHEN p.polqual IS NULL THEN '' ELSE ' USING ('||pg_get_expr(p.polqual,p.polrelid,true)||')' END,
                                  CASE WHEN p.polwithcheck IS NULL THEN '' ELSE ' WITH CHECK ('||pg_get_expr(p.polwithcheck,p.polrelid,true)||')' END),
                           owner.rolname,obj_description(p.oid,'pg_policy'),NULL::bigint,format('Tabla: %I.%I',n.nspname,c.relname)
                    FROM pg_policy p JOIN pg_class c ON c.oid=p.polrelid JOIN pg_namespace n ON n.oid=c.relnamespace
                    JOIN pg_roles owner ON owner.oid=c.relowner WHERE n.nspname=@schema AND c.relname=@parent AND p.polname=@name
                    """,
                "Partition" => """
                    SELECT format('CREATE TABLE %I.%I PARTITION OF %I.%I %s;',n.nspname,c.relname,pn.nspname,p.relname,pg_get_expr(c.relpartbound,c.oid,true)),
                           owner.rolname,obj_description(c.oid),pg_total_relation_size(c.oid),format('Filas estimadas: %s',c.reltuples::bigint)
                    FROM pg_class c JOIN pg_namespace n ON n.oid=c.relnamespace JOIN pg_inherits inh ON inh.inhrelid=c.oid
                    JOIN pg_class p ON p.oid=inh.inhparent JOIN pg_namespace pn ON pn.oid=p.relnamespace
                    JOIN pg_roles owner ON owner.oid=c.relowner WHERE n.nspname=@schema AND c.relname=@name AND c.relispartition
                    """,
                _ => null
            };
            if (sql is null) return null;

            await using var command=CreateCommand(sql);
            command.Parameters.AddWithValue("schema",schema);
            command.Parameters.AddWithValue("name",name);
            command.Parameters.AddWithValue("kind",objectKind);
            AddNullableTextParameter(command,"args",identityArguments);
            AddNullableTextParameter(command,"parent",parentName);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            if (!await reader.ReadAsync(cancellationToken)) return null;
            return new DatabaseObjectDefinition(schema,name,objectKind,reader.IsDBNull(0)?string.Empty:reader.GetString(0),
                reader.IsDBNull(1)?null:reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),
                reader.IsDBNull(3)?null:reader.GetInt64(3),reader.IsDBNull(4)?null:reader.GetString(4));
        });
    }

    public async Task<IEnumerable<DatabaseSessionInfo>> GetSessionsAsync(CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            const string sql="""
                SELECT a.pid,COALESCE(a.datname,''),COALESCE(a.usename,''),a.application_name,
                       host(a.client_addr),COALESCE(a.state,''),a.backend_start,a.xact_start,a.query_start,
                       a.wait_event_type,a.wait_event,COALESCE(a.query,''),
                       EXISTS(SELECT 1 FROM pg_stat_activity other WHERE a.pid=ANY(pg_blocking_pids(other.pid)))
                FROM pg_stat_activity a ORDER BY a.pid
                """;
            await using var command=CreateCommand(sql);
            var results=new List<DatabaseSessionInfo>();
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                results.Add(new DatabaseSessionInfo(reader.GetInt32(0),reader.GetString(1),reader.GetString(2),
                    reader.IsDBNull(3)?null:reader.GetString(3),reader.IsDBNull(4)?null:reader.GetString(4),reader.GetString(5),
                    reader.IsDBNull(6)?null:reader.GetDateTime(6),reader.IsDBNull(7)?null:reader.GetDateTime(7),reader.IsDBNull(8)?null:reader.GetDateTime(8),
                    reader.IsDBNull(9)?null:reader.GetString(9),reader.IsDBNull(10)?null:reader.GetString(10),reader.GetString(11),reader.GetBoolean(12)));
            return results;
        });
    }

    public async Task<DatabaseStatisticsInfo?> GetDatabaseStatisticsAsync(CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            const string sql="""
                SELECT d.datname,pg_database_size(d.datname),d.numbackends,d.xact_commit,d.xact_rollback,
                       d.blks_read,d.blks_hit,d.temp_files,d.temp_bytes,d.stats_reset
                FROM pg_stat_database d WHERE d.datname=current_database()
                """;
            await using var command=CreateCommand(sql);
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            if(!await reader.ReadAsync(cancellationToken)) return null;
            return new DatabaseStatisticsInfo(reader.GetString(0),reader.GetInt64(1),reader.GetInt32(2),reader.GetInt64(3),reader.GetInt64(4),
                reader.GetInt64(5),reader.GetInt64(6),reader.GetInt64(7),reader.GetInt64(8),reader.IsDBNull(9)?null:reader.GetDateTime(9));
        });
    }

    public async Task<bool> CancelSessionAsync(int processId,bool terminate,CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            if(processId<=0) return false;
            var sql=terminate?"SELECT pg_terminate_backend(@pid) WHERE @pid<>pg_backend_pid()":"SELECT pg_cancel_backend(@pid) WHERE @pid<>pg_backend_pid()";
            await using var command=CreateCommand(sql);
            command.Parameters.AddWithValue("pid",processId);
            var result=await command.ExecuteScalarAsync(cancellationToken);
            return result is bool value && value;
        });
    }

    public async Task<IEnumerable<DatabaseLockInfo>> GetLocksAsync(CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            const string sql="""
                SELECT l.pid,l.locktype,l.mode,l.granted,
                       CASE WHEN c.oid IS NULL THEN NULL ELSE quote_ident(n.nspname)||'.'||quote_ident(c.relname) END,
                       l.page,l.tuple,l.transactionid::text,l.virtualxid,l.waitstart,a.usename,a.query
                FROM pg_locks l
                LEFT JOIN pg_class c ON c.oid=l.relation
                LEFT JOIN pg_namespace n ON n.oid=c.relnamespace
                LEFT JOIN pg_stat_activity a ON a.pid=l.pid
                ORDER BY l.granted,l.pid,l.locktype,l.mode
                """;
            await using var command=CreateCommand(sql);
            var results=new List<DatabaseLockInfo>();
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                results.Add(new DatabaseLockInfo(
                    reader.IsDBNull(0)?null:reader.GetInt32(0),reader.GetString(1),reader.GetString(2),reader.GetBoolean(3),
                    reader.IsDBNull(4)?null:reader.GetString(4),reader.IsDBNull(5)?null:reader.GetInt32(5),
                    reader.IsDBNull(6)?null:reader.GetInt16(6),reader.IsDBNull(7)?null:reader.GetString(7),
                    reader.IsDBNull(8)?null:reader.GetString(8),reader.IsDBNull(9)?null:reader.GetDateTime(9),
                    reader.IsDBNull(10)?null:reader.GetString(10),reader.IsDBNull(11)?null:reader.GetString(11)));
            return results;
        });
    }

    public async Task<IEnumerable<DatabaseSettingInfo>> GetSettingsAsync(CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            const string sql="""
                SELECT name,setting,unit,category,short_desc,context,vartype,source,pending_restart,
                       boot_val,reset_val,min_val,max_val,enumvals
                FROM pg_settings ORDER BY category,name
                """;
            await using var command=CreateCommand(sql);
            var results=new List<DatabaseSettingInfo>();
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                results.Add(new DatabaseSettingInfo(
                    reader.GetString(0),reader.GetString(1),reader.IsDBNull(2)?null:reader.GetString(2),reader.GetString(3),
                    reader.GetString(4),reader.GetString(5),reader.GetString(6),reader.GetString(7),reader.GetBoolean(8),
                    reader.IsDBNull(9)?null:reader.GetString(9),reader.IsDBNull(10)?null:reader.GetString(10),
                    reader.IsDBNull(11)?null:reader.GetString(11),reader.IsDBNull(12)?null:reader.GetString(12),
                    reader.IsDBNull(13)?Array.Empty<string>():reader.GetFieldValue<string[]>(13)));
            return results;
        });
    }

    public async Task<IEnumerable<ServerCatalogObjectInfo>> GetServerObjectsAsync(
        string objectKind,CancellationToken cancellationToken=default)
    {
        return await GateAsync(async () =>
        {
            var sql=objectKind switch
            {
                "Tablespace"=>"""
                    SELECT 'Tablespace',t.spcname,r.rolname,
                           CASE WHEN t.spcname IN ('pg_default','pg_global') THEN NULL
                                ELSE format('CREATE TABLESPACE %I OWNER %I LOCATION %L;',t.spcname,r.rolname,pg_tablespace_location(t.oid)) END,
                           format('Ubicación: %s | Tamaño: %s',COALESCE(NULLIF(pg_tablespace_location(t.oid),''),'administrada por PostgreSQL'),pg_tablespace_size(t.oid)),
                           shobj_description(t.oid,'pg_tablespace')
                    FROM pg_tablespace t JOIN pg_roles r ON r.oid=t.spcowner ORDER BY t.spcname
                    """,
                "ForeignDataWrapper"=>"""
                    SELECT 'ForeignDataWrapper',f.fdwname,r.rolname,
                           format('CREATE FOREIGN DATA WRAPPER %I%s%s%s;',f.fdwname,
                               CASE WHEN f.fdwhandler=0 THEN '' ELSE format(' HANDLER %s',f.fdwhandler::regproc) END,
                               CASE WHEN f.fdwvalidator=0 THEN '' ELSE format(' VALIDATOR %s',f.fdwvalidator::regproc) END,
                               CASE WHEN f.fdwoptions IS NULL THEN '' ELSE format(' OPTIONS (%s)',
                                   (SELECT string_agg(format('%I %L',split_part(opt,'=',1),substr(opt,strpos(opt,'=')+1)),', ') FROM unnest(f.fdwoptions) opt)) END),
                           format('Handler: %s | Validator: %s',NULLIF(f.fdwhandler,0)::regproc,NULLIF(f.fdwvalidator,0)::regproc),
                           obj_description(f.oid,'pg_foreign_data_wrapper')
                    FROM pg_foreign_data_wrapper f JOIN pg_roles r ON r.oid=f.fdwowner ORDER BY f.fdwname
                    """,
                "ForeignServer"=>"""
                    SELECT 'ForeignServer',s.srvname,r.rolname,
                           format('CREATE SERVER %I%s%s FOREIGN DATA WRAPPER %I%s;',s.srvname,
                               CASE WHEN s.srvtype IS NULL THEN '' ELSE format(' TYPE %L',s.srvtype) END,
                               CASE WHEN s.srvversion IS NULL THEN '' ELSE format(' VERSION %L',s.srvversion) END,
                               f.fdwname,
                               CASE WHEN s.srvoptions IS NULL THEN '' ELSE format(' OPTIONS (%s)',
                                   (SELECT string_agg(format('%I %L',split_part(opt,'=',1),substr(opt,strpos(opt,'=')+1)),', ') FROM unnest(s.srvoptions) opt)) END),
                           format('FDW: %s | Tipo: %s | Versión: %s',f.fdwname,COALESCE(s.srvtype,'—'),COALESCE(s.srvversion,'—')),
                           obj_description(s.oid,'pg_foreign_server')
                    FROM pg_foreign_server s JOIN pg_foreign_data_wrapper f ON f.oid=s.srvfdw
                    JOIN pg_roles r ON r.oid=s.srvowner ORDER BY s.srvname
                    """,
                "EventTrigger"=>"""
                    SELECT 'EventTrigger',e.evtname,r.rolname,
                           format('CREATE EVENT TRIGGER %I ON %s%s EXECUTE FUNCTION %s;',e.evtname,e.evtevent,
                               CASE WHEN e.evttags IS NULL THEN '' ELSE format(' WHEN TAG IN (%s)',
                                   (SELECT string_agg(quote_literal(tag),', ') FROM unnest(e.evttags) tag)) END,
                               e.evtfoid::regprocedure),
                           format('Evento: %s | Estado: %s | Función: %s',e.evtevent,e.evtenabled,e.evtfoid::regprocedure),
                           obj_description(e.oid,'pg_event_trigger')
                    FROM pg_event_trigger e JOIN pg_roles r ON r.oid=e.evtowner ORDER BY e.evtname
                    """,
                "Publication"=>"""
                    SELECT 'Publication',p.pubname,r.rolname,
                           format('CREATE PUBLICATION %I %s WITH (publish = %L);',p.pubname,
                               CASE WHEN p.puballtables THEN 'FOR ALL TABLES'
                                    WHEN EXISTS(SELECT 1 FROM pg_publication_tables pt WHERE pt.pubname=p.pubname) THEN format('FOR TABLE %s',(
                                        SELECT string_agg(format('%I.%I',pt.schemaname,pt.tablename),', ' ORDER BY pt.schemaname,pt.tablename)
                                        FROM pg_publication_tables pt WHERE pt.pubname=p.pubname))
                                    ELSE '' END,
                               concat_ws(',',CASE WHEN p.pubinsert THEN 'insert' END,CASE WHEN p.pubupdate THEN 'update' END,
                                   CASE WHEN p.pubdelete THEN 'delete' END,CASE WHEN p.pubtruncate THEN 'truncate' END)),
                           format('Todas las tablas: %s | INSERT: %s | UPDATE: %s | DELETE: %s | TRUNCATE: %s',
                               p.puballtables,p.pubinsert,p.pubupdate,p.pubdelete,p.pubtruncate),
                           obj_description(p.oid,'pg_publication')
                    FROM pg_publication p JOIN pg_roles r ON r.oid=p.pubowner ORDER BY p.pubname
                    """,
                "Subscription"=>"""
                    SELECT 'Subscription',s.subname,r.rolname,NULL::text,
                           format('Habilitada: %s | Slot: %s | Publicaciones: %s',s.subenabled,COALESCE(s.subslotname,'—'),array_to_string(s.subpublications,', ')),
                           obj_description(s.oid,'pg_subscription')
                    FROM pg_subscription s JOIN pg_roles r ON r.oid=s.subowner ORDER BY s.subname
                    """,
                _=>null
            };
            if(sql is null) return Enumerable.Empty<ServerCatalogObjectInfo>();
            await using var command=CreateCommand(sql);
            var results=new List<ServerCatalogObjectInfo>();
            await using var reader=await command.ExecuteReaderAsync(cancellationToken);
            while(await reader.ReadAsync(cancellationToken))
                results.Add(new ServerCatalogObjectInfo(reader.GetString(0),reader.GetString(1),
                    reader.IsDBNull(2)?null:reader.GetString(2),reader.IsDBNull(3)?null:reader.GetString(3),
                    reader.IsDBNull(4)?null:reader.GetString(4),reader.IsDBNull(5)?null:reader.GetString(5)));
            return results;
        });
    }

    public async Task<IEnumerable<BackupCatalogObjectInfo>> GetBackupCatalogObjectsAsync(
        CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT object_schema, object_name, object_kind, parent_name, identity_arguments, can_filter_relation
                FROM (
                    SELECT n.nspname AS object_schema,
                           c.relname AS object_name,
                           CASE c.relkind
                             WHEN 'r' THEN 'Table'
                             WHEN 'p' THEN 'PartitionedTable'
                             WHEN 'f' THEN 'ForeignTable'
                             WHEN 'v' THEN 'View'
                             WHEN 'm' THEN 'MaterializedView'
                             WHEN 'S' THEN 'Sequence'
                           END AS object_kind,
                           CASE WHEN c.relispartition THEN parent.relname END AS parent_name,
                           NULL::text AS identity_arguments,
                           TRUE AS can_filter_relation
                    FROM pg_class c
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    LEFT JOIN pg_inherits inh ON inh.inhrelid = c.oid
                    LEFT JOIN pg_class parent ON parent.oid = inh.inhparent
                    WHERE c.relkind IN ('r','p','f','v','m','S')
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, p.proname,
                           CASE WHEN p.prokind = 'p' THEN 'Procedure' ELSE 'Function' END,
                           NULL::text,
                           pg_get_function_identity_arguments(p.oid),
                           FALSE
                    FROM pg_proc p
                    JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE p.prokind IN ('f','a','w','p')
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, t.tgname, 'Trigger', c.relname, NULL::text, FALSE
                    FROM pg_trigger t
                    JOIN pg_class c ON c.oid = t.tgrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE NOT t.tgisinternal
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, t.typname,
                           CASE WHEN t.typtype = 'd' THEN 'Domain' ELSE 'UserType' END,
                           NULL::text, NULL::text, FALSE
                    FROM pg_type t
                    JOIN pg_namespace n ON n.oid = t.typnamespace
                    LEFT JOIN pg_class c ON c.oid = t.typrelid
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'
                      AND (t.typtype = 'd'
                           OR (t.typtype IN ('c','e','r') AND (t.typrelid = 0 OR c.relkind = 'c')))

                    UNION ALL

                    SELECT n.nspname, i.relname, 'Index', t.relname, NULL::text, FALSE
                    FROM pg_index ix
                    JOIN pg_class i ON i.oid = ix.indexrelid
                    JOIN pg_class t ON t.oid = ix.indrelid
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, con.conname, 'Constraint', c.relname, NULL::text, FALSE
                    FROM pg_constraint con
                    JOIN pg_class c ON c.oid = con.conrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE con.conrelid <> 0
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, pol.polname, 'Policy', c.relname, NULL::text, FALSE
                    FROM pg_policy pol
                    JOIN pg_class c ON c.oid = pol.polrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, ext.extname, 'Extension', NULL::text, ext.extversion, FALSE
                    FROM pg_extension ext
                    JOIN pg_namespace n ON n.oid = ext.extnamespace
                    WHERE ext.extname <> 'plpgsql'
                ) catalog
                ORDER BY object_schema, object_kind, object_name, identity_arguments NULLS FIRST
                """;

            await using var command = CreateCommand(sql);
            var results = new List<BackupCatalogObjectInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new BackupCatalogObjectInfo(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.GetBoolean(5)));
            }

            return results;
        });
    }

    public async Task<IEnumerable<ExplorerCatalogObjectInfo>> GetExplorerSearchCatalogAsync(
        CancellationToken cancellationToken = default)
    {
        return await GateAsync(async () =>
        {
            const string sql = """
                SELECT object_schema, object_name, object_kind, parent_name, identity_arguments, detail
                FROM (
                    SELECT n.nspname, n.nspname, 'Schema', NULL::text, NULL::text,
                           pg_get_userbyid(n.nspowner)
                    FROM pg_namespace n
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, c.relname,
                           CASE c.relkind
                             WHEN 'r' THEN 'Table'
                             WHEN 'p' THEN 'PartitionedTable'
                             WHEN 'f' THEN 'ForeignTable'
                             WHEN 'v' THEN 'View'
                             WHEN 'm' THEN 'MaterializedView'
                             WHEN 'S' THEN 'Sequence'
                           END,
                           CASE WHEN c.relispartition THEN parent.relname END,
                           NULL::text,
                           pg_get_userbyid(c.relowner)
                    FROM pg_class c
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    LEFT JOIN pg_inherits inh ON inh.inhrelid = c.oid
                    LEFT JOIN pg_class parent ON parent.oid = inh.inhparent
                    WHERE c.relkind IN ('r','p','f','v','m','S')
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, a.attname, 'Column', c.relname, NULL::text,
                           format_type(a.atttypid, a.atttypmod)
                    FROM pg_attribute a
                    JOIN pg_class c ON c.oid = a.attrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE a.attnum > 0 AND NOT a.attisdropped
                      AND c.relkind IN ('r','p','f','v','m')
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, p.proname,
                           CASE WHEN p.prokind = 'p' THEN 'Procedure' ELSE 'Function' END,
                           NULL::text,
                           pg_get_function_identity_arguments(p.oid),
                           pg_get_function_result(p.oid)
                    FROM pg_proc p
                    JOIN pg_namespace n ON n.oid = p.pronamespace
                    WHERE p.prokind IN ('f','a','w','p')
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, t.tgname, 'Trigger', c.relname, NULL::text, NULL::text
                    FROM pg_trigger t
                    JOIN pg_class c ON c.oid = t.tgrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE NOT t.tgisinternal
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, t.typname,
                           CASE WHEN t.typtype = 'd' THEN 'Domain' ELSE 'UserType' END,
                           NULL::text, NULL::text,
                           CASE t.typtype WHEN 'e' THEN 'enum' WHEN 'c' THEN 'composite'
                                          WHEN 'r' THEN 'range' ELSE 'domain' END
                    FROM pg_type t
                    JOIN pg_namespace n ON n.oid = t.typnamespace
                    LEFT JOIN pg_class c ON c.oid = t.typrelid
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'
                      AND (t.typtype = 'd'
                           OR (t.typtype IN ('c','e','r') AND (t.typrelid = 0 OR c.relkind = 'c')))

                    UNION ALL

                    SELECT n.nspname, i.relname, 'Index', t.relname, NULL::text, am.amname
                    FROM pg_index ix
                    JOIN pg_class i ON i.oid = ix.indexrelid
                    JOIN pg_class t ON t.oid = ix.indrelid
                    JOIN pg_namespace n ON n.oid = t.relnamespace
                    JOIN pg_am am ON am.oid = i.relam
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, con.conname, 'Constraint', c.relname, NULL::text,
                           con.contype::text
                    FROM pg_constraint con
                    JOIN pg_class c ON c.oid = con.conrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE con.conrelid <> 0
                      AND n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, pol.polname, 'Policy', c.relname, NULL::text,
                           pol.polcmd::text
                    FROM pg_policy pol
                    JOIN pg_class c ON c.oid = pol.polrelid
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname NOT IN ('pg_catalog','information_schema')
                      AND n.nspname !~ '^pg_toast'

                    UNION ALL

                    SELECT n.nspname, ext.extname, 'Extension', NULL::text, ext.extversion, NULL::text
                    FROM pg_extension ext
                    JOIN pg_namespace n ON n.oid = ext.extnamespace

                    UNION ALL

                    SELECT ''::text, lanname, 'Language', NULL::text, NULL::text,
                           CASE WHEN lanpltrusted THEN 'trusted' ELSE 'untrusted' END
                    FROM pg_language
                    WHERE lanname <> 'internal'

                    UNION ALL

                    SELECT ''::text, rolname,
                           CASE WHEN rolcanlogin THEN 'User' ELSE 'Role' END,
                           NULL::text, NULL::text,
                           CASE WHEN rolsuper THEN 'superuser' ELSE NULL::text END
                    FROM pg_roles

                    UNION ALL

                    SELECT ''::text, spcname, 'Tablespace', NULL::text, NULL::text,
                           pg_get_userbyid(spcowner)
                    FROM pg_tablespace

                    UNION ALL

                    SELECT ''::text, fdwname, 'ForeignDataWrapper', NULL::text, NULL::text,
                           pg_get_userbyid(fdwowner)
                    FROM pg_foreign_data_wrapper

                    UNION ALL

                    SELECT ''::text, s.srvname, 'ForeignServer', f.fdwname, NULL::text,
                           pg_get_userbyid(s.srvowner)
                    FROM pg_foreign_server s
                    JOIN pg_foreign_data_wrapper f ON f.oid = s.srvfdw

                    UNION ALL

                    SELECT ''::text, evtname, 'EventTrigger', NULL::text, NULL::text, evtevent
                    FROM pg_event_trigger

                    UNION ALL

                    SELECT ''::text, pubname, 'Publication', NULL::text, NULL::text,
                           pg_get_userbyid(pubowner)
                    FROM pg_publication

                    UNION ALL

                    SELECT ''::text, subname, 'Subscription', NULL::text, NULL::text,
                           pg_get_userbyid(subowner)
                    FROM pg_subscription
                ) catalog(object_schema, object_name, object_kind, parent_name, identity_arguments, detail)
                ORDER BY object_schema, object_kind, object_name, parent_name NULLS FIRST
                """;

            await using var command = CreateCommand(sql);
            var results = new List<ExplorerCatalogObjectInfo>();
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken))
            {
                results.Add(new ExplorerCatalogObjectInfo(
                    reader.GetString(0),
                    reader.GetString(1),
                    reader.GetString(2),
                    reader.IsDBNull(3) ? null : reader.GetString(3),
                    reader.IsDBNull(4) ? null : reader.GetString(4),
                    reader.IsDBNull(5) ? null : reader.GetString(5)));
            }

            return results;
        });
    }

    public async Task<DatabaseToolResult> BackupDatabaseAsync(
        DatabaseBackupOptions options,
        CancellationToken cancellationToken = default)
    {
        var stopwatch = Stopwatch.StartNew();
        options.Progress?.Report(new(DatabaseToolStage.Validating, "Validando servidor y herramientas PostgreSQL…"));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FilePath);
        var connectionInfo = _connectionInfo
            ?? throw new InvalidOperationException("No existe una conexión PostgreSQL activa.");

        var directory = Path.GetDirectoryName(Path.GetFullPath(options.FilePath));
        if (string.IsNullOrWhiteSpace(directory) || !Directory.Exists(directory))
            return new(false, "pg_dump", "La carpeta de destino no existe.", directory);

        var tool = FindPostgreSqlTool("pg_dump.exe", options.ToolDirectory);
        if (tool is null)
            return new(false, "pg_dump", "No se encontró pg_dump. Configure PG_BIN o instale las herramientas cliente de PostgreSQL.");

        var serverMajor = await GetServerMajorVersionAsync(cancellationToken);
        var toolMajor = await GetToolMajorVersionAsync(tool, cancellationToken);
        var compatibility = PostgreSqlBackupPlanner.EvaluateCompatibility(serverMajor, toolMajor, null, isBackup: true);
        if (!compatibility.IsCompatible)
        {
            return new(false, "pg_dump", "El respaldo no puede iniciarse por incompatibilidad de versiones.",
                Compatibility: compatibility, Issues: compatibility.Issues, Duration: stopwatch.Elapsed);
        }

        options.Progress?.Report(new(DatabaseToolStage.BackingUp,
            $"Creando respaldo {PostgreSqlBackupPlanner.FormatName(options.Format)}…"));
        var arguments = PostgreSqlBackupPlanner.BuildBackupArguments(connectionInfo, options);
        var result = await RunPostgreSqlToolAsync(tool, arguments, connectionInfo.Password,
            options.Progress, DatabaseToolStage.BackingUp, cancellationToken);
        var issues = compatibility.Issues.Concat(PostgreSqlBackupPlanner.ParseIssues(result.Details)).ToList();
        var outputSize = GetPathSize(options.FilePath);
        options.Progress?.Report(new(DatabaseToolStage.Completed,
            result.Success ? "Respaldo completado." : "El respaldo finalizó con errores.",
            Percentage: result.Success ? 100 : null));
        return result with
        {
            Message = result.Success
                ? $"Respaldo creado correctamente en {Path.GetFullPath(options.FilePath)}."
                : "pg_dump no pudo crear el respaldo.",
            Compatibility = compatibility,
            Issues = issues,
            Duration = stopwatch.Elapsed,
            OutputSizeBytes = outputSize,
            VerificationSucceeded = result.Success && outputSize > 0
        };
    }

    public Task<DatabaseToolResult> RestoreDatabaseAsync(
        DatabaseRestoreOptions options,
        CancellationToken cancellationToken = default) =>
        GateAsync(() => RestoreDatabaseCoreAsync(options, cancellationToken));

    private async Task<DatabaseToolResult> RestoreDatabaseCoreAsync(
        DatabaseRestoreOptions options,
        CancellationToken cancellationToken)
    {
        var stopwatch = Stopwatch.StartNew();
        options.Progress?.Report(new(DatabaseToolStage.Validating, "Analizando respaldo, servidor y herramientas…"));
        ArgumentException.ThrowIfNullOrWhiteSpace(options.FilePath);
        var connectionInfo = _connectionInfo
            ?? throw new InvalidOperationException("No existe una conexión PostgreSQL activa.");
        var fullPath = Path.GetFullPath(options.FilePath);
        var backupExists = options.Format == DatabaseBackupFormat.Directory
            ? Directory.Exists(fullPath)
            : File.Exists(fullPath);
        if (!backupExists)
            return new(false, options.Format == DatabaseBackupFormat.Custom ? "pg_restore" : "psql", "El archivo de respaldo no existe.", fullPath);

        var toolName = options.Format == DatabaseBackupFormat.Custom ? "pg_restore.exe" : "psql.exe";
        var tool = FindPostgreSqlTool(toolName, options.ToolDirectory);
        if (tool is null)
            return new(false, Path.GetFileNameWithoutExtension(toolName), $"No se encontró {toolName}. Configure PG_BIN o instale las herramientas cliente de PostgreSQL.");

        var serverMajor = await GetServerMajorVersionAsync(cancellationToken);
        var toolMajor = await GetToolMajorVersionAsync(tool, cancellationToken);
        var dumpMetadata = await ReadDumpMetadataAsync(options, fullPath, tool, connectionInfo.Password, cancellationToken);
        var dumpMajor = PostgreSqlBackupPlanner.ParseDumpMajorVersion(dumpMetadata);
        var compatibility = PostgreSqlBackupPlanner.EvaluateCompatibility(
            serverMajor, toolMajor, dumpMajor, isBackup: false, options.AllowVersionMismatch);
        var prerequisiteIssues = compatibility.Issues
            .Concat(await ValidateRequiredExtensionsAsync(dumpMetadata, cancellationToken))
            .ToList();
        if (!options.AllowVersionMismatch && prerequisiteIssues.Any(issue => issue.Severity == DatabaseToolIssueSeverity.Error))
        {
            return new(false, Path.GetFileNameWithoutExtension(toolName),
                "La restauración no puede iniciarse porque la validación previa detectó incompatibilidades.",
                dumpMetadata, compatibility, prerequisiteIssues, stopwatch.Elapsed);
        }

        var databaseHasUserObjects = await HasUserObjectsAsync(cancellationToken);
        if (options.CleanBeforeRestore && databaseHasUserObjects)
        {
            var replaced = await RestoreByDatabaseReplacementAsync(options, connectionInfo, tool, fullPath,
                compatibility, prerequisiteIssues, stopwatch, cancellationToken);
            return replaced;
        }

        options.Progress?.Report(new(DatabaseToolStage.Restoring, $"Restaurando en {connectionInfo.Database}…"));
        var arguments = PostgreSqlBackupPlanner.BuildRestoreArguments(connectionInfo, options,
            connectionInfo.Database ?? string.Empty, fullPath);

        var result = await RunPostgreSqlToolAsync(tool, arguments, connectionInfo.Password,
            options.Progress, DatabaseToolStage.Restoring, cancellationToken);
        var issues = prerequisiteIssues.Concat(PostgreSqlBackupPlanner.ParseIssues(result.Details)).ToList();
        var verification = result.Success && (!options.VerifyAfterRestore ||
            await VerifyRestoredDatabaseAsync(options.Progress, cancellationToken));
        options.Progress?.Report(new(DatabaseToolStage.Completed,
            verification ? "Restauración verificada." : "La restauración requiere revisión.",
            Percentage: verification ? 100 : null));
        return result with
        {
            Success = result.Success && verification,
            Message = result.Success && verification
                ? $"El respaldo fue restaurado correctamente en {connectionInfo.Database}."
                : result.Success
                    ? "La herramienta terminó, pero la verificación posterior detectó problemas."
                    : $"{Path.GetFileNameWithoutExtension(toolName)} no pudo restaurar el respaldo.",
            Compatibility = compatibility,
            Issues = issues,
            Duration = stopwatch.Elapsed,
            VerificationSucceeded = verification
        };
    }

    private async Task<DatabaseToolResult> RestoreByDatabaseReplacementAsync(
        DatabaseRestoreOptions options,
        ConnectionStringInfo connectionInfo,
        string restoreTool,
        string backupPath,
        DatabaseToolCompatibility compatibility,
        IReadOnlyList<DatabaseToolIssue> prerequisiteIssues,
        Stopwatch stopwatch,
        CancellationToken cancellationToken)
    {
        var targetDatabase = connectionInfo.Database;
        if (string.IsNullOrWhiteSpace(targetDatabase) || targetDatabase is "postgres" or "template0" or "template1")
            return new(false, Path.GetFileNameWithoutExtension(restoreTool),
                "La restauración por reemplazo no está permitida sobre una base de mantenimiento o plantilla.");

        var suffix = Guid.NewGuid().ToString("N")[..12];
        var stagingDatabase = $"dbpilot_restore_{suffix}";
        var previousDatabase = $"dbpilot_previous_{suffix}";
        var maintenanceDatabase = targetDatabase.Equals("postgres", StringComparison.OrdinalIgnoreCase) ? "template1" : "postgres";

        await using var maintenanceConnection = await OpenAuxiliaryConnectionAsync(connectionInfo, maintenanceDatabase, cancellationToken);
        try
        {
            options.Progress?.Report(new(DatabaseToolStage.Preparing,
                $"Creando base temporal segura {stagingDatabase}…"));
            await ExecuteAdministrativeCommandAsync(maintenanceConnection,
                $"CREATE DATABASE {QuoteIdentifier(stagingDatabase)} TEMPLATE template0", cancellationToken);

            var stagingInfo = new ConnectionStringInfo(connectionInfo.ProviderType, connectionInfo.Host, connectionInfo.Port,
                stagingDatabase, connectionInfo.Username, connectionInfo.Password, connectionInfo.AdditionalParameters);
            var stagingOptions = options with { CleanBeforeRestore = false, CreateDatabase = false };
            var arguments = PostgreSqlBackupPlanner.BuildRestoreArguments(stagingInfo, stagingOptions,
                stagingDatabase, backupPath);

            options.Progress?.Report(new(DatabaseToolStage.Restoring,
                "Restaurando primero en la base temporal; la original permanece intacta…"));
            var restoreResult = await RunPostgreSqlToolAsync(
                restoreTool, arguments, connectionInfo.Password, options.Progress,
                DatabaseToolStage.Restoring, cancellationToken);
            if (!restoreResult.Success)
            {
                await DropTemporaryDatabaseAsync(maintenanceConnection, stagingDatabase, cancellationToken);
                var restoreIssues = prerequisiteIssues.Concat(PostgreSqlBackupPlanner.ParseIssues(restoreResult.Details)).ToList();
                return restoreResult with
                {
                    Message = "La restauración temporal falló; la base original permanece intacta.",
                    Compatibility = compatibility,
                    Issues = restoreIssues,
                    Duration = stopwatch.Elapsed
                };
            }
            cancellationToken.ThrowIfCancellationRequested();

            if (options.VerifyAfterRestore)
            {
                options.Progress?.Report(new(DatabaseToolStage.Verifying,
                    "Verificando integridad de la base temporal…"));
                bool stagingIsValid;
                await using (var stagingConnection = await OpenAuxiliaryConnectionAsync(connectionInfo,
                                 stagingDatabase, cancellationToken))
                    stagingIsValid = await VerifyDatabaseConnectionAsync(stagingConnection, cancellationToken);
                if (!stagingIsValid)
                {
                    await DropTemporaryDatabaseAsync(maintenanceConnection, stagingDatabase, cancellationToken);
                    return restoreResult with
                    {
                        Success = false,
                        Message = "La base temporal no superó la validación; la base original permanece intacta.",
                        Compatibility = compatibility,
                        Issues = prerequisiteIssues.Append(new DatabaseToolIssue(DatabaseToolIssueSeverity.Error,
                            "Se detectaron índices inválidos o constraints sin validar después de restaurar.")).ToList(),
                        Duration = stopwatch.Elapsed
                    };
                }
            }

            if (_connection is not null)
            {
                await _connection.CloseAsync();
                NpgsqlConnection.ClearPool(_connection);
                await _connection.DisposeAsync();
                _connection = null;
            }

            // Desde aquí el intercambio es una sección crítica corta: no se interrumpe entre
            // ambos RENAME para evitar dejar el nombre objetivo sin una base asociada.
            options.Progress?.Report(new(DatabaseToolStage.SwappingDatabase,
                "Intercambiando la base validada con la base original…"));
            await TerminateDatabaseSessionsAsync(maintenanceConnection, targetDatabase, CancellationToken.None);
            await ExecuteAdministrativeCommandAsync(maintenanceConnection,
                $"ALTER DATABASE {QuoteIdentifier(targetDatabase)} RENAME TO {QuoteIdentifier(previousDatabase)}", CancellationToken.None);
            try
            {
                await ExecuteAdministrativeCommandAsync(maintenanceConnection,
                    $"ALTER DATABASE {QuoteIdentifier(stagingDatabase)} RENAME TO {QuoteIdentifier(targetDatabase)}", CancellationToken.None);
            }
            catch
            {
                await ExecuteAdministrativeCommandAsync(maintenanceConnection,
                    $"ALTER DATABASE {QuoteIdentifier(previousDatabase)} RENAME TO {QuoteIdentifier(targetDatabase)}", CancellationToken.None);
                throw;
            }

            await ConnectAsync(connectionInfo, CancellationToken.None);
            await DropTemporaryDatabaseAsync(maintenanceConnection, previousDatabase, CancellationToken.None);
            return restoreResult with
            {
                Message = $"El respaldo fue restaurado correctamente en {targetDatabase}. La base anterior se conservó hasta completar el reemplazo.",
                Compatibility = compatibility,
                Issues = prerequisiteIssues.Concat(PostgreSqlBackupPlanner.ParseIssues(restoreResult.Details)).ToList(),
                Duration = stopwatch.Elapsed,
                VerificationSucceeded = true
            };
        }
        catch (OperationCanceledException)
        {
            try { await DropTemporaryDatabaseAsync(maintenanceConnection, stagingDatabase, CancellationToken.None); } catch { }
            throw;
        }
        catch (Exception ex)
        {
            try { await DropTemporaryDatabaseAsync(maintenanceConnection, stagingDatabase, CancellationToken.None); } catch { }
            if (_connection is null)
            {
                try { await ConnectAsync(connectionInfo, CancellationToken.None); } catch { }
            }
            return new(false, Path.GetFileNameWithoutExtension(restoreTool),
                "No se pudo completar el reemplazo; se intentó conservar la base original.", ex.Message,
                compatibility,
                prerequisiteIssues.Append(new DatabaseToolIssue(DatabaseToolIssueSeverity.Error, ex.Message)).ToList(),
                stopwatch.Elapsed);
        }
    }

    private static async Task<NpgsqlConnection> OpenAuxiliaryConnectionAsync(
        ConnectionStringInfo connectionInfo,
        string database,
        CancellationToken cancellationToken)
    {
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = connectionInfo.Host,
            Port = connectionInfo.Port == 0 ? 5432 : connectionInfo.Port,
            Database = database,
            Username = connectionInfo.Username,
            Password = connectionInfo.Password,
            // Estas conexiones se usan para CREATE/DROP/ALTER DATABASE. Una conexión
            // devuelta al pool sigue siendo una sesión activa y puede bloquear el rename
            // seguro de staging aunque DisposeAsync ya se haya ejecutado.
            Pooling = false
        };
        foreach (var (key, value) in connectionInfo.AdditionalParameters)
            if (!key.Equals("Pooling", StringComparison.OrdinalIgnoreCase))
                builder[key] = value;
        var connection = new NpgsqlConnection(builder.ConnectionString);
        await connection.OpenAsync(cancellationToken);
        return connection;
    }

    private static async Task ExecuteAdministrativeCommandAsync(
        NpgsqlConnection connection,
        string sql,
        CancellationToken cancellationToken)
    {
        await using var command = new NpgsqlCommand(sql, connection);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task TerminateDatabaseSessionsAsync(
        NpgsqlConnection connection,
        string database,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT pg_terminate_backend(pid) FROM pg_stat_activity WHERE datname=@database AND pid<>pg_backend_pid()";
        await using var command = new NpgsqlCommand(sql, connection);
        command.Parameters.AddWithValue("database", database);
        await command.ExecuteNonQueryAsync(cancellationToken);
    }

    private static async Task DropTemporaryDatabaseAsync(
        NpgsqlConnection connection,
        string database,
        CancellationToken cancellationToken)
    {
        await ExecuteAdministrativeCommandAsync(connection,
            $"DROP DATABASE IF EXISTS {QuoteIdentifier(database)} WITH (FORCE)", cancellationToken);
    }

    private static string QuoteIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"")}\"";

    private async Task<bool> HasUserObjectsAsync(CancellationToken cancellationToken) =>
        await GateAsync(async () =>
        {
            const string sql = """
                SELECT EXISTS (
                    SELECT 1
                    FROM pg_class c
                    JOIN pg_namespace n ON n.oid = c.relnamespace
                    WHERE n.nspname <> 'information_schema'
                      AND n.nspname NOT LIKE 'pg_%'
                      AND c.relkind IN ('r', 'p', 'v', 'm', 'S', 'f'))
                """;
            await using var command = CreateCommand(sql);
            return await command.ExecuteScalarAsync(cancellationToken) is true;
        });

    private async Task<int?> GetServerMajorVersionAsync(CancellationToken cancellationToken) =>
        await GateAsync(async () =>
        {
            await using var command = CreateCommand("SHOW server_version_num");
            var value = Convert.ToString(await command.ExecuteScalarAsync(cancellationToken),
                System.Globalization.CultureInfo.InvariantCulture);
            return int.TryParse(value, out var versionNumber) ? versionNumber / 10_000 : (int?)null;
        });

    private static async Task<int?> GetToolMajorVersionAsync(string tool, CancellationToken cancellationToken)
    {
        var result = await RunPostgreSqlToolAsync(tool, ["--version"], null, null,
            DatabaseToolStage.Validating, cancellationToken);
        return PostgreSqlBackupPlanner.ParseMajorVersion(result.Details);
    }

    private static async Task<string?> ReadDumpMetadataAsync(
        DatabaseRestoreOptions options,
        string fullPath,
        string restoreTool,
        string? password,
        CancellationToken cancellationToken)
    {
        if (options.Format == DatabaseBackupFormat.PlainSql)
        {
            await using var stream = new FileStream(fullPath, FileMode.Open, FileAccess.Read, FileShare.Read,
                32_768, FileOptions.Asynchronous | FileOptions.SequentialScan);
            using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true,
                bufferSize: 32_768, leaveOpen: false);
            var buffer = new char[Math.Min(262_144, (int)Math.Min(int.MaxValue, stream.Length))];
            var read = await reader.ReadBlockAsync(buffer.AsMemory(), cancellationToken);
            return new string(buffer, 0, read);
        }

        var result = await RunPostgreSqlToolAsync(restoreTool, ["--list", fullPath], password, null,
            DatabaseToolStage.Validating, cancellationToken);
        return result.Details;
    }

    private async Task<IReadOnlyList<DatabaseToolIssue>> ValidateRequiredExtensionsAsync(
        string? dumpMetadata,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(dumpMetadata)) return [];
        var required = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (Match match in Regex.Matches(dumpMetadata,
                     "(?:CREATE\\s+EXTENSION(?:\\s+IF\\s+NOT\\s+EXISTS)?\\s+|EXTENSION\\s+-\\s+)\"?([A-Za-z0-9_\\-]+)\"?",
                     RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            required.Add(match.Groups[1].Value);
        if (required.Count == 0) return [];

        var available = await GateAsync(async () =>
        {
            var names = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
            await using var command = CreateCommand("SELECT name FROM pg_available_extensions");
            await using var reader = await command.ExecuteReaderAsync(cancellationToken);
            while (await reader.ReadAsync(cancellationToken)) names.Add(reader.GetString(0));
            return names;
        });
        return required.Where(extension => !available.Contains(extension))
            .Select(extension => new DatabaseToolIssue(DatabaseToolIssueSeverity.Error,
                $"La extensión requerida «{extension}» no está disponible en el servidor destino.",
                "EXTENSION", extension))
            .ToList();
    }

    private async Task<bool> VerifyRestoredDatabaseAsync(
        IProgress<DatabaseToolProgress>? progress,
        CancellationToken cancellationToken)
    {
        progress?.Report(new(DatabaseToolStage.Verifying,
            "Verificando índices, constraints y accesibilidad de objetos…"));
        return await GateAsync(async () =>
        {
            EnsureConnected();
            return await VerifyDatabaseConnectionAsync(_connection!, cancellationToken);
        });
    }

    private static async Task<bool> VerifyDatabaseConnectionAsync(
        NpgsqlConnection connection,
        CancellationToken cancellationToken)
    {
        const string sql = "SELECT count(*) FROM pg_index WHERE NOT indisvalid";
        await using var command = new NpgsqlCommand(sql, connection);
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        return await reader.ReadAsync(cancellationToken) && reader.GetInt64(0) == 0;
    }

    private static long? GetPathSize(string path)
    {
        try
        {
            var fullPath = Path.GetFullPath(path);
            if (File.Exists(fullPath)) return new FileInfo(fullPath).Length;
            if (Directory.Exists(fullPath))
                return Directory.EnumerateFiles(fullPath, "*", SearchOption.AllDirectories)
                    .Sum(file => new FileInfo(file).Length);
        }
        catch
        {
            // El resultado principal de pg_dump conserva el diagnóstico real.
        }
        return null;
    }

    private static List<string> CreateConnectionArguments(ConnectionStringInfo connectionInfo) =>
    [
        $"--host={connectionInfo.Host}",
        $"--port={(connectionInfo.Port == 0 ? 5432 : connectionInfo.Port)}",
        $"--username={connectionInfo.Username}",
        "--no-password"
    ];

    private static async Task<DatabaseToolResult> RunPostgreSqlToolAsync(
        string tool,
        IEnumerable<string> arguments,
        string? password,
        IProgress<DatabaseToolProgress>? progress,
        DatabaseToolStage stage,
        CancellationToken cancellationToken)
    {
        var startInfo = new ProcessStartInfo(tool)
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            StandardOutputEncoding = System.Text.Encoding.UTF8,
            StandardErrorEncoding = System.Text.Encoding.UTF8
        };
        foreach (var argument in arguments)
            startInfo.ArgumentList.Add(argument);
        if (!string.IsNullOrEmpty(password))
            startInfo.Environment["PGPASSWORD"] = password;

        using var process = new Process { StartInfo = startInfo };
        try
        {
            if (!process.Start())
                return new(false, Path.GetFileNameWithoutExtension(tool), "No se pudo iniciar la herramienta de PostgreSQL.");

            var output = new List<string>();
            var outputTask = CaptureToolOutputAsync(process.StandardOutput, output, progress, stage,
                cancellationToken);
            var errorTask = CaptureToolOutputAsync(process.StandardError, output, progress, stage,
                cancellationToken);
            try
            {
                await process.WaitForExitAsync(cancellationToken);
            }
            catch (OperationCanceledException)
            {
                try { process.Kill(entireProcessTree: true); } catch { }
                throw;
            }

            await Task.WhenAll(outputTask, errorTask);
            var details = string.Join(Environment.NewLine, output).Trim();
            return new(process.ExitCode == 0, Path.GetFileNameWithoutExtension(tool), string.Empty,
                string.IsNullOrWhiteSpace(details) ? null : details);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception ex)
        {
            return new(false, Path.GetFileNameWithoutExtension(tool), "No se pudo ejecutar la herramienta de PostgreSQL.", ex.Message);
        }
    }

    private static async Task CaptureToolOutputAsync(
        StreamReader reader,
        List<string> output,
        IProgress<DatabaseToolProgress>? progress,
        DatabaseToolStage stage,
        CancellationToken cancellationToken)
    {
        const int maximumLines = 20_000;
        while (await reader.ReadLineAsync(cancellationToken) is { } line)
        {
            lock (output)
            {
                if (output.Count < maximumLines) output.Add(line);
                else if (output.Count == maximumLines)
                    output.Add("[DBPilot] El log fue truncado después de 20.000 líneas.");
            }
            var currentObject = line.Length > 220 ? line[..220] + "…" : line;
            progress?.Report(new(stage, "Procesando objetos PostgreSQL…", currentObject, LogLine: line));
        }
    }

    private static string? FindPostgreSqlTool(string executable, string? preferredDirectory = null)
    {
        static string? Exact(string? directory, string file)
        {
            if (string.IsNullOrWhiteSpace(directory)) return null;
            var path = Path.Combine(directory.Trim('"'), file);
            return File.Exists(path) ? path : null;
        }

        // Una selección explícita desde el diálogo o PG_BIN siempre prevalece.
        var explicitTool = Exact(preferredDirectory, executable);
        if (explicitTool is not null) return explicitTool;
        var configuredBin = Environment.GetEnvironmentVariable("PG_BIN");
        explicitTool = Exact(configuredBin, executable);
        if (explicitTool is not null) return explicitTool;

        var candidates = new List<string>();

        var path = Environment.GetEnvironmentVariable("PATH");
        if (!string.IsNullOrWhiteSpace(path))
            candidates.AddRange(path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries));

        if (OperatingSystem.IsWindows())
        {
            try
            {
                using var installations = Registry.LocalMachine.OpenSubKey(@"SOFTWARE\PostgreSQL\Installations");
                if (installations is not null)
                {
                    foreach (var installationName in installations.GetSubKeyNames())
                    {
                        using var installation = installations.OpenSubKey(installationName);
                        if (installation?.GetValue("Base Directory") is string baseDirectory)
                            candidates.Add(Path.Combine(baseDirectory, "bin"));
                    }
                }
            }
            catch
            {
                // El registro puede no estar disponible; se continúan probando PATH y rutas estándar.
            }

            foreach (var programFiles in new[]
                     {
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFiles),
                         Environment.GetFolderPath(Environment.SpecialFolder.ProgramFilesX86)
                     }.Where(Directory.Exists))
            {
                var root = Path.Combine(programFiles, "PostgreSQL");
                if (Directory.Exists(root))
                    candidates.AddRange(Directory.EnumerateDirectories(root).Select(directory => Path.Combine(directory, "bin")));
            }
        }

        // Con varias instalaciones, la herramienta más reciente es la opción segura:
        // pg_dump nuevo puede leer servidores antiguos, pero no al revés.
        return candidates.Distinct(StringComparer.OrdinalIgnoreCase)
            .Select(candidate => Path.Combine(candidate.Trim('"'), executable))
            .Where(File.Exists)
            .OrderByDescending(path =>
                Regex.Matches(path, @"(?:^|[\\/\-])(\d{2})(?:[.\\/\-]|$)")
                    .Select(match => int.TryParse(match.Groups[1].Value, out var version) ? version : 0)
                    .DefaultIfEmpty(0).Max())
            .FirstOrDefault();
    }

    private async Task<IEnumerable<string>> QueryColumnAsync(string sql, CancellationToken cancellationToken)
    {
        await using var command = CreateCommand(sql);
        var results = new List<string>();
        await using var reader = await command.ExecuteReaderAsync(cancellationToken);
        while (await reader.ReadAsync(cancellationToken))
            results.Add(reader.GetString(0));

        return results;
    }

    private NpgsqlCommand CreateCommand(string sql)
    {
        EnsureConnected();
        var command = _connection!.CreateCommand();
        command.CommandText = sql;
        command.Transaction = _transaction;
        return command;
    }

    /// <summary>
    /// Npgsql puede dejar la conexión física cerrada o rota después de una caída de
    /// red/servidor. Nunca se reintenta automáticamente la sentencia que falló (podría
    /// ser DML), pero la siguiente ejecución recupera de forma segura la sesión.
    /// </summary>
    private async Task EnsureConnectionOpenAsync(CancellationToken cancellationToken)
    {
        if (_connection?.State == ConnectionState.Open)
            return;
        if (_connectionInfo is null)
            throw new InvalidOperationException("El proveedor no conserva información para restablecer la conexión.");

        if (_transaction is not null)
        {
            try { await _transaction.DisposeAsync().ConfigureAwait(false); }
            catch { /* La conexión original ya no puede confirmar ni revertir la transacción. */ }
            _transaction = null;
        }
        if (_connection is not null)
        {
            try { await _connection.DisposeAsync().ConfigureAwait(false); }
            catch { /* Se reemplaza una conexión ya rota. */ }
        }

        var info = _connectionInfo;
        var builder = new NpgsqlConnectionStringBuilder
        {
            Host = info.Host,
            Port = info.Port == 0 ? 5432 : info.Port,
            Database = info.Database,
            Username = info.Username,
            Password = info.Password,
            CommandTimeout = 0
        };
        foreach (var (key, value) in info.AdditionalParameters)
            builder[key] = value;

        var replacement = new NpgsqlConnection(builder.ConnectionString);
        try
        {
            await replacement.OpenAsync(cancellationToken).ConfigureAwait(false);
            _connection = replacement;
        }
        catch
        {
            await replacement.DisposeAsync().ConfigureAwait(false);
            _connection = null;
            throw;
        }
    }

    private static string FormatQueryException(Exception exception)
    {
        if (exception is PostgresException postgres)
        {
            var detail = string.IsNullOrWhiteSpace(postgres.Detail) ? string.Empty : $" Detalle: {postgres.Detail}";
            var hint = string.IsNullOrWhiteSpace(postgres.Hint) ? string.Empty : $" Sugerencia: {postgres.Hint}";
            return $"PostgreSQL {postgres.SqlState}: {postgres.MessageText}.{detail}{hint}".Trim();
        }

        var root = exception.GetBaseException();
        if (root is TimeoutException)
            return "Se agotó el tiempo de espera mientras PostgreSQL procesaba o enviaba el resultado. " +
                   "Aumente o quite 'Command Timeout' en los parámetros avanzados de la conexión y vuelva a ejecutar; " +
                   "el botón Detener permanece disponible para cancelar manualmente.";
        if (root is EndOfStreamException or IOException or SocketException)
            return "La conexión con PostgreSQL se interrumpió mientras se recibían datos. " +
                   $"Detalle: {root.Message}. Verifique el servidor o la red y vuelva a ejecutar; " +
                   "DBPilot restablecerá la sesión en el siguiente intento.";

        return !ReferenceEquals(root, exception) && !string.Equals(root.Message, exception.Message, StringComparison.Ordinal)
            ? $"{exception.Message} Detalle: {root.Message}"
            : exception.Message;
    }

    /// <summary>
    /// AddWithValue(DBNull.Value) leaves Npgsql unable to infer a parameter's type,
    /// which Postgres rejects with 42P08 when that same parameter is also compared
    /// to a typed column (e.g. "@table IS NULL OR col = @table"). Pin the type explicitly.
    /// </summary>
    private static void AddNullableTextParameter(NpgsqlCommand command, string name, string? value) =>
        command.Parameters.Add(new NpgsqlParameter(name, NpgsqlDbType.Text) { Value = (object?)value ?? DBNull.Value });

    private static void AddQueryParameters(
        NpgsqlCommand command,
        IReadOnlyList<SqlQueryParameter>? parameters)
    {
        if (parameters is null) return;

        foreach (var parameter in parameters)
        {
            var value = parameter.Value ?? DBNull.Value;
            NpgsqlParameter native = parameter.Type switch
            {
                SqlQueryParameterType.Text => new(parameter.Name, NpgsqlDbType.Text),
                SqlQueryParameterType.Integer => new(parameter.Name, NpgsqlDbType.Integer),
                SqlQueryParameterType.Bigint => new(parameter.Name, NpgsqlDbType.Bigint),
                SqlQueryParameterType.Decimal => new(parameter.Name, NpgsqlDbType.Numeric),
                SqlQueryParameterType.Boolean => new(parameter.Name, NpgsqlDbType.Boolean),
                SqlQueryParameterType.Date => new(parameter.Name, NpgsqlDbType.Date),
                SqlQueryParameterType.Timestamp => new(parameter.Name, NpgsqlDbType.Timestamp),
                SqlQueryParameterType.TimestampWithTimeZone => new(parameter.Name, NpgsqlDbType.TimestampTz),
                SqlQueryParameterType.Uuid => new(parameter.Name, NpgsqlDbType.Uuid),
                SqlQueryParameterType.Json => new(parameter.Name, NpgsqlDbType.Jsonb),
                // NULL puro no permite inferencia en Npgsql. Text es una elección conservadora;
                // para comparaciones tipadas el usuario puede seleccionar el tipo real en el diálogo.
                SqlQueryParameterType.Null => new(parameter.Name, NpgsqlDbType.Text),
                _ when value == DBNull.Value => new(parameter.Name, NpgsqlDbType.Text),
                _ => new(parameter.Name, value)
            };
            native.Value = value;
            command.Parameters.Add(native);
        }
    }

    private void EnsureConnected()
    {
        if (_connection is null)
            throw new InvalidOperationException("The provider is not connected. Call ConnectAsync first.");
    }

    private static ConstraintType MapConstraintType(char pgContype) => pgContype switch
    {
        'p' => ConstraintType.PrimaryKey,
        'f' => ConstraintType.ForeignKey,
        'u' => ConstraintType.Unique,
        'c' => ConstraintType.Check,
        // PostgreSQL 18 materializa NOT NULL en pg_constraint con contype = 'n'.
        // En versiones anteriores se sigue proyectando desde pg_attribute.attnotnull.
        'n' => ConstraintType.NotNull,
        'x' => ConstraintType.Exclusion,
        _ => ConstraintType.Default
    };

    private static string MapMatchType(char matchType) => matchType switch
    {
        'f' => "FULL",
        'p' => "PARTIAL",
        _ => "SIMPLE"
    };

    private static string? MapAction(char pgAction) => pgAction switch
    {
        'a' => "NO ACTION",
        'r' => "RESTRICT",
        'c' => "CASCADE",
        'n' => "SET NULL",
        'd' => "SET DEFAULT",
        _ => null
    };

    public async ValueTask DisposeAsync()
    {
        if (_transaction is not null) await _transaction.DisposeAsync();
        if (_connection is not null) await _connection.DisposeAsync();
    }
}
