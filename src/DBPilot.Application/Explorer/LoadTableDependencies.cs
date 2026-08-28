using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadTableDependenciesCommand(DatabaseConnection Connection, string Database, string Schema, string TableName)
    : ICommand<IEnumerable<TableDependency>>;

public sealed class LoadTableDependenciesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadTableDependenciesCommand, IEnumerable<TableDependency>>
{
    public async Task<IEnumerable<TableDependency>> HandleAsync(LoadTableDependenciesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        var metadataProvider = (IMetadataProvider)provider;
        return await metadataProvider.GetTableDependenciesAsync(command.Schema, command.TableName, cancellationToken);
    }
}
