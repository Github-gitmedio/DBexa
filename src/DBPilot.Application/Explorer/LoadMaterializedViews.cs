using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadMaterializedViewsCommand(DatabaseConnection Connection, string Database, string? Schema = null)
    : ICommand<IEnumerable<MaterializedViewInfo>>;

public sealed class LoadMaterializedViewsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadMaterializedViewsCommand, IEnumerable<MaterializedViewInfo>>
{
    public async Task<IEnumerable<MaterializedViewInfo>> HandleAsync(LoadMaterializedViewsCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetMaterializedViewsAsync(command.Schema, cancellationToken);
    }
}
