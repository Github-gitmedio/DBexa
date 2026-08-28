using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadDatabasesCommand(DatabaseConnection Connection) : ICommand<IEnumerable<string>>;

public sealed class LoadDatabasesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadDatabasesCommand, IEnumerable<string>>
{
    public async Task<IEnumerable<string>> HandleAsync(LoadDatabasesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectAsync(command.Connection, cancellationToken);
        return await provider.GetDatabasesAsync(cancellationToken);
    }
}
