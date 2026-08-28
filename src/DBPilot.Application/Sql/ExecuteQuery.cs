using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record ExecuteQueryCommand(
    DatabaseConnection Connection,
    QueryText Query,
    string? Database = null,
    int? MaxRows = null,
    long RowOffset = 0,
    IReadOnlyList<SqlQueryParameter>? Parameters = null,
    Guid? SessionId = null) : ICommand<QueryResult>;

public sealed class ExecuteQueryCommandHandler(IQueryExecutor queryExecutor)
    : ICommandHandler<ExecuteQueryCommand, QueryResult>
{
    public Task<QueryResult> HandleAsync(ExecuteQueryCommand command, CancellationToken cancellationToken = default) =>
        queryExecutor.ExecuteAsync(command.Connection, command.Query, command.Database, cancellationToken,
            command.MaxRows, command.RowOffset, command.Parameters, command.SessionId);
}
