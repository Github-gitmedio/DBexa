using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadDomainsCommand(DatabaseConnection Connection, string Database, string? Schema = null)
    : ICommand<IEnumerable<DomainInfo>>;

public sealed class LoadDomainsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadDomainsCommand, IEnumerable<DomainInfo>>
{
    public async Task<IEnumerable<DomainInfo>> HandleAsync(LoadDomainsCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetDomainsAsync(command.Schema, cancellationToken);
    }
}
