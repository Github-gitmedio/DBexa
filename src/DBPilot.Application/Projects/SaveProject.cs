using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Projects;

public sealed record SaveProjectCommand(Project Project) : ICommand;

public sealed class SaveProjectCommandHandler(IProjectService projectService)
    : ICommandHandler<SaveProjectCommand>
{
    public Task HandleAsync(SaveProjectCommand command, CancellationToken cancellationToken = default) =>
        projectService.SaveAsync(command.Project, cancellationToken);
}
