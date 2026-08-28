using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadTypesCommand(DatabaseConnection Connection, string Database, string? Schema = null)
    : ICommand<IEnumerable<UserTypeInfo>>;

public sealed class LoadTypesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadTypesCommand, IEnumerable<UserTypeInfo>>
{
    public async Task<IEnumerable<UserTypeInfo>> HandleAsync(LoadTypesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetTypesAsync(command.Schema, cancellationToken);
    }
}
