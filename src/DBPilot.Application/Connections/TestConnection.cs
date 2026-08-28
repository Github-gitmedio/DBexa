using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Connections;

public sealed record TestConnectionCommand(DatabaseConnection Connection, string? PlainPassword) : ICommand<bool>;

public sealed class TestConnectionCommandHandler(IConnectionService connectionService)
    : ICommandHandler<TestConnectionCommand, bool>
{
    public Task<bool> HandleAsync(TestConnectionCommand command, CancellationToken cancellationToken = default) =>
        connectionService.TestConnectionAsync(command.Connection, command.PlainPassword, cancellationToken);
}
