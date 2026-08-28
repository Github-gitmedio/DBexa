using System.Collections.Concurrent;
using System.Globalization;
using System.Text.Json;
using System.Text.RegularExpressions;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Infrastructure.Services;

/// <summary>
/// Segunda capa del lenguaje: el editor conserva su AST tolerante mientras se escribe y este
/// servicio pide al PostgreSQL conectado que analice/resuelva sentencias completas sin ejecutar
/// sus efectos. Las herramientas de catálogo se ejecutan en un backend separado del editor.
/// </summary>
public sealed class PostgreSqlEngineeringService(IConnectionSessionManager sessions)
    : IPostgreSqlEngineeringService
{
    private readonly ConcurrentDictionary<Guid, ActiveDebugSession> _debugSessions = new();

    public async Task<ServerSqlValidationResult> ValidateAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string sql, CancellationToken cancellationToken = default)
    {
        var provider = await ProviderAsync(connection, database, editorSessionId, cancellationToken);
        var version = await ServerVersionAsync(provider, cancellationToken);
        var diagnostics = new List<ServerSqlDiagnostic>();
        var statements = PostgresSqlScriptParser.SplitStatements(sql);
        for (var index = 0; index < statements.Count; index++)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var statement = statements[index].Trim().TrimEnd(';');
            if (statement.Length == 0) continue;
            var validationSql = BuildValidationSql(statement);
            if (validationSql is null)
            {
                diagnostics.Add(new ServerSqlDiagnostic("PG_PARSE_LOCAL",
                    EngineeringDiagnosticSeverity.Information,
                    "La sentencia se valida con el AST local; PostgreSQL no ofrece una operación de parseo público y segura para este tipo de DDL.",
                    StatementIndex: index));
                continue;
            }

            var result = await provider.ExecuteQueryAsync(new QueryText(validationSql), cancellationToken, maxRows: 1);
            if (result.Status == QueryExecutionStatus.Completed) continue;
            if (result.Status == QueryExecutionStatus.Cancelled)
                throw new OperationCanceledException(cancellationToken);
            diagnostics.Add(ParseServerError(result.ErrorMessage, index));
        }

        return new ServerSqlValidationResult(
            diagnostics.All(item => item.Severity != EngineeringDiagnosticSeverity.Error),
            version, diagnostics,
            "AST tolerante DBexa + parser/planificador del servidor PostgreSQL");
    }

    public async Task<IReadOnlyList<DatabaseSourceReference>> SearchSourcesAsync(DatabaseConnection connection,
        string? database, Guid editorSessionId, string symbol, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(symbol)) return [];
        var provider = await ProviderAsync(connection, database, editorSessionId, cancellationToken);
        var pattern = $"%{symbol.Replace("%", "\\%", StringComparison.Ordinal).Replace("_", "\\_", StringComparison.Ordinal)}%";
        var result = await provider.ExecuteQueryAsync(new QueryText("""
            WITH source_objects(kind, schema_name, object_name, identity, definition) AS (
                SELECT CASE p.prokind WHEN 'p' THEN 'Procedure' ELSE 'Function' END,
                       n.nspname, p.proname, pg_get_function_identity_arguments(p.oid), pg_get_functiondef(p.oid)
                FROM pg_catalog.pg_proc p
                JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
                WHERE p.prokind IN ('f','p') AND n.nspname NOT IN ('pg_catalog','information_schema')
                UNION ALL
                SELECT CASE c.relkind WHEN 'm' THEN 'MaterializedView' ELSE 'View' END,
                       n.nspname, c.relname, '', pg_get_viewdef(c.oid,true)
                FROM pg_catalog.pg_class c
                JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                WHERE c.relkind IN ('v','m') AND n.nspname NOT IN ('pg_catalog','information_schema')
                UNION ALL
                SELECT 'Trigger', n.nspname, t.tgname, c.relname, pg_get_triggerdef(t.oid,true)
                FROM pg_catalog.pg_trigger t
                JOIN pg_catalog.pg_class c ON c.oid=t.tgrelid
                JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
                WHERE NOT t.tgisinternal
                UNION ALL
                SELECT 'Policy', n.nspname, p.polname, c.relname,
                       concat_ws(' ',pg_get_expr(p.polqual,p.polrelid,true),pg_get_expr(p.polwithcheck,p.polrelid,true))
                FROM pg_catalog.pg_policy p
                JOIN pg_catalog.pg_class c ON c.oid=p.polrelid
                JOIN pg_catalog.pg_namespace n ON n.oid=c.relnamespace
            )
            SELECT kind,schema_name,object_name,identity,definition
            FROM source_objects
            WHERE definition ILIKE @pattern ESCAPE '\'
            ORDER BY kind,schema_name,object_name
            LIMIT 500
            """), cancellationToken, parameters: [new SqlQueryParameter("pattern", pattern)]);
        if (result.Status != QueryExecutionStatus.Completed) return [];
        var set = Tabular(result);
        return set.Rows.Select(row =>
        {
            var definition = Text(row, 4);
            return new DatabaseSourceReference(Text(row, 0), Text(row, 1), Text(row, 2), Text(row, 3),
                definition, CountOccurrences(definition, symbol));
        }).ToArray();
    }

    public async Task<PlPgSqlRoutineAnalysis> AnalyzeRoutineAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string schema, string routine, string? identityArguments = null,
        CancellationToken cancellationToken = default)
    {
        var provider = await ProviderAsync(connection, database, editorSessionId, cancellationToken);
        var extensions = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT extname FROM pg_catalog.pg_extension
            WHERE extname IN ('plpgsql_check','pldbgapi','pldebugger')
            """), cancellationToken);
        var installed = Tabular(extensions).Rows.Select(row => Text(row, 0))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var checkAvailable = installed.Contains("plpgsql_check");
        var debuggerCapabilities = await CapabilitiesFromProviderAsync(provider, cancellationToken);
        var debuggerAvailable = debuggerCapabilities.CanStep;
        var signature = $"{QuoteIdentifier(schema)}.{QuoteIdentifier(routine)}({identityArguments ?? string.Empty})";
        var diagnostics = new List<PlPgSqlRoutineDiagnostic>();

        if (checkAvailable)
        {
            var checkedResult = await provider.ExecuteQueryAsync(new QueryText("""
                SELECT to_jsonb(item)::text
                FROM plpgsql_check_function_tb(@signature::regprocedure) item
                """), cancellationToken, parameters: [new SqlQueryParameter("signature", signature)]);
            if (checkedResult.Status == QueryExecutionStatus.Completed)
            {
                foreach (var row in Tabular(checkedResult).Rows)
                {
                    var payload = Text(row, 0);
                    try
                    {
                        using var document = JsonDocument.Parse(payload);
                        var root = document.RootElement;
                        diagnostics.Add(new PlPgSqlRoutineDiagnostic(
                            JsonInt(root, "lineno"), JsonText(root, "level") ?? "info",
                            JsonText(root, "message") ?? "Diagnóstico PL/pgSQL",
                            JsonText(root, "sqlstate"), JsonText(root, "detail"), JsonText(root, "hint")));
                    }
                    catch (JsonException) { }
                }
            }
            else if (!string.IsNullOrWhiteSpace(checkedResult.ErrorMessage))
                diagnostics.Add(new PlPgSqlRoutineDiagnostic(0, "error", checkedResult.ErrorMessage!, null, null, null));
        }

        var definitionResult = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT pg_get_functiondef(p.oid)
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname=@schema AND p.proname=@routine
              AND (@arguments='' OR pg_get_function_identity_arguments(p.oid)=@arguments)
            ORDER BY p.oid LIMIT 1
            """), cancellationToken, parameters:
            [
                new SqlQueryParameter("schema", schema), new SqlQueryParameter("routine", routine),
                new SqlQueryParameter("arguments", identityArguments ?? string.Empty)
            ]);
        var definition = Tabular(definitionResult).Rows.FirstOrDefault() is { } definitionRow
            ? Text(definitionRow, 0) : string.Empty;
        var variables = ExtractDeclaredVariables(definition);
        var capability = $"plpgsql_check {(checkAvailable ? "activo" : "no disponible")} · " +
                         debuggerCapabilities.Message;
        return new PlPgSqlRoutineAnalysis(checkAvailable, debuggerAvailable, capability, diagnostics, variables);
    }

    public async Task<QueryResult> DebugInvocationAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string invocationSql, CancellationToken cancellationToken = default)
    {
        if (!Regex.IsMatch(invocationSql,
                @"^\s*(?:SELECT|CALL|DO)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = "La sesión de depuración solo admite SELECT, CALL o DO."
            };
        var provider = await sessions.GetOrConnectDedicatedAsync(connection, database, editorSessionId,
            "debugger", cancellationToken);
        var result = await provider.ExecuteQueryAsync(new QueryText(invocationSql), cancellationToken, maxRows: 1000);
        result.Messages.Insert(0, "Invocación ejecutada en un backend de depuración aislado del editor.");
        return result;
    }

    public async Task<PlPgSqlDebuggerCapabilities> GetDebuggerCapabilitiesAsync(DatabaseConnection connection,
        string? database, Guid editorSessionId, CancellationToken cancellationToken = default)
    {
        var provider = await ProviderAsync(connection, database, editorSessionId, cancellationToken);
        return await CapabilitiesFromProviderAsync(provider, cancellationToken);
    }

    public async Task<PlPgSqlDebugSnapshot> StartDebugSessionAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string schema, string routine, string? identityArguments, string invocationSql,
        CancellationToken cancellationToken = default)
    {
        if (!IsAllowedInvocation(invocationSql))
            return UnavailableSnapshot("La depuración sólo admite una invocación SELECT, CALL o DO.");

        var engineeringProvider = await ProviderAsync(connection, database, editorSessionId, cancellationToken);
        var capabilities = await CapabilitiesFromProviderAsync(engineeringProvider, cancellationToken);
        if (!capabilities.CanStep)
            return new PlPgSqlDebugSnapshot(null, PlPgSqlDebugState.Unavailable, capabilities, null,
                [], [], [], [capabilities.Message]);

        var routineResult = await engineeringProvider.ExecuteQueryAsync(new QueryText("""
            SELECT p.oid::bigint, l.lanname, pg_get_functiondef(p.oid),
                   pg_get_function_identity_arguments(p.oid)
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
            JOIN pg_catalog.pg_language l ON l.oid=p.prolang
            WHERE n.nspname=@schema AND p.proname=@routine
              AND p.prokind IN ('f','p')
              AND (@arguments='' OR pg_get_function_identity_arguments(p.oid)=@arguments)
            ORDER BY p.oid
            """), cancellationToken, maxRows: 3, parameters:
        [
            new SqlQueryParameter("schema", schema), new SqlQueryParameter("routine", routine),
            new SqlQueryParameter("arguments", identityArguments ?? string.Empty)
        ]);
        var routineRows = Tabular(routineResult).Rows;
        if (routineRows.Count == 0)
            return new PlPgSqlDebugSnapshot(null, PlPgSqlDebugState.Failed, capabilities, null, [], [], [], [],
                $"No existe la rutina {schema}.{routine}({identityArguments}).");
        if (routineRows.Count > 1 && string.IsNullOrWhiteSpace(identityArguments))
            return new PlPgSqlDebugSnapshot(null, PlPgSqlDebugState.Failed, capabilities, null, [], [], [], [],
                "La rutina está sobrecargada. Indique los tipos de argumentos para seleccionar una firma exacta.");
        var routineRow = routineRows[0];
        if (!Text(routineRow, 1).Equals("plpgsql", StringComparison.OrdinalIgnoreCase))
            return new PlPgSqlDebugSnapshot(null, PlPgSqlDebugState.Failed, capabilities, null, [], [], [], [],
                $"La rutina usa {Text(routineRow, 1)}; pldebugger sólo puede detener código PL/pgSQL.");

        var functionOid = UInt(routineRow, 0);
        var definition = Text(routineRow, 2);
        var debugSessionId = Guid.NewGuid();
        var linked = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        ActiveDebugSession? state = null;
        try
        {
            var proxy = await sessions.GetOrConnectDedicatedAsync(connection, database, debugSessionId,
                "debugger", cancellationToken);
            var target = await sessions.GetOrConnectDedicatedAsync(connection, database, debugSessionId,
                "debug-target", cancellationToken);
            if (target is not IPostgreSqlDebuggerTransport transport)
                throw new InvalidOperationException("El proveedor PostgreSQL activo no expone el transporte de pldbgapi.");

            state = new ActiveDebugSession(debugSessionId, connection, capabilities, proxy, target,
                functionOid, definition, linked);
            var api = QuoteIdentifier(capabilities.ExtensionSchema!);
            var prepare = await target.ExecuteQueryAsync(new QueryText(
                    $"SELECT {api}.pldbg_oid_debug(@function_oid::oid) AS status"), cancellationToken,
                parameters: [new SqlQueryParameter("function_oid", (long)functionOid, SqlQueryParameterType.Bigint)]);
            EnsureCompleted(prepare, "No se pudo preparar el breakpoint local de pldbgapi");
            var prepareStatus = Int(Tabular(prepare).Rows.FirstOrDefault(), 0);
            if (prepareStatus != 0)
                throw new InvalidOperationException(
                    $"pldbg_oid_debug rechazó la rutina (código {prepareStatus}). Verifique permisos y que la biblioteca plugin_debugger corresponda a esta versión de PostgreSQL.");

            var portAvailable = new TaskCompletionSource<int>(TaskCreationOptions.RunContinuationsAsynchronously);
            state.TargetTask = transport.ExecuteDebugTargetAsync(new QueryText(invocationSql), port =>
            {
                portAvailable.TrySetResult(port);
                return ValueTask.CompletedTask;
            }, linked.Token);

            var timeout = Task.Delay(TimeSpan.FromSeconds(30), cancellationToken);
            var completed = await Task.WhenAny(portAvailable.Task, state.TargetTask, timeout);
            cancellationToken.ThrowIfCancellationRequested();
            if (completed == timeout)
                throw new TimeoutException("La rutina no alcanzó el breakpoint en 30 segundos. Verifique la invocación y la firma seleccionada.");
            if (completed == state.TargetTask)
            {
                var targetResult = await state.TargetTask;
                throw new InvalidOperationException(targetResult.ErrorMessage ??
                    "La invocación terminó sin alcanzar la rutina seleccionada.");
            }

            var port = await portAvailable.Task;
            var attached = await proxy.ExecuteQueryAsync(new QueryText(
                    $"SELECT {api}.pldbg_attach_to_port(@port) AS session_id"), cancellationToken,
                parameters: [new SqlQueryParameter("port", port, SqlQueryParameterType.Integer)]);
            EnsureCompleted(attached, "No se pudo adjuntar el controlador al destino PL/pgSQL");
            state.ProxySessionId = Int(Tabular(attached).Rows.FirstOrDefault(), 0);
            if (state.ProxySessionId <= 0)
                throw new InvalidOperationException("pldbg_attach_to_port no devolvió una sesión válida.");

            _debugSessions[debugSessionId] = state;
            return await RefreshSnapshotAsync(state, null, cancellationToken,
                "Sesión pldbgapi conectada. La ejecución está detenida en el primer punto ejecutable.");
        }
        catch (OperationCanceledException)
        {
            linked.Cancel();
            await sessions.CloseDedicatedAsync(connection.Id, debugSessionId, CancellationToken.None);
            linked.Dispose();
            return new PlPgSqlDebugSnapshot(null, PlPgSqlDebugState.Cancelled, capabilities, null,
                [], [], [], ["Inicio de depuración cancelado."]);
        }
        catch (Exception ex)
        {
            linked.Cancel();
            await sessions.CloseDedicatedAsync(connection.Id, debugSessionId, CancellationToken.None);
            linked.Dispose();
            return new PlPgSqlDebugSnapshot(null, PlPgSqlDebugState.Failed, capabilities, null,
                [], [], [], [], ex.Message);
        }
    }

    public async Task<PlPgSqlDebugSnapshot> ExecuteDebugCommandAsync(Guid debugSessionId,
        PlPgSqlDebugCommand command, CancellationToken cancellationToken = default)
    {
        if (!_debugSessions.TryGetValue(debugSessionId, out var state))
            return MissingSessionSnapshot();
        await state.Gate.WaitAsync(cancellationToken);
        CancellationTokenSource? commandCts = null;
        try
        {
            commandCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken, state.Lifetime.Token);
            state.CommandCancellation = commandCts;
            var token = commandCts.Token;
            PlPgSqlDebugLocation? location;
            if (command == PlPgSqlDebugCommand.StepOut)
                location = await StepOutAsync(state, token);
            else
            {
                var function = command switch
                {
                    PlPgSqlDebugCommand.Continue => "pldbg_continue",
                    PlPgSqlDebugCommand.StepInto => "pldbg_step_into",
                    _ => "pldbg_step_over"
                };
                location = await ExecuteLocationCommandAsync(state, function, token);
            }
            if (location is null || location.FunctionOid == 0 || location.Line < 0)
                return await CompleteSessionAsync(state, "La rutina finalizó.");
            return await RefreshSnapshotAsync(state, location, token);
        }
        catch (OperationCanceledException)
        {
            return Snapshot(state, state.Lifetime.IsCancellationRequested
                ? PlPgSqlDebugState.Cancelled : PlPgSqlDebugState.Paused,
                messages: ["La operación del depurador fue cancelada."]);
        }
        catch (Exception ex)
        {
            return Snapshot(state, PlPgSqlDebugState.Failed, error: ex.Message);
        }
        finally
        {
            if (ReferenceEquals(state.CommandCancellation, commandCts)) state.CommandCancellation = null;
            commandCts?.Dispose();
            state.Gate.Release();
        }
    }

    public async Task<PlPgSqlDebugSnapshot> SetDebugBreakpointAsync(Guid debugSessionId, int line, bool enabled,
        CancellationToken cancellationToken = default)
    {
        if (!_debugSessions.TryGetValue(debugSessionId, out var state)) return MissingSessionSnapshot();
        if (line <= 0) return Snapshot(state, PlPgSqlDebugState.Paused, error: "La línea debe ser mayor que cero.");
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            var oid = state.Location?.FunctionOid ?? state.RootFunctionOid;
            var api = Api(state);
            var function = enabled ? "pldbg_set_breakpoint" : "pldbg_drop_breakpoint";
            var result = await state.Proxy.ExecuteQueryAsync(new QueryText(
                    $"SELECT {api}.{function}(@session,@function_oid::oid,@line) AS applied"), cancellationToken,
                parameters: DebugParameters(state, oid, line));
            EnsureCompleted(result, enabled ? "No se pudo agregar el breakpoint" : "No se pudo quitar el breakpoint");
            if (!Bool(Tabular(result).Rows.FirstOrDefault(), 0))
                throw new InvalidOperationException("pldbgapi rechazó la línea; puede no contener una instrucción ejecutable.");
            return await RefreshSnapshotAsync(state, state.Location, cancellationToken,
                enabled ? $"Breakpoint agregado en la línea {line}." : $"Breakpoint eliminado de la línea {line}.");
        }
        catch (Exception ex) { return Snapshot(state, PlPgSqlDebugState.Paused, error: ex.Message); }
        finally { state.Gate.Release(); }
    }

    public async Task<PlPgSqlDebugSnapshot> SelectDebugFrameAsync(Guid debugSessionId, int frame,
        CancellationToken cancellationToken = default)
    {
        if (!_debugSessions.TryGetValue(debugSessionId, out var state)) return MissingSessionSnapshot();
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            var result = await state.Proxy.ExecuteQueryAsync(new QueryText(
                    $"SELECT func::bigint,linenumber,targetname FROM {Api(state)}.pldbg_select_frame(@session,@frame)"),
                cancellationToken, parameters:
                [
                    new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer),
                    new SqlQueryParameter("frame", frame, SqlQueryParameterType.Integer)
                ]);
            var location = Location(result);
            if (location is null) throw new InvalidOperationException("El frame seleccionado ya no está disponible.");
            return await RefreshSnapshotAsync(state, location, cancellationToken);
        }
        catch (Exception ex) { return Snapshot(state, PlPgSqlDebugState.Paused, error: ex.Message); }
        finally { state.Gate.Release(); }
    }

    public async Task<PlPgSqlDebugSnapshot> SetDebugVariableAsync(Guid debugSessionId, string variable,
        int declarationLine, string expression, CancellationToken cancellationToken = default)
    {
        if (!_debugSessions.TryGetValue(debugSessionId, out var state)) return MissingSessionSnapshot();
        if (string.IsNullOrWhiteSpace(variable) || string.IsNullOrWhiteSpace(expression))
            return Snapshot(state, PlPgSqlDebugState.Paused, error: "Seleccione una variable e indique una expresión PostgreSQL.");
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            var result = await state.Proxy.ExecuteQueryAsync(new QueryText(
                    $"SELECT {Api(state)}.pldbg_deposit_value(@session,@variable,@line,@value) AS applied"),
                cancellationToken, parameters:
                [
                    new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer),
                    new SqlQueryParameter("variable", variable),
                    new SqlQueryParameter("line", declarationLine, SqlQueryParameterType.Integer),
                    new SqlQueryParameter("value", expression)
                ]);
            EnsureCompleted(result, "No se pudo modificar la variable");
            if (!Bool(Tabular(result).Rows.FirstOrDefault(), 0))
                throw new InvalidOperationException("pldbgapi rechazó el nuevo valor de la variable.");
            return await RefreshSnapshotAsync(state, state.Location, cancellationToken,
                $"Variable {variable} actualizada.");
        }
        catch (Exception ex) { return Snapshot(state, PlPgSqlDebugState.Paused, error: ex.Message); }
        finally { state.Gate.Release(); }
    }

    public async Task<PlPgSqlDebugSnapshot> StopDebugSessionAsync(Guid debugSessionId,
        CancellationToken cancellationToken = default)
    {
        if (!_debugSessions.TryGetValue(debugSessionId, out var state)) return MissingSessionSnapshot();
        state.CommandCancellation?.Cancel();
        await state.Gate.WaitAsync(cancellationToken);
        try
        {
            QueryResult? abort = null;
            if (state.ProxySessionId > 0)
                abort = await state.Proxy.ExecuteQueryAsync(new QueryText(
                        $"SELECT * FROM {Api(state)}.pldbg_abort_target(@session)"), cancellationToken,
                    parameters: [new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer)]);
            state.Lifetime.Cancel();
            var snapshot = Snapshot(state, PlPgSqlDebugState.Cancelled,
                messages: abort?.Status == QueryExecutionStatus.Failed
                    ? ["La conexión destino se cerró; pldbgapi ya no aceptó el aborto explícito."]
                    : ["Depuración detenida por el usuario."]);
            await CloseDebugSessionAsync(state);
            return snapshot;
        }
        finally { state.Gate.Release(); }
    }

    public async Task<DatabaseSchemaSnapshot> CaptureSchemaAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, CancellationToken cancellationToken = default)
    {
        var provider = await ProviderAsync(connection, database, editorSessionId, cancellationToken);
        if (provider is not IMetadataProvider metadata)
            return new DatabaseSchemaSnapshot(database ?? connection.Database ?? string.Empty, DateTime.UtcNow, []);
        var objects = new List<SchemaObjectSnapshot>();
        var schemas = await provider.GetSchemasAsync(cancellationToken);
        foreach (var schema in schemas.OrderBy(value => value, StringComparer.OrdinalIgnoreCase))
        {
            foreach (var table in await provider.GetTablesAsync(schema, cancellationToken))
            {
                var detail = await metadata.GetTableDetailAsync(schema, table.Name, cancellationToken);
                objects.Add(new SchemaObjectSnapshot("Table", schema, table.Name,
                    BuildTableDefinition(detail),
                    detail.Columns.OrderBy(column => column.OrdinalPosition).Select(column => new SchemaColumnSnapshot(
                        column.Name, column.DataType, column.IsNullable, column.DefaultValue,
                        column.GeneratedExpression, column.OrdinalPosition)).ToArray(),
                    detail.Constraints.Select(item => item.Definition ?? item.Name).Order().ToArray(),
                    detail.Indexes.Select(item => item.Definition ?? item.Name).Order().ToArray()));
            }
            foreach (var view in await provider.GetViewsAsync(schema, cancellationToken))
                await AddDefinitionAsync("View", schema, view.Name);
            foreach (var function in await provider.GetFunctionsAsync(schema, cancellationToken))
                await AddDefinitionAsync("Function", schema, function.Name, function.IdentityArguments);
            foreach (var procedure in await provider.GetProceduresAsync(schema, cancellationToken))
                await AddDefinitionAsync("Procedure", schema, procedure.Name, procedure.IdentityArguments);
        }
        return new DatabaseSchemaSnapshot(database ?? connection.Database ?? string.Empty, DateTime.UtcNow, objects);

        async Task AddDefinitionAsync(string kind, string schemaName, string name, string? arguments = null)
        {
            var definition = await metadata.GetObjectDefinitionAsync(kind, schemaName, name, arguments,
                cancellationToken: cancellationToken);
            if (definition is not null)
                objects.Add(new SchemaObjectSnapshot(kind, schemaName, name, definition.Definition, [], [], []));
        }
    }

    private static async Task<PlPgSqlDebuggerCapabilities> CapabilitiesFromProviderAsync(
        IDatabaseProvider provider, CancellationToken cancellationToken)
    {
        var extension = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT e.extname,n.nspname,e.extversion,
                   current_setting('shared_preload_libraries',true)
            FROM pg_catalog.pg_extension e
            JOIN pg_catalog.pg_namespace n ON n.oid=e.extnamespace
            WHERE e.extname IN ('pldbgapi','pldebugger')
            ORDER BY CASE e.extname WHEN 'pldbgapi' THEN 0 ELSE 1 END
            LIMIT 1
            """), cancellationToken, maxRows: 1);
        if (extension.Status != QueryExecutionStatus.Completed || Tabular(extension).Rows.Count == 0)
            return new PlPgSqlDebuggerCapabilities(false, false, false, null, null, null, 0,
                "Depuración paso a paso no disponible: instale pldebugger y ejecute CREATE EXTENSION pldbgapi en esta base. El análisis estático y la ejecución aislada continúan disponibles.");

        var row = Tabular(extension).Rows[0];
        var name = Text(row, 0);
        var schema = Text(row, 1);
        var version = Text(row, 2);
        var preloaded = Text(row, 3).Contains("plugin_debugger", StringComparison.OrdinalIgnoreCase);
        var api = QuoteIdentifier(schema);
        var required = await provider.ExecuteQueryAsync(new QueryText("""
            SELECT count(DISTINCT p.proname)::int
            FROM pg_catalog.pg_proc p
            JOIN pg_catalog.pg_namespace n ON n.oid=p.pronamespace
            WHERE n.nspname=@schema AND p.proname IN (
                'pldbg_oid_debug','pldbg_attach_to_port','pldbg_continue','pldbg_step_into',
                'pldbg_step_over','pldbg_abort_target','pldbg_get_stack','pldbg_get_variables',
                'pldbg_get_source','pldbg_get_breakpoints','pldbg_set_breakpoint',
                'pldbg_drop_breakpoint','pldbg_select_frame','pldbg_deposit_value')
            """), cancellationToken, maxRows: 1,
            parameters: [new SqlQueryParameter("schema", schema)]);
        var apiAvailable = Int(Tabular(required).Rows.FirstOrDefault(), 0) == 14;
        var proxyVersion = 1;
        if (apiAvailable)
        {
            var proxy = await provider.ExecuteQueryAsync(new QueryText($"""
                SELECT proxyapiver FROM {api}.pldbg_get_proxy_info()
                """), cancellationToken, maxRows: 1);
            if (proxy.Status == QueryExecutionStatus.Completed && Tabular(proxy).Rows.Count > 0)
                proxyVersion = Int(Tabular(proxy).Rows[0], 0);
        }
        var message = apiAvailable
            ? $"Depurador {name} {version} activo (API {proxyVersion}, esquema {schema})." +
              (preloaded
                  ? " La biblioteca también está precargada para breakpoints globales."
                  : " La depuración directa funciona; shared_preload_libraries sólo es necesaria para breakpoints globales/indirectos.")
            : $"La extensión {name} está registrada, pero su API está incompleta. Reinstale o actualice pldbgapi; el análisis estático y la ejecución aislada siguen disponibles.";
        return new PlPgSqlDebuggerCapabilities(true, apiAvailable, preloaded, name, schema, version,
            proxyVersion, message);
    }

    private async Task<PlPgSqlDebugLocation?> StepOutAsync(ActiveDebugSession state,
        CancellationToken cancellationToken)
    {
        var initialDepth = (await LoadStackAsync(state, cancellationToken)).Count;
        if (initialDepth <= 1)
            return await ExecuteLocationCommandAsync(state, "pldbg_continue", cancellationToken);
        for (var step = 0; step < 10_000; step++)
        {
            var location = await ExecuteLocationCommandAsync(state, "pldbg_step_over", cancellationToken);
            if (location is null || location.FunctionOid == 0 || location.Line < 0) return location;
            if ((await LoadStackAsync(state, cancellationToken)).Count < initialDepth) return location;
        }
        throw new InvalidOperationException("Salir de la rutina superó 10.000 pasos. Use Continuar o agregue un breakpoint en el llamador.");
    }

    private static async Task<PlPgSqlDebugLocation?> ExecuteLocationCommandAsync(ActiveDebugSession state,
        string function, CancellationToken cancellationToken)
    {
        var result = await state.Proxy.ExecuteQueryAsync(new QueryText(
                $"SELECT func::bigint,linenumber,targetname FROM {Api(state)}.{function}(@session)"),
            cancellationToken, parameters:
            [new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer)]);
        if (result.Status == QueryExecutionStatus.Cancelled) throw new OperationCanceledException(cancellationToken);
        EnsureCompleted(result, $"Falló {function}");
        return Location(result);
    }

    private static async Task<PlPgSqlDebugSnapshot> RefreshSnapshotAsync(ActiveDebugSession state,
        PlPgSqlDebugLocation? location, CancellationToken cancellationToken, string? message = null)
    {
        var stack = await LoadStackAsync(state, cancellationToken);
        var variablesResult = await state.Proxy.ExecuteQueryAsync(new QueryText($"""
            SELECT v.name,v.varclass::text,v.linenumber,v.isunique,v.isconst,v.isnotnull,
                   v.dtype::bigint,pg_catalog.format_type(v.dtype,NULL),v.value
            FROM {Api(state)}.pldbg_get_variables(@session) v
            ORDER BY v.varclass,v.name,v.linenumber
            """), cancellationToken, parameters:
            [new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer)]);
        EnsureCompleted(variablesResult, "No se pudieron leer las variables");
        var variables = Tabular(variablesResult).Rows.Select(row => new PlPgSqlDebugVariable(
            Text(row, 0), Text(row, 1), Int(row, 2), Bool(row, 3), Bool(row, 4), Bool(row, 5),
            UInt(row, 6), Text(row, 7), NullableText(row, 8))).ToArray();

        var breakpointsResult = await state.Proxy.ExecuteQueryAsync(new QueryText($"""
            SELECT func::bigint,linenumber,targetname
            FROM {Api(state)}.pldbg_get_breakpoints(@session)
            ORDER BY func,linenumber
            """), cancellationToken, parameters:
            [new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer)]);
        EnsureCompleted(breakpointsResult, "No se pudieron leer los breakpoints");
        var breakpoints = Tabular(breakpointsResult).Rows.Select(row => new PlPgSqlDebugBreakpoint(
            UInt(row, 0), Int(row, 1), Text(row, 2))).ToArray();

        location ??= stack.FirstOrDefault() is { } frame
            ? new PlPgSqlDebugLocation(frame.FunctionOid, frame.Line, frame.TargetName, string.Empty)
            : state.Location;
        if (location is not null)
        {
            var sourceResult = await state.Proxy.ExecuteQueryAsync(new QueryText(
                    $"SELECT {Api(state)}.pldbg_get_source(@session,@function_oid::oid)"), cancellationToken,
                parameters:
                [
                    new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer),
                    new SqlQueryParameter("function_oid", (long)location.FunctionOid, SqlQueryParameterType.Bigint)
                ]);
            var source = sourceResult.Status == QueryExecutionStatus.Completed && Tabular(sourceResult).Rows.Count > 0
                ? Text(Tabular(sourceResult).Rows[0], 0)
                : location.FunctionOid == state.RootFunctionOid ? state.RootSource : string.Empty;
            location = location with { Source = source };
        }
        state.Location = location;
        state.Stack = stack;
        state.Variables = variables;
        state.Breakpoints = breakpoints;
        return Snapshot(state, PlPgSqlDebugState.Paused,
            messages: string.IsNullOrWhiteSpace(message) ? [] : [message]);
    }

    private static async Task<IReadOnlyList<PlPgSqlDebugStackFrame>> LoadStackAsync(ActiveDebugSession state,
        CancellationToken cancellationToken)
    {
        var result = await state.Proxy.ExecuteQueryAsync(new QueryText($"""
            SELECT level,targetname,func::bigint,linenumber,args
            FROM {Api(state)}.pldbg_get_stack(@session)
            ORDER BY level
            """), cancellationToken, parameters:
            [new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer)]);
        EnsureCompleted(result, "No se pudo leer la pila");
        return Tabular(result).Rows.Select(row => new PlPgSqlDebugStackFrame(
            Int(row, 0), Text(row, 1), UInt(row, 2), Int(row, 3), Text(row, 4))).ToArray();
    }

    private async Task<PlPgSqlDebugSnapshot> CompleteSessionAsync(ActiveDebugSession state, string message)
    {
        QueryResult? invocation = null;
        if (state.TargetTask is not null)
        {
            var completed = await Task.WhenAny(state.TargetTask, Task.Delay(TimeSpan.FromSeconds(2)));
            if (completed == state.TargetTask) invocation = await state.TargetTask;
        }
        var finalState = invocation?.Status == QueryExecutionStatus.Failed
            ? PlPgSqlDebugState.Failed : PlPgSqlDebugState.Completed;
        var snapshot = Snapshot(state, finalState, messages: [message],
            error: invocation?.ErrorMessage, invocation: invocation);
        await CloseDebugSessionAsync(state);
        return snapshot;
    }

    private async Task CloseDebugSessionAsync(ActiveDebugSession state)
    {
        _debugSessions.TryRemove(state.Id, out _);
        state.Lifetime.Cancel();
        try { await sessions.CloseDedicatedAsync(state.Connection.Id, state.Id, CancellationToken.None); }
        finally { state.Lifetime.Dispose(); }
    }

    private static PlPgSqlDebugSnapshot Snapshot(ActiveDebugSession state, PlPgSqlDebugState status,
        IReadOnlyList<string>? messages = null, string? error = null, QueryResult? invocation = null)
    {
        state.State = status;
        return new PlPgSqlDebugSnapshot(state.Id, status, state.Capabilities, state.Location,
            state.Stack, state.Variables, state.Breakpoints, messages ?? [], error, invocation);
    }

    private static PlPgSqlDebugSnapshot MissingSessionSnapshot() => UnavailableSnapshot(
        "La sesión de depuración ya finalizó o no existe.");

    private static PlPgSqlDebugSnapshot UnavailableSnapshot(string message) => new(null,
        PlPgSqlDebugState.Unavailable,
        new PlPgSqlDebuggerCapabilities(false, false, false, null, null, null, 0, message),
        null, [], [], [], [message]);

    private static PlPgSqlDebugLocation? Location(QueryResult result)
    {
        var row = Tabular(result).Rows.FirstOrDefault();
        return row is null ? null : new PlPgSqlDebugLocation(UInt(row, 0), Int(row, 1), Text(row, 2), string.Empty);
    }

    private static IReadOnlyList<SqlQueryParameter> DebugParameters(ActiveDebugSession state, uint oid, int line) =>
    [
        new SqlQueryParameter("session", state.ProxySessionId, SqlQueryParameterType.Integer),
        new SqlQueryParameter("function_oid", (long)oid, SqlQueryParameterType.Bigint),
        new SqlQueryParameter("line", line, SqlQueryParameterType.Integer)
    ];

    private static string Api(ActiveDebugSession state) => QuoteIdentifier(state.Capabilities.ExtensionSchema!);

    private static bool IsAllowedInvocation(string value) => Regex.IsMatch(value,
        @"^\s*(?:SELECT|CALL|DO)\b", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);

    private static void EnsureCompleted(QueryResult result, string context)
    {
        if (result.Status == QueryExecutionStatus.Cancelled) throw new OperationCanceledException();
        if (result.Status != QueryExecutionStatus.Completed)
            throw new InvalidOperationException($"{context}: {result.ErrorMessage ?? "PostgreSQL no devolvió detalles."}");
    }

    private static int Int(IReadOnlyList<object?>? row, int index) => row is not null && index < row.Count &&
        row[index] is not null and not DBNull
        ? Convert.ToInt32(row[index], CultureInfo.InvariantCulture) : 0;
    private static uint UInt(IReadOnlyList<object?>? row, int index) => row is not null && index < row.Count &&
        row[index] is not null and not DBNull
        ? Convert.ToUInt32(row[index], CultureInfo.InvariantCulture) : 0;
    private static bool Bool(IReadOnlyList<object?>? row, int index) => row is not null && index < row.Count &&
        row[index] is not null and not DBNull && Convert.ToBoolean(row[index], CultureInfo.InvariantCulture);
    private static string? NullableText(IReadOnlyList<object?> row, int index) => index < row.Count &&
        row[index] is not null and not DBNull ? Convert.ToString(row[index], CultureInfo.InvariantCulture) : null;

    private sealed class ActiveDebugSession(
        Guid id,
        DatabaseConnection connection,
        PlPgSqlDebuggerCapabilities capabilities,
        IDatabaseProvider proxy,
        IDatabaseProvider target,
        uint rootFunctionOid,
        string rootSource,
        CancellationTokenSource lifetime)
    {
        public Guid Id { get; } = id;
        public DatabaseConnection Connection { get; } = connection;
        public PlPgSqlDebuggerCapabilities Capabilities { get; } = capabilities;
        public IDatabaseProvider Proxy { get; } = proxy;
        public IDatabaseProvider Target { get; } = target;
        public uint RootFunctionOid { get; } = rootFunctionOid;
        public string RootSource { get; } = rootSource;
        public CancellationTokenSource Lifetime { get; } = lifetime;
        public SemaphoreSlim Gate { get; } = new(1, 1);
        public int ProxySessionId { get; set; }
        public Task<QueryResult>? TargetTask { get; set; }
        public CancellationTokenSource? CommandCancellation { get; set; }
        public PlPgSqlDebugState State { get; set; } = PlPgSqlDebugState.Starting;
        public PlPgSqlDebugLocation? Location { get; set; }
        public IReadOnlyList<PlPgSqlDebugStackFrame> Stack { get; set; } = [];
        public IReadOnlyList<PlPgSqlDebugVariable> Variables { get; set; } = [];
        public IReadOnlyList<PlPgSqlDebugBreakpoint> Breakpoints { get; set; } = [];
    }

    private Task<IDatabaseProvider> ProviderAsync(DatabaseConnection connection, string? database, Guid sessionId,
        CancellationToken cancellationToken) =>
        sessions.GetOrConnectDedicatedAsync(connection, database, sessionId, "engineering", cancellationToken);

    private static string? BuildValidationSql(string statement)
    {
        if (Regex.IsMatch(statement, @"^\s*(SELECT|WITH|VALUES|INSERT|UPDATE|DELETE|MERGE)\b",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant))
            return $"EXPLAIN (FORMAT JSON) {statement}";
        return null;
    }

    private static ServerSqlDiagnostic ParseServerError(string? error, int statementIndex)
    {
        var message = error ?? "PostgreSQL rechazó la sentencia durante el análisis.";
        var sqlState = Regex.Match(message, @"\b(?<state>[0-9A-Z]{5})\b", RegexOptions.CultureInvariant);
        var position = Regex.Match(message, @"(?:POSITION|Posición):\s*(?<position>\d+)",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        return new ServerSqlDiagnostic(sqlState.Success ? sqlState.Groups["state"].Value : "PG_SERVER",
            EngineeringDiagnosticSeverity.Error, message,
            position.Success && int.TryParse(position.Groups["position"].Value, out var value) ? value : null,
            StatementIndex: statementIndex);
    }

    private static async Task<int> ServerVersionAsync(IDatabaseProvider provider, CancellationToken cancellationToken)
    {
        var result = await provider.ExecuteQueryAsync(new QueryText("SHOW server_version_num"), cancellationToken, maxRows: 1);
        return int.TryParse(Tabular(result).Rows.FirstOrDefault()?.FirstOrDefault()?.ToString(),
            NumberStyles.Integer, CultureInfo.InvariantCulture, out var version) ? version : 0;
    }

    private static QueryResult Tabular(QueryResult result) =>
        result.ResultSets.LastOrDefault(set => set.ColumnNames.Count > 0) ?? result;
    private static string Text(IReadOnlyList<object?> row, int index) => index < row.Count && row[index] is not null and not DBNull
        ? Convert.ToString(row[index], CultureInfo.InvariantCulture) ?? string.Empty : string.Empty;
    private static int CountOccurrences(string text, string value) => string.IsNullOrWhiteSpace(value)
        ? 0 : Regex.Matches(text, Regex.Escape(value), RegexOptions.IgnoreCase | RegexOptions.CultureInvariant).Count;
    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    private static string? JsonText(JsonElement root, string property) => root.TryGetProperty(property, out var value) &&
        value.ValueKind is not JsonValueKind.Null ? value.ToString() : null;
    private static int JsonInt(JsonElement root, string property) => root.TryGetProperty(property, out var value) &&
        value.TryGetInt32(out var number) ? number : 0;

    private static IReadOnlyList<string> ExtractDeclaredVariables(string definition)
    {
        var match = Regex.Match(definition, @"\bDECLARE\b(?<body>.*?)\bBEGIN\b",
            RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);
        if (!match.Success) return [];
        return Regex.Matches(match.Groups["body"].Value,
                @"(?m)^\s*(?<name>[A-Za-z_][A-Za-z0-9_$]*)\s+(?:CONSTANT\s+)?(?<type>[A-Za-z_][A-Za-z0-9_$]*(?:\s*\.\s*[A-Za-z_][A-Za-z0-9_$]*|\s*%\s*(?:TYPE|ROWTYPE))?)",
                RegexOptions.IgnoreCase | RegexOptions.CultureInvariant)
            .Select(item => $"{item.Groups["name"].Value} : {Regex.Replace(item.Groups["type"].Value, @"\s+", " ")}")
            .Distinct(StringComparer.OrdinalIgnoreCase).ToArray();
    }

    private static string BuildTableDefinition(DatabaseTable table)
    {
        var lines = table.Columns.OrderBy(column => column.OrdinalPosition).Select(column =>
            $"    {QuoteIdentifier(column.Name)} {column.DataType}" +
            (column.IsIdentity ? " GENERATED BY DEFAULT AS IDENTITY" : string.Empty) +
            (!string.IsNullOrWhiteSpace(column.GeneratedExpression) ? $" GENERATED ALWAYS AS ({column.GeneratedExpression}) STORED" : string.Empty) +
            (!string.IsNullOrWhiteSpace(column.DefaultValue) ? $" DEFAULT {column.DefaultValue}" : string.Empty) +
            (column.IsNullable ? string.Empty : " NOT NULL")).ToList();
        lines.AddRange(table.Constraints.Where(item => !string.IsNullOrWhiteSpace(item.Definition))
            .Select(item => $"    CONSTRAINT {QuoteIdentifier(item.Name)} {item.Definition}"));
        return $"CREATE TABLE {QuoteIdentifier(table.Schema.Value)}.{QuoteIdentifier(table.Name.Value)} ({Environment.NewLine}" +
               string.Join($",{Environment.NewLine}", lines) + $"{Environment.NewLine});";
    }
}
