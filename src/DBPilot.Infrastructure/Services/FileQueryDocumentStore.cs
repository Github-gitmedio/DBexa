using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;

namespace DBPilot.Infrastructure.Services;

public class FileQueryDocumentStore : IQueryDocumentStore
{
    public async Task SaveAsync(QueryDocument document, string filePath, CancellationToken cancellationToken = default)
    {
        await File.WriteAllTextAsync(filePath, document.SqlText, cancellationToken);
        document.FilePath = Path.GetFullPath(filePath);
        document.Title = Path.GetFileName(filePath);
        document.IsDirty = false;
        document.ModifiedDate = DateTime.UtcNow;
    }

    public async Task<QueryDocument> LoadAsync(string filePath, CancellationToken cancellationToken = default)
    {
        var sqlText = await File.ReadAllTextAsync(filePath, cancellationToken);

        return new QueryDocument
        {
            Title = Path.GetFileName(filePath),
            SqlText = sqlText,
            FilePath = Path.GetFullPath(filePath),
            IsDirty = false
        };
    }
}
