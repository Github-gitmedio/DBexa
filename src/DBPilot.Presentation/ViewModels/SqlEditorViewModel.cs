using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Exceptions;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Filtering;
using DBPilot.Presentation.Sql.Semantics;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.Views;
using DBPilot.Shared.Messaging;
using System.Windows.Threading;

namespace DBPilot.Presentation.ViewModels;

public partial class SqlEditorViewModel : ObservableObject, IDocumentTabViewModel, IDatabaseContextDocument, IDisposable
{
    private readonly ICommandBus _commandBus;
    private readonly Func<ObjectExplorerViewModel>? _objectExplorer;
    private readonly ConcurrentDictionary<string, DatabaseTable> _tableDetailCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, DatabaseTable> _semanticDetailCache = new(StringComparer.OrdinalIgnoreCase);
    private readonly ConcurrentDictionary<string, Lazy<Task<DatabaseTable?>>> _semanticDetailLoads = new(StringComparer.OrdinalIgnoreCase);
    private bool _isSynchronizingContextSelectors;
    private readonly SqlParameterSetService _parameterSets;
    private readonly IQueryPerformanceService? _performanceService;
    private readonly IPostgreSqlEngineeringService? _engineeringService;
    private readonly SqlGlobalReferenceService? _globalReferences;
    private readonly SqlScriptWorkspaceService? _workspaceService;
    private readonly SqlOpenDocumentRegistry? _openDocuments;
    private IReadOnlyList<SqlQueryParameter> _lastQueryParameters = [];
    private CancellationTokenSource? _executionCancellation;
    private readonly ConcurrentDictionary<Guid, CancellationTokenSource> _queryExecutionCancellations = new();
    private readonly object _queryExecutionGate = new();
    private Guid _queryExecutionBatchId;
    private int _queryExecutionBatchOrdinal;
    private int _activeQueryExecutionCount;
    private string? _lastPageableSql;
    private string? _lastPageableBaseSql;
    private string? _resultFilterSql;
    private int _lastResultPageSize;
    private string? _simpleTablePageBaseSql;
    private string? _simpleTableQualifiedName;
    private DatabaseTable? _simpleTableDefinition;
    private IReadOnlyList<string> _simpleTablePageKeys = [];
    private IReadOnlyList<string> _resultEditKeyColumns = [];
    private IReadOnlyDictionary<string, string> _resultToSourceColumns =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<long, IReadOnlyList<object?>> _pageStartCursors = [];
    private IReadOnlyList<object?>? _currentFirstPageCursor;
    private IReadOnlyList<object?>? _currentLastPageCursor;
    private long _loadedResultPageIndex = -1;
    private long? _pageTotalRowsEstimate;
    private bool _pageTotalRowsEstimated;
    private readonly DispatcherTimer _executionTimer;
    private long _executionStartedTimestamp;
    private long _lastLiveStatisticsTimestamp;
    private int _liveStatisticsRequestRunning;
    private bool _disposed;

    public SqlEditorViewModel(ICommandBus commandBus, QueryDocument? document = null)
        : this(commandBus, objectExplorer: null, document, editorSettings: null, parameterSets: null,
            performanceService: null, engineeringService: null, globalReferences: null, workspaceService: null,
            openDocuments: null)
    {
    }

