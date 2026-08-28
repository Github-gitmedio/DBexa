using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadTableDetailCommand(DatabaseConnection Connection, string Database, string Schema, string TableName)
    : ICommand<DatabaseTable>;

public sealed class LoadTableDetailCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadTableDetailCommand, DatabaseTable>
{
    public async Task<DatabaseTable> HandleAsync(LoadTableDetailCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        var metadataProvider = (IMetadataProvider)provider;
        return await metadataProvider.GetTableDetailAsync(command.Schema, command.TableName, cancellationToken);
    }
}
