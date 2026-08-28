using System.Collections.ObjectModel;
using System.Collections.Specialized;
using System.Data;
using System.Globalization;
using System.IO;
using System.Runtime.CompilerServices;
using System.Text.Json;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Export;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Presentation.Filtering;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.Services;
using DBPilot.Plugins;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;

namespace DBPilot.Presentation.ViewModels;

public enum ResultPageNavigation { First, Previous, Next, Last }

public sealed record ResultExportSource(
    Func<long, int, CancellationToken, Task<QueryResult>> LoadPageAsync,
    string? TargetTable);

public sealed record ResultExportFormatOption(
    QueryResultExportFormat Format,
    string Name,
    string Group,
    PackIconKind Icon,
    string Extension,
    string Filter);

/// <summary>
/// Backs the SSMS-style Results / Messages / Execution Plan / Statistics tab group.
/// The native WPF DataGrid is preferred initially (see DBPilot.DataGrid requirement);
/// swapping it for Extended WPF Toolkit later only touches the View, not this ViewModel.
/// </summary>
public partial class ResultsViewModel : ObservableObject
{
    private readonly Dictionary<string, string> _columnFilters = [];
    private string? _advancedFilterExpression;
    private FilterGroupNode? _advancedFilterModel;
    private FilterBuilderDialogViewModel? _advancedFilterDialog;
    private Func<FilterGroupNode?, Task>? _resultFilterApplier;
    private bool _preserveAdvancedFilterOnNextDisplay;
    private Func<ResultPageNavigation, long, int, Task>? _resultPageLoader;
    private readonly Dictionary<Guid, (DataView View, int RowCount)> _resultViewCache = [];
    private CancellationTokenSource? _resultPreparationCancellation;
    private CancellationTokenSource? _resultExportCancellation;
    private ResultExportSource? _resultExportSource;
    private ResultEditSource? _resultEditSource;
    private long _resultPreparationVersion;
    private long _planHistoryVersion;
    private bool _applyingPagingMetadata;
    private string _performanceStatisticsText = string.Empty;
    private readonly ExecutionPlanHistoryService? _planHistoryService;
    private readonly IPluginRegistry? _pluginRegistry;
    private Guid? _messageEditorSessionId;
    private string? _messageSourceSql;
    private ResultMessageSeverity? _nextMessageSeverity;

    public ResultsViewModel(EditorSettingsService? editorSettings = null,
        ExecutionPlanHistoryService? planHistoryService = null,
        IPluginRegistry? pluginRegistry = null)
    {
        Messages.CollectionChanged += OnMessagesCollectionChanged;
        _planHistoryService = planHistoryService;
        _pluginRegistry = pluginRegistry;
        if (_pluginRegistry is not null)
            _pluginRegistry.Changed += OnPluginRegistryChanged;
        _selectedExportFormat = ExportFormats.First(option => option.Format == QueryResultExportFormat.Csv);

        if (editorSettings is null)
            return;

        _resultPageSize = editorSettings.Current.ResultPageSize;
        editorSettings.RegisterWeak(this,
            static (viewModel, preferences) => viewModel.ApplyPaginationPreferences(preferences));
    }

    private void ApplyPaginationPreferences(EditorPreferences preferences)
    {
        if (ResultPageSize != preferences.ResultPageSize)
            ResultPageSize = preferences.ResultPageSize;
    }

    public static IReadOnlyList<int> ResultPageSizes { get; } = [25, 50, 100, 500, 1000];
    public bool HasCSharpClassExporter => FindCSharpClassExporter() is not null;
    /// <summary>Acciones aportadas por plugins para la barra de resultados, en su orden declarado.</summary>
    public IReadOnlyList<PluginVisualActionDescriptor> ResultToolbarPluginActions => _pluginRegistry?.VisualActions
        .Where(action => (action.Location & PluginLocation.ResultsToolbar) != 0)
        .OrderBy(action => action.Order).ThenBy(action => action.Title, StringComparer.CurrentCulture)
        .ToArray() ?? [];
    /// <summary>Mantiene el botón histórico para DLLs anteriores al contrato de acciones visuales.</summary>
    public bool ShowLegacyCSharpCopyAction => HasCSharpClassExporter &&
        !ResultToolbarPluginActions.Any(action => string.Equals(action.Id, "dbpilot.table-class-exporter.copy-csharp", StringComparison.Ordinal));

