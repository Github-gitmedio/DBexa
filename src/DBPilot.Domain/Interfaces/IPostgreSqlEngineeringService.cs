using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Capacidades avanzadas que necesitan al motor PostgreSQL real. Se mantienen separadas del
/// proveedor base para no convertir los stubs de otros motores en dependencias PostgreSQL.
/// </summary>
public interface IPostgreSqlEngineeringService
{
    Task<ServerSqlValidationResult> ValidateAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string sql, CancellationToken cancellationToken = default);

    Task<IReadOnlyList<DatabaseSourceReference>> SearchSourcesAsync(DatabaseConnection connection,
        string? database, Guid editorSessionId, string symbol, CancellationToken cancellationToken = default);

    Task<PlPgSqlRoutineAnalysis> AnalyzeRoutineAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string schema, string routine, string? identityArguments = null,
        CancellationToken cancellationToken = default);

    Task<QueryResult> DebugInvocationAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string invocationSql, CancellationToken cancellationToken = default);

    Task<PlPgSqlDebuggerCapabilities> GetDebuggerCapabilitiesAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, CancellationToken cancellationToken = default);

    Task<PlPgSqlDebugSnapshot> StartDebugSessionAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, string schema, string routine, string? identityArguments, string invocationSql,
        CancellationToken cancellationToken = default);

    Task<PlPgSqlDebugSnapshot> ExecuteDebugCommandAsync(Guid debugSessionId, PlPgSqlDebugCommand command,
        CancellationToken cancellationToken = default);

    Task<PlPgSqlDebugSnapshot> SetDebugBreakpointAsync(Guid debugSessionId, int line, bool enabled,
        CancellationToken cancellationToken = default);

    Task<PlPgSqlDebugSnapshot> SelectDebugFrameAsync(Guid debugSessionId, int frame,
        CancellationToken cancellationToken = default);

    Task<PlPgSqlDebugSnapshot> SetDebugVariableAsync(Guid debugSessionId, string variable, int declarationLine,
        string expression, CancellationToken cancellationToken = default);

    Task<PlPgSqlDebugSnapshot> StopDebugSessionAsync(Guid debugSessionId,
        CancellationToken cancellationToken = default);

    Task<DatabaseSchemaSnapshot> CaptureSchemaAsync(DatabaseConnection connection, string? database,
        Guid editorSessionId, CancellationToken cancellationToken = default);
}
