using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadExtensionsCommand(DatabaseConnection Connection, string Database) : ICommand<IEnumerable<ExtensionInfo>>;

public sealed class LoadExtensionsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadExtensionsCommand, IEnumerable<ExtensionInfo>>
{
    public async Task<IEnumerable<ExtensionInfo>> HandleAsync(LoadExtensionsCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetExtensionsAsync(cancellationToken);
    }
}
