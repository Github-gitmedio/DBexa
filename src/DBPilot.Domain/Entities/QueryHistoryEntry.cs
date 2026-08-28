namespace DBPilot.Domain.Entities;

/// <summary>
/// One row of automatically recorded SQL execution history.
/// </summary>
public class QueryHistoryEntry
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public DateTime ExecutedAt { get; set; } = DateTime.UtcNow;
    public Guid? ConnectionId { get; set; }
    public string ConnectionName { get; set; } = string.Empty;
    public string SqlText { get; set; } = string.Empty;
    public TimeSpan Duration { get; set; }
    public string? UserName { get; set; }
    public bool Succeeded { get; set; }
    public string? ErrorMessage { get; set; }
}
