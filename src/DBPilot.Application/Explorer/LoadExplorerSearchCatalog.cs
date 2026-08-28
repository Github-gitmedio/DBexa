using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadExplorerSearchCatalogCommand(DatabaseConnection Connection, string Database)
    : ICommand<IEnumerable<ExplorerCatalogObjectInfo>>;

public sealed class LoadExplorerSearchCatalogCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadExplorerSearchCatalogCommand, IEnumerable<ExplorerCatalogObjectInfo>>
{
    public async Task<IEnumerable<ExplorerCatalogObjectInfo>> HandleAsync(
        LoadExplorerSearchCatalogCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetExplorerSearchCatalogAsync(cancellationToken);
    }
}
