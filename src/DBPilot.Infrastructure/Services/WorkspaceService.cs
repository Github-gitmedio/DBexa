using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Repositories;

namespace DBPilot.Infrastructure.Services;

public class WorkspaceService(IRepository<Workspace> repository) : IWorkspaceService
{
    public async Task<Workspace> OpenAsync(CancellationToken cancellationToken = default)
    {
        var existing = (await repository.GetAllAsync(cancellationToken)).FirstOrDefault();
        if (existing is not null) return existing;

        var workspace = new Workspace();
        await repository.AddAsync(workspace, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return workspace;
    }

    public async Task SaveAsync(Workspace workspace, CancellationToken cancellationToken = default)
    {
        workspace.LastModified = DateTime.UtcNow;

        if (await repository.GetByIdAsync(workspace.Id, cancellationToken) is null)
            await repository.AddAsync(workspace, cancellationToken);
        else
            repository.Update(workspace);

        await repository.SaveChangesAsync(cancellationToken);
    }

    public Task<Workspace> RestoreAsync(CancellationToken cancellationToken = default) =>
        OpenAsync(cancellationToken);
}
