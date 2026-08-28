using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record CloseQuerySessionCommand(Guid ConnectionId, Guid SessionId) : ICommand;

public sealed class CloseQuerySessionCommandHandler(IQueryExecutor queryExecutor)
    : ICommandHandler<CloseQuerySessionCommand>
{
    public Task HandleAsync(CloseQuerySessionCommand command, CancellationToken cancellationToken = default) =>
        queryExecutor.CloseSessionAsync(command.ConnectionId, command.SessionId, cancellationToken);
}
