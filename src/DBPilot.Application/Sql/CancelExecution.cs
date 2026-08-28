using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Sql;

public sealed record CancelExecutionCommand(Guid ExecutionId) : ICommand;

public sealed class CancelExecutionCommandHandler(IQueryExecutor queryExecutor)
    : ICommandHandler<CancelExecutionCommand>
{
    public Task HandleAsync(CancelExecutionCommand command, CancellationToken cancellationToken = default) =>
        queryExecutor.CancelAsync(command.ExecutionId, cancellationToken);
}
