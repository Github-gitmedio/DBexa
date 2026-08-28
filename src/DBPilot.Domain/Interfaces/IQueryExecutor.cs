using DBPilot.Domain.Entities;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Domain.Interfaces;

public interface IQueryExecutor
{
    /// <summary>
    /// database lets a caller target a database other than connection.Database (e.g. browsing
    /// a non-default database in the Object Explorer) - Postgres has no "USE database", so this
    /// needs its own provider session; see IConnectionSessionManager.GetOrConnectToDatabaseAsync.
    /// </summary>
    Task<QueryResult> ExecuteAsync(DatabaseConnection connection, QueryText query, string? database = null,
        CancellationToken cancellationToken = default, int? maxRows = null, long rowOffset = 0,
        IReadOnlyList<SqlQueryParameter>? parameters = null, Guid? sessionId = null);

    Task<IReadOnlyList<QueryResult>> ExecuteScriptAsync(DatabaseConnection connection, QueryText script,
        string? database = null, CancellationToken cancellationToken = default, int? maxRowsPerResult = null,
        IReadOnlyList<SqlQueryParameter>? parameters = null, Guid? sessionId = null);

    /// <summary>
    /// Cancela las operaciones de una consola y libera su conexión física. Una transacción
    /// abierta en esa pestaña no puede sobrevivir ni propagarse a otra consola.
    /// </summary>
    Task CloseSessionAsync(Guid connectionId, Guid sessionId, CancellationToken cancellationToken = default);

    Task CancelAsync(Guid executionId, CancellationToken cancellationToken = default);
}
