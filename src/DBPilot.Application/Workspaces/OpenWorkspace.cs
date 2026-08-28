using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Workspaces;

public sealed record OpenWorkspaceCommand : ICommand<Workspace>;

public sealed class OpenWorkspaceCommandHandler(IWorkspaceService workspaceService)
    : ICommandHandler<OpenWorkspaceCommand, Workspace>
{
    public Task<Workspace> HandleAsync(OpenWorkspaceCommand command, CancellationToken cancellationToken = default) =>
        workspaceService.OpenAsync(cancellationToken);
}
