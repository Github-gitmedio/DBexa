using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Projects;

public sealed record OpenProjectCommand(string FilePath) : ICommand<Project>;

public sealed class OpenProjectCommandHandler(IProjectService projectService)
    : ICommandHandler<OpenProjectCommand, Project>
{
    public Task<Project> HandleAsync(OpenProjectCommand command, CancellationToken cancellationToken = default) =>
        projectService.OpenAsync(command.FilePath, cancellationToken);
}
