using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadProceduresCommand(DatabaseConnection Connection, string Database, string? Schema = null) : ICommand<IEnumerable<ProcedureInfo>>;

public sealed class LoadProceduresCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadProceduresCommand, IEnumerable<ProcedureInfo>>
{
    public async Task<IEnumerable<ProcedureInfo>> HandleAsync(LoadProceduresCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await provider.GetProceduresAsync(command.Schema, cancellationToken);
    }
}
