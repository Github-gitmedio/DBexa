using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Connections;

public sealed record UpdateConnectionCommand(DatabaseConnection Connection, string? PlainPassword) : ICommand<DatabaseConnection>;

public sealed class UpdateConnectionCommandHandler(IConnectionService connectionService)
    : ICommandHandler<UpdateConnectionCommand, DatabaseConnection>
{
    public Task<DatabaseConnection> HandleAsync(UpdateConnectionCommand command, CancellationToken cancellationToken = default) =>
        connectionService.UpdateAsync(command.Connection, command.PlainPassword, cancellationToken);
}
