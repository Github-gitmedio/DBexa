using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Providers.Common;

/// <summary>
/// Placeholder implementation for engines not yet wired to a real driver.
/// Keeps the provider visible and selectable in the UI while signalling clearly
/// that the underlying capability is pending implementation.
/// </summary>
public abstract class StubDatabaseProviderBase : IDatabaseProvider, IMetadataProvider
{
    public abstract DatabaseProviderType ProviderType { get; }

    private Exception NotImplemented([System.Runtime.CompilerServices.CallerMemberName] string member = "") =>
        new NotImplementedException($"{ProviderType} provider does not implement '{member}' yet.");

    public Task ConnectAsync(ConnectionStringInfo connectionInfo, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task DisconnectAsync(CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<string>> GetDatabasesAsync(CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<string>> GetSchemasAsync(CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<TableInfo>> GetTablesAsync(string? schema = null, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<ViewInfo>> GetViewsAsync(string? schema = null, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<FunctionInfo>> GetFunctionsAsync(string? schema = null, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<ProcedureInfo>> GetProceduresAsync(string? schema = null, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<QueryResult> ExecuteQueryAsync(QueryText query, CancellationToken cancellationToken = default,
        int? maxRows = null, long rowOffset = 0, IReadOnlyList<SqlQueryParameter>? parameters = null) => throw NotImplemented();
    public Task BeginTransactionAsync(CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task CommitTransactionAsync(CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task RollbackTransactionAsync(CancellationToken cancellationToken = default) => throw NotImplemented();

    public Task<DatabaseTable> GetTableDetailAsync(string schema, string tableName, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<DatabaseView> GetViewDetailAsync(string schema, string viewName, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<DatabaseFunction> GetFunctionDetailAsync(string schema, string functionName, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<DatabaseProcedure> GetProcedureDetailAsync(string schema, string procedureName, CancellationToken cancellationToken = default) => throw NotImplemented();
    public Task<IEnumerable<DatabaseTrigger>> GetTriggersAsync(string schema, string? tableName = null, CancellationToken cancellationToken = default) => throw NotImplemented();
}
