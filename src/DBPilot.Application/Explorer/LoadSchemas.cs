using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadSchemasCommand(DatabaseConnection Connection, string Database) : ICommand<IEnumerable<string>>;

public sealed class LoadSchemasCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadSchemasCommand, IEnumerable<string>>
{
    public async Task<IEnumerable<string>> HandleAsync(LoadSchemasCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await provider.GetSchemasAsync(cancellationToken);
    }
}
