using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

public interface IWorkspaceService
{
    Task<Workspace> OpenAsync(CancellationToken cancellationToken = default);

    Task SaveAsync(Workspace workspace, CancellationToken cancellationToken = default);

    Task<Workspace> RestoreAsync(CancellationToken cancellationToken = default);
}
