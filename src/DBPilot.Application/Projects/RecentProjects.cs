using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Projects;

public sealed record RecentProjectsCommand : ICommand<IEnumerable<string>>;

public sealed class RecentProjectsCommandHandler(IProjectService projectService)
    : ICommandHandler<RecentProjectsCommand, IEnumerable<string>>
{
    public Task<IEnumerable<string>> HandleAsync(RecentProjectsCommand command, CancellationToken cancellationToken = default) =>
        projectService.GetRecentProjectsAsync(cancellationToken);
}
