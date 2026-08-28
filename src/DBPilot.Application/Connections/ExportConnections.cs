using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Connections;

public sealed record ExportConnectionsCommand(IEnumerable<Guid> ConnectionIds) : ICommand<string>;

public sealed class ExportConnectionsCommandHandler(IConnectionService connectionService)
    : ICommandHandler<ExportConnectionsCommand, string>
{
    public Task<string> HandleAsync(ExportConnectionsCommand command, CancellationToken cancellationToken = default) =>
        connectionService.ExportAsync(command.ConnectionIds, cancellationToken);
}