    public SqlEditorViewModel(ICommandBus commandBus, Func<ObjectExplorerViewModel>? objectExplorer,
        QueryDocument? document = null, EditorSettingsService? editorSettings = null,
        SqlParameterSetService? parameterSets = null, IQueryPerformanceService? performanceService = null,
        IPostgreSqlEngineeringService? engineeringService = null,
        SqlGlobalReferenceService? globalReferences = null,
        SqlScriptWorkspaceService? workspaceService = null,
        SqlOpenDocumentRegistry? openDocuments = null)
    {
        _commandBus = commandBus;
        // Accesor diferido al ObjectExplorerViewModel compartido (la instancia que retiene
        // MainViewModel). Se resuelve bajo demanda, nunca durante la construcción, para evitar
        // la dependencia circular MainViewModel → editor → MainViewModel en el arranque.
        _objectExplorer = objectExplorer;
        _parameterSets = parameterSets ?? new SqlParameterSetService();
        _performanceService = performanceService;
        _engineeringService = engineeringService;
        _globalReferences = globalReferences;
        _workspaceService = workspaceService;
        _openDocuments = openDocuments;
        Document = document ?? new QueryDocument { Title = "SQLQuery1.sql" };
        _sqlText = Document.SqlText;
        _title = Document.Title;
        _isDirty = Document.IsDirty;
        _openDocuments?.Register(Document.Id,
            () => new SqlWorkspaceDocument(Document.Id, Title, Document.FilePath, SqlText),
            value => SqlText = value);
        _executionTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(200)
        };
        _executionTimer.Tick += (_, _) =>
        {
            UpdateExecutionElapsed();
            SqlQueryExecutionProgressViewModel[] executions;
            lock (_queryExecutionGate) executions = ActiveQueryExecutions.ToArray();
            foreach (var execution in executions)
                execution.UpdateElapsed();
            TryRefreshLiveStatistics();
        };
        if (editorSettings is not null)
        {
            _maxResultRows = editorSettings.Current.ResultPageSize;
            editorSettings.RegisterWeak(this,
                static (viewModel, preferences) => viewModel.MaxResultRows = preferences.ResultPageSize);
        }
    }

    public QueryDocument Document { get; }

    public DatabaseConnection? ContextConnection => Document.Connection;
    public string? ContextDatabase => Document.Database;
    public string? ContextObject => null;

    [ObservableProperty]
    private string _title;

    [ObservableProperty]
    private string _sqlText;

    [ObservableProperty]
    private bool _isDirty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExecuteCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExplainEstimateCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExplainAnalyzeCommand))]
    [NotifyCanExecuteChangedFor(nameof(ValidateAgainstServerCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelExecutionCommand))]
    [NotifyCanExecuteChangedFor(nameof(BeginTransactionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CommitTransactionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RollbackTransactionCommand))]
    [NotifyPropertyChangedFor(nameof(IsNonExplainExecuting))]
    private bool _isExecuting;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(IsNonExplainExecuting))]
    [NotifyCanExecuteChangedFor(nameof(ExecuteCommand))]
    private bool _isExplainExecuting;

    [ObservableProperty]
    private string _executionStatusText = "Listo";

    [ObservableProperty]
    private string _executionElapsedText = "00:00.0";

    public string ExecutionProgressText => $"{ExecutionStatusText} · {ExecutionElapsedText}";

    [ObservableProperty]
    private string _liveExecutionDetailText = "Sesión dedicada lista";

    [ObservableProperty]
    private double _liveExecutionProgress;

    [ObservableProperty]
    private bool _hasLiveExecutionProgress;

    /// <summary>
    /// Mantiene el indicador global para las consultas ordinarias. EXPLAIN dispone de un
    /// indicador contextual dentro de su propia pestaña, donde también puede cancelarse.
    /// </summary>
    public bool IsNonExplainExecuting => IsExecuting && !IsExplainExecuting;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(BeginTransactionCommand))]
    [NotifyCanExecuteChangedFor(nameof(CommitTransactionCommand))]
    [NotifyCanExecuteChangedFor(nameof(RollbackTransactionCommand))]
    [NotifyCanExecuteChangedFor(nameof(ExecuteCommand))]
    private bool _isTransactionActive;

    [ObservableProperty]
    private string _selectedSqlText = string.Empty;

    [ObservableProperty]
    private int _selectedSqlStartOffset;

    /// <summary>
    /// Consultas ordinarias activas en esta consola. Cada elemento usa una sesión PostgreSQL
    /// independiente, su propio token de cancelación y su propio cronómetro.
    /// </summary>
    public ObservableCollection<SqlQueryExecutionProgressViewModel> ActiveQueryExecutions { get; } = [];

    public int ActiveQueryExecutionCount => Volatile.Read(ref _activeQueryExecutionCount);

    // Las opciones son propias de cada pestaña: una consulta de diagnóstico puede requerir
    // READ ONLY y un timeout corto, mientras que un script de mantenimiento no.
    [ObservableProperty]
    private bool _preferSelectedText = true;

    [ObservableProperty]
    private bool _includeBuffersInExplain = true;

    [ObservableProperty]
    private bool _includeVerboseInExplain = true;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExecuteCommand))]
    private bool _startTransactionForExecution;

    [ObservableProperty]
    private bool _commitTransactionOnSuccess = true;

    [ObservableProperty]
    private bool _rollbackTransactionOnError = true;

    [ObservableProperty]
    private bool _readOnlyTransaction;

    [ObservableProperty]
    private string _transactionIsolationLevel = "READ COMMITTED";

    [ObservableProperty]
    private int _statementTimeoutSeconds;

    // Las herramientas profesionales no materializan millones de filas en la grilla. El límite
    // se aplica en PostgreSQL y puede configurarse por pestaña (0 permite ejecución sin límite).
    [ObservableProperty]
    private int _maxResultRows = 1000;

    public IReadOnlyList<string> TransactionIsolationLevels { get; } =
        ["READ COMMITTED", "REPEATABLE READ", "SERIALIZABLE", "READ UNCOMMITTED"];

    private SqlSchemaCatalog? _catalog;

    /// <summary>
    /// Catálogo semántico de la conexión y base activa. Se actualiza de forma atómica
    /// al terminar la carga para que los consumidores del editor nunca trabajen con un
    /// catálogo de la base anterior.
    /// </summary>
    public SqlSchemaCatalog? Catalog
    {
        get => _catalog;
        private set
        {
            if (ReferenceEquals(_catalog, value)) return;
            _catalog = value;
            OnPropertyChanged();
            SemanticContextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    /// <summary>
    /// Ruta de resolución efectiva de PostgreSQL para la base activa. El binder la usa
    /// como punto de partida y todavía respeta un SET search_path escrito en el script.
    /// </summary>
    private IReadOnlyList<string> _semanticSearchPath = ["public"];

    public IReadOnlyList<string> SemanticSearchPath
    {
        get => _semanticSearchPath;
        private set
        {
            if (_semanticSearchPath.SequenceEqual(value, StringComparer.OrdinalIgnoreCase)) return;
            _semanticSearchPath = value;
            OnPropertyChanged();
            SemanticContextChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public ObservableCollection<DatabaseServer> Connections { get; } = [];
    public ObservableCollection<string> Databases { get; } = [];

    [ObservableProperty]
    private DatabaseServer? _selectedConnection;

    [ObservableProperty]
    private string? _selectedDatabase;

    public event EventHandler<QueryResult>? QueryExecuted;

    /// <summary>
    /// Notifica a los editores que el catálogo o el search_path cambió. Esto permite
    /// reconstruir el AST al abrir un script desde el explorador, sin exigir una edición.
    /// </summary>
    public event EventHandler? SemanticContextChanged;

    async partial void OnSelectedConnectionChanged(DatabaseServer? value)
    {
        if (_isSynchronizingContextSelectors)
            return;

        await ApplySelectedConnectionAsync(value, closePreviousSession: true);
    }

    /// <summary>
    /// Carga y selecciona explícitamente los ComboBox del contexto ya incluido en el
    /// documento. Se usa al abrir consultas generadas desde el asistente, antes de
    /// ejecutarlas, para que lo visible y el destino real de PostgreSQL sean idénticos.
    /// </summary>
    public async Task SynchronizeContextSelectorsAsync()
    {
        var connection = Document.Connection;
        if (connection is null)
            return;

        try
        {
            var servers = await _commandBus.SendAsync(new LoadServersCommand());
            Connections.Clear();
            foreach (var server in servers)
                Connections.Add(server);

            var selected = Connections.FirstOrDefault(item => item.Connection.Id == connection.Id);
            if (selected is null)
                return;

            await ApplySelectedConnectionAsync(selected, closePreviousSession: false);
            _isSynchronizingContextSelectors = true;
            try
            {
                SelectedConnection = selected;
            }
            finally
            {
                _isSynchronizingContextSelectors = false;
            }
        }
        catch
        {
            // El documento conserva la conexión/base ya asignadas. Si el explorador no
            // puede refrescar los combos, la ejecución normal seguirá reportando su error.
        }
    }

    private async Task ApplySelectedConnectionAsync(DatabaseServer? value, bool closePreviousSession)
    {
        var previousConnection = Document.Connection;
        if (closePreviousSession && previousConnection is not null &&
            (value is null || previousConnection.Id != value.Connection.Id))
            await CloseDedicatedEditorSessionAsync(previousConnection.Id);

        _tableDetailCache.Clear();
        _semanticDetailCache.Clear();
        _semanticDetailLoads.Clear();
        SemanticSearchPath = ["public"];
        Databases.Clear();
        if (value is null)
        {
            Document.Connection = null;
            Document.Database = null;
            _isSynchronizingContextSelectors = true;
            try
            {
                SelectedDatabase = null;
            }
            finally
            {
                _isSynchronizingContextSelectors = false;
            }
            OnPropertyChanged(nameof(ContextConnection));
            OnPropertyChanged(nameof(ContextDatabase));
            return;
        }

        Document.Connection = value.Connection;
        OnPropertyChanged(nameof(ContextConnection));

        try
        {
            var databases = await _commandBus.SendAsync(new LoadDatabasesCommand(value.Connection));
            foreach (var database in databases)
                Databases.Add(database);

            var preferred = Document.Database ?? value.Connection.Database;
            SelectedDatabase = !string.IsNullOrEmpty(preferred) && Databases.Contains(preferred)
                ? preferred
                : Databases.FirstOrDefault();
        }
        catch
        {
            SelectedDatabase = null;
        }
    }

    async partial void OnSelectedDatabaseChanged(string? value)
    {
        if (_isSynchronizingContextSelectors)
            return;

        var databaseChanged = !string.Equals(Document.Database, value, StringComparison.Ordinal);
        if (databaseChanged && Document.Connection is { } connection)
            await CloseDedicatedEditorSessionAsync(connection.Id);

        _tableDetailCache.Clear();
        _semanticDetailCache.Clear();
        _semanticDetailLoads.Clear();
        SemanticSearchPath = ["public"];
        if (string.IsNullOrEmpty(value))
        {
            Document.Database = null;
            OnPropertyChanged(nameof(ContextDatabase));
            return;
        }

        Document.Database = value;
        OnPropertyChanged(nameof(ContextDatabase));
        _ = LoadIntellisenseCommand.ExecuteAsync(null);
    }

    /// <summary>
    /// Aplica la instantánea de perfiles del Explorador sin cambiar silenciosamente de
    /// servidor. Si el perfil activo fue eliminado, el contexto queda vacío; si aún existe,
    /// se conserva conexión/base y sólo se reemplaza el objeto por su versión actualizada.
    /// </summary>
    public async Task SynchronizeAvailableConnectionsAsync(IReadOnlyList<DatabaseServer> servers)
    {
        var currentConnectionId = Document.Connection?.Id ?? SelectedConnection?.Connection.Id;
        var currentDatabase = Document.Database;
        var selected = currentConnectionId is null
            ? null
            : servers.FirstOrDefault(server => server.Connection.Id == currentConnectionId.Value);

        _isSynchronizingContextSelectors = true;
        try
        {
            Connections.Clear();
            foreach (var server in servers)
                Connections.Add(server);
            SelectedConnection = selected;
        }
        finally
        {
            _isSynchronizingContextSelectors = false;
        }

        if (currentConnectionId is not null && selected is null)
        {
            await ApplySelectedConnectionAsync(null, closePreviousSession: true);
            return;
        }

        if (selected is null)
            return;

        // El perfil pudo editarse conservando su Id. Actualizar el objeto garantiza que
        // futuras operaciones utilicen host, puerto y credenciales actuales.
        Document.Connection = selected.Connection;
        OnPropertyChanged(nameof(ContextConnection));

        if (Databases.Count == 0)
        {
            await ApplySelectedConnectionAsync(selected, closePreviousSession: false);
            return;
        }

        if (!string.IsNullOrWhiteSpace(currentDatabase) && Databases.Contains(currentDatabase))
        {
            _isSynchronizingContextSelectors = true;
            try
            {
                SelectedDatabase = currentDatabase;
                Document.Database = currentDatabase;
            }
            finally
            {
                _isSynchronizingContextSelectors = false;
            }
            OnPropertyChanged(nameof(ContextDatabase));
        }
    }

    private async Task CloseDedicatedEditorSessionAsync(Guid connectionId)
    {
        IsTransactionActive = false;
        try
        {
            await _commandBus.SendAsync(new CloseQuerySessionCommand(connectionId, Document.Id));
        }
        catch
        {
            // Cambiar de contexto no debe impedir que el usuario siga trabajando. El host
            // vuelve a intentar liberar todas las sesiones al cerrar la aplicación.
        }
    }

    [RelayCommand]
    private async Task LoadConnectionsAsync()
    {
        var servers = (await _commandBus.SendAsync(new LoadServersCommand())).ToArray();
        var hadConnection = Document.Connection is not null;
        await SynchronizeAvailableConnectionsAsync(servers);

        if (hadConnection || SelectedConnection is not null || Connections.Count == 0)
            return;

        var first = Connections[0];
        await ApplySelectedConnectionAsync(first, closePreviousSession: false);
        _isSynchronizingContextSelectors = true;
        try
        {
            SelectedConnection = first;
        }
        finally
        {
            _isSynchronizingContextSelectors = false;
        }
    }

    partial void OnSqlTextChanged(string value)
    {
        Document.SqlText = value;
        Document.IsDirty = true;
        Document.ModifiedDate = DateTime.UtcNow;
        IsDirty = true;
    }

    /// <summary>Sincroniza el estado visible después de guardar el documento.</summary>
    public void MarkSaved()
    {
        IsDirty = false;
        Document.IsDirty = false;
        Title = Document.Title;
    }

    private void PublishUserExecution(
        QueryResult result,
        string sourceSql,
        SqlQueryExecutionProgressViewModel? execution = null)
    {
        result.IncludeInHistory = true;
        result.SourceSql = sourceSql;
        result.ConnectionId = Document.Connection?.Id;
        result.EditorSessionId = Document.Id;
        result.DatabaseName = Document.Database;
        if (execution is not null)
            DecorateExecutionResult(result, execution);
        QueryExecuted?.Invoke(this, result);
    }

    [RelayCommand(CanExecute = nameof(CanExecuteQuery), AllowConcurrentExecutions = true)]
    private async Task ExecuteAsync()
    {
        if (Document.Connection is null)
        {
            PublishUserExecution(new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = "No hay una conexión activa. Seleccione un servidor y una base de datos antes de ejecutar."
            }, GetTextToExecute());
            return;
        }

        if (string.IsNullOrWhiteSpace(SqlText))
            return;

        var sourceSql = GetTextToExecute();
        var prepared = await PrepareSqlParametersAsync(sourceSql);
        if (prepared is null) return;
        if (string.IsNullOrWhiteSpace(prepared.Sql))
        {
            PublishUserExecution(new QueryResult
            {
                Status = QueryExecutionStatus.Completed,
                Messages = prepared.ClientMessages.ToList()
            }, sourceSql);
            return;
        }

        var cancellation = new CancellationTokenSource();
        var execution = StartQueryOperation(sourceSql, cancellation);
        var useIsolatedSession = !StartTransactionForExecution && !IsTransactionActive;
        var executionSessionId = useIsolatedSession ? execution.SessionId : Document.Id;
        var completionStatus = "Consulta finalizada";
        try
        {
            SetQueryExecutionStatus(execution, "Validando semántica contra PostgreSQL");
            var semanticSql = MaskParametersForSemanticAnalysis(prepared.Sql, prepared.Parameters);
            var semanticDiagnostics = await AnalyzeBeforeExecutionAsync(semanticSql, cancellation.Token);
            var semanticErrors = semanticDiagnostics
                .Where(diagnostic => diagnostic.Severity == SqlSemanticDiagnosticSeverity.Error)
                .ToList();
            if (semanticErrors.Count > 0)
            {
                completionStatus = "Consulta no ejecutada: errores semánticos";
                PublishUserExecution(new QueryResult
                {
                    Status = QueryExecutionStatus.Failed,
                    ErrorMessage = FormatSemanticDiagnostics(semanticSql, semanticErrors),
                    Messages = semanticDiagnostics
                        .Select(diagnostic => FormatSemanticDiagnostic(semanticSql, diagnostic))
                        .ToList()
                }, sourceSql, execution);
                return;
            }

            if (_engineeringService is not null)
            {
                SetQueryExecutionStatus(execution, "Validando con el parser de PostgreSQL");
                var serverValidation = await _engineeringService.ValidateAsync(Document.Connection,
                    Document.Database, Document.Id, semanticSql, cancellation.Token);
                var serverErrors = serverValidation.Diagnostics
                    .Where(item => item.Severity == EngineeringDiagnosticSeverity.Error).ToArray();
                if (serverErrors.Length > 0)
                {
                    completionStatus = "Consulta no ejecutada: PostgreSQL detectó errores";
                    PublishUserExecution(new QueryResult
                    {
                        Status = QueryExecutionStatus.Failed,
                        ErrorMessage = string.Join(Environment.NewLine, serverErrors.Select(FormatServerDiagnostic)),
                        Messages = serverValidation.Diagnostics.Select(FormatServerDiagnostic).ToList()
                    }, sourceSql, execution);
                    return;
                }
            }

            SetQueryExecutionStatus(execution, "Ejecutando consulta");
            _lastQueryParameters = prepared.Parameters;
            _resultFilterSql = null;
            _lastPageableBaseSql = null;
            var textToExecute = await PreparePageableQueryAsync(prepared.Sql, cancellation.Token);
            var result = await ExecuteConfiguredQueryAsync(textToExecute, prepared.Parameters,
                executionSessionId, cancellation.Token);
            if (result.Status == QueryExecutionStatus.Completed && SupportsAutomaticPerformanceAnalysis(prepared.Sql))
                await EnrichPerformanceAsync(result, prepared.Sql, executionPlanJson: null,
                    executionSessionId, cancellation.Token);
            if (result.Status == QueryExecutionStatus.Completed &&
                result.ColumnNames.Count == 0 &&
                result.ResultSets.All(resultSet => resultSet.ColumnNames.Count == 0) &&
                result.Messages.Count == 0)
            {
                result.Messages.Add("Sentencia ejecutada correctamente por PostgreSQL.");
            }
            result.Messages.InsertRange(0, prepared.ClientMessages);
            foreach (var warning in semanticDiagnostics.Where(diagnostic =>
                         diagnostic.Severity == SqlSemanticDiagnosticSeverity.Warning))
                result.Messages.Add(FormatSemanticDiagnostic(semanticSql, warning));
            if (result.Status == QueryExecutionStatus.Cancelled)
            {
                IsTransactionActive = false;
                completionStatus = "Consulta cancelada";
            }
            else if (result.Status == QueryExecutionStatus.Completed)
            {
                SetResultPagingMetadata(result, offset: 0);
                CapturePageCursors(result, pageIndex: 0);
            }
            else
            {
                completionStatus = "Consulta finalizada con error";
            }
            PublishUserExecution(result, sourceSql, execution);
        }
        catch (OperationCanceledException)
        {
            completionStatus = "Consulta cancelada";
            PublishUserExecution(new QueryResult
            {
                Status = QueryExecutionStatus.Cancelled,
                ErrorMessage = "La ejecución fue cancelada por el usuario."
            }, sourceSql, execution);
        }
        catch (Exception ex)
        {
            completionStatus = "Consulta finalizada con error";
            PublishUserExecution(new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = ex is DatabaseConnectionException ? ex.Message : $"Error al ejecutar la consulta: {ex.Message}"
            }, sourceSql, execution);
        }
        finally
        {
            if (useIsolatedSession && Document.Connection is { } connection)
            {
                try
                {
                    await _commandBus.SendAsync(new CloseQuerySessionCommand(connection.Id, executionSessionId));
                }
                catch
                {
                    // La sesión también se libera al cerrar la aplicación. Un fallo de
                    // limpieza no debe ocultar el resultado devuelto por PostgreSQL.
                }
            }
            FinishQueryOperation(execution, cancellation, completionStatus);
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancelExecution))]
    private async Task CancelExecutionAsync()
    {
        var queryCancellations = _queryExecutionCancellations.Values.ToArray();
        var cancellation = _executionCancellation;
        if (queryCancellations.Length == 0 && cancellation is null)
            return;

        // CancellationTokenSource.Cancel ejecuta callbacks registrados de forma síncrona.
        // Npgsql puede enviar aquí el CancelRequest; se hace en el pool para que el propio clic
        // de Detener nunca congele el Dispatcher.
        await Task.Run(() =>
        {
            foreach (var source in queryCancellations.Append(cancellation).Where(source => source is not null).Distinct())
            {
                try { source!.Cancel(); }
                catch (ObjectDisposedException) { }
            }
        });
    }

    private bool CanExecuteQuery() =>
        !IsExplainExecuting &&
        ((!IsTransactionActive && !StartTransactionForExecution) || !IsExecuting);

    // EXPLAIN, validación explícita y tareas de ingeniería conservan exclusión mutua.
    // Solamente ExecuteQuery admite paralelismo seguro mediante sesiones aisladas.
    private bool CanExecute() => !IsExecuting;

    private bool CanCancelExecution() =>
        IsExecuting && (_executionCancellation is not null || !_queryExecutionCancellations.IsEmpty);

    [RelayCommand(CanExecute = nameof(CanExecute))]
    private Task ExplainEstimateAsync() => ExplainAsync(analyze: false);

    [RelayCommand(CanExecute = nameof(CanExecute))]
    private Task ExplainAnalyzeAsync() => ExplainAsync(analyze: true);

    private async Task ExplainAsync(bool analyze)
    {
        var sourceSql = GetTextToExecute();
        if (Document.Connection is null)
        {
            PublishUserExecution(new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = "No hay una conexión activa para generar el plan."
            }, sourceSql);
            return;
        }
        var prepared = await PrepareSqlParametersAsync(sourceSql);
        if (prepared is null) return;
        var sql = prepared.Sql.Trim().TrimEnd(';');
        if (string.IsNullOrWhiteSpace(sql))
            return;
        if (analyze && !sql.StartsWith("SELECT", StringComparison.OrdinalIgnoreCase) && !sql.StartsWith("WITH", StringComparison.OrdinalIgnoreCase))
        {
            PublishUserExecution(new QueryResult { Status = QueryExecutionStatus.Failed, ErrorMessage = "EXPLAIN ANALYZE solo se habilita para SELECT o WITH." }, sourceSql);
            return;
        }
        if (!analyze && !IsExplainableStatement(sql))
        {
            PublishUserExecution(new QueryResult { Status = QueryExecutionStatus.Failed, ErrorMessage = "La sentencia seleccionada no admite EXPLAIN." }, sourceSql);
            return;
        }

        using var cancellation = new CancellationTokenSource();
        _executionCancellation = cancellation;
        IsExplainExecuting = true;
        StartOperation(analyze ? "Ejecutando EXPLAIN ANALYZE" : "Generando plan estimado");
        var completionStatus = analyze ? "Análisis del plan finalizado" : "Plan estimado generado";
        try
        {
            var options = analyze
                ? $"ANALYZE TRUE, BUFFERS {(IncludeBuffersInExplain ? "TRUE" : "FALSE")}, VERBOSE {(IncludeVerboseInExplain ? "TRUE" : "FALSE")}, SETTINGS TRUE, SUMMARY TRUE, FORMAT JSON"
                : $"ANALYZE FALSE, COSTS TRUE, VERBOSE {(IncludeVerboseInExplain ? "TRUE" : "FALSE")}, SETTINGS TRUE, SUMMARY TRUE, FORMAT JSON";
            var result = await RunOffUiThreadAsync(() => _commandBus.SendAsync(new ExecuteQueryCommand(Document.Connection,
                new QueryText($"EXPLAIN ({options}){Environment.NewLine}{sql};"), Document.Database,
                MaxRows: 1, Parameters: prepared.Parameters, SessionId: Document.Id), cancellation.Token),
                cancellation.Token);
            result.Messages.InsertRange(0, prepared.ClientMessages);
            if (result.Rows.FirstOrDefault()?.FirstOrDefault() is { } plan)
            {
                result.ExecutionPlanJson = plan switch { JsonDocument d => d.RootElement.GetRawText(), JsonElement e => e.GetRawText(), _ => Convert.ToString(plan, CultureInfo.InvariantCulture) };
                result.Messages.Add(analyze
                    ? "Plan real generado con EXPLAIN ANALYZE; la consulta fue ejecutada por PostgreSQL."
                    : "Plan estimado generado sin ejecutar la consulta.");
            }
            else if (result.Status == QueryExecutionStatus.Completed)
                result.Messages.Add("El servidor no devolvió un plan JSON para la consulta.");
            else
                completionStatus = "No se pudo generar el plan";
            if (result.Status == QueryExecutionStatus.Completed)
                await EnrichPerformanceAsync(result, sql, result.ExecutionPlanJson, cancellation.Token);
            PublishUserExecution(result, sourceSql);
        }
        catch (OperationCanceledException)
        {
            completionStatus = "Análisis del plan cancelado";
            PublishUserExecution(new QueryResult { Status = QueryExecutionStatus.Cancelled, ErrorMessage = "El análisis del plan fue cancelado por el usuario." }, sourceSql);
        }
        catch (Exception ex)
        {
            completionStatus = "No se pudo generar el plan";
            PublishUserExecution(new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = ex is DatabaseConnectionException ? ex.Message : $"Error al generar el plan: {ex.Message}"
            }, sourceSql);
        }
        finally
        {
            _executionCancellation = null;
            FinishOperation(completionStatus);
            IsExplainExecuting = false;
        }
    }

    private static bool IsExplainableStatement(string sql) => Regex.IsMatch(sql,
        @"^\s*(SELECT|WITH|INSERT|UPDATE|DELETE|MERGE|VALUES|EXECUTE|DECLARE|CREATE\s+(?:TEMP(?:ORARY)?\s+)?TABLE\b.+?\bAS\b|CREATE\s+MATERIALIZED\s+VIEW\b.+?\bAS\b)",
        RegexOptions.IgnoreCase | RegexOptions.Singleline | RegexOptions.CultureInvariant);

    private SqlQueryExecutionProgressViewModel StartQueryOperation(
        string sql,
        CancellationTokenSource cancellation)
    {
        Guid batchId;
        int ordinal;
        lock (_queryExecutionGate)
        {
            if (_activeQueryExecutionCount == 0)
            {
                _queryExecutionBatchId = Guid.NewGuid();
                _queryExecutionBatchOrdinal = 0;
            }
            _activeQueryExecutionCount++;
            batchId = _queryExecutionBatchId;
            ordinal = ++_queryExecutionBatchOrdinal;
        }

        var execution = new SqlQueryExecutionProgressViewModel(
            Guid.NewGuid(), Guid.NewGuid(), batchId, ordinal, sql, SelectedSqlStartOffset);
        _queryExecutionCancellations[execution.Id] = cancellation;
        lock (_queryExecutionGate)
            ActiveQueryExecutions.Add(execution);
        _executionCancellation = cancellation;
        OnPropertyChanged(nameof(ActiveQueryExecutionCount));

        if (ActiveQueryExecutionCount == 1)
            StartOperation("Ejecutando consulta");
        else
        {
            ExecutionStatusText = $"Ejecutando {ActiveQueryExecutionCount} consultas";
            IsExecuting = true;
            _executionTimer.Start();
        }
        return execution;
    }

    private void SetQueryExecutionStatus(SqlQueryExecutionProgressViewModel execution, string status)
    {
        execution.StatusText = status;
        ExecutionStatusText = ActiveQueryExecutionCount > 1
            ? $"Ejecutando {ActiveQueryExecutionCount} consultas"
            : status;
    }

    private void FinishQueryOperation(
        SqlQueryExecutionProgressViewModel execution,
        CancellationTokenSource cancellation,
        string status)
    {
        execution.StatusText = status;
        execution.UpdateElapsed();
        _queryExecutionCancellations.TryRemove(execution.Id, out _);
        cancellation.Dispose();

        int remaining;
        lock (_queryExecutionGate)
        {
            ActiveQueryExecutions.Remove(execution);
            _activeQueryExecutionCount = Math.Max(0, _activeQueryExecutionCount - 1);
            remaining = _activeQueryExecutionCount;
        }
        OnPropertyChanged(nameof(ActiveQueryExecutionCount));

        if (remaining == 0)
        {
            if (ReferenceEquals(_executionCancellation, cancellation))
                _executionCancellation = null;
            FinishOperation(status);
            return;
        }

        _executionCancellation = _queryExecutionCancellations.Values.LastOrDefault();
        ExecutionStatusText = $"Ejecutando {remaining} consulta{(remaining == 1 ? string.Empty : "s")}";
        IsExecuting = true;

        // Otra ejecución puede finalizar entre el cálculo de remaining y la actualización
        // anterior. La comprobación final evita que una continuación tardía reactive el estado
        // global cuando ya no queda ninguna consulta en curso.
        if (ActiveQueryExecutionCount == 0)
            FinishOperation(status);
    }

    private static void DecorateExecutionResult(
        QueryResult result,
        SqlQueryExecutionProgressViewModel execution)
    {
        var compactSql = Regex.Replace(execution.Sql, @"\s+", " ").Trim();
        if (compactSql.Length > 52)
            compactSql = compactSql[..49] + "…";
        var label = $"Ejecución {execution.Ordinal} · {execution.StartedAt:HH:mm:ss}";

        Apply(result, $"{label} · {compactSql}");
        for (var index = 0; index < result.ResultSets.Count; index++)
            Apply(result.ResultSets[index], $"{label} · Resultado {index + 1} · {compactSql}");

        void Apply(QueryResult target, string title)
        {
            target.Title = title;
            target.SourceSql = execution.Sql;
            target.ExecutionBatchId = execution.BatchId;
            target.ExecutionOrdinal = execution.Ordinal;
            target.ExecutionStartedAt = execution.StartedAt;
        }
    }

    private void StartOperation(string status)
    {
        ExecutionStatusText = status;
        ExecutionElapsedText = "00:00.0";
        _executionStartedTimestamp = Stopwatch.GetTimestamp();
        _lastLiveStatisticsTimestamp = 0;
        LiveExecutionDetailText = "Abriendo o reutilizando la sesión exclusiva del editor…";
        HasLiveExecutionProgress = false;
        LiveExecutionProgress = 0;
        IsExecuting = true;
        _executionTimer.Start();
    }

    private void FinishOperation(string status)
    {
        UpdateExecutionElapsed();
        _executionTimer.Stop();
        IsExecuting = false;
        ExecutionStatusText = status;
        if (!HasLiveExecutionProgress)
            LiveExecutionDetailText = "Sesión dedicada · operación finalizada";
    }

    private void UpdateExecutionElapsed()
    {
        if (_executionStartedTimestamp == 0)
            return;
        var elapsed = Stopwatch.GetElapsedTime(_executionStartedTimestamp);
        ExecutionElapsedText = $"{(int)elapsed.TotalMinutes:00}:{elapsed.Seconds:00}.{elapsed.Milliseconds / 100}";
    }

    private void TryRefreshLiveStatistics()
    {
        if (!IsExecuting || _performanceService is null || Document.Connection is null ||
            Interlocked.CompareExchange(ref _liveStatisticsRequestRunning, 1, 0) != 0)
            return;
        var now = Stopwatch.GetTimestamp();
        if (_lastLiveStatisticsTimestamp != 0 &&
            Stopwatch.GetElapsedTime(_lastLiveStatisticsTimestamp, now) < TimeSpan.FromSeconds(1))
        {
            Interlocked.Exchange(ref _liveStatisticsRequestRunning, 0);
            return;
        }
        _lastLiveStatisticsTimestamp = now;
        _ = RefreshLiveStatisticsAsync();
    }

    private async Task RefreshLiveStatisticsAsync()
    {
        try
        {
            if (_performanceService is null || Document.Connection is null)
                return;
            SqlQueryExecutionProgressViewModel? activeQuery;
            lock (_queryExecutionGate) activeQuery = ActiveQueryExecutions.LastOrDefault();
            var sessionId = activeQuery?.SessionId ?? Document.Id;
            var token = activeQuery is not null &&
                        _queryExecutionCancellations.TryGetValue(activeQuery.Id, out var queryCancellation)
                ? queryCancellation.Token
                : _executionCancellation?.Token ?? CancellationToken.None;
            var snapshot = await _performanceService.GetLiveSnapshotAsync(Document.Connection, sessionId,
                Document.Database, token);
            if (!IsExecuting) return;
            LiveExecutionDetailText = $"{snapshot.Phase} · {snapshot.Detail}";
            HasLiveExecutionProgress = snapshot.ProgressPercentage is not null;
            LiveExecutionProgress = snapshot.ProgressPercentage ?? 0;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            if (IsExecuting)
                LiveExecutionDetailText = $"Telemetría en vivo no disponible: {ex.Message}";
        }
        finally
        {
            Interlocked.Exchange(ref _liveStatisticsRequestRunning, 0);
        }
    }

    private Task EnrichPerformanceAsync(QueryResult result, string sql, string? executionPlanJson,
        CancellationToken cancellationToken) =>
        EnrichPerformanceAsync(result, sql, executionPlanJson, Document.Id, cancellationToken);

    private async Task EnrichPerformanceAsync(QueryResult result, string sql, string? executionPlanJson,
        Guid sessionId, CancellationToken cancellationToken)
    {
        if (_performanceService is null || Document.Connection is null)
            return;
        try
        {
            ExecutionStatusText = "Consultando estadísticas reales";
            result.PerformanceAnalysis = await _performanceService.AnalyzeAsync(Document.Connection, sessionId,
                sql, executionPlanJson, Document.Database, cancellationToken);
            // El estado de extensiones opcionales se presenta en Statistics. No se agrega a
            // Messages porque no describe un fallo de la sentencia ejecutada por el usuario.
        }
        catch (OperationCanceledException) { throw; }
        catch (Exception ex)
        {
            result.Messages.Add($"La consulta terminó correctamente, pero el análisis de rendimiento no estuvo disponible: {ex.Message}");
        }
    }

    partial void OnExecutionStatusTextChanged(string value) => OnPropertyChanged(nameof(ExecutionProgressText));
    partial void OnExecutionElapsedTextChanged(string value) => OnPropertyChanged(nameof(ExecutionProgressText));
    partial void OnIsExecutingChanged(bool value)
    {
        if (value)
        {
            if (_executionStartedTimestamp == 0)
                _executionStartedTimestamp = Stopwatch.GetTimestamp();
            if (ExecutionStatusText == "Listo")
                ExecutionStatusText = "Procesando";
            _executionTimer.Start();
        }
        else
        {
            UpdateExecutionElapsed();
            _executionTimer.Stop();
            _executionStartedTimestamp = 0;
        }
    }

    [RelayCommand(CanExecute = nameof(CanBeginTransaction))]
    private async Task BeginTransactionAsync()
    {
        if (Document.Connection is null)
            return;

        IsExecuting = true;
        try
        {
            var statements = new List<string> { BuildBeginTransactionStatement() };
            if (StatementTimeoutSeconds > 0)
                statements.Add($"SET LOCAL statement_timeout = {StatementTimeoutSeconds * 1000};");

            var results = await _commandBus.SendAsync(new ExecuteScriptCommand(
                Document.Connection, new QueryText(string.Join(Environment.NewLine, statements)), Document.Database,
                SessionId: Document.Id));
            var result = results.FirstOrDefault(r => r.Status == QueryExecutionStatus.Failed) ?? results.LastOrDefault() ?? new QueryResult();
            if (result.Status == QueryExecutionStatus.Completed)
            {
                IsTransactionActive = true;
                result.Messages.Add("Transacción iniciada con la configuración seleccionada.");
            }
            QueryExecuted?.Invoke(this, result);
        }
        finally
        {
            IsExecuting = false;
        }
    }

    [RelayCommand(CanExecute = nameof(CanFinishTransaction))]
    private Task CommitTransactionAsync() => ExecuteTransactionControlAsync("COMMIT;", transactionActive: false);

    [RelayCommand(CanExecute = nameof(CanFinishTransaction))]
    private Task RollbackTransactionAsync() => ExecuteTransactionControlAsync("ROLLBACK;", transactionActive: false);

    private bool CanBeginTransaction() => !IsExecuting && !IsTransactionActive && Document.Connection is not null;

    private bool CanFinishTransaction() => !IsExecuting && IsTransactionActive && Document.Connection is not null;

    private async Task ExecuteTransactionControlAsync(string statement, bool transactionActive)
    {
        if (Document.Connection is null)
            return;

        IsExecuting = true;
        try
        {
            var result = await _commandBus.SendAsync(
                new ExecuteQueryCommand(Document.Connection, new QueryText(statement), Document.Database,
                    SessionId: Document.Id));
            QueryExecuted?.Invoke(this, result);
            if (result.Status == QueryExecutionStatus.Completed)
                IsTransactionActive = transactionActive;
        }
        finally
        {
            IsExecuting = false;
        }
    }

    private string GetTextToExecute() =>
        PreferSelectedText && !string.IsNullOrWhiteSpace(SelectedSqlText) ? SelectedSqlText : SqlText;

    private async Task<PreparedSqlCommand?> PrepareSqlParametersAsync(string sourceSql)
    {
        var analysis = SqlParameterProcessor.Analyze(sourceSql);
        if (!analysis.RequiresPrompt)
            return analysis.Prepare();

        var scope = BuildParameterSetScope();
        var savedSets = await _parameterSets.GetAsync(scope, analysis.Signature);
        var dialogViewModel = new SqlParameterDialogViewModel(analysis, savedSets);
        var dialog = new SqlParameterDialogWindow(dialogViewModel)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        dialog.ShowDialog();
        if (dialogViewModel.Result != SqlParameterDialogResult.Execute)
            return null;

        var inputs = dialogViewModel.BuildInputs();
        var prepared = analysis.Prepare(inputs);
        if (dialogViewModel.ShouldSaveSet)
        {
            await _parameterSets.SaveAsync(new SavedSqlParameterSet(
                scope,
                analysis.Signature,
                dialogViewModel.SaveSetName,
                dialogViewModel.BuildSavedValues(),
                DateTime.UtcNow));
        }
        return prepared;
    }

    private string BuildParameterSetScope()
    {
        var document = string.IsNullOrWhiteSpace(Document.FilePath)
            ? Document.Title
            : Path.GetFullPath(Document.FilePath);
        return $"{Document.Connection?.Id}|{Document.Database}|{document}";
    }

    private static string MaskParametersForSemanticAnalysis(
        string sql,
        IReadOnlyList<SqlQueryParameter> parameters)
    {
        foreach (var parameter in parameters.OrderByDescending(item => item.Name.Length))
        {
            var marker = "@" + parameter.Name;
            var replacement = marker.Length <= 4 ? "NULL" : "NULL".PadRight(marker.Length);
            sql = sql.Replace(marker, replacement, StringComparison.Ordinal);
        }
        return sql;
    }

    private async Task<QueryResult> ExecuteConfiguredQueryAsync(
        string sql,
        IReadOnlyList<SqlQueryParameter> parameters,
        Guid sessionId,
        CancellationToken cancellationToken)
    {
        var statements = PostgresSqlScriptParser.SplitStatements(sql);
        int? rowLimit = MaxResultRows > 0 ? MaxResultRows : null;

        if (!StartTransactionForExecution || IsTransactionActive)
        {
            if (statements.Count <= 1)
            {
                _lastPageableSql = rowLimit is > 0 && IsPageableStatement(sql) ? sql : null;
                _lastPageableBaseSql = _lastPageableSql;
                _lastResultPageSize = rowLimit ?? 0;
                return await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                    new ExecuteQueryCommand(Document.Connection!, new QueryText(sql), Document.Database, rowLimit,
                        Parameters: parameters, SessionId: sessionId),
                    cancellationToken), cancellationToken);
            }

            _lastPageableSql = null;
            var batchResults = await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                new ExecuteScriptCommand(Document.Connection!, new QueryText(sql), Document.Database, rowLimit,
                    parameters, sessionId),
                cancellationToken), cancellationToken);
            return CombineScriptResults(batchResults);
        }

        _lastPageableSql = null;
        if (statements.Any(IsTransactionControlStatement))
        {
            return new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = "La ejecución automática con transacción no puede combinarse con BEGIN, COMMIT o ROLLBACK escritos en el editor."
            };
        }

        var scriptStatements = new List<string> { BuildBeginTransactionStatement() };
        if (StatementTimeoutSeconds > 0)
            scriptStatements.Add($"SET LOCAL statement_timeout = {StatementTimeoutSeconds * 1000};");
        scriptStatements.Add(sql);
        if (CommitTransactionOnSuccess)
            scriptStatements.Add("COMMIT;");

        var results = await RunOffUiThreadAsync(() => _commandBus.SendAsync(new ExecuteScriptCommand(
            Document.Connection!, new QueryText(string.Join(Environment.NewLine, scriptStatements)), Document.Database,
            rowLimit, parameters, sessionId),
            cancellationToken), cancellationToken);
        // El script puede contener un batch de varias sentencias; el resultado útil es la última
        // sentencia del usuario, inmediatamente anterior al COMMIT automático si éste existe.
        var queryResult = results.ElementAtOrDefault(CommitTransactionOnSuccess ? results.Count - 2 : results.Count - 1)
            ?? results.LastOrDefault() ?? new QueryResult();

        if (queryResult.Status == QueryExecutionStatus.Completed)
        {
            if (CommitTransactionOnSuccess)
            {
                var commitResult = results.LastOrDefault();
                if (commitResult?.Status == QueryExecutionStatus.Failed)
                    return new QueryResult { Status = QueryExecutionStatus.Failed, ErrorMessage = commitResult.ErrorMessage ?? "No se pudo confirmar la transacción automática." };
                queryResult.Messages.Add("Transacción automática confirmada.");
            }
            else
            {
                IsTransactionActive = true;
                queryResult.Messages.Add("Transacción automática abierta; confírmela o reviértala desde Opciones de ejecución.");
            }
            return queryResult;
        }

        if (RollbackTransactionOnError)
        {
            await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                new ExecuteQueryCommand(Document.Connection!, new QueryText("ROLLBACK;"), Document.Database,
                    SessionId: sessionId),
                CancellationToken.None), CancellationToken.None);
            queryResult.Messages.Add("La transacción automática se revirtió debido al error.");
        }
        else
        {
            IsTransactionActive = true;
            queryResult.Messages.Add("La transacción quedó abierta para inspección; reviértala desde Opciones de ejecución.");
        }

        return queryResult;
    }

    private static async Task<T> RunOffUiThreadAsync<T>(Func<Task<T>> operation, CancellationToken cancellationToken) =>
        await Task.Run(operation, cancellationToken).ConfigureAwait(true);

    /// <summary>Carga otra página del último SELECT sin materializar el resultado completo.</summary>
    public Task LoadResultPageAsync(long pageIndex, int pageSize = 0) =>
        LoadResultPageAsync(ResultPageNavigation.Next, pageIndex, pageSize);

    public async Task LoadResultPageAsync(ResultPageNavigation navigation, long pageIndex, int pageSize)
    {
        pageSize = pageSize > 0 ? pageSize : _lastResultPageSize;
        if (IsExecuting || Document.Connection is null || _lastPageableSql is null || pageSize <= 0)
            return;

        if (_lastResultPageSize != pageSize)
        {
            _lastResultPageSize = pageSize;
            MaxResultRows = pageSize;
            _pageStartCursors.Clear();
            _currentFirstPageCursor = null;
            _currentLastPageCursor = null;
            _loadedResultPageIndex = -1;
            pageIndex = 0;
            navigation = ResultPageNavigation.First;
        }

        var safePage = Math.Max(0, pageIndex);
        using var cancellation = new CancellationTokenSource();
        _executionCancellation = cancellation;
        IsExecuting = true;
        try
        {
            var logicalOffset = checked(safePage * _lastResultPageSize);
            var sql = _lastPageableSql;
            var databaseOffset = logicalOffset;
            var reverseLastPage = false;
            var reversePreviousPage = false;
            if (_simpleTablePageBaseSql is not null && _simpleTablePageKeys.Count > 0)
            {
                if (navigation == ResultPageNavigation.Last && _simpleTableQualifiedName is not null)
                {
                    // COUNT sólo se ejecuta al solicitar la última página. Permite numerarla
                    // exactamente y evita un OFFSET de millones de filas. La página se obtiene
                    // desde el extremo del índice PK y luego se invierte en memoria.
                    var countResult = await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                        new ExecuteQueryCommand(Document.Connection,
                            new QueryText($"SELECT COUNT(*) FROM {_simpleTableQualifiedName}{BuildResultFilterWhere()}"),
                            Document.Database, 1, SessionId: Document.Id), cancellation.Token), cancellation.Token);
                    if (countResult.Status != QueryExecutionStatus.Completed ||
                        countResult.Rows.FirstOrDefault()?.FirstOrDefault() is not { } countValue)
                    {
                        QueryExecuted?.Invoke(this, countResult);
                        return;
                    }

                    var exactTotal = Convert.ToInt64(countValue, CultureInfo.InvariantCulture);
                    _pageTotalRowsEstimate = exactTotal;
                    _pageTotalRowsEstimated = false;
                    safePage = exactTotal > 0 ? (exactTotal - 1) / _lastResultPageSize : 0;
                    logicalOffset = checked(safePage * _lastResultPageSize);
                    var rowsOnLastPage = exactTotal > 0
                        ? checked((int)(exactTotal - logicalOffset))
                        : _lastResultPageSize;
                    sql = BuildSimpleTableLastPageSql(rowsOnLastPage);
                    databaseOffset = 0;
                    reverseLastPage = true;
                }
                else if (safePage == 0)
                {
                    sql = BuildSimpleTablePageSql(cursor: null);
                    databaseOffset = 0;
                }
                else if (navigation == ResultPageNavigation.Previous &&
                         _loadedResultPageIndex == safePage + 1 && _currentFirstPageCursor is not null)
                {
                    sql = BuildSimpleTablePageSql(_currentFirstPageCursor, after: false, descending: true);
                    databaseOffset = 0;
                    reversePreviousPage = true;
                }
                else if (navigation == ResultPageNavigation.Next &&
                         _loadedResultPageIndex + 1 == safePage && _currentLastPageCursor is not null)
                {
                    sql = BuildSimpleTablePageSql(_currentLastPageCursor);
                    databaseOffset = 0;
                }
                else if (_pageStartCursors.TryGetValue(safePage, out var cursor))
                {
                    sql = BuildSimpleTablePageSql(cursor);
                    databaseOffset = 0;
                }
            }

            var result = await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                new ExecuteQueryCommand(Document.Connection, new QueryText(sql!), Document.Database,
                    _lastResultPageSize, databaseOffset, _lastQueryParameters, Document.Id), cancellation.Token), cancellation.Token);
            if (reverseLastPage || reversePreviousPage)
            {
                result.Rows.Reverse();
                foreach (var resultSet in result.ResultSets)
                    resultSet.Rows.Reverse();
            }
            if (reverseLastPage)
            {
                result.HasMoreRows = false;
                result.IsTruncated = false;
                foreach (var resultSet in result.ResultSets)
                {
                    resultSet.HasMoreRows = false;
                    resultSet.IsTruncated = false;
                }
            }
            else if (reversePreviousPage)
            {
                // Si retrocedimos, la página que acabamos de abandonar sigue existiendo
                // hacia adelante, independientemente de la fila extra leída por el provider.
                result.HasMoreRows = true;
                foreach (var resultSet in result.ResultSets)
                    resultSet.HasMoreRows = true;
            }
            SetResultPagingMetadata(result, logicalOffset);
            CapturePageCursors(result, safePage);
            QueryExecuted?.Invoke(this, result);
        }
        catch (OperationCanceledException)
        {
            QueryExecuted?.Invoke(this, new QueryResult
            {
                Status = QueryExecutionStatus.Cancelled,
                ErrorMessage = "La carga de la página fue cancelada por el usuario."
            });
        }
        finally
        {
            _executionCancellation = null;
            IsExecuting = false;
        }
    }

    public bool CanLoadResultPages => _lastPageableSql is not null && _lastResultPageSize > 0;

    /// <summary>Aplica el filtro antes de la paginación y vuelve a cargar la primera página.</summary>
    public async Task ApplyResultFilterAsync(FilterGroupNode? filter)
    {
        if (IsExecuting || Document.Connection is null || _lastPageableBaseSql is null || _lastResultPageSize <= 0)
            return;

        _resultFilterSql = filter is null ? null : PostgresFilterExpressionBuilder.Build(filter);
        _pageStartCursors.Clear();
        _currentFirstPageCursor = null;
        _currentLastPageCursor = null;
        _loadedResultPageIndex = -1;
        _pageTotalRowsEstimate = null;
        _pageTotalRowsEstimated = false;

        var sql = _simpleTablePageBaseSql is not null && _simpleTablePageKeys.Count > 0
            ? BuildSimpleTablePageSql(cursor: null)
            : BuildFilteredPageableSql(_lastPageableBaseSql);
        _lastPageableSql = sql;

        using var cancellation = new CancellationTokenSource();
        _executionCancellation = cancellation;
        IsExecuting = true;
        try
        {
            var result = await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                new ExecuteQueryCommand(Document.Connection, new QueryText(sql), Document.Database,
                    _lastResultPageSize, Parameters: _lastQueryParameters, SessionId: Document.Id),
                cancellation.Token), cancellation.Token);
            SetResultPagingMetadata(result, offset: 0);
            CapturePageCursors(result, pageIndex: 0);
            QueryExecuted?.Invoke(this, result);
        }
        catch (OperationCanceledException)
        {
            QueryExecuted?.Invoke(this, new QueryResult
            {
                Status = QueryExecutionStatus.Cancelled,
                ErrorMessage = "La aplicación del filtro fue cancelada por el usuario."
            });
        }
        catch (Exception ex)
        {
            QueryExecuted?.Invoke(this, new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = $"No se pudo aplicar el filtro: {ex.Message}"
            });
        }
        finally
        {
            _executionCancellation = null;
            IsExecuting = false;
        }
    }

    /// <summary>
    /// Crea una fuente independiente para exportar el último resultado desde la fila cero.
    /// Captura la consulta y el contexto actuales, por lo que cambiar de pestaña o editar el SQL
    /// después no altera una exportación ya iniciada. Para SELECT * de una tabla con PK utiliza
    /// keyset por bloques; las demás consultas usan LIMIT/OFFSET del provider.
    /// </summary>
    public ResultExportSource? CreateResultExportSource()
    {
        if (Document.Connection is null || _lastPageableSql is null)
            return null;

        var connection = Document.Connection;
        var database = Document.Database;
        var pageableSql = _lastPageableSql;
        var tableBaseSql = _simpleTablePageBaseSql;
        var tableTarget = _simpleTableQualifiedName;
        var keyColumns = _simpleTablePageKeys.ToArray();
        var filterSql = _resultFilterSql;
        var parameters = _lastQueryParameters.ToArray();
        IReadOnlyList<object?>? cursor = null;
        long expectedOffset = 0;

        async Task<QueryResult> LoadPageAsync(long offset, int pageSize, CancellationToken cancellationToken)
        {
            var sql = pageableSql;
            var databaseOffset = offset;
            if (tableBaseSql is not null && keyColumns.Length > 0)
            {
                if (offset == 0)
                {
                    cursor = null;
                    expectedOffset = 0;
                }
                if (offset != expectedOffset)
                    throw new InvalidOperationException("La exportación por clave requiere leer las páginas en orden secuencial.");

                var keys = string.Join(", ", keyColumns.Select(QuoteIdentifier));
                var predicates = new List<string>();
                if (!string.IsNullOrWhiteSpace(filterSql)) predicates.Add($"({filterSql})");
                if (cursor is not null)
                    predicates.Add($"({keys}) > ({string.Join(", ", cursor.Select(FormatPageCursorLiteral))})");
                var where = predicates.Count == 0 ? string.Empty : $" WHERE {string.Join(" AND ", predicates)}";
                sql = $"{tableBaseSql}{where} ORDER BY {keys}";
                databaseOffset = 0;
            }

            var result = await RunOffUiThreadAsync(() => _commandBus.SendAsync(
                new ExecuteQueryCommand(connection, new QueryText(sql), database, pageSize, databaseOffset, parameters,
                    Document.Id),
                cancellationToken), cancellationToken);

            var resultSet = result.ResultSets.LastOrDefault(set => set.ColumnNames.Count > 0) ?? result;
            if (tableBaseSql is not null && keyColumns.Length > 0 && resultSet.Rows.Count > 0)
            {
                var indexes = keyColumns.Select(key => resultSet.ColumnNames.FindIndex(
                    name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase))).ToArray();
                if (indexes.All(index => index >= 0))
                    cursor = indexes.Select(index => resultSet.Rows[^1][index]).ToArray();
                expectedOffset += resultSet.Rows.Count;
            }
            return result;
        }

        return new ResultExportSource(LoadPageAsync, tableTarget);
    }

    /// <summary>
    /// Las extensiones de telemetría son opcionales y sólo aportan valor a una consulta de lectura
    /// individual. DDL, DML y scripts se ejecutan directamente: nunca dependen de
    /// pg_stat_statements ni HypoPG.
    /// </summary>
    private static bool SupportsAutomaticPerformanceAnalysis(string sql)
    {
        var statements = PostgresSqlScriptParser.SplitStatements(sql)
            .Where(statement => !string.IsNullOrWhiteSpace(statement))
            .ToArray();
        return statements.Length == 1 && Regex.IsMatch(
            statements[0],
            @"^\s*(?:SELECT|WITH|VALUES|TABLE|SHOW)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static bool IsPageableStatement(string sql)
    {
        var firstToken = sql.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return firstToken is not null && (firstToken.Equals("SELECT", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("WITH", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("VALUES", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("TABLE", StringComparison.OrdinalIgnoreCase));
    }

    /// <summary>
    /// Para el caso habitual SELECT * FROM tabla, obtiene la PK y convierte la navegación en
    /// keyset pagination. Así la página 9.000 cuesta lo mismo que la página 2.
    /// </summary>
    private async Task<string> PreparePageableQueryAsync(string sql, CancellationToken cancellationToken)
    {
        _simpleTablePageBaseSql = null;
        _simpleTableQualifiedName = null;
        _simpleTableDefinition = null;
        _simpleTablePageKeys = [];
        _resultEditKeyColumns = [];
        _resultToSourceColumns = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        _pageStartCursors.Clear();
        _currentFirstPageCursor = null;
        _currentLastPageCursor = null;
        _loadedResultPageIndex = -1;
        _pageTotalRowsEstimate = null;
        _pageTotalRowsEstimated = false;

        if (Document.Connection is null)
            return sql;

        var updateability = SqlResultUpdateabilityAnalyzer.Analyze(sql);
        if (updateability.IsUpdatable && updateability.Table is not null)
        {
            var updateSchema = updateability.Schema ?? "public";
            try
            {
                var detail = await _commandBus.SendAsync(new LoadTableDetailCommand(Document.Connection,
                    Document.Database ?? Document.Connection.Database ?? string.Empty, updateSchema,
                    updateability.Table), cancellationToken);
                _simpleTableQualifiedName = $"{QuoteIdentifier(updateSchema)}.{QuoteIdentifier(updateability.Table)}";
                _simpleTableDefinition = detail;
                _resultEditKeyColumns = detail.Indexes.FirstOrDefault(index => index.IsPrimary)?.Columns
                    ?? detail.Constraints.FirstOrDefault(constraint => constraint.Type == ConstraintType.PrimaryKey)?.Columns
                    ?? [];
                _pageTotalRowsEstimate = detail.RowCount;
                _pageTotalRowsEstimated = detail.RowCount is not null;
                _resultToSourceColumns = updateability.SelectsAllColumns
                    ? detail.Columns.ToDictionary(column => column.Name, column => column.Name, StringComparer.OrdinalIgnoreCase)
                    : updateability.Columns.ToDictionary(column => column.ResultName, column => column.SourceName,
                        StringComparer.OrdinalIgnoreCase);
            }
            catch
            {
                _simpleTableQualifiedName = null;
                _simpleTableDefinition = null;
            }
        }

        if (MaxResultRows <= 0 || StartTransactionForExecution)
            return sql;

        var match = Regex.Match(sql,
            """^\s*SELECT\s+\*\s+FROM\s+(?:(?<schema>"(?:""|[^"])+"|[A-Za-z_][A-Za-z0-9_$]*)\s*\.\s*)?(?<table>"(?:""|[^"])+"|[A-Za-z_][A-Za-z0-9_$]*)\s*;?\s*$""",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
        if (!match.Success)
            return sql;

        var schema = match.Groups["schema"].Success ? UnquoteIdentifier(match.Groups["schema"].Value) : "public";
        var tableName = UnquoteIdentifier(match.Groups["table"].Value);
        DatabaseTable? table;
        try
        {
            table = await _commandBus.SendAsync(
                new LoadTableDetailCommand(Document.Connection, Document.Database ?? Document.Connection.Database ?? string.Empty,
                    schema, tableName), cancellationToken);
        }
        catch
        {
            return sql;
        }

        // La estimación sirve también para tablas sin PK (que navegan con OFFSET) y permite
        // habilitar primera/última página y mostrar el total sin ejecutar COUNT(*).
        _pageTotalRowsEstimate = table.RowCount;
        _pageTotalRowsEstimated = table.RowCount is not null;
        _simpleTableQualifiedName = $"{QuoteIdentifier(schema)}.{QuoteIdentifier(tableName)}";
        _simpleTableDefinition = table;

        var primaryColumns = table.Indexes.FirstOrDefault(index => index.IsPrimary)?.Columns
            ?? table.Constraints.FirstOrDefault(constraint => constraint.Type == ConstraintType.PrimaryKey)?.Columns;
        if (primaryColumns is not { Count: > 0 })
            return sql;

        _simpleTablePageBaseSql = $"SELECT * FROM {_simpleTableQualifiedName}";
        _simpleTablePageKeys = primaryColumns;
        _resultEditKeyColumns = primaryColumns;
        return BuildSimpleTablePageSql(cursor: null);
    }

    public ResultEditSource? CreateResultEditSource()
    {
        var editKeyColumns = _resultEditKeyColumns.Count > 0 ? _resultEditKeyColumns : _simpleTablePageKeys;
        if (_simpleTableDefinition is null || _simpleTableQualifiedName is null ||
            editKeyColumns.Count == 0 || Document.Connection is null)
            return null;

        var columnMappings = _resultToSourceColumns.Count > 0
            ? _resultToSourceColumns
            : _simpleTableDefinition.Columns.ToDictionary(column => column.Name, column => column.Name,
                StringComparer.OrdinalIgnoreCase);

        var sourceEditable = _simpleTableDefinition.Columns
            .Where(column => !column.IsIdentity && string.IsNullOrWhiteSpace(column.GeneratedExpression))
            .Select(column => column.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var editable = columnMappings.Where(pair => sourceEditable.Contains(pair.Value))
            .Select(pair => pair.Key).ToArray();
        var insertable = editable.ToArray();
        var resultKeys = editKeyColumns.Select(source => columnMappings
                .FirstOrDefault(pair => pair.Value.Equals(source, StringComparison.OrdinalIgnoreCase)).Key)
            .Where(name => !string.IsNullOrWhiteSpace(name)).ToArray();
        if (resultKeys.Length != editKeyColumns.Count)
            return null;
        return new ResultEditSource(
            _simpleTableQualifiedName,
            resultKeys,
            editable,
            insertable,
            ApplyResultChangesAsync,
            columnMappings);
    }

    private async Task<ResultEditOutcome> ApplyResultChangesAsync(
        IReadOnlyList<ResultRowChange> changes,
        CancellationToken cancellationToken)
    {
        if (Document.Connection is null || _simpleTableQualifiedName is null || changes.Count == 0)
            return new ResultEditOutcome(false, "No existe un resultado actualizable activo.");

        var statements = new List<string> { "BEGIN;" };
        var parameters = new List<SqlQueryParameter>();
        var index = 0;
        foreach (var change in changes)
        {
            index++;
            switch (change.Kind)
            {
                case ResultRowChangeKind.Insert:
                {
                    var columns = change.CurrentValues.Keys
                        .Where(name => _simpleTableDefinition!.Columns.Any(column =>
                            column.Name.Equals(SourceColumn(name), StringComparison.OrdinalIgnoreCase)
                            && !column.IsIdentity && string.IsNullOrWhiteSpace(column.GeneratedExpression)))
                        .Where(name => change.CurrentValues[name] is not null ||
                                       _simpleTableDefinition!.Columns.First(column =>
                                           column.Name.Equals(SourceColumn(name), StringComparison.OrdinalIgnoreCase)).DefaultValue is null)
                        .ToList();
                    if (columns.Count == 0)
                    {
                        statements.Add($"INSERT INTO {_simpleTableQualifiedName} DEFAULT VALUES;");
                        break;
                    }
                    var markers = new List<string>();
                    foreach (var column in columns)
                    {
                        var name = $"edit_{index}_{parameters.Count}";
                        parameters.Add(new SqlQueryParameter(name, change.CurrentValues[column]));
                        markers.Add("@" + name);
                    }
                    statements.Add($"INSERT INTO {_simpleTableQualifiedName} " +
                                   $"({string.Join(", ", columns.Select(name => QuoteIdentifier(SourceColumn(name))))}) VALUES ({string.Join(", ", markers)});");
                    break;
                }
                case ResultRowChangeKind.Update:
                {
                    var columns = change.ChangedColumns.Where(name => change.CurrentValues.ContainsKey(name)).ToList();
                    if (columns.Count == 0) continue;
                    var assignments = new List<string>();
                    foreach (var column in columns)
                    {
                        var name = $"edit_{index}_{parameters.Count}";
                        parameters.Add(new SqlQueryParameter(name, change.CurrentValues[column]));
                        assignments.Add($"{QuoteIdentifier(SourceColumn(column))} = @{name}");
                    }
                    var predicate = BuildEditKeyPredicate(change.OriginalValues, index, parameters);
                    predicate += BuildOriginalValuePredicates(change.OriginalValues, columns, index, parameters);
                    statements.Add($"UPDATE {_simpleTableQualifiedName} SET {string.Join(", ", assignments)} WHERE {predicate} RETURNING 1 AS __dbpilot_changed;");
                    break;
                }
                case ResultRowChangeKind.Delete:
                {
                    var predicate = BuildEditKeyPredicate(change.OriginalValues, index, parameters);
                    var comparable = change.OriginalValues.Keys.Where(name =>
                        !_resultEditKeyColumns.Contains(SourceColumn(name), StringComparer.OrdinalIgnoreCase) &&
                        !_simpleTablePageKeys.Contains(SourceColumn(name), StringComparer.OrdinalIgnoreCase)).ToArray();
                    predicate += BuildOriginalValuePredicates(change.OriginalValues, comparable, index, parameters);
                    statements.Add($"DELETE FROM {_simpleTableQualifiedName} WHERE {predicate} RETURNING 1 AS __dbpilot_changed;");
                    break;
                }
            }
        }
        statements.Add("COMMIT;");

        try
        {
            var results = await RunOffUiThreadAsync(() => _commandBus.SendAsync(new ExecuteScriptCommand(
                Document.Connection,
                new QueryText(string.Join(Environment.NewLine, statements)),
                Document.Database,
                Parameters: parameters,
                SessionId: Document.Id), cancellationToken), cancellationToken);
            var failed = results.FirstOrDefault(result => result.Status == QueryExecutionStatus.Failed);
            if (failed is not null)
            {
                await RunOffUiThreadAsync(() => _commandBus.SendAsync(new ExecuteQueryCommand(
                    Document.Connection, new QueryText("ROLLBACK;"), Document.Database,
                    SessionId: Document.Id), CancellationToken.None),
                    CancellationToken.None);
                return new ResultEditOutcome(false,
                    failed.ErrorMessage ?? "PostgreSQL rechazó los cambios del resultado.", failed);
            }
            var cancelled = results.FirstOrDefault(result => result.Status == QueryExecutionStatus.Cancelled);
            if (cancelled is not null)
                return new ResultEditOutcome(false, "La aplicación de cambios fue cancelada.", cancelled);
            var conflict = results.FirstOrDefault(result => result.ColumnNames.Any(name =>
                name.Equals("__dbpilot_changed", StringComparison.OrdinalIgnoreCase)) && result.Rows.Count == 0);
            if (conflict is not null)
                return new ResultEditOutcome(false,
                    "Conflicto de concurrencia: otra sesión modificó o eliminó una fila desde que fue cargada. Recargue los resultados antes de reintentar.", conflict);
            return new ResultEditOutcome(true,
                $"Se aplicaron {changes.Count} cambio(s) en {_simpleTableQualifiedName}.", results.LastOrDefault());
        }
        catch (Exception ex)
        {
            return new ResultEditOutcome(false, $"No se pudieron aplicar los cambios: {ex.Message}");
        }
    }

    private string SourceColumn(string resultColumn)
        => _resultToSourceColumns.TryGetValue(resultColumn, out var source) ? source : resultColumn;

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        try { _executionCancellation?.Cancel(); }
        catch (ObjectDisposedException) { }
        foreach (var cancellation in _queryExecutionCancellations.Values)
        {
            try { cancellation.Cancel(); }
            catch (ObjectDisposedException) { }
        }
        _executionTimer.Stop();
        _openDocuments?.Unregister(Document.Id);
        if (Document.Connection is { } connection)
            _ = _commandBus.SendAsync(new CloseQuerySessionCommand(connection.Id, Document.Id));
    }

    private string BuildEditKeyPredicate(
        IReadOnlyDictionary<string, object?> originalValues,
        int changeIndex,
        ICollection<SqlQueryParameter> parameters)
    {
        var predicates = new List<string>();
        var editKeys = _resultEditKeyColumns.Count > 0 ? _resultEditKeyColumns : _simpleTablePageKeys;
        foreach (var key in editKeys)
        {
            var resultKey = _resultToSourceColumns.FirstOrDefault(pair =>
                pair.Value.Equals(key, StringComparison.OrdinalIgnoreCase)).Key ?? key;
            if (!originalValues.TryGetValue(resultKey, out var value))
                throw new InvalidOperationException($"El resultado no contiene la clave primaria {key}.");
            var name = $"key_{changeIndex}_{parameters.Count}";
            parameters.Add(new SqlQueryParameter(name, value));
            predicates.Add($"{QuoteIdentifier(key)} IS NOT DISTINCT FROM @{name}");
        }
        return string.Join(" AND ", predicates);
    }

    private string BuildOriginalValuePredicates(IReadOnlyDictionary<string, object?> originalValues,
        IEnumerable<string> resultColumns, int changeIndex, ICollection<SqlQueryParameter> parameters)
    {
        var predicates = new List<string>();
        foreach (var resultColumn in resultColumns.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            if (!originalValues.TryGetValue(resultColumn, out var value)) continue;
            var parameter = $"original_{changeIndex}_{parameters.Count}";
            parameters.Add(new SqlQueryParameter(parameter, value));
            predicates.Add($"{QuoteIdentifier(SourceColumn(resultColumn))} IS NOT DISTINCT FROM @{parameter}");
        }
        return predicates.Count == 0 ? string.Empty : " AND " + string.Join(" AND ", predicates);
    }

    private string BuildSimpleTablePageSql(
        IReadOnlyList<object?>? cursor,
        bool after = true,
        bool descending = false)
    {
        var keys = string.Join(", ", _simpleTablePageKeys.Select(QuoteIdentifier));
        var predicates = new List<string>();
        if (!string.IsNullOrWhiteSpace(_resultFilterSql)) predicates.Add($"({_resultFilterSql})");
        if (cursor is not null)
            predicates.Add($"({keys}) {(after ? ">" : "<")} ({string.Join(", ", cursor.Select(FormatPageCursorLiteral))})");
        var where = predicates.Count == 0 ? string.Empty : $" WHERE {string.Join(" AND ", predicates)}";
        var orderBy = descending
            ? string.Join(", ", _simpleTablePageKeys.Select(key => $"{QuoteIdentifier(key)} DESC"))
            : keys;
        return $"{_simpleTablePageBaseSql}{where} ORDER BY {orderBy}";
    }

    private string BuildSimpleTableLastPageSql(int rowCount)
    {
        var descendingKeys = string.Join(", ",
            _simpleTablePageKeys.Select(key => $"{QuoteIdentifier(key)} DESC"));
        return $"{_simpleTablePageBaseSql}{BuildResultFilterWhere()} ORDER BY {descendingKeys} LIMIT {Math.Max(1, rowCount)}";
    }

    private string BuildResultFilterWhere() => string.IsNullOrWhiteSpace(_resultFilterSql)
        ? string.Empty
        : $" WHERE ({_resultFilterSql})";

    private string BuildFilteredPageableSql(string baseSql)
    {
        if (string.IsNullOrWhiteSpace(_resultFilterSql)) return baseSql;
        return $"SELECT * FROM ({baseSql.Trim().TrimEnd(';')}) AS dbpilot_filtered WHERE ({_resultFilterSql})";
    }

    private void CapturePageCursors(QueryResult result, long pageIndex)
    {
        if (_simpleTablePageKeys.Count == 0 || result.Rows.Count == 0)
            return;

        var indexes = _simpleTablePageKeys.Select(key =>
            result.ColumnNames.FindIndex(name => string.Equals(name, key, StringComparison.OrdinalIgnoreCase))).ToArray();
        if (indexes.Any(index => index < 0))
            return;

        var firstRow = result.Rows[0];
        var lastRow = result.Rows[^1];
        _currentFirstPageCursor = indexes.Select(index => firstRow[index]).ToArray();
        _currentLastPageCursor = indexes.Select(index => lastRow[index]).ToArray();
        _loadedResultPageIndex = pageIndex;
        _pageStartCursors[pageIndex + 1] = _currentLastPageCursor;
    }

    private void SetResultPagingMetadata(QueryResult result, long offset)
    {
        result.ResultOffset = offset;
        result.TotalRowsEstimate = _pageTotalRowsEstimate;
        result.IsTotalRowsEstimated = _pageTotalRowsEstimated;
        foreach (var resultSet in result.ResultSets)
        {
            resultSet.ResultOffset = offset;
            resultSet.TotalRowsEstimate = _pageTotalRowsEstimate;
            resultSet.IsTotalRowsEstimated = _pageTotalRowsEstimated;
        }
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
    private static string UnquoteIdentifier(string value) =>
        value.StartsWith('"') && value.EndsWith('"')
            ? value[1..^1].Replace("\"\"", "\"")
            : value.ToLowerInvariant();

    private static string FormatPageCursorLiteral(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool boolean => boolean ? "TRUE" : "FALSE",
        DateOnly date => $"'{date:yyyy-MM-dd}'",
        TimeOnly time => $"'{time:HH:mm:ss.ffffff}'",
        DateTime dateTime => $"'{dateTime:yyyy-MM-dd HH:mm:ss.ffffff}'",
        DateTimeOffset dateTimeOffset => $"'{dateTimeOffset:yyyy-MM-dd HH:mm:ss.ffffff zzz}'",
        Guid guid => $"'{guid}'",
        string text => $"'{text.Replace("'", "''")}'",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL"
    };

    /// <summary>Consolida un script conservando todos sus conjuntos tabulares para el selector.</summary>
    private static QueryResult CombineScriptResults(IReadOnlyList<QueryResult> results)
    {
        var tabularSets = results
            .SelectMany(result => result.ResultSets.Count > 0
                ? result.ResultSets
                : result.ColumnNames.Count > 0 ? [result] : [])
            .ToList();
        var useful = tabularSets.LastOrDefault() ?? results.LastOrDefault() ?? new QueryResult();
        var failure = results.FirstOrDefault(result => result.Status == QueryExecutionStatus.Failed);
        var cancelled = results.FirstOrDefault(result => result.Status == QueryExecutionStatus.Cancelled);

        return new QueryResult
        {
            ColumnNames = useful.ColumnNames,
            Rows = useful.Rows,
            RowsAffected = useful.RowsAffected,
            Duration = TimeSpan.FromTicks(results.Sum(result => result.Duration.Ticks)),
            Status = failure?.Status ?? cancelled?.Status ?? useful.Status,
            ErrorMessage = failure?.ErrorMessage ?? cancelled?.ErrorMessage,
            IsTruncated = tabularSets.Any(result => result.IsTruncated),
            Messages = results.SelectMany(result => result.Messages).Distinct().ToList(),
            ResultSets = tabularSets
        };
    }

    private string BuildBeginTransactionStatement()
    {
        var isolation = TransactionIsolationLevels.Contains(TransactionIsolationLevel, StringComparer.OrdinalIgnoreCase)
            ? TransactionIsolationLevel
            : "READ COMMITTED";
        return $"BEGIN ISOLATION LEVEL {isolation}{(ReadOnlyTransaction ? " READ ONLY" : string.Empty)};";
    }

    private static bool IsTransactionControlStatement(string statement)
    {
        var firstToken = statement.TrimStart().Split((char[]?)null, 2, StringSplitOptions.RemoveEmptyEntries).FirstOrDefault();
        return firstToken is not null && (firstToken.Equals("BEGIN", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("START", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("COMMIT", StringComparison.OrdinalIgnoreCase)
            || firstToken.Equals("ROLLBACK", StringComparison.OrdinalIgnoreCase));
    }

    [RelayCommand]
    private async Task FormatAsync()
    {
        SqlText = await _commandBus.SendAsync(new FormatQueryCommand(SqlText));
    }

    [RelayCommand]
    private Task LoadIntellisenseAsync() => LoadIntellisenseCoreAsync(CancellationToken.None);

    /// <summary>
    /// Garantiza que exista un catálogo para resolver una referencia desde el editor.
    /// Se usa al abrir definiciones desde el explorador y al invocar F12, por lo que el
    /// AST no queda a la espera de la primera pulsación del usuario.
    /// </summary>
    public Task EnsureSemanticCatalogAsync(CancellationToken cancellationToken = default)
        => Catalog is not null
            ? Task.CompletedTask
            : LoadIntellisenseCoreAsync(cancellationToken);

    private async Task LoadIntellisenseCoreAsync(CancellationToken cancellationToken)
    {
        var connection = Document.Connection;
        var database = Document.Database;
        if (connection is null || string.IsNullOrEmpty(database))
        {
            Catalog = null;
            SemanticSearchPath = ["public"];
            return;
        }

        try
        {
            var tables = await _commandBus.SendAsync(new LoadTablesCommand(connection, database), cancellationToken);
            var views = await _commandBus.SendAsync(new LoadViewsCommand(connection, database), cancellationToken);
            var functions = await _commandBus.SendAsync(new LoadFunctionsCommand(connection, database), cancellationToken);
            var procedures = await _commandBus.SendAsync(new LoadProceduresCommand(connection, database), cancellationToken);
            var searchPath = await _commandBus.SendAsync(new LoadSearchPathCommand(connection, database), cancellationToken);
            Catalog = new SqlSchemaCatalog(tables.ToList(), views.ToList(), functions.ToList(), procedures.ToList());
            SemanticSearchPath = searchPath is { Count: > 0 } ? searchPath : ["public"];
        }
        catch (OperationCanceledException) { throw; }
        catch
        {
            Catalog = null;
            SemanticSearchPath = ["public"];
        }
    }

    private async Task<IReadOnlyList<SqlSemanticDiagnostic>> AnalyzeBeforeExecutionAsync(
        string sql,
        CancellationToken cancellationToken)
    {
        if (Catalog is null)
        {
            ExecutionStatusText = "Cargando catálogo semántico";
            await LoadIntellisenseCoreAsync(cancellationToken);
        }
        var procedural = PlPgSqlAstParser.Parse(sql).Diagnostics;
        if (Catalog is null)
            return procedural;

        var model = await SqlDatabaseSemanticAnalyzer.AnalyzeAsync(
            sql,
            Catalog,
            GetCachedTableDetails(),
            GetSemanticRelationDetailAsync,
            SemanticSearchPath,
            cancellationToken);
        return model.Diagnostics.Concat(procedural).ToArray();
    }

    [RelayCommand(CanExecute = nameof(CanExecute))]
    private async Task ValidateAgainstServerAsync()
    {
        var sql = GetTextToExecute();
        if (Document.Connection is null || _engineeringService is null || string.IsNullOrWhiteSpace(sql))
            return;
        using var cancellation = new CancellationTokenSource();
        _executionCancellation = cancellation;
        StartOperation("Validando SQL en PostgreSQL");
        try
        {
            var local = await AnalyzeBeforeExecutionAsync(sql, cancellation.Token);
            var server = await _engineeringService.ValidateAsync(Document.Connection, Document.Database,
                Document.Id, sql, cancellation.Token);
            var messages = local.Select(item => FormatSemanticDiagnostic(sql, item))
                .Concat(server.Diagnostics.Select(FormatServerDiagnostic)).ToList();
            if (messages.Count == 0)
                messages.Add($"SQL válido en PostgreSQL {server.ServerVersion / 10000}. Modo: {server.ValidationMode}.");
            PublishUserExecution(new QueryResult
            {
                Status = local.Any(item => item.Severity == SqlSemanticDiagnosticSeverity.Error) || !server.IsValid
                    ? QueryExecutionStatus.Failed : QueryExecutionStatus.Completed,
                ErrorMessage = !server.IsValid ? string.Join(Environment.NewLine,
                    server.Diagnostics.Where(item => item.Severity == EngineeringDiagnosticSeverity.Error)
                        .Select(FormatServerDiagnostic)) : null,
                Messages = messages
            }, sql);
        }
        catch (OperationCanceledException)
        {
            PublishUserExecution(new QueryResult { Status = QueryExecutionStatus.Cancelled,
                ErrorMessage = "La validación fue cancelada." }, sql);
        }
        finally
        {
            _executionCancellation = null;
            FinishOperation("Validación finalizada");
        }
    }

    private static string FormatServerDiagnostic(ServerSqlDiagnostic diagnostic)
    {
        var location = diagnostic.Position is > 0 ? $" Posición {diagnostic.Position}:" : string.Empty;
        var detail = string.IsNullOrWhiteSpace(diagnostic.Detail) ? string.Empty : $" Detalle: {diagnostic.Detail}";
        var hint = string.IsNullOrWhiteSpace(diagnostic.Hint) ? string.Empty : $" Sugerencia: {diagnostic.Hint}";
        return $"[{diagnostic.Code}]{location} {diagnostic.Message}{detail}{hint}";
    }

    [RelayCommand]
    private void OpenEngineeringTools()
    {
        if (_engineeringService is null || _globalReferences is null || _workspaceService is null)
            return;
        var window = new DatabaseEngineeringWindow(this, _commandBus, _engineeringService,
            _globalReferences, _workspaceService, _openDocuments)
        {
            Owner = System.Windows.Application.Current?.MainWindow
        };
        window.Show();
    }

    private static string FormatSemanticDiagnostics(
        string sql,
        IReadOnlyList<SqlSemanticDiagnostic> diagnostics)
    {
        const int maximumVisible = 8;
        var lines = diagnostics.Take(maximumVisible)
            .Select(diagnostic => FormatSemanticDiagnostic(sql, diagnostic))
            .ToList();
        if (diagnostics.Count > maximumVisible)
            lines.Add($"… y {diagnostics.Count - maximumVisible} diagnóstico(s) adicional(es).");
        return "La consulta no se ejecutó porque contiene errores semánticos:" +
               Environment.NewLine + string.Join(Environment.NewLine, lines);
    }

    private static string FormatSemanticDiagnostic(string sql, SqlSemanticDiagnostic diagnostic)
    {
        var offset = Math.Clamp(diagnostic.Span.Start, 0, sql.Length);
        var line = 1;
        var column = 1;
        for (var index = 0; index < offset; index++)
        {
            if (sql[index] == '\n')
            {
                line++;
                column = 1;
            }
            else if (sql[index] != '\r')
            {
                column++;
            }
        }
        return $"[{diagnostic.Code}] Línea {line}, columna {column}: {diagnostic.Message}";
    }

    public async Task<DatabaseTable?> GetTableDetailAsync(string? schema, string table)
    {
        var connection = Document.Connection;
        var database = Document.Database;
        if (connection is null || string.IsNullOrEmpty(database))
            return null;

        var key = $"{connection.Id}|{database}|{schema ?? "public"}.{table}";
        if (_tableDetailCache.TryGetValue(key, out var cached))
            return cached;

        try
        {
            var detail = await _commandBus.SendAsync(new LoadTableDetailCommand(connection, database, schema ?? "public", table));
            _tableDetailCache[key] = detail;
            return detail;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>
    /// Captura inmutable para el analizador semántico en segundo plano. Evita que
    /// el binder enumere el caché mientras una carga lazy agrega otra tabla.
    /// </summary>
    public IReadOnlyList<DatabaseTable> GetCachedTableDetails()
        => _tableDetailCache.Values
            .Concat(_semanticDetailCache.Values)
            .GroupBy(table => $"{table.Schema.Value}.{table.Name.Value}", StringComparer.OrdinalIgnoreCase)
            .Select(group => group.OrderByDescending(table => table.Constraints.Count + table.Indexes.Count).First())
            .ToList();

    /// <summary>
    /// Carga lazy y deduplicada de columnas para el diagnóstico. Varias pasadas de
    /// debounce sobre la misma relación comparten una sola consulta al catálogo.
    /// </summary>
    public async Task<DatabaseTable?> GetSemanticRelationDetailAsync(
        string schema,
        string relation,
        CancellationToken cancellationToken = default)
    {
        var connection = Document.Connection;
        var database = Document.Database;
        if (connection is null || string.IsNullOrWhiteSpace(database)) return null;

        var key = $"{connection.Id}|{database}|{schema}.{relation}";
        if (_tableDetailCache.TryGetValue(key, out var complete)) return complete;
        if (_semanticDetailCache.TryGetValue(key, out var cached)) return cached;

        var lazy = _semanticDetailLoads.GetOrAdd(key, cacheKey => new Lazy<Task<DatabaseTable?>>(
            async () =>
            {
                try
                {
                    var detail = await _commandBus.SendAsync(new LoadRelationColumnsCommand(
                        connection, database, schema, relation), cancellationToken);
                    _semanticDetailCache[key] = detail;
                    return detail;
                }
                catch (OperationCanceledException) { throw; }
                catch { return null; }
                finally { _semanticDetailLoads.TryRemove(cacheKey, out _); }
            }, LazyThreadSafetyMode.ExecutionAndPublication));

        return await lazy.Value.WaitAsync(cancellationToken);
    }

    /// <summary>
    /// Acciones de tabla que el menú contextual del editor SQL puede disparar sobre el
    /// identificador bajo el cursor. Reutilizan los MISMOS comandos del Explorador de Bases
    /// de Datos (no duplican lógica): se construye un nodo de tabla sintético a partir del
    /// contexto del documento (conexión + base de datos) y se invoca el comando público
    /// correspondiente del <see cref="ObjectExplorerViewModel"/>.
    /// </summary>
    public enum EditorTableAction
    {
        OpenData,         // Abrir datos...     → editor de tabla, pestaña Datos
        OpenStructure,    // Ver estructura     → editor de tabla (Propiedades)
        OpenColumns,      // Ver columnas       → editor de tabla, pestaña Columnas
        ScriptCreate,     // Ir a definición → abre el DDL CREATE TABLE
        CopyName,         // Copiar nombre
        CopyFullName      // Copiar nombre completo (schema.table)
    }

    /// <summary>
    /// Invoca una acción de tabla del explorador sobre la tabla indicada, reutilizando la
    /// funcionalidad existente. Devuelve false (y muestra un mensaje) si el documento no tiene
    /// una conexión/base de datos activas sobre las que actuar.
    /// </summary>
    public bool TryInvokeTableAction(EditorTableAction action, string schema, string table)
    {
        var connection = Document.Connection;
        var database = Document.Database;
        if (connection is null || string.IsNullOrEmpty(database) || _objectExplorer is null)
        {
            AppDialog.Show(
                "Selecciona una conexión y una base de datos antes de usar esta opción.",
                "Acción de tabla", AppDialogButtons.Ok, AppDialogKind.Warning);
            return false;
        }

        // Nodo sintético con el contexto mínimo que los comandos del explorador necesitan:
        // DatabaseServer (envoltorio de la conexión) + base de datos + TableInfo(schema, name).
        var server = new DatabaseServer
        {
            Name = connection.Name,
            ProviderType = connection.ProviderType,
            Connection = connection
        };
        var node = new TreeNodeViewModel(table, NodeKind.Table, tag: new TableNodeContext(server, database, new TableInfo(schema, table)));
        var explorer = _objectExplorer();

        switch (action)
        {
            case EditorTableAction.OpenData:
                explorer.OpenEditDataCommand.Execute(node);
                break;
            case EditorTableAction.OpenStructure:
            case EditorTableAction.OpenColumns:
                // Ambas abren el editor de tabla unificado (su pestaña por defecto ya es Columnas,
                // que muestra la estructura completa: columnas, tipos, PK, restricciones, etc.).
                explorer.OpenTablePropertiesCommand.Execute(node);
                break;
            case EditorTableAction.ScriptCreate:
                explorer.GenerateTableScriptCommand.Execute((node, TableScriptKind.Create));
                break;
            case EditorTableAction.CopyName:
                explorer.CopyTableNameCommand.Execute(node);
                break;
            case EditorTableAction.CopyFullName:
                explorer.CopyFullTableNameCommand.Execute(node);
                break;
        }

        return true;
    }

    /// <summary>
    /// Abre la definición de una vista, rutina u otro objeto navegable reutilizando el
    /// mismo comando del Explorador. Las tablas conservan su ruta especializada porque
    /// pueden abrir Datos/Estructura además del DDL.
    /// </summary>
    public bool TryInvokeObjectDefinition(NodeKind kind, string schema, string name,
        string? identityArguments = null)
    {
        var connection = Document.Connection;
        var database = Document.Database;
        if (connection is null || string.IsNullOrEmpty(database) || _objectExplorer is null)
        {
            AppDialog.Show(
                "Selecciona una conexión y una base de datos antes de usar esta opción.",
                "Ir a definición", AppDialogButtons.Ok, AppDialogKind.Warning);
            return false;
        }

        var server = new DatabaseServer
        {
            Name = connection.Name,
            ProviderType = connection.ProviderType,
            Connection = connection
        };
        var node = new TreeNodeViewModel(name, kind,
            tag: new ExplorerObjectNodeContext(server, database, schema, name, kind,
                IdentityArguments: identityArguments));
        _objectExplorer().OpenObjectDefinitionCommand.Execute(node);
        return true;
    }
}
