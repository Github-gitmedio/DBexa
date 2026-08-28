namespace DBPilot.Domain.Entities;

public class FavoriteQuery
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Title { get; set; } = string.Empty;
    public string SqlText { get; set; } = string.Empty;
    public Guid? ConnectionId { get; set; }
    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;
}
