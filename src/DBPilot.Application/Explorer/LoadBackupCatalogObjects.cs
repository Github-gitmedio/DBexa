using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadBackupCatalogObjectsCommand(DatabaseConnection Connection, string Database)
    : ICommand<IEnumerable<BackupCatalogObjectInfo>>;

public sealed class LoadBackupCatalogObjectsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadBackupCatalogObjectsCommand, IEnumerable<BackupCatalogObjectInfo>>
{
    public async Task<IEnumerable<BackupCatalogObjectInfo>> HandleAsync(
        LoadBackupCatalogObjectsCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetBackupCatalogObjectsAsync(cancellationToken);
    }
}
