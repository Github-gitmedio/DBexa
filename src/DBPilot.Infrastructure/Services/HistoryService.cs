using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Repositories;

namespace DBPilot.Infrastructure.Services;

public class HistoryService(IRepository<QueryHistoryEntry> historyRepository, IRepository<FavoriteQuery> favoritesRepository)
    : IHistoryService
{
    public async Task RecordAsync(QueryHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        await historyRepository.AddAsync(entry, cancellationToken);
        await historyRepository.SaveChangesAsync(cancellationToken);
    }

    public async Task<IEnumerable<QueryHistoryEntry>> SearchAsync(string? text = null, Guid? connectionId = null, CancellationToken cancellationToken = default)
    {
        var entries = await historyRepository.GetAllAsync(cancellationToken);

        return entries
            .Where(e => connectionId is null || e.ConnectionId == connectionId)
            .Where(e => string.IsNullOrWhiteSpace(text) || e.SqlText.Contains(text, StringComparison.OrdinalIgnoreCase))
            .OrderByDescending(e => e.ExecutedAt);
    }

    public async Task<FavoriteQuery> MarkAsFavoriteAsync(QueryHistoryEntry entry, string title, CancellationToken cancellationToken = default)
    {
        var favorite = new FavoriteQuery
        {
            Title = title,
            SqlText = entry.SqlText,
            ConnectionId = entry.ConnectionId
        };

        await favoritesRepository.AddAsync(favorite, cancellationToken);
        await favoritesRepository.SaveChangesAsync(cancellationToken);
        return favorite;
    }

    public async Task<IEnumerable<FavoriteQuery>> GetFavoritesAsync(CancellationToken cancellationToken = default) =>
        await favoritesRepository.GetAllAsync(cancellationToken);

    public async Task RemoveHistoryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var entry = await historyRepository.GetByIdAsync(id, cancellationToken);
        if (entry is null) return;
        historyRepository.Remove(entry);
        await historyRepository.SaveChangesAsync(cancellationToken);
    }

    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        // GetAll usa AsNoTracking. Resolver cada Id de nuevo permite que Find devuelva la
        // instancia ya seguida por el DbContext (si existe) y evita conflictos de identidad.
        foreach (var snapshot in await historyRepository.GetAllAsync(cancellationToken))
        {
            var entry = await historyRepository.GetByIdAsync(snapshot.Id, cancellationToken);
            if (entry is not null) historyRepository.Remove(entry);
        }
        await historyRepository.SaveChangesAsync(cancellationToken);
    }

    public async Task RemoveFavoriteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        var favorite = await favoritesRepository.GetByIdAsync(id, cancellationToken);
        if (favorite is null) return;
        favoritesRepository.Remove(favorite);
        await favoritesRepository.SaveChangesAsync(cancellationToken);
    }
}
