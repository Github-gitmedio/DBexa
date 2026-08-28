using System.Collections.ObjectModel;
using System.Collections.Concurrent;
using System.Text;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Domain.Entities;
using System.Windows.Threading;

namespace DBPilot.Presentation.ViewModels;

public enum DatabaseBackupObjectDisposition
{
    Incluir,
    Excluir
}

public sealed class DatabaseToolLogBatchEventArgs(string text) : EventArgs
{
    public string Text { get; } = text;
}

public sealed record DatabaseBackupObjectCatalog(
    IReadOnlyList<string> Schemas,
    IReadOnlyList<TableInfo> Tables,
    IReadOnlyList<BackupCatalogObjectInfo>? Objects = null);

/// <summary>
/// Nodo reutilizable del selector de objetos. Los esquemas admiten un estado mixto y
/// propagan su selección a las tablas; las tablas recalculan el estado de su esquema.
/// </summary>
public sealed class DatabaseBackupObjectSelectionItemViewModel : ObservableObject
{
    private bool _synchronizing;
    private bool? _isSelected = false;
    private DatabaseBackupObjectDisposition _disposition = DatabaseBackupObjectDisposition.Incluir;
    private bool _isVisible = true;
    private bool _isExpanded;

    public DatabaseBackupObjectSelectionItemViewModel(
        string name,
        string qualifiedName,
        bool isSchema,
        string objectKind,
        bool canSelectDirectly = true,
        string? parentObject = null,
        DatabaseBackupObjectSelectionItemViewModel? parent = null)
    {
        Name = name;
        QualifiedName = qualifiedName;
        IsSchema = isSchema;
        ObjectKind = objectKind;
        CanSelectDirectly = canSelectDirectly;
        ParentObject = parentObject;
        Parent = parent;
    }

    public string Name { get; }
    public string QualifiedName { get; }
    public bool IsSchema { get; }
    public string ObjectKind { get; }
    public bool CanSelectDirectly { get; }
    public bool UsesParentSelection => !CanSelectDirectly;
    public string? ParentObject { get; }
    public DatabaseBackupObjectSelectionItemViewModel? Parent { get; }
    public ObservableCollection<DatabaseBackupObjectSelectionItemViewModel> Children { get; } = [];
    public string ObjectCountLabel => IsSchema ? $"{Children.Count} objeto(s)" : ObjectKind;
    public bool IsExplicitlySelected => IsSelected == true;
    public string SelectionHelp => CanSelectDirectly
        ? "Este objeto se puede filtrar directamente."
        : string.IsNullOrWhiteSpace(ParentObject)
            ? "PostgreSQL incluye este objeto al seleccionar su esquema."
            : $"PostgreSQL incluye este objeto junto con {ParentObject}.";
    public string ParentSelectionLabel => string.IsNullOrWhiteSpace(ParentObject) ? "Con esquema" : "Con tabla";
    public string IconKind => ObjectKind switch
    {
        "Vista" or "Vista materializada" => "Eye",
        "Secuencia" => "Numeric",
        "Función" => "Function",
        "Procedimiento" => "Play",
        "Trigger" => "Flash",
        "Tipo" or "Dominio" => "Shape",
        "Índice" => "Key",
        "Constraint" => "Link",
        "Política RLS" => "Shield",
        "Extensión" => "Puzzle",
        _ => "Table"
    };
    public bool IsExplicitGroupSelection { get; private set; }

