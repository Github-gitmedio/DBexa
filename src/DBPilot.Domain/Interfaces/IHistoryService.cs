using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

public interface IHistoryService
{
    Task RecordAsync(QueryHistoryEntry entry, CancellationToken cancellationToken = default);

    Task<IEnumerable<QueryHistoryEntry>> SearchAsync(string? text = null, Guid? connectionId = null, CancellationToken cancellationToken = default);

    Task<FavoriteQuery> MarkAsFavoriteAsync(QueryHistoryEntry entry, string title, CancellationToken cancellationToken = default);

    Task<IEnumerable<FavoriteQuery>> GetFavoritesAsync(CancellationToken cancellationToken = default);

    Task RemoveHistoryAsync(Guid id, CancellationToken cancellationToken = default);

    Task ClearHistoryAsync(CancellationToken cancellationToken = default);

    Task RemoveFavoriteAsync(Guid id, CancellationToken cancellationToken = default);
}
