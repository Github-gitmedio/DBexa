using System.Text.Json;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Repositories;

namespace DBPilot.Infrastructure.Services;

public class ProjectService(IRepository<Project> repository) : IProjectService
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public async Task<Project> CreateAsync(string name, string filePath, CancellationToken cancellationToken = default)
    {
        var project = new Project { Name = name, FilePath = filePath };
        await repository.AddAsync(project, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return project;
    }

    public async Task<Project> OpenAsync(string filePath, CancellationToken cancellationToken = default)
    {
        if (!File.Exists(filePath))
            throw new FileNotFoundException("Project file not found.", filePath);

        var json = await File.ReadAllTextAsync(filePath, cancellationToken);
        return JsonSerializer.Deserialize<Project>(json, JsonOptions)
            ?? throw new InvalidOperationException("Project file is invalid or corrupted.");
    }

    public async Task SaveAsync(Project project, CancellationToken cancellationToken = default)
    {
        project.ModifiedDate = DateTime.UtcNow;
        var json = JsonSerializer.Serialize(project, JsonOptions);
        await File.WriteAllTextAsync(project.FilePath, json, cancellationToken);

        if (await repository.GetByIdAsync(project.Id, cancellationToken) is null)
            await repository.AddAsync(project, cancellationToken);
        else
            repository.Update(project);

        await repository.SaveChangesAsync(cancellationToken);
    }

    public Task CloseAsync(Guid projectId, CancellationToken cancellationToken = default) =>
        Task.CompletedTask;

    public async Task<IEnumerable<string>> GetRecentProjectsAsync(CancellationToken cancellationToken = default)
    {
        var projects = await repository.GetAllAsync(cancellationToken);
        return projects.OrderByDescending(p => p.ModifiedDate).Select(p => p.FilePath);
    }
}
