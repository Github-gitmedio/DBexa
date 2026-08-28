using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadTablesCommand(DatabaseConnection Connection, string Database, string? Schema = null) : ICommand<IEnumerable<TableInfo>>;

public sealed class LoadTablesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadTablesCommand, IEnumerable<TableInfo>>
{
    public async Task<IEnumerable<TableInfo>> HandleAsync(LoadTablesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await provider.GetTablesAsync(command.Schema, cancellationToken);
    }
}
