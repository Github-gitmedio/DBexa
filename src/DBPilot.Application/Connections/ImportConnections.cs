using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Connections;

public sealed record ImportConnectionsCommand(string Payload) : ICommand<IEnumerable<DatabaseConnection>>;

public sealed class ImportConnectionsCommandHandler(IConnectionService connectionService)
    : ICommandHandler<ImportConnectionsCommand, IEnumerable<DatabaseConnection>>
{
    public Task<IEnumerable<DatabaseConnection>> HandleAsync(ImportConnectionsCommand command, CancellationToken cancellationToken = default) =>
        connectionService.ImportAsync(command.Payload, cancellationToken);
}
