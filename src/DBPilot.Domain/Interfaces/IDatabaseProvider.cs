using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Domain.Interfaces;

/// <summary>
/// Contract implemented by every database engine provider (PostgreSql, SqlServer,
/// MySql, Oracle, Sqlite). Allows the rest of the application to remain decoupled
/// from any specific ADO.NET driver.
/// </summary>
public interface IDatabaseProvider
{
    DatabaseProviderType ProviderType { get; }

    Task ConnectAsync(ConnectionStringInfo connectionInfo, CancellationToken cancellationToken = default);

    Task DisconnectAsync(CancellationToken cancellationToken = default);

    Task<IEnumerable<string>> GetDatabasesAsync(CancellationToken cancellationToken = default);

    Task<IEnumerable<string>> GetSchemasAsync(CancellationToken cancellationToken = default);

    Task<IEnumerable<TableInfo>> GetTablesAsync(string? schema = null, CancellationToken cancellationToken = default);

    Task<IEnumerable<ViewInfo>> GetViewsAsync(string? schema = null, CancellationToken cancellationToken = default);

    Task<IEnumerable<FunctionInfo>> GetFunctionsAsync(string? schema = null, CancellationToken cancellationToken = default);

    Task<IEnumerable<ProcedureInfo>> GetProceduresAsync(string? schema = null, CancellationToken cancellationToken = default);

    Task<QueryResult> ExecuteQueryAsync(QueryText query, CancellationToken cancellationToken = default,
        int? maxRows = null, long rowOffset = 0, IReadOnlyList<SqlQueryParameter>? parameters = null);

    Task BeginTransactionAsync(CancellationToken cancellationToken = default);

    Task CommitTransactionAsync(CancellationToken cancellationToken = default);

    Task RollbackTransactionAsync(CancellationToken cancellationToken = default);
}
