using System.Collections.ObjectModel;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Services;

namespace DBPilot.Presentation.ViewModels;

public partial class QueryHistoryViewModel : ObservableObject, IDisposable
{
    private const string AllConnections = "Todas las conexiones";
    private readonly QueryHistoryCoordinator _coordinator;
    private readonly Action<string, Guid?, bool> _openSql;
    private readonly SynchronizationContext? _uiContext;
    private CancellationTokenSource? _refreshCancellation;
    private long _refreshVersion;
    private bool _isApplyingSnapshot;
    private bool _disposed;

    public QueryHistoryViewModel(QueryHistoryCoordinator coordinator, Action<string, Guid?, bool> openSql)
    {
        _coordinator = coordinator;
        _openSql = openSql;
        _uiContext = SynchronizationContext.Current;
        ConnectionNames.Add(AllConnections);
        _selectedConnectionName = AllConnections;
        coordinator.Changed += OnHistoryChanged;
        _ = RequestRefreshAsync(TimeSpan.Zero);
    }

    public ObservableCollection<QueryHistoryEntry> History { get; } = [];
    public ObservableCollection<FavoriteQuery> Favorites { get; } = [];
    public ObservableCollection<string> ConnectionNames { get; } = [];

    [ObservableProperty] private string _searchText = string.Empty;
    [ObservableProperty] private string _selectedConnectionName;
    [ObservableProperty] private QueryHistoryEntry? _selectedHistory;
    [ObservableProperty] private FavoriteQuery? _selectedFavorite;
    [ObservableProperty] private bool _isBusy;
    [ObservableProperty] private string? _statusText;

    partial void OnSearchTextChanged(string value)
    {
        if (!_isApplyingSnapshot) ScheduleRefresh();
    }

    partial void OnSelectedConnectionNameChanged(string value)
    {
        if (!_isApplyingSnapshot) ScheduleRefresh();
    }

    private void ScheduleRefresh() =>
        _ = RequestRefreshAsync(TimeSpan.FromMilliseconds(250));

    [RelayCommand]
    private Task RefreshAsync(CancellationToken cancellationToken = default) =>
        RequestRefreshAsync(TimeSpan.Zero, cancellationToken);

