using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadRolesCommand(DatabaseConnection Connection, string Database) : ICommand<IEnumerable<RoleInfo>>;

public sealed class LoadRolesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadRolesCommand, IEnumerable<RoleInfo>>
{
    public async Task<IEnumerable<RoleInfo>> HandleAsync(LoadRolesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetRolesAsync(cancellationToken);
    }
}

public sealed record LoadUsersCommand(DatabaseConnection Connection, string Database) : ICommand<IEnumerable<RoleInfo>>;

public sealed class LoadUsersCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadUsersCommand, IEnumerable<RoleInfo>>
{
    public async Task<IEnumerable<RoleInfo>> HandleAsync(LoadUsersCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetUsersAsync(cancellationToken);
    }
}
