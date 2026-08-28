namespace DBPilot.Domain.Entities;

/// <summary>
/// Represents a single SQL editor tab/document.
/// </summary>
public class QueryDocument
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public string SqlText { get; set; } = string.Empty;
    /// <summary>Ruta del script cuando el documento está asociado a un archivo.</summary>
    public string? FilePath { get; set; }
    public bool IsDirty { get; set; }
    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;
    public DateTime ModifiedDate { get; set; } = DateTime.UtcNow;
    public DatabaseConnection? Connection { get; set; }

    /// <summary>
    /// Database this script was generated for, if not connection.Database (e.g. opened from
    /// a table editor/data editor browsing a non-default database) - threaded through to
    /// ExecuteQueryCommand so execution targets the right per-database session.
    /// </summary>
    public string? Database { get; set; }
}
