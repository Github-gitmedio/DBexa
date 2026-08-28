using DBPilot.Domain.Entities;

namespace DBPilot.Application.Sql;

/// <summary>
/// Port for persisting SQL editor documents to disk. Implemented in Infrastructure.
/// </summary>
public interface IQueryDocumentStore
{
    Task SaveAsync(QueryDocument document, string filePath, CancellationToken cancellationToken = default);

    Task<QueryDocument> LoadAsync(string filePath, CancellationToken cancellationToken = default);
}
