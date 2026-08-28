using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record ExecuteScriptCommand(
    DatabaseConnection Connection,
    QueryText Script,
    string? Database = null,
    int? MaxRowsPerResult = null,
    IReadOnlyList<SqlQueryParameter>? Parameters = null,
    Guid? SessionId = null) : ICommand<IReadOnlyList<QueryResult>>;

public sealed class ExecuteScriptCommandHandler(IQueryExecutor queryExecutor)
    : ICommandHandler<ExecuteScriptCommand, IReadOnlyList<QueryResult>>
{
    public Task<IReadOnlyList<QueryResult>> HandleAsync(ExecuteScriptCommand command, CancellationToken cancellationToken = default) =>
        queryExecutor.ExecuteScriptAsync(command.Connection, command.Script, command.Database, cancellationToken,
            command.MaxRowsPerResult, command.Parameters, command.SessionId);
}
