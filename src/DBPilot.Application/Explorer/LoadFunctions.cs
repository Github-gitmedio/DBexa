using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadFunctionsCommand(DatabaseConnection Connection, string Database, string? Schema = null) : ICommand<IEnumerable<FunctionInfo>>;

public sealed class LoadFunctionsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadFunctionsCommand, IEnumerable<FunctionInfo>>
{
    public async Task<IEnumerable<FunctionInfo>> HandleAsync(LoadFunctionsCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        return await provider.GetFunctionsAsync(command.Schema, cancellationToken);
    }
}
