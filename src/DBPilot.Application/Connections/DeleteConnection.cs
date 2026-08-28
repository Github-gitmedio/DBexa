using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Connections;

public sealed record DeleteConnectionCommand(Guid ConnectionId) : ICommand;

public sealed class DeleteConnectionCommandHandler(IConnectionService connectionService)
    : ICommandHandler<DeleteConnectionCommand>
{
    public Task HandleAsync(DeleteConnectionCommand command, CancellationToken cancellationToken = default) =>
        connectionService.DeleteAsync(command.ConnectionId, cancellationToken);
}