    private void OnPluginRegistryChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HasCSharpClassExporter));
        OnPropertyChanged(nameof(ResultToolbarPluginActions));
        OnPropertyChanged(nameof(ShowLegacyCSharpCopyAction));
        CopyCSharpClassCommand.NotifyCanExecuteChanged();
        SaveCSharpClassCommand.NotifyCanExecuteChanged();
        ExecuteResultPluginActionCommand.NotifyCanExecuteChanged();
    }

    public static IReadOnlyList<ResultExportFormatOption> ExportFormats { get; } =
    [
        new(QueryResultExportFormat.SqlInserts, "SQL Inserts", "SQL", PackIconKind.DatabaseExportOutline, "sql", "Scripts SQL (*.sql)|*.sql"),
        new(QueryResultExportFormat.SqlUpdates, "SQL Updates", "SQL", PackIconKind.DatabaseEditOutline, "sql", "Scripts SQL (*.sql)|*.sql"),
        new(QueryResultExportFormat.WhereClause, "Where Clause", "SQL", PackIconKind.FilterOutline, "sql", "Scripts SQL (*.sql)|*.sql"),
        new(QueryResultExportFormat.Excel, "Excel (xlsx)", "Hoja de cálculo", PackIconKind.MicrosoftExcel, "xlsx", "Libro de Excel (*.xlsx)|*.xlsx"),
        new(QueryResultExportFormat.Csv, "CSV", "Texto delimitado", PackIconKind.FileCsvOutline, "csv", "CSV (*.csv)|*.csv"),
        new(QueryResultExportFormat.Tsv, "TSV", "Texto delimitado", PackIconKind.FileDelimitedOutline, "tsv", "TSV (*.tsv)|*.tsv"),
        new(QueryResultExportFormat.PipeSeparated, "Pipe-separated", "Texto delimitado", PackIconKind.FileDelimitedOutline, "txt", "Texto separado por | (*.txt)|*.txt"),
        new(QueryResultExportFormat.SemicolonSeparated, "Semicolon-separated", "Texto delimitado", PackIconKind.FileDelimitedOutline, "csv", "Texto separado por ; (*.csv)|*.csv"),
        new(QueryResultExportFormat.Json, "JSON", "Estructurado y web", PackIconKind.CodeJson, "json", "JSON (*.json)|*.json"),
        new(QueryResultExportFormat.Xml, "XML", "Estructurado y web", PackIconKind.Xml, "xml", "XML (*.xml)|*.xml"),
        new(QueryResultExportFormat.Html, "HTML", "Estructurado y web", PackIconKind.LanguageHtml5, "html", "HTML (*.html)|*.html"),
        new(QueryResultExportFormat.HtmlJavaScript, "HTML (js)", "Estructurado y web", PackIconKind.CodeBlockHtml, "html", "HTML con JavaScript (*.html)|*.html")
    ];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportResultsCommand))]
    private ResultExportFormatOption? _selectedExportFormat;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportResultsCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelResultExportCommand))]
    private bool _isExporting;

    [ObservableProperty]
    private string _exportProgressText = string.Empty;

    [ObservableProperty]
    private DataView? _resultsView;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(AddResultRowCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyResultChangesCommand))]
    [NotifyCanExecuteChangedFor(nameof(RevertResultChangesCommand))]
    private bool _isResultEditable;

    [ObservableProperty] private string _resultEditTarget = string.Empty;
    [ObservableProperty] private string _resultEditStatus = string.Empty;
    [ObservableProperty] private bool _hasPendingResultChanges;
    [ObservableProperty] private bool _isApplyingResultChanges;

    public ObservableCollection<string> ResultColumns { get; } = [];
    public IReadOnlyList<string> AggregateOperations { get; } = ["COUNT", "SUM", "AVG", "MIN", "MAX"];
    [ObservableProperty] private string? _selectedGroupColumn;
    [ObservableProperty] private string? _selectedAggregateColumn;
    [ObservableProperty] private string _selectedAggregateOperation = "COUNT";
    [ObservableProperty] private bool _isQuickAnalysisVisible;
    [ObservableProperty] private bool _isQuickAnalysisBusy;
    [ObservableProperty] private double _maxQuickAnalysisValue = 1;
    public ObservableCollection<QuickResultAnalysisItem> QuickAnalysisItems { get; } = [];

    [ObservableProperty]
    private string _advancedFilterSummary = "Sin filtro personalizado";

    public bool HasAdvancedFilter => _advancedFilterModel is not null;

    public ObservableCollection<QueryResult> ResultSets { get; } = [];
    private Guid? _visibleExecutionBatchId;

    [ObservableProperty]
    private QueryResult? _selectedResultSet;

    [ObservableProperty]
    private int _activeTabIndex;

    [ObservableProperty]
    private string _statisticsText = string.Empty;

    [ObservableProperty]
    private string _performanceAnalysisStatus = "Sin diagnóstico operativo";

    [ObservableProperty]
    private bool _hasOperationalPerformanceAnalysis;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportExecutionPlanCommand))]
    [NotifyCanExecuteChangedFor(nameof(ApplyExecutionPlanJsonCommand))]
    private string _executionPlanText = string.Empty;

    [ObservableProperty]
    private string _executionPlanEmptyMessage = "Ejecute Explain en la barra superior para analizar la consulta y generar su mapa de operadores.";

    [ObservableProperty]
    private string _executionPlanSummary = "Sin plan disponible";

    [ObservableProperty]
    private string _executionPlanModeText = "Sin plan";

    [ObservableProperty]
    private string _executionPlanOperatorCountText = "0";

    [ObservableProperty]
    private string _executionPlanCostText = "—";

    [ObservableProperty]
    private string _executionPlanDurationText = "—";

    [ObservableProperty]
    private string _executionPlanHighestImpactText = "—";

    [ObservableProperty]
    private string _executionPlanComparisonText = "Ejecute dos planes para comparar costo, tiempo y operadores.";

    [ObservableProperty]
    private string _executionPlanSearchText = string.Empty;

    [ObservableProperty]
    private bool _isFlameGraph;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(ExportExecutionPlanCommand))]
    private bool _hasExecutionPlan;

    [ObservableProperty]
    private bool _hasExecutionPlanComparison;

    [ObservableProperty]
    private bool _hasExecutionPlanRegression;

    [ObservableProperty]
    private string _executionPlanRegressionText = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FirstResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousResultPageCommand))]
    private bool _hasPreviousResultPage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(NextResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(LastResultPageCommand))]
    private bool _hasNextResultPage;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FirstResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(LastResultPageCommand))]
    private bool _isLoadingResultPage;

    [ObservableProperty]
    private long _currentResultPage = 1;

    [ObservableProperty]
    private long _currentResultOffset;

    [ObservableProperty]
    private int _resultPageSize = 1000;

    [ObservableProperty]
    private long? _totalResultRowsEstimate;

    [ObservableProperty]
    private bool _isTotalResultRowsEstimated;

    [ObservableProperty]
    private int _currentResultRowCount;

    [ObservableProperty]
    private bool _isResultPagingAvailable;

    [ObservableProperty]
    private string _resultRangeLabel = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(FirstResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(PreviousResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(NextResultPageCommand))]
    [NotifyCanExecuteChangedFor(nameof(LastResultPageCommand))]
    private bool _isPreparingResults;

    public long ResultPageCount => ResultPageSize <= 0
        ? 1
        : TotalResultRowsEstimate is > 0
            ? Math.Max(1, (TotalResultRowsEstimate.Value + ResultPageSize - 1) / ResultPageSize)
            : Math.Max(1, CurrentResultPage + (HasNextResultPage ? 1 : 0));

    public string ResultPageLabel =>
        $"Página {Plain(CurrentResultPage)} de {(IsTotalResultRowsEstimated ? "~" : string.Empty)}{Plain(ResultPageCount)}";

    public string ResultRowCountLabel => TotalResultRowsEstimate is > 0
        ? $"{(IsTotalResultRowsEstimated ? "~" : string.Empty)}{Plain(TotalResultRowsEstimate.Value)} registro(s)"
        : $"{Plain(CurrentResultRowCount)} registro(s) en esta página";

    public string ResultCompactRangeLabel => CurrentResultRowCount > 0
        ? $"{Plain(CurrentResultOffset + 1)}-{Plain(CurrentResultOffset + CurrentResultRowCount)}"
        : "0-0";

    public string ResultPaginatorTotalLabel => TotalResultRowsEstimate is > 0
        ? $"de {(IsTotalResultRowsEstimated ? "~" : string.Empty)}{Plain(TotalResultRowsEstimate.Value)}"
        : "de —";

    public bool IsResultBusy => IsLoadingResultPage || IsPreparingResults || IsExporting;

    public double ResultRowHeaderWidth
    {
        get
        {
            var largestVisibleNumber = Math.Max(1,
                CurrentResultOffset + Math.Max(CurrentResultRowCount, 1));
            return RowNumberLayout.CompactWidth(largestVisibleNumber);
        }
    }

    public ObservableCollection<ExecutionPlanNodeViewModel> ExecutionPlanNodes { get; } = [];
    public ObservableCollection<string> ExecutionPlanRecommendations { get; } = [];
    public ObservableCollection<StoredExecutionPlan> ExecutionPlanHistory { get; } = [];
    private ExecutionPlanSnapshot? _lastExecutionPlan;
    private string? _lastExecutionPlanFingerprint;

    /// <summary>Texto original de los mensajes. Se conserva por compatibilidad interna.</summary>
    public ObservableCollection<string> Messages { get; } = [];

    /// <summary>Mensajes enriquecidos que consume la pestaña Messages.</summary>
    public ObservableCollection<ResultMessageItem> MessageItems { get; } = [];

    /// <summary>Solicita que la ventana principal active el editor que produjo el diagnóstico.</summary>
    public event EventHandler<ResultMessageItem>? MessageNavigationRequested;

    /// <summary>Cancela la conversión de una página grande sin bloquear el Dispatcher.</summary>
    public void CancelPreparation() => CancelSafely(_resultPreparationCancellation);

    [RelayCommand]
    private void NavigateMessage(ResultMessageItem? message)
    {
        if (message?.CanNavigate == true)
            MessageNavigationRequested?.Invoke(this, message);
    }

    [RelayCommand]
    private static void CopyMessage(ResultMessageItem? message)
    {
        if (string.IsNullOrWhiteSpace(message?.Text)) return;
        try { System.Windows.Clipboard.SetText(message.Text); }
        catch { /* El portapapeles puede estar ocupado temporalmente. */ }
    }

    private void OnMessagesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action == NotifyCollectionChangedAction.Reset)
        {
            MessageItems.Clear();
            _nextMessageSeverity = null;
            return;
        }

        if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems is null) return;
        foreach (var message in e.NewItems.OfType<string>())
        {
            MessageItems.Add(ResultMessageItem.Create(message, _messageEditorSessionId,
                _messageSourceSql, _nextMessageSeverity));
            _nextMessageSeverity = null;
        }
    }

    private void AddMessage(string message, ResultMessageSeverity? severity = null)
    {
        _nextMessageSeverity = severity;
        Messages.Add(message);
    }

    public void Display(
        QueryResult result,
        Func<ResultPageNavigation, long, int, Task>? resultPageLoader = null,
        ResultExportSource? resultExportSource = null,
        Func<FilterGroupNode?, Task>? resultFilterApplier = null,
        ResultEditSource? resultEditSource = null)
    {
        // La primera sentencia que termina en un lote concurrente reemplaza la ejecución
        // anterior. Las demás sentencias del mismo lote se agregan y permanecen disponibles
        // en el selector, aunque completen en un orden distinto.
        var appendConcurrentExecution = result.ExecutionBatchId is { } batchId &&
                                        _visibleExecutionBatchId == batchId &&
                                        ResultSets.Count > 0;
        var preservedResultSets = appendConcurrentExecution ? ResultSets.ToArray() : [];
        _visibleExecutionBatchId = result.ExecutionBatchId;
        _messageEditorSessionId = result.EditorSessionId;
        _messageSourceSql = result.SourceSql;
        CancelSafely(Interlocked.Exchange(ref _resultPreparationCancellation, null));
        _resultViewCache.Clear();
        _resultPageLoader = resultPageLoader;
        _resultExportSource = resultExportSource;
        _resultFilterApplier = resultFilterApplier;
        _resultEditSource = resultEditSource;
        IsResultEditable = resultEditSource is not null;
        ResultEditTarget = resultEditSource?.TargetTable ?? "Resultado de solo lectura";
        ResultEditStatus = resultEditSource is null
            ? "La consulta no es un SELECT * simple sobre una tabla con clave primaria."
            : $"Edición segura habilitada sobre {resultEditSource.TargetTable}.";
        HasPendingResultChanges = false;
        QuickAnalysisItems.Clear();
        if (_preserveAdvancedFilterOnNextDisplay)
        {
            _preserveAdvancedFilterOnNextDisplay = false;
        }
        else
        {
            _advancedFilterExpression = null;
            _advancedFilterModel = null;
            _advancedFilterDialog = null;
            AdvancedFilterSummary = "Sin filtro personalizado";
            OnPropertyChanged(nameof(HasAdvancedFilter));
        }
        Messages.Clear();
        ExecutionPlanNodes.Clear();
        ExecutionPlanRecommendations.Clear();
        ExecutionPlanText = string.Empty;
        ExecutionPlanSummary = "Sin plan disponible";
        ExecutionPlanModeText = "Sin plan";
        ExecutionPlanOperatorCountText = "0";
        ExecutionPlanCostText = "—";
        ExecutionPlanDurationText = "—";
        ExecutionPlanHighestImpactText = "—";
        ExecutionPlanSearchText = string.Empty;
        HasExecutionPlanRegression = false;
        ExecutionPlanRegressionText = string.Empty;
        HasExecutionPlan = false;
        ExecutionPlanEmptyMessage = "Ejecute Explain en la barra superior para analizar la consulta y generar su mapa de operadores.";
        HasOperationalPerformanceAnalysis = result.PerformanceAnalysis is not null;
        PerformanceAnalysisStatus = result.PerformanceAnalysis?.StatusMessage ?? "Sin diagnóstico operativo";
        _performanceStatisticsText = BuildPerformanceStatistics(result.PerformanceAnalysis);
        foreach (var message in result.Messages)
            Messages.Add(message);

        if (result.Status == QueryExecutionStatus.Failed && result.ErrorMessage is not null)
            AddMessage(result.ErrorMessage, ResultMessageSeverity.Error);

        if (!string.IsNullOrWhiteSpace(result.ExecutionPlanJson))
        {
            try
            {
                var fingerprint = ExecutionPlanHistoryService.Fingerprint(result.SourceSql);
                var snapshot = LoadExecutionPlan(result.ExecutionPlanJson, updateHistory: true, fingerprint);
                if (_planHistoryService is not null && !string.IsNullOrWhiteSpace(result.SourceSql))
                {
                    var version = Interlocked.Increment(ref _planHistoryVersion);
                    _ = PersistAndComparePlanAsync(result, snapshot, fingerprint, version);
                }
                ActiveTabIndex = 2;
            }
            catch (JsonException)
            {
                Messages.Add("No se pudo interpretar el plan JSON devuelto por PostgreSQL.");
                ExecutionPlanEmptyMessage = "PostgreSQL devolvió un plan que no pudo interpretarse. Revise la pestaña Messages.";
                ActiveTabIndex = 1;
            }
        }

        if (result.PerformanceAnalysis is { } performance)
        {
            foreach (var recommendation in performance.Recommendations)
                if (!ExecutionPlanRecommendations.Contains(recommendation))
                    ExecutionPlanRecommendations.Add(recommendation);
        }

        ResultSets.Clear();
        foreach (var preserved in preservedResultSets)
            ResultSets.Add(preserved);
        foreach (var resultSet in result.ResultSets.Count > 0 ? result.ResultSets : [result])
        {
            if (ResultSets.All(existing => existing.Id != resultSet.Id))
                ResultSets.Add(resultSet);
        }

        if (appendConcurrentExecution)
        {
            var ordered = ResultSets
                .OrderBy(item => item.ExecutionOrdinal)
                .ThenBy(item => item.Title, StringComparer.CurrentCultureIgnoreCase)
                .ToArray();
            ResultSets.Clear();
            foreach (var item in ordered)
                ResultSets.Add(item);
        }

        var hasTabularResult = ResultSets.Any(resultSet => resultSet.ColumnNames.Count > 0);
        ActiveTabIndex = ExecutionPlanNodes.Count > 0
            ? 2
            : result.Status == QueryExecutionStatus.Failed || (!hasTabularResult && Messages.Count > 0)
                ? 1
                : 0;

        SelectedResultSet = (result.ResultSets.Count > 0 ? result.ResultSets.LastOrDefault() : result)
                            ?? ResultSets.LastOrDefault();
        if (SelectedResultSet is null)
            _ = DisplayResultSetAsync(result);

        var pageSize = result.ResultPageSize.GetValueOrDefault();
        var currentRowCount = result.Rows.Count;
        _applyingPagingMetadata = true;
        try
        {
            ResultPageSize = pageSize > 0 ? pageSize : Math.Max(1, currentRowCount);
            CurrentResultOffset = result.ResultOffset;
            CurrentResultPage = pageSize > 0 ? result.ResultOffset / pageSize + 1 : 1;
            TotalResultRowsEstimate = result.TotalRowsEstimate;
            IsTotalResultRowsEstimated = result.IsTotalRowsEstimated;
            CurrentResultRowCount = currentRowCount;
            IsResultPagingAvailable = resultPageLoader is not null && pageSize > 0;
            HasPreviousResultPage = IsResultPagingAvailable && result.ResultOffset > 0;
            HasNextResultPage = IsResultPagingAvailable && result.HasMoreRows;
        }
        finally
        {
            _applyingPagingMetadata = false;
        }

        ResultRangeLabel = pageSize > 0 && currentRowCount > 0
            ? $"Filas {Plain(result.ResultOffset + 1)}–{Plain(result.ResultOffset + currentRowCount)}" +
              (result.TotalRowsEstimate is > 0
                  ? $" de {(result.IsTotalRowsEstimated ? "~" : string.Empty)}{Plain(result.TotalRowsEstimate.Value)}"
                  : string.Empty)
            : string.Empty;
        NotifyResultPagingProperties();
    }

    [RelayCommand(CanExecute = nameof(CanExportExecutionPlan))]
    private async Task ExportExecutionPlanAsync()
    {
        var dialog = new SaveFileDialog
        {
            Title = "Exportar plan de ejecución PostgreSQL",
            FileName = $"plan_ejecucion_{DateTime.Now:yyyyMMdd_HHmmss}.json",
            DefaultExt = "json",
            AddExtension = true,
            Filter = "Plan JSON (*.json)|*.json|Todos los archivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true)
            return;

        try
        {
            await File.WriteAllTextAsync(dialog.FileName, ExecutionPlanText);
            Messages.Add($"Plan exportado a {dialog.FileName}");
        }
        catch (Exception ex)
        {
            Messages.Add($"No se pudo exportar el plan: {ex.Message}");
        }
    }

    private bool CanExportExecutionPlan() => HasExecutionPlan && !string.IsNullOrWhiteSpace(ExecutionPlanText);

    [RelayCommand(CanExecute = nameof(CanApplyExecutionPlanJson))]
    private void ApplyExecutionPlanJson()
    {
        try
        {
            LoadExecutionPlan(ExecutionPlanText, updateHistory: false);
            Messages.Add("El JSON editado se aplicó al mapa del plan.");
        }
        catch (JsonException ex)
        {
            Messages.Add($"JSON del plan no válido: {ex.Message}");
        }
    }

    private bool CanApplyExecutionPlanJson() => !string.IsNullOrWhiteSpace(ExecutionPlanText);

    private ExecutionPlanSnapshot LoadExecutionPlan(string json, bool updateHistory,
        string? fingerprint = null)
    {
        var roots = ExecutionPlanNodeViewModel.Parse(json);
        using var document = JsonDocument.Parse(json);
        var formatted = JsonSerializer.Serialize(document, new JsonSerializerOptions { WriteIndented = true });
        var snapshot = BuildExecutionPlanSnapshot(document.RootElement, roots);

        ExecutionPlanNodes.Clear();
        foreach (var node in roots)
            ExecutionPlanNodes.Add(node);
        ExecutionPlanRecommendations.Clear();
        foreach (var recommendation in ExecutionPlanNodeViewModel.BuildRecommendations(roots))
            ExecutionPlanRecommendations.Add(recommendation);

        ExecutionPlanText = formatted;
        ExecutionPlanEmptyMessage = roots.Count == 0 ? "El JSON no contiene un nodo Plan." : string.Empty;
        HasExecutionPlan = roots.Count > 0;
        ExecutionPlanSummary = BuildPlanSummary(snapshot);
        ExecutionPlanModeText = snapshot.IsAnalyzed ? "ANALYZE · REAL" : "PLAN ESTIMADO";
        ExecutionPlanOperatorCountText = snapshot.OperatorCount.ToString(CultureInfo.InvariantCulture);
        ExecutionPlanCostText = snapshot.TotalCost.ToString("N2", CultureInfo.CurrentCulture);
        ExecutionPlanDurationText = snapshot.IsAnalyzed
            ? $"{snapshot.ExecutionTime:N2} ms"
            : "Sin ejecutar";
        ExecutionPlanHighestImpactText = snapshot.HighestImpactOperator;

        if (updateHistory)
        {
            if (_lastExecutionPlan is not null && _lastExecutionPlanFingerprint == fingerprint)
            {
                var comparison = ComparePlans(_lastExecutionPlan, snapshot);
                ExecutionPlanComparisonText = comparison.Text;
                HasExecutionPlanComparison = true;
                HasExecutionPlanRegression = comparison.IsRegression;
                ExecutionPlanRegressionText = comparison.RegressionText;
            }
            else
            {
                ExecutionPlanComparisonText = "Este es el primer plan. Ejecute otro para habilitar la comparación automática.";
                HasExecutionPlanComparison = false;
            }
            _lastExecutionPlan = snapshot;
            _lastExecutionPlanFingerprint = fingerprint;
        }
        return snapshot;
    }

    private static ExecutionPlanSnapshot BuildExecutionPlanSnapshot(
        JsonElement rootElement, IReadOnlyList<ExecutionPlanNodeViewModel> roots)
    {
        var envelope = rootElement.ValueKind == JsonValueKind.Array && rootElement.GetArrayLength() > 0
            ? rootElement[0]
            : rootElement;
        var flattened = ExecutionPlanNodeViewModel.Flatten(roots).ToList();
        var root = roots.FirstOrDefault();
        var impactCandidates = flattened.Count > 1 ? flattened.Skip(1) : flattened;
        return new ExecutionPlanSnapshot(
            root?.TotalCost ?? 0,
            JsonNumber(envelope, "Planning Time"),
            JsonNumber(envelope, "Execution Time"),
            flattened.Count,
            root?.HasActualStatistics == true,
            impactCandidates.MaxBy(node => node.ImpactPercentage)?.Title ?? "—",
            BuildNodeSnapshots(roots));
    }

    private static string BuildPlanSummary(ExecutionPlanSnapshot plan)
    {
        var mode = plan.IsAnalyzed ? "Ejecutado (ANALYZE)" : "Estimado, sin ejecutar";
        var timing = plan.IsAnalyzed
            ? $" · ejecución {plan.ExecutionTime:N2} ms"
            : string.Empty;
        return $"{mode} · {plan.OperatorCount:N0} operador(es) · costo {plan.TotalCost:N2}{timing} · mayor impacto: {plan.HighestImpactOperator}";
    }

    private static PlanComparisonResult ComparePlans(ExecutionPlanSnapshot previous, ExecutionPlanSnapshot current)
    {
        var costDelta = Delta(previous.TotalCost, current.TotalCost);
        var operatorDelta = current.OperatorCount - previous.OperatorCount;
        var time = previous.ExecutionTime > 0 && current.ExecutionTime > 0
            ? $" · tiempo {Delta(previous.ExecutionTime, current.ExecutionTime)}"
            : " · tiempo no comparable (se requieren dos EXPLAIN ANALYZE)";
        var previousNodes = previous.Nodes.ToDictionary(node => node.Path, StringComparer.Ordinal);
        var currentNodes = current.Nodes.ToDictionary(node => node.Path, StringComparer.Ordinal);
        var replacements = currentNodes.Values.Where(node => previousNodes.TryGetValue(node.Path, out var old) &&
                                                              old.Signature != node.Signature)
            .Select(node => $"{node.Path}: {previousNodes[node.Path].NodeType} → {node.NodeType}").Take(3).ToArray();
        var added = currentNodes.Keys.Except(previousNodes.Keys, StringComparer.Ordinal).Count();
        var removed = previousNodes.Keys.Except(currentNodes.Keys, StringComparer.Ordinal).Count();
        var structural = replacements.Length == 0 && added == 0 && removed == 0
            ? "estructura estable nodo por nodo"
            : $"estructura: {replacements.Length} reemplazo(s), +{added}/-{removed} nodo(s)" +
              (replacements.Length > 0 ? $" [{string.Join("; ", replacements)}]" : string.Empty);
        var timeRegression = previous.ExecutionTime > 0 && current.ExecutionTime > previous.ExecutionTime * 1.20 &&
                             current.ExecutionTime - previous.ExecutionTime >= 10;
        var costRegression = previous.TotalCost > 0 && current.TotalCost > previous.TotalCost * 1.25;
        var isRegression = timeRegression || costRegression;
        var regression = isRegression
            ? $"Regresión detectada: {(timeRegression ? $"tiempo {Delta(previous.ExecutionTime, current.ExecutionTime)}" : string.Empty)}" +
              (timeRegression && costRegression ? " · " : string.Empty) +
              (costRegression ? $"costo {Delta(previous.TotalCost, current.TotalCost)}" : string.Empty)
            : string.Empty;
        return new PlanComparisonResult(
            $"Plan actual vs. comparable: costo {costDelta}{time} · operadores {(operatorDelta >= 0 ? "+" : string.Empty)}{operatorDelta} · {structural}.",
            isRegression, regression);
    }

    private static IReadOnlyList<ExecutionPlanNodeSnapshot> BuildNodeSnapshots(
        IReadOnlyList<ExecutionPlanNodeViewModel> roots)
    {
        var nodes = new List<ExecutionPlanNodeSnapshot>();
        for (var index = 0; index < roots.Count; index++) Walk(roots[index], index.ToString(CultureInfo.InvariantCulture));
        return nodes;

        void Walk(ExecutionPlanNodeViewModel node, string path)
        {
            var signature = $"{node.NodeType}|{node.QualifiedRelation}|{node.Index}|{node.JoinType}|{node.Strategy}";
            nodes.Add(new ExecutionPlanNodeSnapshot(path, signature, node.NodeType, node.QualifiedRelation,
                node.TotalCost, node.EffectiveTime, node.EstimatedRows, node.ActualRows));
            for (var child = 0; child < node.Children.Count; child++)
                Walk(node.Children[child], $"{path}.{child}");
        }
    }

    private async Task PersistAndComparePlanAsync(QueryResult result, ExecutionPlanSnapshot snapshot,
        string fingerprint, long version)
    {
        if (_planHistoryService is null) return;
        try
        {
            var previous = (await _planHistoryService.GetAsync(result.ConnectionId, result.DatabaseName,
                fingerprint)).FirstOrDefault();
            if (version != Volatile.Read(ref _planHistoryVersion)) return;
            if (previous is not null)
            {
                var previousRoots = ExecutionPlanNodeViewModel.Parse(previous.PlanJson);
                using var previousDocument = JsonDocument.Parse(previous.PlanJson);
                var previousSnapshot = BuildExecutionPlanSnapshot(previousDocument.RootElement, previousRoots);
                var comparison = ComparePlans(previousSnapshot, snapshot);
                ExecutionPlanComparisonText = comparison.Text;
                HasExecutionPlanComparison = true;
                HasExecutionPlanRegression = comparison.IsRegression;
                ExecutionPlanRegressionText = comparison.RegressionText;
            }

            await _planHistoryService.RecordAsync(new StoredExecutionPlan(
                Guid.NewGuid(), DateTime.UtcNow, result.ConnectionId, result.DatabaseName, fingerprint,
                BuildSqlPreview(result.SourceSql),
                ExecutionPlanText, snapshot.TotalCost, snapshot.ExecutionTime, snapshot.OperatorCount,
                snapshot.IsAnalyzed));
            var history = await _planHistoryService.GetAsync(result.ConnectionId, result.DatabaseName);
            if (version != Volatile.Read(ref _planHistoryVersion)) return;
            ExecutionPlanHistory.Clear();
            foreach (var entry in history.Take(12)) ExecutionPlanHistory.Add(entry);
        }
        catch (Exception ex)
        {
            Messages.Add($"No se pudo actualizar el historial persistente de planes: {ex.Message}");
        }
    }

    private static string BuildSqlPreview(string? sql)
    {
        var preview = (sql ?? string.Empty).Replace('\r', ' ').Replace('\n', ' ').Trim();
        return preview.Length <= 160 ? preview : preview[..160];
    }

    [RelayCommand]
    private void LoadStoredExecutionPlan(StoredExecutionPlan? entry)
    {
        if (entry is null) return;
        LoadExecutionPlan(entry.PlanJson, updateHistory: false);
        ExecutionPlanSummary += $" · historial {entry.CapturedAtUtc.ToLocalTime():g}";
    }

    private static string Delta(double previous, double current)
    {
        if (previous <= 0)
            return "sin base previa";
        var percent = (current - previous) / previous * 100;
        return $"{(percent >= 0 ? "+" : string.Empty)}{percent:N1}%";
    }

    private static double JsonNumber(JsonElement element, string property) =>
        element.ValueKind == JsonValueKind.Object && element.TryGetProperty(property, out var value) && value.TryGetDouble(out var number)
            ? number
            : 0;

    private sealed record ExecutionPlanSnapshot(
        double TotalCost,
        double PlanningTime,
        double ExecutionTime,
        int OperatorCount,
        bool IsAnalyzed,
        string HighestImpactOperator,
        IReadOnlyList<ExecutionPlanNodeSnapshot> Nodes);

    private sealed record ExecutionPlanNodeSnapshot(string Path, string Signature, string NodeType,
        string? Relation, double Cost, double Time, long EstimatedRows, long ActualRows);

    private sealed record PlanComparisonResult(string Text, bool IsRegression, string RegressionText);

    [RelayCommand(CanExecute = nameof(CanLoadPreviousResultPage))]
    private Task FirstResultPageAsync() => LoadResultPageAsync(ResultPageNavigation.First, 0);

    [RelayCommand(CanExecute = nameof(CanLoadPreviousResultPage))]
    private Task PreviousResultPageAsync() => LoadResultPageAsync(ResultPageNavigation.Previous, Math.Max(0, CurrentResultPage - 2));

    [RelayCommand(CanExecute = nameof(CanLoadNextResultPage))]
    private Task NextResultPageAsync() => LoadResultPageAsync(ResultPageNavigation.Next, CurrentResultPage);

    [RelayCommand(CanExecute = nameof(CanLoadNextResultPage))]
    private Task LastResultPageAsync() => LoadResultPageAsync(ResultPageNavigation.Last, Math.Max(0, ResultPageCount - 1));

    private bool CanLoadPreviousResultPage() => HasPreviousResultPage && !IsLoadingResultPage && !IsPreparingResults && _resultPageLoader is not null;
    private bool CanLoadNextResultPage() => HasNextResultPage && !IsLoadingResultPage && !IsPreparingResults && _resultPageLoader is not null;

    private async Task LoadResultPageAsync(ResultPageNavigation navigation, long zeroBasedPage)
    {
        if (_resultPageLoader is null)
            return;

        IsLoadingResultPage = true;
        try { await _resultPageLoader(navigation, zeroBasedPage, ResultPageSize); }
        finally { IsLoadingResultPage = false; }
    }

    partial void OnResultPageSizeChanged(int value)
    {
        NotifyResultPagingProperties();
        if (!_applyingPagingMetadata && _resultPageLoader is not null && value > 0)
            _ = LoadResultPageAsync(ResultPageNavigation.First, 0);
    }

    partial void OnCurrentResultPageChanged(long value) => NotifyResultPagingProperties();
    partial void OnIsLoadingResultPageChanged(bool value) => OnPropertyChanged(nameof(IsResultBusy));
    partial void OnIsPreparingResultsChanged(bool value) => OnPropertyChanged(nameof(IsResultBusy));
    partial void OnTotalResultRowsEstimateChanged(long? value) => NotifyResultPagingProperties();
    partial void OnIsTotalResultRowsEstimatedChanged(bool value) => NotifyResultPagingProperties();
    partial void OnCurrentResultOffsetChanged(long value) => NotifyResultPagingProperties();
    partial void OnCurrentResultRowCountChanged(int value) => NotifyResultPagingProperties();
    partial void OnHasNextResultPageChanged(bool value) => NotifyResultPagingProperties();

    private void NotifyResultPagingProperties()
    {
        OnPropertyChanged(nameof(ResultPageCount));
        OnPropertyChanged(nameof(ResultPageLabel));
        OnPropertyChanged(nameof(ResultRowCountLabel));
        OnPropertyChanged(nameof(ResultCompactRangeLabel));
        OnPropertyChanged(nameof(ResultPaginatorTotalLabel));
        OnPropertyChanged(nameof(ResultRowHeaderWidth));
    }

    /// <summary>Convierte el índice local virtualizado en posición absoluta del resultado.</summary>
    public long GetAbsoluteRowNumber(int zeroBasedRowIndex) =>
        CurrentResultOffset + Math.Max(0, zeroBasedRowIndex) + 1;

    private static string Plain(long value) => value.ToString(CultureInfo.InvariantCulture);
    private static string Plain(int value) => value.ToString(CultureInfo.InvariantCulture);

    partial void OnSelectedResultSetChanged(QueryResult? value)
    {
        ExportResultsCommand.NotifyCanExecuteChanged();
        CopyCSharpClassCommand.NotifyCanExecuteChanged();
        SaveCSharpClassCommand.NotifyCanExecuteChanged();
        if (value is not null)
            _ = DisplayResultSetAsync(value);
    }

    partial void OnIsExportingChanged(bool value) => OnPropertyChanged(nameof(IsResultBusy));

    [RelayCommand(CanExecute = nameof(CanExportResults))]
    private async Task ExportResultsAsync()
    {
        if (SelectedResultSet is not { ColumnNames.Count: > 0 } selected || SelectedExportFormat is null)
            return;

        var option = SelectedExportFormat;
        var dialog = new SaveFileDialog
        {
            Title = "Exportar todos los resultados",
            FileName = $"resultados_{DateTime.Now:yyyyMMdd_HHmmss}.{option.Extension}",
            DefaultExt = option.Extension,
            AddExtension = true,
            Filter = $"{option.Filter}|Todos los archivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true)
            return;

        var destination = dialog.FileName;
        var directory = Path.GetDirectoryName(destination) ?? Environment.CurrentDirectory;
        var partialPath = Path.Combine(directory, $".{Path.GetFileName(destination)}.{Guid.NewGuid():N}.dbpilot-partial");
        var cancellation = new CancellationTokenSource();
        _resultExportCancellation = cancellation;
        IsExporting = true;
        ExportProgressText = "Preparando exportación…";
        var progress = new Progress<long>(count => ExportProgressText = $"Exportando {Plain(count)} filas…");

        try
        {
            var rows = _resultExportSource is null
                ? ReadLoadedRowsAsync(cancellation.Token)
                : ReadAllRowsAsync(
                    _resultExportSource,
                    selected.ColumnNames,
                    Math.Max(0, ResultSets.IndexOf(selected)),
                    cancellation.Token);
            var count = await QueryResultExportWriter.WriteAsync(
                partialPath,
                option.Format,
                selected.ColumnNames,
                rows,
                _resultExportSource?.TargetTable,
                progress,
                cancellation.Token);

            File.Move(partialPath, destination, overwrite: true);
            ExportProgressText = $"Exportación completada: {Plain(count)} filas";
            Messages.Add($"Se exportaron {Plain(count)} filas a {destination}");
        }
        catch (OperationCanceledException)
        {
            ExportProgressText = "Exportación cancelada";
            Messages.Add("La exportación de resultados fue cancelada.");
        }
        catch (Exception ex)
        {
            ExportProgressText = "Error al exportar";
            Messages.Add($"No se pudieron exportar los resultados: {ex.Message}");
        }
        finally
        {
            try { if (File.Exists(partialPath)) File.Delete(partialPath); }
            catch { /* El archivo temporal se limpiará manualmente si el sistema lo mantiene bloqueado. */ }
            _resultExportCancellation = null;
            cancellation.Dispose();
            IsExporting = false;
        }
    }

    private bool CanExportResults() =>
        !IsExporting && SelectedExportFormat is not null && SelectedResultSet is { ColumnNames.Count: > 0 };

    [RelayCommand(CanExecute = nameof(CanCancelResultExport))]
    private void CancelResultExport() => _resultExportCancellation?.Cancel();

    private bool CanCancelResultExport() => IsExporting && _resultExportCancellation is not null;

    [RelayCommand(CanExecute = nameof(CanExecuteResultPluginAction))]
    private async Task ExecuteResultPluginActionAsync(PluginVisualActionDescriptor? action)
    {
        if (action is null || SelectedResultSet is not { ColumnNames.Count: > 0 } result)
            return;

        var context = new PluginActionContext(
            PluginLocation.ResultsToolbar,
            PluginActionContextKind.QueryResult,
            result,
            result.DatabaseName);
        if (!action.CanExecute(context))
        {
            Messages.Add($"La acción '{action.Title}' no está disponible para el resultado actual.");
            return;
        }

        try
        {
            var outcome = await action.Execute(context);
            if (!string.IsNullOrWhiteSpace(outcome.ClipboardText))
                System.Windows.Clipboard.SetText(outcome.ClipboardText);
            if (!string.IsNullOrWhiteSpace(outcome.Message))
                Messages.Add(outcome.Message);
        }
        catch (Exception exception)
        {
            Messages.Add($"El complemento no pudo ejecutar '{action.Title}': {exception.Message}");
        }
    }

    private bool CanExecuteResultPluginAction(PluginVisualActionDescriptor? action) =>
        action is not null && SelectedResultSet is { ColumnNames.Count: > 0 } result &&
        action.CanExecute(new PluginActionContext(PluginLocation.ResultsToolbar, PluginActionContextKind.QueryResult, result, result.DatabaseName));

    [RelayCommand(CanExecute = nameof(CanGenerateCSharpClass))]
    private void CopyCSharpClass()
    {
        if (!TryGenerateCSharpClass(out var source)) return;
        System.Windows.Clipboard.SetText(source);
        Messages.Add("Clase C# generada por el complemento y copiada al portapapeles.");
    }

    [RelayCommand(CanExecute = nameof(CanGenerateCSharpClass))]
    private void SaveCSharpClass()
    {
        if (!TryGenerateCSharpClass(out var source)) return;
        var dialog = new SaveFileDialog
        {
            Title = "Guardar clase C# generada",
            FileName = $"{GetCSharpClassBaseName()}.cs",
            DefaultExt = "cs",
            AddExtension = true,
            Filter = "Clase C# (*.cs)|*.cs|Todos los archivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        File.WriteAllText(dialog.FileName, source);
        Messages.Add($"Clase C# generada por el complemento: {dialog.FileName}");
    }

    private bool CanGenerateCSharpClass() => SelectedResultSet is { ColumnNames.Count: > 0 } && HasCSharpClassExporter;

    private bool TryGenerateCSharpClass(out string source)
    {
        source = string.Empty;
        var exporter = FindCSharpClassExporter();
        if (exporter is null || SelectedResultSet is not { ColumnNames.Count: > 0 } selected)
            return false;

        try
        {
            var result = new QueryResult
            {
                Title = GetCSharpClassBaseName(),
                ColumnNames = [.. selected.ColumnNames],
                ColumnDataTypes = [.. selected.ColumnDataTypes],
                ColumnNullable = [.. selected.ColumnNullable]
            };
            source = System.Text.Encoding.UTF8.GetString(exporter.Export(result));
            return !string.IsNullOrWhiteSpace(source);
        }
        catch (Exception exception)
        {
            Messages.Add($"El complemento no pudo generar la clase C#: {exception.Message}");
            return false;
        }
    }

    private ExporterDescriptor? FindCSharpClassExporter() => _pluginRegistry?.Exporters.FirstOrDefault(exporter =>
        string.Equals(exporter.FileExtension.TrimStart('.'), "cs", StringComparison.OrdinalIgnoreCase));

    private string GetCSharpClassBaseName()
    {
        var target = _resultExportSource?.TargetTable;
        if (!string.IsNullOrWhiteSpace(target)) return target.Split('.').Last();
        return SelectedResultSet?.Title is { Length: > 0 } title && !title.StartsWith("Resultado", StringComparison.OrdinalIgnoreCase)
            ? title : "ResultModel";
    }

    private async IAsyncEnumerable<IReadOnlyList<object?>> ReadAllRowsAsync(
        ResultExportSource source,
        IReadOnlyList<string> expectedColumns,
        int selectedResultSetIndex,
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        const int exportPageSize = 10_000;
        long offset = 0;
        while (true)
        {
            cancellationToken.ThrowIfCancellationRequested();
            var page = await source.LoadPageAsync(offset, exportPageSize, cancellationToken).ConfigureAwait(false);
            if (page.Status == QueryExecutionStatus.Cancelled)
                throw new OperationCanceledException(cancellationToken);
            if (page.Status == QueryExecutionStatus.Failed)
                throw new InvalidOperationException(page.ErrorMessage ?? "La consulta de exportación devolvió un error.");

            var tabularSets = page.ResultSets.Where(set => set.ColumnNames.Count > 0).ToList();
            var resultSet = tabularSets.ElementAtOrDefault(selectedResultSetIndex)
                            ?? tabularSets.LastOrDefault()
                            ?? page;
            if (resultSet.ColumnNames.Count != expectedColumns.Count)
                throw new InvalidOperationException("La estructura del resultado cambió durante la exportación.");

            foreach (var row in resultSet.Rows)
            {
                cancellationToken.ThrowIfCancellationRequested();
                yield return row;
            }

            var rowCount = resultSet.Rows.Count;
            offset += rowCount;
            if (rowCount == 0 || !(resultSet.HasMoreRows || page.HasMoreRows))
                yield break;
        }
    }

    private async IAsyncEnumerable<IReadOnlyList<object?>> ReadLoadedRowsAsync(
        [EnumeratorCancellation] CancellationToken cancellationToken)
    {
        if (ResultsView?.Table is not { } table)
            yield break;

        foreach (DataRow row in table.Rows)
        {
            cancellationToken.ThrowIfCancellationRequested();
            yield return row.ItemArray.Select(value => value is DBNull ? null : value).ToArray();
        }
        await Task.CompletedTask;
    }

    private async Task DisplayResultSetAsync(QueryResult result)
    {
        _columnFilters.Clear();

        var version = Interlocked.Increment(ref _resultPreparationVersion);
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _resultPreparationCancellation, cancellation);
        previous?.Cancel();
        IsPreparingResults = true;

        try
        {
            (DataView View, int RowCount) prepared;
            if (!_resultViewCache.TryGetValue(result.Id, out prepared))
            {
                var preparation = await Task.Run(() => BuildResultsView(result, _resultEditSource, cancellation.Token));
                if (preparation.IsCancelled || cancellation.IsCancellationRequested ||
                    version != Volatile.Read(ref _resultPreparationVersion))
                {
                    preparation.View?.Table?.Dispose();
                    return;
                }

                prepared = (preparation.View!, preparation.RowCount);
                _resultViewCache[result.Id] = prepared;

                // El DataTable ya conserva los valores. Se libera la lista cruda para evitar
                // mantener dos copias de una página de un millón de filas.
                result.Rows.Clear();
                result.Rows.TrimExcess();
            }

            ResultsView = prepared.View;
            var table = prepared.View.Table
                        ?? throw new InvalidOperationException("La vista preparada no contiene una tabla de resultados.");
            ResultColumns.Clear();
            foreach (DataColumn column in table.Columns) ResultColumns.Add(column.ColumnName);
            SelectedGroupColumn = ResultColumns.FirstOrDefault();
            SelectedAggregateColumn = ResultColumns.FirstOrDefault(column =>
                IsNumericType(table.Columns[column]!.DataType)) ?? ResultColumns.FirstOrDefault();
            table.RowChanged -= OnEditableResultRowChanged;
            table.RowDeleted -= OnEditableResultRowChanged;
            table.RowChanged += OnEditableResultRowChanged;
            table.RowDeleted += OnEditableResultRowChanged;
            UpdatePendingResultChanges();
            StatisticsText = $"Rows: {prepared.RowCount}{(result.IsTruncated ? " (limitado)" : string.Empty)}    " +
                             $"Affected: {result.RowsAffected}    Duration: {result.Duration.TotalMilliseconds:N0} ms    Status: {result.Status}" +
                             _performanceStatisticsText;
        }
        catch (Exception ex)
        {
            if (version == Volatile.Read(ref _resultPreparationVersion))
                Messages.Add($"No se pudo preparar la grilla de resultados: {ex.Message}");
        }
        finally
        {
            if (version == Volatile.Read(ref _resultPreparationVersion))
                IsPreparingResults = false;
            Interlocked.CompareExchange(ref _resultPreparationCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private static string BuildPerformanceStatistics(QueryPerformanceAnalysis? analysis)
    {
        if (analysis is null)
            return string.Empty;
        var text = $"{Environment.NewLine}{Environment.NewLine}ANÁLISIS POSTGRESQL REAL{Environment.NewLine}" +
                   $"{analysis.StatusMessage}{Environment.NewLine}";
        if (analysis.StatementStatistics is { } statistics)
        {
            text += $"Query ID: {statistics.QueryId}{Environment.NewLine}" +
                    $"Llamadas: {statistics.Calls:N0}{Environment.NewLine}" +
                    $"Tiempo medio: {statistics.MeanExecutionTime:N3} ms{Environment.NewLine}" +
                    $"Tiempo total de ejecución: {statistics.TotalExecutionTime:N3} ms{Environment.NewLine}" +
                    $"Tiempo total de planificación: {statistics.TotalPlanTime:N3} ms{Environment.NewLine}" +
                    $"Filas acumuladas: {statistics.Rows:N0}{Environment.NewLine}" +
                    $"Hit ratio compartido: {statistics.CacheHitPercentage:N2}%{Environment.NewLine}" +
                    $"Bloques hit/leídos: {statistics.SharedBlocksHit:N0}/{statistics.SharedBlocksRead:N0}{Environment.NewLine}" +
                    $"Bloques temporales escritos: {statistics.TempBlocksWritten:N0}{Environment.NewLine}" +
                    $"Tiempo de lectura/escritura: {statistics.BlockReadTime:N3}/{statistics.BlockWriteTime:N3} ms{Environment.NewLine}";
        }
        if (analysis.HypotheticalIndexes.Count > 0)
        {
            text += $"{Environment.NewLine}ÍNDICES HIPOTÉTICOS CONFIRMADOS{Environment.NewLine}";
            foreach (var finding in analysis.HypotheticalIndexes)
                text += $"{finding.Definition} · costo {finding.OriginalCost:N2} → {finding.HypotheticalCost:N2} " +
                        $"({finding.ImprovementPercentage:N1}%){Environment.NewLine}";
        }
        if (analysis.OperatorStatistics is { Count: > 0 })
        {
            text += $"{Environment.NewLine}ESTADÍSTICAS POR OPERADOR{Environment.NewLine}";
            foreach (var item in analysis.OperatorStatistics
                         .OrderByDescending(item => item.ExclusiveTime).Take(20))
                text += $"{item.Path} · {item.NodeType} {item.Relation} · total {item.ActualTime:N3} ms · " +
                        $"propio {item.ExclusiveTime:N3} ms · filas {item.ActualRows:N0}/{item.EstimatedRows:N0} · " +
                        $"estimación {item.EstimationFactor:N1}×{Environment.NewLine}";
        }
        if (analysis.AdvancedIndexRecommendations is { Count: > 0 })
        {
            text += $"{Environment.NewLine}ASESOR DE ÍNDICES VALIDADO{Environment.NewLine}";
            foreach (var item in analysis.AdvancedIndexRecommendations)
                text += $"{item.Definition} · mejora {item.ImprovementPercentage:N1}% · {item.Evidence}{Environment.NewLine}";
        }
        return text;
    }

    private static ResultViewPreparation BuildResultsView(
        QueryResult result,
        ResultEditSource? editSource,
        CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
            return ResultViewPreparation.Cancelled;

        var rowCount = result.Rows.Count;
        var table = new DataTable { MinimumCapacity = rowCount };
        var displayColumnNames = BuildUniqueColumnNames(result.ColumnNames);
        for (var i = 0; i < result.ColumnNames.Count; i++)
        {
            if (cancellationToken.IsCancellationRequested)
            {
                table.Dispose();
                return ResultViewPreparation.Cancelled;
            }

            var column = table.Columns.Add(displayColumnNames[i], InferColumnType(result.Rows, i));
            // Conserva el nombre informado por PostgreSQL para diagnóstico, aunque DataTable
            // necesite una etiqueta única para enlazar cada columna a la grilla.
            column.ExtendedProperties["PostgreSqlColumnName"] = result.ColumnNames[i];
            var databaseName = result.ColumnNames[i];
            column.ExtendedProperties["IsResultEditable"] = editSource?.EditableColumns.Contains(
                databaseName, StringComparer.OrdinalIgnoreCase) == true;
            column.ExtendedProperties["IsResultKey"] = editSource?.KeyColumns.Contains(
                databaseName, StringComparer.OrdinalIgnoreCase) == true;
            column.ReadOnly = editSource is null || editSource.EditableColumns.Contains(
                databaseName, StringComparer.OrdinalIgnoreCase) == false;
        }

        var wasCancelled = false;
        table.BeginLoadData();
        try
        {
            for (var rowIndex = 0; rowIndex < rowCount; rowIndex++)
            {
                if ((rowIndex & 1023) == 0 && cancellationToken.IsCancellationRequested)
                {
                    wasCancelled = true;
                    break;
                }
                table.Rows.Add(result.Rows[rowIndex].Select(value => value ?? DBNull.Value).ToArray());
            }
        }
        finally
        {
            table.EndLoadData();
        }

        if (wasCancelled || cancellationToken.IsCancellationRequested)
        {
            table.Dispose();
            return ResultViewPreparation.Cancelled;
        }

        table.AcceptChanges();
        return new ResultViewPreparation(table.DefaultView, rowCount, IsCancelled: false);
    }

    private void OnEditableResultRowChanged(object? sender, DataRowChangeEventArgs e) =>
        UpdatePendingResultChanges();

    public void NotifyResultEditCommitted() => UpdatePendingResultChanges();

    private void UpdatePendingResultChanges()
    {
        HasPendingResultChanges = ResultsView?.Table is { } table && table.Rows.Cast<DataRow>()
            .Any(row => row.RowState is DataRowState.Added or DataRowState.Modified or DataRowState.Deleted);
        ApplyResultChangesCommand.NotifyCanExecuteChanged();
        RevertResultChangesCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanEditResult))]
    private void AddResultRow()
    {
        if (ResultsView?.Table is not { } table) return;
        var row = table.NewRow();
        table.Rows.Add(row);
        ResultEditStatus = "Nueva fila pendiente. Complete los valores y pulse Aplicar cambios.";
        UpdatePendingResultChanges();
    }

    public void DeleteResultRows(IEnumerable<DataRowView> selectedRows)
    {
        if (!CanEditResult()) return;
        foreach (var row in selectedRows.Select(item => item.Row).Distinct().ToList()) row.Delete();
        ResultEditStatus = "Eliminación pendiente. Pulse Aplicar cambios para confirmar en PostgreSQL.";
        UpdatePendingResultChanges();
    }

    [RelayCommand(CanExecute = nameof(CanRevertResultChanges))]
    private void RevertResultChanges()
    {
        ResultsView?.Table?.RejectChanges();
        ResultEditStatus = "Cambios locales descartados.";
        UpdatePendingResultChanges();
    }

    [RelayCommand(CanExecute = nameof(CanApplyResultChanges))]
    private async Task ApplyResultChangesAsync()
    {
        if (_resultEditSource is null || ResultsView?.Table is not { } table) return;
        var changes = BuildResultChanges(table, _resultEditSource);
        if (changes.Count == 0)
        {
            UpdatePendingResultChanges();
            return;
        }

        IsApplyingResultChanges = true;
        try
        {
            var outcome = await _resultEditSource.ApplyChangesAsync(changes, CancellationToken.None);
            ResultEditStatus = outcome.Message;
            if (!outcome.Success)
            {
                Messages.Add(outcome.Message);
                ActiveTabIndex = 1;
                return;
            }
            table.AcceptChanges();
            Messages.Add(outcome.Message);
            UpdatePendingResultChanges();
            if (_resultPageLoader is not null)
                await _resultPageLoader(ResultPageNavigation.Next, Math.Max(0, CurrentResultPage - 1), ResultPageSize);
        }
        catch (Exception ex)
        {
            ResultEditStatus = $"No se pudieron aplicar los cambios: {ex.Message}";
            Messages.Add(ResultEditStatus);
            ActiveTabIndex = 1;
        }
        finally
        {
            IsApplyingResultChanges = false;
            ApplyResultChangesCommand.NotifyCanExecuteChanged();
            RevertResultChangesCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanEditResult() => IsResultEditable && !IsApplyingResultChanges && ResultsView is not null;
    private bool CanApplyResultChanges() => CanEditResult() && HasPendingResultChanges;
    private bool CanRevertResultChanges() => CanEditResult() && HasPendingResultChanges;

    private static IReadOnlyList<ResultRowChange> BuildResultChanges(DataTable table, ResultEditSource source)
    {
        var result = new List<ResultRowChange>();
        foreach (DataRow row in table.Rows)
        {
            if (row.RowState is not (DataRowState.Added or DataRowState.Modified or DataRowState.Deleted)) continue;
            var current = row.RowState == DataRowState.Deleted
                ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                : Values(row, DataRowVersion.Current);
            var original = row.RowState == DataRowState.Added
                ? new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase)
                : Values(row, DataRowVersion.Original);
            var changed = row.RowState == DataRowState.Modified
                ? table.Columns.Cast<DataColumn>()
                    .Where(column => source.EditableColumns.Contains(DatabaseColumnName(column), StringComparer.OrdinalIgnoreCase))
                    .Where(column => !Equals(row[column, DataRowVersion.Current], row[column, DataRowVersion.Original]))
                    .Select(DatabaseColumnName).ToList()
                : [];
            result.Add(new ResultRowChange(
                row.RowState switch
                {
                    DataRowState.Added => ResultRowChangeKind.Insert,
                    DataRowState.Modified => ResultRowChangeKind.Update,
                    _ => ResultRowChangeKind.Delete
                }, current, original, changed));
        }
        return result;
    }

    private static Dictionary<string, object?> Values(DataRow row, DataRowVersion version)
        => row.Table.Columns.Cast<DataColumn>().ToDictionary(
            DatabaseColumnName,
            column => row[column, version] is DBNull ? null : row[column, version],
            StringComparer.OrdinalIgnoreCase);

    private static string DatabaseColumnName(DataColumn column)
        => Convert.ToString(column.ExtendedProperties["PostgreSqlColumnName"], CultureInfo.InvariantCulture)
           ?? column.ColumnName;

    [RelayCommand]
    private async Task BuildQuickAnalysisAsync()
    {
        if (ResultsView?.Table is not { } table || string.IsNullOrWhiteSpace(SelectedGroupColumn)) return;
        IsQuickAnalysisVisible = true;
        IsQuickAnalysisBusy = true;
        try
        {
            var groupColumn = SelectedGroupColumn;
            var aggregateColumn = SelectedAggregateColumn;
            var operation = SelectedAggregateOperation;
            var items = await Task.Run(() => AnalyzeRows(table, groupColumn, aggregateColumn, operation));
            QuickAnalysisItems.Clear();
            foreach (var item in items) QuickAnalysisItems.Add(item);
            MaxQuickAnalysisValue = Math.Max(1, items.Select(item => item.NumericValue).DefaultIfEmpty(1).Max());
        }
        finally { IsQuickAnalysisBusy = false; }
    }

    [RelayCommand]
    private void CloseQuickAnalysis()
    {
        IsQuickAnalysisVisible = false;
        QuickAnalysisItems.Clear();
    }

    private static IReadOnlyList<QuickResultAnalysisItem> AnalyzeRows(
        DataTable table,
        string groupColumn,
        string? aggregateColumn,
        string operation)
    {
        var groups = table.Rows.Cast<DataRow>()
            .Where(row => row.RowState != DataRowState.Deleted)
            .GroupBy(row => Convert.ToString(row[groupColumn] is DBNull ? "NULL" : row[groupColumn], CultureInfo.CurrentCulture) ?? "NULL")
            .Select(group =>
            {
                var values = string.IsNullOrWhiteSpace(aggregateColumn)
                    ? []
                    : group.Select(row => ToDouble(row[aggregateColumn])).Where(value => value is not null)
                        .Select(value => value!.Value).ToList();
                var number = operation switch
                {
                    "SUM" => values.Sum(),
                    "AVG" => values.Count == 0 ? 0 : values.Average(),
                    "MIN" => values.Count == 0 ? 0 : values.Min(),
                    "MAX" => values.Count == 0 ? 0 : values.Max(),
                    _ => group.LongCount()
                };
                return new QuickResultAnalysisItem(group.Key,
                    number.ToString("0.####", CultureInfo.CurrentCulture), number);
            })
            .OrderByDescending(item => item.NumericValue)
            .Take(100)
            .ToList();
        return groups;
    }

    private static double? ToDouble(object value)
    {
        if (value is DBNull) return null;
        try { return Convert.ToDouble(value, CultureInfo.InvariantCulture); }
        catch { return null; }
    }

    private static bool IsNumericType(Type type) => type == typeof(byte) || type == typeof(short)
        || type == typeof(int) || type == typeof(long) || type == typeof(float)
        || type == typeof(double) || type == typeof(decimal);

    private static void CancelSafely(CancellationTokenSource? cancellation)
    {
        if (cancellation is null)
            return;

        try
        {
            cancellation.Cancel();
        }
        catch (ObjectDisposedException)
        {
            // Otra continuación terminó y liberó el origen entre la lectura y Cancel().
        }
    }

    private readonly record struct ResultViewPreparation(DataView? View, int RowCount, bool IsCancelled)
    {
        public static ResultViewPreparation Cancelled { get; } = new(null, 0, IsCancelled: true);
    }

    private static IReadOnlyList<string> BuildUniqueColumnNames(IReadOnlyList<string> columnNames)
    {
        var uniqueNames = new string[columnNames.Count];
        var usedNames = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (var i = 0; i < columnNames.Count; i++)
        {
            var baseName = string.IsNullOrWhiteSpace(columnNames[i])
                ? $"Columna {i + 1}"
                : columnNames[i];
            var candidate = baseName;
            var occurrence = 2;
            while (!usedNames.Add(candidate))
                candidate = $"{baseName} ({occurrence++})";

            uniqueNames[i] = candidate;
        }

        return uniqueNames;
    }

    /// <summary>
    /// Combines this column's filter text with whatever's active on every other column into
    /// a single DataView.RowFilter (AND across columns), so the funnel filters in the Results
    /// grid header (see ResultsView.xaml.cs) compose instead of overwriting each other.
    /// </summary>
    public void SetColumnFilter(string columnName, string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText))
            _columnFilters.Remove(columnName);
        else
            _columnFilters[columnName] = filterText;

        RecomputeRowFilter();
    }

    /// <summary>
    /// One dialog per grid (not per column) - reopening "Customizable..." from any column's
    /// funnel shows the same in-progress tree, since the resulting filter applies to the whole
    /// grid, not a single column. initialColumnName only seeds the first empty condition row
    /// the first time the dialog is created.
    /// </summary>
    public FilterBuilderDialogViewModel GetOrCreateAdvancedFilterDialog(IReadOnlyList<FilterColumnInfo> columns, string initialColumnName)
    {
        if (_advancedFilterDialog is null ||
            !_advancedFilterDialog.AvailableColumns.Select(column => column.Name)
                .SequenceEqual(columns.Select(column => column.Name), StringComparer.OrdinalIgnoreCase))
        {
            _advancedFilterDialog = new FilterBuilderDialogViewModel(columns, initialColumnName);
            _advancedFilterDialog.Applied += (_, filter) => _ = ApplyAdvancedFilterAsync(filter);
        }

        return _advancedFilterDialog;
    }

    private async Task ApplyAdvancedFilterAsync(FilterAppliedEventArgs filter)
    {
        _advancedFilterModel = filter.Model;
        _advancedFilterExpression = filter.RowFilter;
        AdvancedFilterSummary = filter.Model is null ? "Sin filtro personalizado" : filter.Preview;
        OnPropertyChanged(nameof(HasAdvancedFilter));

        if (_resultFilterApplier is not null)
        {
            _preserveAdvancedFilterOnNextDisplay = true;
            await _resultFilterApplier(filter.Model);
            return;
        }

        RecomputeRowFilter();
    }

    [RelayCommand]
    private Task ClearAdvancedFilterAsync()
    {
        _advancedFilterDialog?.ResetConditions();
        return ApplyAdvancedFilterAsync(new FilterAppliedEventArgs(null, null, null, "Sin filtro"));
    }

    private void RecomputeRowFilter()
    {
        if (ResultsView is null)
            return;

        var clauses = _columnFilters.Select(kvp =>
            $"Convert([{kvp.Key}], 'System.String') LIKE '%{kvp.Value.Replace("'", "''")}%'").ToList();

        // Wrapped unconditionally: without the outer parens, an advanced expression whose root
        // is "A OR B" joined with " AND " against the quick filters would let B alone satisfy
        // the whole filter, silently bypassing every quick filter.
        if (_advancedFilterExpression is not null)
            clauses.Add($"({_advancedFilterExpression})");

        ResultsView.RowFilter = string.Join(" AND ", clauses);
    }

    /// <summary>
    /// Every value in result.Rows already carries its real CLR type from the provider, but
    /// DataColumn needs one declared type up front - infer it from the data instead of always
    /// falling back to string, so AutoGeneratingColumn (ResultsView.xaml.cs) can render numbers,
    /// booleans and dates distinctly instead of everything looking like plain text.
    /// </summary>
    private static Type InferColumnType(List<IReadOnlyList<object?>> rows, int columnIndex)
    {
        Type? inferred = null;
        // PostgreSQL fija un tipo por columna. Una muestra acotada evita recorrer un millón de
        // filas una vez por cada columna antes incluso de empezar a construir el DataTable.
        var sampleCount = Math.Min(rows.Count, 4096);
        for (var rowIndex = 0; rowIndex < sampleCount; rowIndex++)
        {
            var value = rows[rowIndex][columnIndex];
            if (value is null or DBNull) continue;
            if (inferred is null) inferred = value.GetType();
            else if (inferred != value.GetType()) return typeof(string);
        }

        return inferred ?? typeof(string);
    }
}
