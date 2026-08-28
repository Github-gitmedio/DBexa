using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadSearchPathCommand(DatabaseConnection Connection, string Database)
    : ICommand<IReadOnlyList<string>>;

public sealed class LoadSearchPathCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadSearchPathCommand, IReadOnlyList<string>>
{
    public async Task<IReadOnlyList<string>> HandleAsync(
        LoadSearchPathCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetSearchPathAsync(cancellationToken);
    }
}