    public bool? IsSelected
    {
        get => _isSelected;
        set
        {
            if (!SetProperty(ref _isSelected, value)) return;
            OnPropertyChanged(nameof(IsExplicitlySelected));

            if (IsSchema && !_synchronizing)
            {
                IsExplicitGroupSelection = value == true;
            }

            if (!_synchronizing && IsSchema && value is not null)
            {
                _synchronizing = true;
                foreach (var child in Children.Where(child => child.CanSelectDirectly))
                {
                    child.SetFromParent(value.Value, Disposition);
                }
                _synchronizing = false;
            }

            if (!_synchronizing) Parent?.RefreshFromChildren();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public DatabaseBackupObjectDisposition Disposition
    {
        get => _disposition;
        set
        {
            if (!SetProperty(ref _disposition, value)) return;

            if (!_synchronizing && IsSchema && IsSelected == true)
            {
                _synchronizing = true;
                foreach (var child in Children.Where(child => child.IsSelected == true))
                {
                    child.SetFromParent(true, value);
                }
                _synchronizing = false;
            }

            if (!_synchronizing) Parent?.RefreshFromChildren();
            SelectionChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    public bool IsVisible
    {
        get => _isVisible;
        private set => SetProperty(ref _isVisible, value);
    }

    public bool IsExpanded
    {
        get => _isExpanded;
        set => SetProperty(ref _isExpanded, value);
    }

    public event EventHandler? SelectionChanged;

    public void ApplyFilter(string? filter)
    {
        var normalized = filter?.Trim() ?? string.Empty;
        var directlyMatches = normalized.Length == 0
            || Name.Contains(normalized, StringComparison.OrdinalIgnoreCase)
            || QualifiedName.Contains(normalized, StringComparison.OrdinalIgnoreCase)
            || ObjectKind.Contains(normalized, StringComparison.OrdinalIgnoreCase);

        foreach (var child in Children)
        {
            child.ApplyFilter(directlyMatches ? string.Empty : normalized);
        }

        IsVisible = directlyMatches || Children.Any(child => child.IsVisible);
        if (normalized.Length > 0 && IsVisible) IsExpanded = true;
    }

    public void SetSelection(bool selected, DatabaseBackupObjectDisposition disposition)
    {
        if (!CanSelectDirectly) return;
        Disposition = disposition;
        IsSelected = selected;
    }

    public void NotifyChildrenLoaded() => OnPropertyChanged(nameof(ObjectCountLabel));

    private void SetFromParent(bool selected, DatabaseBackupObjectDisposition disposition)
    {
        _synchronizing = true;
        Disposition = disposition;
        IsSelected = selected;
        _synchronizing = false;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }

    private void RefreshFromChildren()
    {
        if (_synchronizing || Children.Count == 0) return;

        _synchronizing = true;
        IsExplicitGroupSelection = false;
        var selectableChildren = Children.Where(child => child.CanSelectDirectly).ToList();
        if (selectableChildren.Count == 0)
        {
            IsSelected = false;
            _synchronizing = false;
            SelectionChanged?.Invoke(this, EventArgs.Empty);
            return;
        }
        var selected = selectableChildren.Count(child => child.IsSelected == true);
        var unselected = selectableChildren.Count(child => child.IsSelected == false);
        var distinctDispositions = selectableChildren
            .Where(child => child.IsSelected == true)
            .Select(child => child.Disposition)
            .Distinct()
            .ToList();

        IsSelected = selected == selectableChildren.Count
            ? true
            : unselected == selectableChildren.Count
                ? false
                : null;
        if (distinctDispositions.Count == 1) Disposition = distinctDispositions[0];
        _synchronizing = false;
        SelectionChanged?.Invoke(this, EventArgs.Empty);
    }
}

public partial class DatabaseBackupRestoreViewModel : ObservableObject, IProgress<DatabaseToolProgress>, IDisposable
{
    private readonly Func<DatabaseBackupRestoreViewModel, CancellationToken, Task<DatabaseToolResult>> _execute;
    private readonly Func<CancellationToken, Task<DatabaseBackupObjectCatalog>>? _loadCatalog;
    private readonly SynchronizationContext? _uiContext;
    private readonly DispatcherTimer _progressTimer;
    private DatabaseToolProgress? _pendingProgress;
    private readonly ConcurrentQueue<string> _pendingLogLines = new();
    private int _receivedToolLogLine;
    private CancellationTokenSource? _cancellation;
    private readonly CancellationTokenSource _catalogCancellation = new();
    private bool _disposed;

    public DatabaseBackupRestoreViewModel(string database, bool isRestore,
        Func<DatabaseBackupRestoreViewModel, CancellationToken, Task<DatabaseToolResult>> execute,
        Func<CancellationToken, Task<DatabaseBackupObjectCatalog>>? loadCatalog = null)
    {
        Database = database;
        IsRestore = isRestore;
        _execute = execute;
        _loadCatalog = loadCatalog;
        _uiContext = SynchronizationContext.Current;
        SelectionDispositions = IsRestore
            ? [DatabaseBackupObjectDisposition.Incluir]
            : Enum.GetValues<DatabaseBackupObjectDisposition>();
        _progressTimer = new DispatcherTimer(DispatcherPriority.Background)
        {
            Interval = TimeSpan.FromMilliseconds(125)
        };
        _progressTimer.Tick += (_, _) => FlushProgress();
        _progressTimer.Start();
    }

    public string Database { get; }
    public bool IsRestore { get; }
    public string OperationTitle => IsRestore ? "Restaurar base de datos" : "Respaldar base de datos";
    public IReadOnlyList<DatabaseBackupFormat> Formats { get; } = Enum.GetValues<DatabaseBackupFormat>();
    public IReadOnlyList<DatabaseBackupContent> Contents { get; } = Enum.GetValues<DatabaseBackupContent>();
    public IReadOnlyList<int> JobChoices { get; } = [1, 2, 4, 8, 12, 16];
    public IReadOnlyList<DatabaseBackupObjectDisposition> SelectionDispositions { get; private set; } = [];
    public ObservableCollection<DatabaseToolIssue> Issues { get; } = [];
    public ObservableCollection<DatabaseBackupObjectSelectionItemViewModel> ObjectSchemas { get; } = [];

    [ObservableProperty] private string _filePath = string.Empty;
    [ObservableProperty] private DatabaseBackupFormat _format = DatabaseBackupFormat.Custom;
    [ObservableProperty] private DatabaseBackupContent _content = DatabaseBackupContent.Complete;
    [ObservableProperty] private int _compressionLevel = 6;
    [ObservableProperty] private int _jobs = 1;
    [ObservableProperty] private bool _includeBlobs = true;
    [ObservableProperty] private bool _includePrivileges = true;
    [ObservableProperty] private bool _includeOwner = true;
    [ObservableProperty] private bool _createDatabase;
    [ObservableProperty] private bool _useColumnInserts;
    [ObservableProperty] private bool _cleanBeforeRestore = true;
    [ObservableProperty] private bool _exitOnError = true;
    [ObservableProperty] private bool _singleTransaction = true;
    [ObservableProperty] private bool _verifyAfterRestore = true;
    [ObservableProperty] private bool _allowVersionMismatch;
    [ObservableProperty] private string _role = string.Empty;
    [ObservableProperty] private string _schemas = string.Empty;
    [ObservableProperty] private string _tables = string.Empty;
    [ObservableProperty] private string _excludedSchemas = string.Empty;
    [ObservableProperty] private string _excludedTables = string.Empty;
    [ObservableProperty] private string _toolDirectory = string.Empty;
    [ObservableProperty] private bool _isRunning;
    [ObservableProperty] private bool _hasCompleted;
    [ObservableProperty] private bool _wasSuccessful;
    [ObservableProperty] private string _statusText = "Configure la operación y revise las opciones antes de iniciar.";
    [ObservableProperty] private string _currentObject = string.Empty;
    [ObservableProperty] private string _logText = string.Empty;
    [ObservableProperty] private double _percentage;
    [ObservableProperty] private bool _hasPercentage;
    [ObservableProperty] private int _warningCount;
    [ObservableProperty] private int _errorCount;
    [ObservableProperty] private int _selectedOperationTabIndex;
    [ObservableProperty] private int _selectedProgressTabIndex;
    [ObservableProperty] private string _objectFilter = string.Empty;
    [ObservableProperty] private bool _isLoadingObjects;
    [ObservableProperty] private bool _hasLoadedObjects;
    [ObservableProperty] private bool _exportAllObjects = true;
    [ObservableProperty] private string _objectCatalogStatus = "Todos los objetos serán procesados. Active la selección personalizada sólo si necesita limitar el alcance.";

    public event EventHandler? RequestBrowse;
    public event EventHandler? RequestToolDirectory;
    public event EventHandler? RequestClose;
    public event EventHandler? LiveLogCleared;
    public event EventHandler<DatabaseToolLogBatchEventArgs>? LiveLogBatchAvailable;

    public bool UseCustomObjectSelection
    {
        get => !ExportAllObjects;
        set
        {
            if (value == !ExportAllObjects) return;
            ExportAllObjects = !value;
        }
    }

    public IReadOnlyList<string>? ParsedSchemas => ExportAllObjects
        ? null
        : MergeFilters(ParseList(Schemas), BuildSelectionFilters().IncludedSchemas);
    public IReadOnlyList<string>? ParsedTables => ExportAllObjects
        ? null
        : MergeFilters(ParseList(Tables), BuildSelectionFilters().IncludedTables);
    public IReadOnlyList<string>? ParsedExcludedSchemas => ExportAllObjects
        ? null
        : MergeFilters(ParseList(ExcludedSchemas), BuildSelectionFilters().ExcludedSchemas);
    public IReadOnlyList<string>? ParsedExcludedTables => ExportAllObjects
        ? null
        : MergeFilters(ParseList(ExcludedTables), BuildSelectionFilters().ExcludedTables);

    public string ObjectSelectionSummary
    {
        get
        {
            if (ExportAllObjects) return "Todos los objetos de la base de datos.";
            var filters = BuildSelectionFilters();
            var included = (MergeFilters(ParseList(Schemas), filters.IncludedSchemas)?.Count ?? 0)
                           + (MergeFilters(ParseList(Tables), filters.IncludedTables)?.Count ?? 0);
            var excluded = (MergeFilters(ParseList(ExcludedSchemas), filters.ExcludedSchemas)?.Count ?? 0)
                           + (MergeFilters(ParseList(ExcludedTables), filters.ExcludedTables)?.Count ?? 0);
            if (included == 0 && excluded == 0)
            {
                return "Sin filtros: se procesará toda la base de datos.";
            }

            return $"Filtros activos: {included} incluido(s) y {excluded} excluido(s).";
        }
    }

    [RelayCommand]
    private async Task LoadObjectsAsync()
    {
        if (HasLoadedObjects || IsLoadingObjects) return;
        if (_loadCatalog is null)
        {
            ObjectCatalogStatus = "El catálogo no está disponible; puede utilizar los patrones avanzados.";
            return;
        }

        IsLoadingObjects = true;
        ObjectCatalogStatus = "Cargando esquemas y objetos de la base activa…";
        try
        {
            var token = _catalogCancellation.Token;
            var catalog = _uiContext is null
                ? await _loadCatalog(token)
                : await Task.Run(async () => await _loadCatalog(token).ConfigureAwait(false), token);
            await PopulateCatalogAsync(catalog, token);
            HasLoadedObjects = true;
            var objectCount = ObjectSchemas.Sum(schema => schema.Children.Count);
            ObjectCatalogStatus = $"{ObjectSchemas.Count} esquema(s) y {objectCount} objeto(s) disponibles.";
        }
        catch (OperationCanceledException) when (_catalogCancellation.IsCancellationRequested)
        {
            ObjectCatalogStatus = "Carga del catálogo cancelada.";
        }
        catch (Exception ex)
        {
            ObjectCatalogStatus = $"No se pudo cargar el catálogo: {ex.Message}. Puede utilizar los patrones avanzados.";
        }
        finally
        {
            IsLoadingObjects = false;
        }
    }

    [RelayCommand]
    private void SelectAllObjects()
    {
        foreach (var schema in ObjectSchemas.Where(schema => schema.IsVisible))
        {
            var visibleChildren = schema.Children
                .Where(child => child.IsVisible && child.CanSelectDirectly)
                .ToList();
            if (string.IsNullOrWhiteSpace(ObjectFilter))
            {
                schema.SetSelection(true, DatabaseBackupObjectDisposition.Incluir);
                continue;
            }

            foreach (var item in visibleChildren)
            {
                item.SetSelection(true, DatabaseBackupObjectDisposition.Incluir);
            }
        }
        NotifySelectionChanged();
    }

    [RelayCommand]
    private void ClearObjectSelection()
    {
        foreach (var schema in ObjectSchemas)
        {
            schema.SetSelection(false, DatabaseBackupObjectDisposition.Incluir);
        }
        NotifySelectionChanged();
    }

    [RelayCommand]
    private void InvertObjectSelection()
    {
        foreach (var schema in ObjectSchemas.Where(schema => schema.IsVisible))
        {
            if (schema.Children.Count == 0)
            {
                schema.SetSelection(schema.IsSelected != true, DatabaseBackupObjectDisposition.Incluir);
                continue;
            }

            foreach (var item in schema.Children.Where(item => item.IsVisible && item.CanSelectDirectly))
            {
                item.SetSelection(item.IsSelected != true, DatabaseBackupObjectDisposition.Incluir);
            }
        }
        NotifySelectionChanged();
    }

    [RelayCommand]
    private void CollapseAllObjects()
    {
        foreach (var schema in ObjectSchemas) schema.IsExpanded = false;
    }

    [RelayCommand]
    private void Browse() => RequestBrowse?.Invoke(this, EventArgs.Empty);

    [RelayCommand]
    private void BrowseToolDirectory() => RequestToolDirectory?.Invoke(this, EventArgs.Empty);

    [RelayCommand(CanExecute = nameof(CanStart))]
    private async Task StartAsync()
    {
        if (!CanStart()) return;
        SelectedOperationTabIndex = 3;
        SelectedProgressTabIndex = 1;
        IsRunning = true;
        HasCompleted = false;
        WasSuccessful = false;
        LogText = string.Empty;
        while (_pendingLogLines.TryDequeue(out _)) { }
        Interlocked.Exchange(ref _receivedToolLogLine, 0);
        LiveLogCleared?.Invoke(this, EventArgs.Empty);
        _pendingLogLines.Enqueue($"[{DateTime.Now:HH:mm:ss}] Iniciando: {OperationTitle} · {Database}");
        Issues.Clear();
        CurrentObject = string.Empty;
        WarningCount = ErrorCount = 0;
        _cancellation = new CancellationTokenSource();
        StartCommand.NotifyCanExecuteChanged();
        try
        {
            var result = await _execute(this, _cancellation.Token);
            FlushProgress(flushAllLogLines: true);
            WasSuccessful = result.Success;
            HasCompleted = true;
            StatusText = result.Message;
            LogText = result.Details ?? string.Empty;
            if (Interlocked.CompareExchange(ref _receivedToolLogLine, 0, 0) == 0
                && !string.IsNullOrWhiteSpace(result.Details))
                PublishLogText(result.Details);
            if (string.IsNullOrWhiteSpace(result.Details) && !result.Success)
                PublishLogText(result.Message);
            var issues = result.Issues ?? [];
            foreach (var issue in issues) Issues.Add(issue);
            WarningCount = issues.Count(issue => issue.Severity == DatabaseToolIssueSeverity.Warning);
            ErrorCount = issues.Count(issue => issue.Severity == DatabaseToolIssueSeverity.Error);
        }
        catch (OperationCanceledException)
        {
            FlushProgress(flushAllLogLines: true);
            HasCompleted = true;
            StatusText = "Operación cancelada. La base original se conservó cuando se utilizó restauración segura.";
            PublishLogText($"[{DateTime.Now:HH:mm:ss}] {StatusText}");
        }
        catch (Exception ex)
        {
            FlushProgress(flushAllLogLines: true);
            HasCompleted = true;
            StatusText = $"No se pudo completar la operación: {ex.Message}";
            LogText = ex.ToString();
            PublishLogText(ex.ToString());
            ErrorCount = 1;
        }
        finally
        {
            IsRunning = false;
            _cancellation?.Dispose();
            _cancellation = null;
            StartCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanStart() => !IsRunning
                               && !string.IsNullOrWhiteSpace(FilePath)
                               && (ExportAllObjects || HasLoadedObjects || HasManualObjectFilters());

    partial void OnFilePathChanged(string value) => StartCommand.NotifyCanExecuteChanged();

    partial void OnObjectFilterChanged(string value)
    {
        foreach (var schema in ObjectSchemas) schema.ApplyFilter(value);
    }

    partial void OnSchemasChanged(string value)
    {
        NotifySelectionChanged();
        StartCommand.NotifyCanExecuteChanged();
    }

    partial void OnTablesChanged(string value)
    {
        NotifySelectionChanged();
        StartCommand.NotifyCanExecuteChanged();
    }

    partial void OnExcludedSchemasChanged(string value)
    {
        NotifySelectionChanged();
        StartCommand.NotifyCanExecuteChanged();
    }

    partial void OnExcludedTablesChanged(string value)
    {
        NotifySelectionChanged();
        StartCommand.NotifyCanExecuteChanged();
    }

    partial void OnExportAllObjectsChanged(bool value)
    {
        OnPropertyChanged(nameof(UseCustomObjectSelection));
        NotifySelectionChanged();
        StartCommand.NotifyCanExecuteChanged();
        if (!value && !HasLoadedObjects && !IsLoadingObjects)
            _ = LoadObjectsCommand.ExecuteAsync(null);
    }

    partial void OnIsLoadingObjectsChanged(bool value) => StartCommand.NotifyCanExecuteChanged();
    partial void OnHasLoadedObjectsChanged(bool value) => StartCommand.NotifyCanExecuteChanged();

    [RelayCommand(CanExecute = nameof(IsRunning))]
    private void Cancel() => _cancellation?.Cancel();

    partial void OnIsRunningChanged(bool value) => CancelCommand.NotifyCanExecuteChanged();

    [RelayCommand]
    private void Close()
    {
        if (!IsRunning) RequestClose?.Invoke(this, EventArgs.Empty);
    }

    public void Report(DatabaseToolProgress value)
    {
        if (!string.IsNullOrWhiteSpace(value.LogLine))
        {
            _pendingLogLines.Enqueue(value.LogLine);
            Interlocked.Exchange(ref _receivedToolLogLine, 1);
        }
        Interlocked.Exchange(ref _pendingProgress, value);
    }

    private void FlushProgress(bool flushAllLogLines = false)
    {
        var progress = Interlocked.Exchange(ref _pendingProgress, null);
        if (progress is not null)
        {
            StatusText = progress.Message;
            CurrentObject = progress.CurrentObject ?? string.Empty;
            HasPercentage = progress.Percentage is not null;
            Percentage = progress.Percentage ?? 0;
        }

        var batch = new StringBuilder();
        var maximumLines = flushAllLogLines ? int.MaxValue : 400;
        var count = 0;
        while (count < maximumLines && _pendingLogLines.TryDequeue(out var line))
        {
            if (batch.Length > 0) batch.AppendLine();
            batch.Append(line);
            count++;
        }
        if (batch.Length > 0) PublishLogText(batch.ToString());
    }

    private void PublishLogText(string text)
    {
        if (string.IsNullOrWhiteSpace(text)) return;
        LiveLogBatchAvailable?.Invoke(this, new DatabaseToolLogBatchEventArgs(text + Environment.NewLine));
    }

    private static IReadOnlyList<string>? ParseList(string? text)
    {
        if (string.IsNullOrWhiteSpace(text)) return null;
        var values = text.Split([',', ';', '\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Distinct(StringComparer.OrdinalIgnoreCase).ToList();
        return values.Count == 0 ? null : values;
    }

    private bool HasManualObjectFilters() =>
        ParseList(Schemas) is not null
        || ParseList(Tables) is not null
        || ParseList(ExcludedSchemas) is not null
        || ParseList(ExcludedTables) is not null;

    private async Task PopulateCatalogAsync(DatabaseBackupObjectCatalog catalog, CancellationToken cancellationToken)
    {
        SelectionDispositions = IsRestore
            ? [DatabaseBackupObjectDisposition.Incluir]
            : Enum.GetValues<DatabaseBackupObjectDisposition>();
        OnPropertyChanged(nameof(SelectionDispositions));

        var schemas = _uiContext is null
            ? BuildCatalogNodes(catalog, cancellationToken)
            : await Task.Run(() => BuildCatalogNodes(catalog, cancellationToken), cancellationToken);

        ObjectSchemas.Clear();
        foreach (var schema in schemas) ObjectSchemas.Add(schema);
        foreach (var schema in ObjectSchemas) schema.ApplyFilter(ObjectFilter);
        NotifySelectionChanged();
    }

    private List<DatabaseBackupObjectSelectionItemViewModel> BuildCatalogNodes(
        DatabaseBackupObjectCatalog catalog,
        CancellationToken cancellationToken)
    {

        var catalogObjects = catalog.Tables.Select(table => new BackupCatalogObjectInfo(
                table.Schema,
                table.Name,
                table.IsPartition ? "Partition" : table.Kind,
                table.ParentName,
                CanFilterAsRelation: true))
            .Concat(catalog.Objects ?? [])
            .DistinctBy(item => $"{item.Schema}\u001f{item.Kind}\u001f{item.Name}\u001f{item.ParentName}\u001f{item.IdentityArguments}",
                StringComparer.OrdinalIgnoreCase)
            .ToList();

        var schemaNames = catalog.Schemas
            .Concat(catalogObjects.Select(item => item.Schema))
            .Where(schema => !string.IsNullOrWhiteSpace(schema))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .OrderBy(schema => schema, StringComparer.OrdinalIgnoreCase);

        var schemas = new List<DatabaseBackupObjectSelectionItemViewModel>();
        foreach (var schemaName in schemaNames)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var schema = new DatabaseBackupObjectSelectionItemViewModel(
                schemaName, schemaName, true, "Esquema");
            schema.SelectionChanged += OnObjectSelectionChanged;

            foreach (var catalogObject in catalogObjects
                         .Where(item => string.Equals(item.Schema, schemaName, StringComparison.OrdinalIgnoreCase))
                         .OrderBy(item => ObjectKindOrder(item.Kind))
                         .ThenBy(item => item.Name, StringComparer.OrdinalIgnoreCase)
                         .ThenBy(item => item.IdentityArguments, StringComparer.OrdinalIgnoreCase))
            {
                var displayName = FormatCatalogObjectName(catalogObject);
                var item = new DatabaseBackupObjectSelectionItemViewModel(
                    displayName,
                    $"{catalogObject.Schema}.{displayName}",
                    false,
                    FriendlyObjectKind(catalogObject.Kind),
                    catalogObject.CanFilterAsRelation,
                    catalogObject.ParentName,
                    schema);
                item.SelectionChanged += OnObjectSelectionChanged;
                schema.Children.Add(item);
            }

            schema.NotifyChildrenLoaded();
            schemas.Add(schema);
        }
        return schemas;
    }

    private void OnObjectSelectionChanged(object? sender, EventArgs e) => NotifySelectionChanged();

    private void NotifySelectionChanged()
    {
        OnPropertyChanged(nameof(ParsedSchemas));
        OnPropertyChanged(nameof(ParsedTables));
        OnPropertyChanged(nameof(ParsedExcludedSchemas));
        OnPropertyChanged(nameof(ParsedExcludedTables));
        OnPropertyChanged(nameof(ObjectSelectionSummary));
    }

    private (List<string> IncludedSchemas, List<string> IncludedTables,
        List<string> ExcludedSchemas, List<string> ExcludedTables) BuildSelectionFilters()
    {
        var includedSchemas = new List<string>();
        var includedTables = new List<string>();
        var excludedSchemas = new List<string>();
        var excludedTables = new List<string>();

        foreach (var schema in ObjectSchemas)
        {
            if (schema.IsSelected == true && schema.IsExplicitGroupSelection)
            {
                AddByDisposition(schema.Disposition, schema.QualifiedName, includedSchemas, excludedSchemas);
                continue;
            }

            foreach (var item in schema.Children.Where(item => item.IsSelected == true && item.CanSelectDirectly))
            {
                AddByDisposition(item.Disposition, item.QualifiedName, includedTables, excludedTables);
            }
        }

        return (includedSchemas, includedTables, excludedSchemas, excludedTables);
    }

    private static void AddByDisposition(DatabaseBackupObjectDisposition disposition, string value,
        ICollection<string> included, ICollection<string> excluded)
    {
        if (disposition == DatabaseBackupObjectDisposition.Incluir) included.Add(value);
        else excluded.Add(value);
    }

    private static IReadOnlyList<string>? MergeFilters(IReadOnlyList<string>? manual, IReadOnlyList<string> selected)
    {
        var merged = (manual ?? [])
            .Concat(selected)
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToList();
        return merged.Count == 0 ? null : merged;
    }

    private static int ObjectKindOrder(string kind) => kind.ToLowerInvariant() switch
    {
        "table" or "unloggedtable" or "partitionedtable" or "foreigntable" or "partition" => 0,
        "view" => 1,
        "materializedview" => 2,
        "sequence" => 3,
        "function" => 4,
        "procedure" => 5,
        "trigger" => 6,
        "index" => 7,
        "constraint" => 8,
        "policy" => 9,
        "usertype" or "domain" => 10,
        "extension" => 11,
        _ => 20
    };

    private static string FormatCatalogObjectName(BackupCatalogObjectInfo item)
    {
        if (item.Kind is "Function" or "Procedure")
            return $"{item.Name}({item.IdentityArguments ?? string.Empty})";
        return item.Name;
    }

    private static string FriendlyObjectKind(string kind)
    {
        return kind.ToLowerInvariant() switch
        {
            "view" or "v" => "Vista",
            "materialized view" or "materializedview" or "m" => "Vista materializada",
            "foreign table" or "foreigntable" or "f" => "Tabla externa",
            "partitioned table" or "partitionedtable" or "p" => "Tabla particionada",
            "partition" => "Partición",
            "unloggedtable" => "Tabla no registrada",
            "sequence" => "Secuencia",
            "function" => "Función",
            "procedure" => "Procedimiento",
            "trigger" => "Trigger",
            "usertype" => "Tipo",
            "domain" => "Dominio",
            "index" => "Índice",
            "constraint" => "Constraint",
            "policy" => "Política RLS",
            "extension" => "Extensión",
            _ => "Tabla"
        };
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        _progressTimer.Stop();
        _catalogCancellation.Cancel();
        _catalogCancellation.Dispose();
        _cancellation?.Cancel();
        _cancellation?.Dispose();
    }
}
