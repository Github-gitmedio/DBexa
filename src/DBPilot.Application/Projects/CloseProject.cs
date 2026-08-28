using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Projects;

public sealed record CloseProjectCommand(Guid ProjectId) : ICommand;

public sealed class CloseProjectCommandHandler(IProjectService projectService)
    : ICommandHandler<CloseProjectCommand>
{
    public Task HandleAsync(CloseProjectCommand command, CancellationToken cancellationToken = default) =>
        projectService.CloseAsync(command.ProjectId, cancellationToken);
}
