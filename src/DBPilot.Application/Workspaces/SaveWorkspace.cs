using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Workspaces;

public sealed record SaveWorkspaceCommand(Workspace Workspace) : ICommand;

public sealed class SaveWorkspaceCommandHandler(IWorkspaceService workspaceService)
    : ICommandHandler<SaveWorkspaceCommand>
{
    public Task HandleAsync(SaveWorkspaceCommand command, CancellationToken cancellationToken = default) =>
        workspaceService.SaveAsync(command.Workspace, cancellationToken);
}
