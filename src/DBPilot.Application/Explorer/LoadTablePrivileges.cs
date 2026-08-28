using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadTablePrivilegesCommand(DatabaseConnection Connection, string Database, string Schema, string TableName)
    : ICommand<IEnumerable<TablePrivilege>>;

public sealed class LoadTablePrivilegesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadTablePrivilegesCommand, IEnumerable<TablePrivilege>>
{
    public async Task<IEnumerable<TablePrivilege>> HandleAsync(LoadTablePrivilegesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        var metadataProvider = (IMetadataProvider)provider;
        return await metadataProvider.GetTablePrivilegesAsync(command.Schema, command.TableName, cancellationToken);
    }
}
