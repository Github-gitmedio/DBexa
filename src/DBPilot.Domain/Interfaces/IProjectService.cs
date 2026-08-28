using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

public interface IProjectService
{
    Task<Project> CreateAsync(string name, string filePath, CancellationToken cancellationToken = default);

    Task<Project> OpenAsync(string filePath, CancellationToken cancellationToken = default);

    Task SaveAsync(Project project, CancellationToken cancellationToken = default);

    Task CloseAsync(Guid projectId, CancellationToken cancellationToken = default);

    Task<IEnumerable<string>> GetRecentProjectsAsync(CancellationToken cancellationToken = default);
}
