using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadTriggersCommand(DatabaseConnection Connection, string Database, string Schema, string? TableName = null)
    : ICommand<IEnumerable<DatabaseTrigger>>;

public sealed class LoadTriggersCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadTriggersCommand, IEnumerable<DatabaseTrigger>>
{
    public async Task<IEnumerable<DatabaseTrigger>> HandleAsync(LoadTriggersCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        var metadataProvider = (IMetadataProvider)provider;
        return await metadataProvider.GetTriggersAsync(command.Schema, command.TableName, cancellationToken);
    }
}
