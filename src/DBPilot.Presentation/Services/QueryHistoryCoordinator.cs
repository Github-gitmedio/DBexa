using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Presentation.Services;

/// <summary>
/// Puente singleton de presentación hacia el servicio scoped de historial. Cada operación
/// usa su propio scope para que una ejecución en segundo plano nunca reutilice un DbContext.
/// </summary>
public sealed class QueryHistoryCoordinator(IServiceScopeFactory scopeFactory)
{
    public event EventHandler? Changed;

    public async Task RecordAsync(QueryHistoryEntry entry, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IHistoryService>().RecordAsync(entry, cancellationToken);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task<IReadOnlyList<QueryHistoryEntry>> SearchAsync(
        string? text = null, Guid? connectionId = null, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IHistoryService>()
                .SearchAsync(text, connectionId, cancellationToken)).ToList();
    }

    public async Task<IReadOnlyList<FavoriteQuery>> GetFavoritesAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        return (await scope.ServiceProvider.GetRequiredService<IHistoryService>()
                .GetFavoritesAsync(cancellationToken)).OrderByDescending(item => item.CreatedDate).ToList();
    }

    public async Task MarkFavoriteAsync(QueryHistoryEntry entry, string title, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IHistoryService>()
            .MarkAsFavoriteAsync(entry, title, cancellationToken);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveHistoryAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IHistoryService>().RemoveHistoryAsync(id, cancellationToken);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task ClearHistoryAsync(CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IHistoryService>().ClearHistoryAsync(cancellationToken);
        Changed?.Invoke(this, EventArgs.Empty);
    }

    public async Task RemoveFavoriteAsync(Guid id, CancellationToken cancellationToken = default)
    {
        using var scope = scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<IHistoryService>().RemoveFavoriteAsync(id, cancellationToken);
        Changed?.Invoke(this, EventArgs.Empty);
    }
}
