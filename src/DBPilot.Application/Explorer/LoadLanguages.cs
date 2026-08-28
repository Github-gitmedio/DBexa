using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadLanguagesCommand(DatabaseConnection Connection, string Database) : ICommand<IEnumerable<LanguageInfo>>;

public sealed class LoadLanguagesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadLanguagesCommand, IEnumerable<LanguageInfo>>
{
    public async Task<IEnumerable<LanguageInfo>> HandleAsync(LoadLanguagesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetLanguagesAsync(cancellationToken);
    }
}
