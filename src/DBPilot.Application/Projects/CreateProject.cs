using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Projects;

public sealed record CreateProjectCommand(string Name, string FilePath) : ICommand<Project>;

public sealed class CreateProjectCommandHandler(IProjectService projectService)
    : ICommandHandler<CreateProjectCommand, Project>
{
    public Task<Project> HandleAsync(CreateProjectCommand command, CancellationToken cancellationToken = default) =>
        projectService.CreateAsync(command.Name, command.FilePath, cancellationToken);
}
