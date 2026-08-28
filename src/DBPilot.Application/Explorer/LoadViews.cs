using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadViewsCommand(DatabaseConnection Connection, string Database, string? Schema = null) : ICommand<IEnumerable<ViewInfo>>;

public sealed class LoadViewsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadViewsCommand, IEnumerable<ViewInfo>>
{
    public async Task<IEnumerable<ViewInfo>> HandleAsync(LoadViewsCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await provider.GetViewsAsync(command.Schema, cancellationToken);
    }
}
