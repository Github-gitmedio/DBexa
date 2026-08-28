using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadSequencesCommand(DatabaseConnection Connection, string Database, string? Schema = null)
    : ICommand<IEnumerable<SequenceInfo>>;

public sealed class LoadSequencesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadSequencesCommand, IEnumerable<SequenceInfo>>
{
    public async Task<IEnumerable<SequenceInfo>> HandleAsync(LoadSequencesCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await ((IMetadataProvider)provider).GetSequencesAsync(command.Schema, cancellationToken);
    }
}
