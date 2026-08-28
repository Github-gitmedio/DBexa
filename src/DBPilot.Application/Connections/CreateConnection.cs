using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Connections;

public sealed record CreateConnectionCommand(DatabaseConnection Connection, string? PlainPassword) : ICommand<DatabaseConnection>;

public sealed class CreateConnectionCommandHandler(IConnectionService connectionService)
    : ICommandHandler<CreateConnectionCommand, DatabaseConnection>
{
    public Task<DatabaseConnection> HandleAsync(CreateConnectionCommand command, CancellationToken cancellationToken = default) =>
        connectionService.CreateAsync(command.Connection, command.PlainPassword, cancellationToken);
}
