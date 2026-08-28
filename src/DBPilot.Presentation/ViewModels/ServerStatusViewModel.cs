using System.Collections.ObjectModel;
using System.ComponentModel;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Services;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Monitor operativo de PostgreSQL. Reutiliza los comandos de administración del
/// explorador para no abrir conexiones ni consultas paralelas innecesarias.
/// </summary>
public partial class ServerStatusViewModel : ObservableObject, IDocumentTabViewModel, IDatabaseContextDocument, IDisposable
{
    private readonly ICommandBus _commandBus;
    private CancellationTokenSource? _loadCancellation;

    public ServerStatusViewModel(ICommandBus commandBus, DatabaseServer server, string database)
    {
        _commandBus = commandBus;
        Server = server;
        Database = database;
        Title = $"{database} (Estado del servidor)";
        SessionsView = CollectionViewSource.GetDefaultView(Sessions);
        SessionsView.Filter = item => item is DatabaseSessionInfo session &&
            (string.IsNullOrWhiteSpace(UserFilterText) || session.User.Contains(UserFilterText, StringComparison.OrdinalIgnoreCase));
    }

    public string Title { get; }
    public DatabaseServer Server { get; }
    public string Database { get; }
    public DatabaseConnection ContextConnection => Server.Connection;
    public string ContextDatabase => Database;
    public string? ContextObject => null;

    public ObservableCollection<DatabaseSessionInfo> Sessions { get; } = [];
    public ICollectionView SessionsView { get; }
    public ObservableCollection<DatabaseLockInfo> Locks { get; } = [];

    [ObservableProperty] private DatabaseSessionInfo? _selectedSession;
    [ObservableProperty] private DatabaseStatisticsInfo? _statistics;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _statusText = "Listo para consultar el estado del servidor.";
    [ObservableProperty] private string? _errorMessage;
    [ObservableProperty] private string _userFilterText = string.Empty;

    public string ServerCaption => $"{Server.Connection.Name} · {Database}";
    public string ActiveConnectionsText => Statistics is null ? "—" : Statistics.ActiveConnections.ToString();
    public string DatabaseSizeText => Statistics is null ? "—" : FormatSize(Statistics.SizeBytes);
    public string CacheHitText => Statistics is null || Statistics.BlocksHit + Statistics.BlocksRead == 0
        ? "—"
        : $"{(100d * Statistics.BlocksHit / (Statistics.BlocksHit + Statistics.BlocksRead)):0.0}%";
    public string TransactionsText => Statistics is null ? "—" : Statistics.TransactionsCommitted.ToString();
    public string SelectedSessionDetails => SelectedSession is null
        ? "Seleccione una sesión para ver su consulta, origen y eventos de espera."
        : $"PID {SelectedSession.ProcessId} · {SelectedSession.Database} · {SelectedSession.User} · " +
          $"{SelectedSession.State}" +
          $"{(string.IsNullOrWhiteSpace(SelectedSession.ClientAddress) ? string.Empty : $" · {SelectedSession.ClientAddress}")}" +
          $"{(string.IsNullOrWhiteSpace(SelectedSession.WaitEvent) ? string.Empty : $" · Espera: {SelectedSession.WaitEventType}/{SelectedSession.WaitEvent}")}";

    partial void OnUserFilterTextChanged(string value) => SessionsView.Refresh();

    partial void OnStatisticsChanged(DatabaseStatisticsInfo? value)
    {
        OnPropertyChanged(nameof(ActiveConnectionsText));
        OnPropertyChanged(nameof(DatabaseSizeText));
        OnPropertyChanged(nameof(CacheHitText));
        OnPropertyChanged(nameof(TransactionsText));
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var cancellationToken = _loadCancellation.Token;

        IsLoading = true;
        ErrorMessage = null;
        StatusText = "Leyendo sesiones, bloqueos y estadísticas de PostgreSQL…";
        try
        {
            var sessionsTask = _commandBus.SendAsync(new LoadSessionsCommand(Server.Connection, Database), cancellationToken);
            var locksTask = _commandBus.SendAsync(new LoadLocksCommand(Server.Connection, Database), cancellationToken);
            var statisticsTask = _commandBus.SendAsync(new LoadDatabaseStatisticsCommand(Server.Connection, Database), cancellationToken);
            await Task.WhenAll(sessionsTask, locksTask, statisticsTask);

            Replace(Sessions, await sessionsTask);
            Replace(Locks, await locksTask);
            Statistics = await statisticsTask;
            StatusText = $"Actualizado: {Sessions.Count} sesión(es) · {Locks.Count} bloqueo(s).";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusText = "Actualización cancelada.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusText = "No se pudo consultar el estado del servidor.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanControlSelectedSession))]
    private async Task CancelSelectedSessionAsync() => await ControlSelectedSessionAsync(terminate: false);

    [RelayCommand(CanExecute = nameof(CanControlSelectedSession))]
    private async Task TerminateSelectedSessionAsync() => await ControlSelectedSessionAsync(terminate: true);

    private bool CanControlSelectedSession() => SelectedSession is not null && SelectedSession.ProcessId > 0;

    partial void OnSelectedSessionChanged(DatabaseSessionInfo? value)
    {
        OnPropertyChanged(nameof(SelectedSessionDetails));
        CancelSelectedSessionCommand.NotifyCanExecuteChanged();
        TerminateSelectedSessionCommand.NotifyCanExecuteChanged();
    }

    private async Task ControlSelectedSessionAsync(bool terminate)
    {
        if (SelectedSession is null) return;

        var action = terminate ? "terminar" : "cancelar";
        if (AppDialog.Show($"¿Desea {action} la sesión PID {SelectedSession.ProcessId}?", "Estado del servidor",
                AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes)
            return;

        try
        {
            var success = await _commandBus.SendAsync(new ControlSessionCommand(
                Server.Connection, Database, SelectedSession.ProcessId, terminate));
            StatusText = success
                ? $"La sesión PID {SelectedSession.ProcessId} fue {(terminate ? "terminada" : "cancelada")}."
                : $"PostgreSQL no pudo {action} la sesión PID {SelectedSession.ProcessId}.";
            await RefreshAsync();
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusText = $"No se pudo {action} la sesión.";
        }
    }

    [RelayCommand]
    private void CancelLoad() => _loadCancellation?.Cancel();

    public void Dispose()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
    }

    private static void Replace<T>(ObservableCollection<T> target, IEnumerable<T> source)
    {
        target.Clear();
        foreach (var item in source) target.Add(item);
    }

    private static string FormatSize(long bytes)
    {
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        double value = bytes;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }
}

public delegate ServerStatusViewModel ServerStatusViewModelFactory(DatabaseServer server, string database);
