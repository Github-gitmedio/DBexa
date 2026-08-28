using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Workspaces;

public sealed record RestoreWorkspaceCommand : ICommand<Workspace>;

public sealed class RestoreWorkspaceCommandHandler(IWorkspaceService workspaceService)
    : ICommandHandler<RestoreWorkspaceCommand, Workspace>
{
    public Task<Workspace> HandleAsync(RestoreWorkspaceCommand command, CancellationToken cancellationToken = default) =>
        workspaceService.RestoreAsync(cancellationToken);
}
