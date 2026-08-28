using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadServersCommand : ICommand<IEnumerable<DatabaseServer>>;

public sealed class LoadServersCommandHandler(IConnectionService connectionService)
    : ICommandHandler<LoadServersCommand, IEnumerable<DatabaseServer>>
{
    public async Task<IEnumerable<DatabaseServer>> HandleAsync(LoadServersCommand command, CancellationToken cancellationToken = default)
    {
        var connections = await connectionService.GetAllAsync(cancellationToken);

        return connections.Select(connection => new DatabaseServer
        {
            Name = connection.Name,
            ProviderType = connection.ProviderType,
            Connection = connection
        });
    }
}