    private async Task RequestRefreshAsync(TimeSpan delay, CancellationToken cancellationToken = default)
    {
        if (_disposed) return;
        var version = Interlocked.Increment(ref _refreshVersion);
        var current = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        var previous = Interlocked.Exchange(ref _refreshCancellation, current);
        previous?.Cancel();
        using var busyDelay = CancellationTokenSource.CreateLinkedTokenSource(current.Token);
        var busyTask = ShowBusyAfterDelayAsync(version, busyDelay.Token);
        try
        {
            if (delay > TimeSpan.Zero)
                await Task.Delay(delay, current.Token);

            var historyTask = _coordinator.SearchAsync(SearchText, cancellationToken: current.Token);
            var favoritesTask = _coordinator.GetFavoritesAsync(current.Token);
            await Task.WhenAll(historyTask, favoritesTask);
            current.Token.ThrowIfCancellationRequested();
            if (version != Volatile.Read(ref _refreshVersion)) return;

            var history = await historyTask;
            var favorites = await favoritesTask;
            var selectedConnection = string.IsNullOrWhiteSpace(SelectedConnectionName)
                ? AllConnections
                : SelectedConnectionName;
            if (!string.Equals(selectedConnection, AllConnections, StringComparison.OrdinalIgnoreCase))
                history = history.Where(item => string.Equals(item.ConnectionName, selectedConnection,
                    StringComparison.OrdinalIgnoreCase)).ToList();

            var filteredFavorites = favorites.Where(item => string.IsNullOrWhiteSpace(SearchText) ||
                    item.Title.Contains(SearchText, StringComparison.OrdinalIgnoreCase) ||
                    item.SqlText.Contains(SearchText, StringComparison.OrdinalIgnoreCase))
                .ToList();

            var connectionNames = history.Select(item => item.ConnectionName)
                .Where(name => !string.IsNullOrWhiteSpace(name))
                .Concat(ConnectionNames.Where(name => name != AllConnections))
                .Distinct(StringComparer.OrdinalIgnoreCase).OrderBy(name => name).ToList();

            _isApplyingSnapshot = true;
            try
            {
                SynchronizeCollection(History, history, item => item.Id);
                SynchronizeCollection(Favorites, filteredFavorites, item => item.Id);
                SynchronizeCollection(ConnectionNames, [AllConnections, .. connectionNames],
                    item => item, StringComparer.OrdinalIgnoreCase);
                if (!ConnectionNames.Contains(selectedConnection, StringComparer.OrdinalIgnoreCase))
                    SelectedConnectionName = AllConnections;
                else if (!string.Equals(SelectedConnectionName, selectedConnection, StringComparison.OrdinalIgnoreCase))
                    SelectedConnectionName = selectedConnection;
            }
            finally
            {
                _isApplyingSnapshot = false;
            }
            StatusText = $"{History.Count} ejecución(es) · {Favorites.Count} favorito(s)";
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref _refreshVersion))
                StatusText = $"No se pudo cargar el historial: {ex.Message}";
        }
        finally
        {
            busyDelay.Cancel();
            try { await busyTask; }
            catch (OperationCanceledException) { }
            if (version == Volatile.Read(ref _refreshVersion)) IsBusy = false;
            Interlocked.CompareExchange(ref _refreshCancellation, null, current);
            current.Dispose();
        }
    }

    private async Task ShowBusyAfterDelayAsync(long version, CancellationToken cancellationToken)
    {
        await Task.Delay(150, cancellationToken);
        if (version == Volatile.Read(ref _refreshVersion) && !cancellationToken.IsCancellationRequested)
            IsBusy = true;
    }

    private static void SynchronizeCollection<T, TKey>(
        ObservableCollection<T> target,
        IReadOnlyList<T> source,
        Func<T, TKey> keySelector,
        IEqualityComparer<TKey>? comparer = null)
        where TKey : notnull
    {
        comparer ??= EqualityComparer<TKey>.Default;
        var desiredKeys = source.Select(keySelector).ToHashSet(comparer);
        for (var index = target.Count - 1; index >= 0; index--)
            if (!desiredKeys.Contains(keySelector(target[index])))
                target.RemoveAt(index);

        for (var desiredIndex = 0; desiredIndex < source.Count; desiredIndex++)
        {
            var desiredKey = keySelector(source[desiredIndex]);
            if (desiredIndex < target.Count && comparer.Equals(keySelector(target[desiredIndex]), desiredKey))
                continue;

            var existingIndex = -1;
            for (var index = desiredIndex + 1; index < target.Count; index++)
            {
                if (!comparer.Equals(keySelector(target[index]), desiredKey)) continue;
                existingIndex = index;
                break;
            }

            if (existingIndex >= 0)
                target.Move(existingIndex, desiredIndex);
            else
                target.Insert(desiredIndex, source[desiredIndex]);
        }

        while (target.Count > source.Count)
            target.RemoveAt(target.Count - 1);
    }

    [RelayCommand]
    private void OpenHistory(QueryHistoryEntry? entry)
    {
        if (entry is not null) _openSql(entry.SqlText, entry.ConnectionId, false);
    }

    [RelayCommand]
    private void ReexecuteHistory(QueryHistoryEntry? entry)
    {
        if (entry is not null) _openSql(entry.SqlText, entry.ConnectionId, true);
    }

    [RelayCommand]
    private void OpenFavorite(FavoriteQuery? favorite)
    {
        if (favorite is not null) _openSql(favorite.SqlText, favorite.ConnectionId, false);
    }

    [RelayCommand]
    private void ReexecuteFavorite(FavoriteQuery? favorite)
    {
        if (favorite is not null) _openSql(favorite.SqlText, favorite.ConnectionId, true);
    }

    [RelayCommand]
    private async Task AddFavoriteAsync(QueryHistoryEntry? entry)
    {
        if (entry is null) return;
        var title = entry.SqlText.ReplaceLineEndings(" ").Trim();
        if (title.Length > 60) title = title[..57] + "...";
        await _coordinator.MarkFavoriteAsync(entry, string.IsNullOrWhiteSpace(title) ? "Consulta favorita" : title);
    }

    [RelayCommand]
    private async Task DeleteHistoryAsync(QueryHistoryEntry? entry)
    {
        if (entry is not null) await _coordinator.RemoveHistoryAsync(entry.Id);
    }

    [RelayCommand]
    private async Task DeleteFavoriteAsync(FavoriteQuery? favorite)
    {
        if (favorite is not null) await _coordinator.RemoveFavoriteAsync(favorite.Id);
    }

    [RelayCommand]
    private async Task ClearHistoryAsync()
    {
        if (History.Count == 0) return;
        var answer = AppDialog.Show("¿Desea eliminar todo el historial de ejecución? Los favoritos se conservarán.",
            "Limpiar historial", AppDialogButtons.YesNo, AppDialogKind.Warning);
        if (answer == AppDialogResult.Yes) await _coordinator.ClearHistoryAsync();
    }

    private void OnHistoryChanged(object? sender, EventArgs e)
    {
        if (_uiContext is not null && !ReferenceEquals(SynchronizationContext.Current, _uiContext))
        {
            _uiContext.Post(_ => _ = RequestRefreshAsync(TimeSpan.Zero), null);
            return;
        }
        _ = RequestRefreshAsync(TimeSpan.Zero);
    }

    public void Dispose()
    {
        _disposed = true;
        Interlocked.Increment(ref _refreshVersion);
        _refreshCancellation?.Cancel();
        _coordinator.Changed -= OnHistoryChanged;
    }
}
