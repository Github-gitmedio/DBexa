using System.Data;
using System.Globalization;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Converters;
using DBPilot.Presentation.Filtering;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.Views;
using DBPilot.Plugins;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.ViewModels;

public delegate DataEditorViewModel DataEditorViewModelFactory(DatabaseServer server, string database, string schema, string tableName);

/// <summary>Nivel visual de los mensajes mostrados debajo de la grilla de datos.</summary>
public enum DataEditorNotificationKind
{
    Information,
    Success,
    Warning,
    Error
}

/// <summary>
/// "Editar datos" tab. Modelo de escritura DIRECTA con transacciones (Nuevo / Confirmar /
/// Cancelar / Eliminar ejecutan INSERT/UPDATE/DELETE en la BD dentro de BEGIN...COMMIT,
/// con ROLLBACK ante error) y PAGINACIÓN servidor por cursor (keyset pagination). Reemplaza al antiguo
/// "generar script y abrirlo en otra pestaña". El filtro avanzado se ejecuta en PostgreSQL antes
/// de paginar; los filtros rápidos de cabecera permanecen instantáneos sobre la página visible.
/// </summary>
public partial class DataEditorViewModel : ObservableObject, IDocumentTabViewModel
{
    private readonly ICommandBus _commandBus;
    private readonly DatabaseServer _server;
    private readonly Action<DatabaseConnection, string, string?> _openScript;
    private readonly IPluginRegistry? _pluginRegistry;
    private readonly Dictionary<string, string> _columnFilters = [];
    private DatabaseTable? _table;
    private string? _advancedFilterSql;
    private bool _advancedFilterCountDirty;
    private FilterBuilderDialogViewModel? _advancedFilterDialog;

    // Orden actual. Se aplica en PostgreSQL y se completa con la PK como desempate estable.
    private string? _sortColumn;
    private bool _sortAscending = true;

    // Serializa las consultas de ESTE editor de datos (Refrescar, paginación, carga inicial):
    // todas comparten la única NpgsqlConnection de la conexión, y Npgsql no admite comandos
    // concurrentes en una sola conexión. Sin esto, pulsar Refrescar mientras la carga inicial
    // (o un cambio de página) aún corre solapaba consultas y la grilla quedaba vacía.
    private readonly SemaphoreSlim _loadGate = new(1, 1);
    private CancellationTokenSource? _loadCancellation;
    private IReadOnlyList<object?>? _firstCursor;
    private IReadOnlyList<object?>? _lastCursor;
    private bool _hasNextPage;

    private enum PageNavigation { First, Previous, Next, Last, Reload }
    private sealed record OrderTerm(DatabaseColumn Column, bool Ascending);

    public static IReadOnlyList<int> PageSizes { get; } = [25, 50, 100, 500, 1000];
    public bool HasCSharpClassExporter => FindCSharpClassExporter() is not null;
    /// <summary>Acciones visuales que los complementos declararon para esta barra de datos.</summary>
    public IReadOnlyList<PluginVisualActionDescriptor> TableDataToolbarPluginActions => _pluginRegistry?.VisualActions
        .Where(action => (action.Location & PluginLocation.TableDataToolbar) != 0)
        .OrderBy(action => action.Order).ThenBy(action => action.Title, StringComparer.CurrentCulture)
        .ToArray() ?? [];
    /// <summary>Compatibilidad con el exportador C# instalado antes de las acciones visuales.</summary>
    public bool ShowLegacyCSharpCopyAction => HasCSharpClassExporter &&
        !TableDataToolbarPluginActions.Any(action => string.Equals(action.Id, "dbpilot.table-class-exporter.copy-csharp", StringComparison.Ordinal));

    private void OnPluginRegistryChanged(object? sender, EventArgs e)
    {
        OnPropertyChanged(nameof(HasCSharpClassExporter));
        OnPropertyChanged(nameof(TableDataToolbarPluginActions));
        OnPropertyChanged(nameof(ShowLegacyCSharpCopyAction));
        CopyCSharpClassCommand.NotifyCanExecuteChanged();
        SaveCSharpClassCommand.NotifyCanExecuteChanged();
        ExecuteTableDataPluginActionCommand.NotifyCanExecuteChanged();
    }

    public DataEditorViewModel(
        ICommandBus commandBus,
        DatabaseServer server,
        string database,
        string schema,
        string tableName,
        Action<DatabaseConnection, string, string?> openScript,
        EditorSettingsService? editorSettings = null,
        IPluginRegistry? pluginRegistry = null)
    {
        _commandBus = commandBus;
        _server = server;
        _openScript = openScript;
        _pluginRegistry = pluginRegistry;
        if (_pluginRegistry is not null)
            _pluginRegistry.Changed += OnPluginRegistryChanged;
        Database = database;
        Schema = schema;
        TableName = tableName;
        _title = $"{tableName} (Data)";

        if (editorSettings is not null)
        {
            _pageSize = editorSettings.Current.DataPageSize;
            editorSettings.RegisterWeak(this,
                static (viewModel, preferences) => viewModel.ApplyPaginationPreferences(preferences));
        }

        _ = RefreshAsync();
    }

    private void ApplyPaginationPreferences(EditorPreferences preferences)
    {
        if (PageSize != preferences.DataPageSize)
            PageSize = preferences.DataPageSize;
    }

    public string Database { get; }
    public string Schema { get; }
    public string TableName { get; }

    [ObservableProperty] private string _title;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private DataView? _rowsView;
    [ObservableProperty] private DataRowView? _selectedRow;
    [ObservableProperty] private long _totalRowCount;
    [ObservableProperty] private bool _isRowCountEstimated = true;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private DataEditorNotificationKind _statusMessageKind;
    [ObservableProperty] private string _advancedFilterSummary = "Sin filtro personalizado";

    public bool HasAdvancedFilter => !string.IsNullOrWhiteSpace(_advancedFilterSql);

    public bool IsStatusError => StatusMessageKind == DataEditorNotificationKind.Error;
    public bool IsStatusWarning => StatusMessageKind == DataEditorNotificationKind.Warning;
    public bool IsStatusSuccess => StatusMessageKind == DataEditorNotificationKind.Success;

    partial void OnStatusMessageChanged(string? value)
    {
        // Conserva compatibilidad con los puntos que todavía asignan StatusMessage directamente.
        // Las operaciones CRUD usan SetStatus para indicar el nivel sin depender del texto.
        StatusMessageKind = InferStatusKind(value);
    }

    partial void OnStatusMessageKindChanged(DataEditorNotificationKind value)
    {
        OnPropertyChanged(nameof(IsStatusError));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusSuccess));
    }

    private void SetStatus(string message, DataEditorNotificationKind kind)
    {
        StatusMessage = message;
        StatusMessageKind = kind;
    }

    /// <summary>
    /// Recibe errores de conversión/validación producidos por los controles WPF antes de que el
    /// valor llegue al DataRow. Así esos fallos también se muestran en la Card común.
    /// </summary>
    public void ReportCellValidationError(string? columnName, string message)
    {
        var location = string.IsNullOrWhiteSpace(columnName) ? string.Empty : $" en «{columnName}»";
        SetStatus($"Error de validación{location}: {message}", DataEditorNotificationKind.Error);
    }

    /// <summary>
    /// Informa que el visor especializado actualizó el DataRow. La escritura en PostgreSQL sigue
    /// requiriendo Confirmar, igual que cualquier edición inline de la grilla.
    /// </summary>
    public void ReportSpecializedValueEdited(string columnName, string kindLabel)
    {
        var location = string.IsNullOrWhiteSpace(columnName) ? string.Empty : $" de «{columnName}»";
        SetStatus($"Valor {kindLabel}{location} actualizado en la grilla. Pulse Confirmar para guardarlo en la base de datos.",
            DataEditorNotificationKind.Information);
    }

    private static DataEditorNotificationKind InferStatusKind(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return DataEditorNotificationKind.Information;
        if (message.StartsWith("Error", StringComparison.OrdinalIgnoreCase)) return DataEditorNotificationKind.Error;
        if (message.StartsWith("Advertencia", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("La tabla no", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Selecciona", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("No hay", StringComparison.OrdinalIgnoreCase))
            return DataEditorNotificationKind.Warning;
        if (message.StartsWith("Registro insertado", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Registro actualizado", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Registro eliminado", StringComparison.OrdinalIgnoreCase))
            return DataEditorNotificationKind.Success;
        return DataEditorNotificationKind.Information;
    }

    [RelayCommand]
    private void DismissStatus() => StatusMessage = null;

    // ── Paginación ──
    [ObservableProperty] private long _currentPage = 1;
    [ObservableProperty] private int _pageSize = 50;

    /// <summary>Índice de una fila recién creada que la vista debe enfocar y poner en edición.</summary>
    [ObservableProperty] private int _pendingNewRowIndex = -1;

    public long PageCount => TotalRowCount <= 0 ? 1 : Math.Max(1, (TotalRowCount + PageSize - 1) / PageSize);
    public string PageLabel =>
        $"Página {Plain(CurrentPage)} de {(IsRowCountEstimated ? "~" : string.Empty)}{Plain(PageCount)}";
    public string RowCountLabel =>
        $"{(IsRowCountEstimated ? "~" : string.Empty)}{Plain(TotalRowCount)} registro(s)";

    public string CompactRangeLabel
    {
        get
        {
            var visibleRows = RowsView?.Count ?? 0;
            if (visibleRows == 0) return "0-0";
            var first = Math.Max(0, (CurrentPage - 1) * PageSize) + 1;
            return $"{Plain(first)}-{Plain(first + visibleRows - 1)}";
        }
    }

    public string PaginatorTotalLabel =>
        $"de {(IsRowCountEstimated ? "~" : string.Empty)}{Plain(TotalRowCount)}";

    /// <summary>Ancho suficiente para mostrar el número absoluto completo, incluso con millones de filas.</summary>
    public double RowHeaderWidth
    {
        get
        {
            var largestVisibleNumber = Math.Max(1,
                (CurrentPage - 1) * PageSize + Math.Max(RowsView?.Count ?? 0, 1));
            return RowNumberLayout.CompactWidth(largestVisibleNumber);
        }
    }

    /// <summary>Convierte el índice local de la página en la posición absoluta de la tabla.</summary>
    public long GetAbsoluteRowNumber(int zeroBasedRowIndex) =>
        Math.Max(0, (CurrentPage - 1) * PageSize) + Math.Max(0, zeroBasedRowIndex) + 1;

    /// <summary>Columna por la que está ordenada la página actual, o null si sin ordenar.</summary>
    public string? SortColumn => _sortColumn;
    /// <summary>Dirección del orden actual (ASC/DESC). Solo relevante si SortColumn no es null.</summary>
    public bool SortAscending => _sortAscending;

    partial void OnPageSizeChanged(int value)
    {
        OnPropertyChanged(nameof(RowHeaderWidth));
        OnPropertyChanged(nameof(CompactRangeLabel));
        _ = LoadPageGatedAsync(PageNavigation.First);
    }

    partial void OnCurrentPageChanged(long value)
    {
        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(RowHeaderWidth));
        OnPropertyChanged(nameof(CompactRangeLabel));
        RefreshPaginationCommands();
    }

    partial void OnTotalRowCountChanged(long value)
    {
        OnPropertyChanged(nameof(PageCount));
        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(RowCountLabel));
        OnPropertyChanged(nameof(RowHeaderWidth));
        OnPropertyChanged(nameof(PaginatorTotalLabel));
        RefreshPaginationCommands();
    }

    partial void OnIsRowCountEstimatedChanged(bool value)
    {
        OnPropertyChanged(nameof(PageLabel));
        OnPropertyChanged(nameof(RowCountLabel));
        OnPropertyChanged(nameof(PaginatorTotalLabel));
    }

    partial void OnRowsViewChanged(DataView? value)
    {
        OnPropertyChanged(nameof(CompactRangeLabel));
        OnPropertyChanged(nameof(RowHeaderWidth));
    }

    partial void OnIsLoadingChanged(bool value) => RefreshPaginationCommands();

    public bool IsSameTable(string database, string schema, string tableName) =>
        string.Equals(Database, database, StringComparison.Ordinal) &&
        string.Equals(Schema, schema, StringComparison.Ordinal) &&
        string.Equals(TableName, tableName, StringComparison.Ordinal);

    [RelayCommand]
    private Task RefreshAsync() => LoadPageGatedAsync(PageNavigation.First, reloadMetadata: true);

    [RelayCommand(CanExecute = nameof(CanExecuteTableDataPluginAction))]
    private async Task ExecuteTableDataPluginActionAsync(PluginVisualActionDescriptor? action)
    {
        var result = CreateTableMetadataResult();
        if (action is null || result is null)
            return;

        var context = new PluginActionContext(
            PluginLocation.TableDataToolbar,
            PluginActionContextKind.QueryResult | PluginActionContextKind.Database | PluginActionContextKind.Schema | PluginActionContextKind.Table,
            result, Database, Schema, TableName);
        if (!action.CanExecute(context))
        {
            SetStatus($"La acción '{action.Title}' no está disponible para esta tabla.", DataEditorNotificationKind.Warning);
            return;
        }

        try
        {
            var outcome = await action.Execute(context);
            if (!string.IsNullOrWhiteSpace(outcome.ClipboardText))
                System.Windows.Clipboard.SetText(outcome.ClipboardText);
            if (!string.IsNullOrWhiteSpace(outcome.Message))
                SetStatus(outcome.Message, DataEditorNotificationKind.Success);
        }
        catch (Exception exception)
        {
            SetStatus($"El complemento no pudo ejecutar '{action.Title}': {exception.Message}", DataEditorNotificationKind.Error);
        }
    }

    private bool CanExecuteTableDataPluginAction(PluginVisualActionDescriptor? action)
    {
        var result = CreateTableMetadataResult();
        return action is not null && result is not null && action.CanExecute(new PluginActionContext(
            PluginLocation.TableDataToolbar,
            PluginActionContextKind.QueryResult | PluginActionContextKind.Database | PluginActionContextKind.Schema | PluginActionContextKind.Table,
            result, Database, Schema, TableName));
    }

    [RelayCommand(CanExecute = nameof(CanGenerateCSharpClass))]
    private void CopyCSharpClass()
    {
        if (!TryGenerateCSharpClass(out var source)) return;
        System.Windows.Clipboard.SetText(source);
        SetStatus("Clase C# generada por el complemento y copiada al portapapeles.", DataEditorNotificationKind.Success);
    }

    [RelayCommand(CanExecute = nameof(CanGenerateCSharpClass))]
    private void SaveCSharpClass()
    {
        if (!TryGenerateCSharpClass(out var source)) return;
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Guardar clase C# generada",
            FileName = $"{TableName}.cs",
            DefaultExt = "cs",
            AddExtension = true,
            Filter = "Clase C# (*.cs)|*.cs|Todos los archivos (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;
        File.WriteAllText(dialog.FileName, source);
        SetStatus($"Clase C# guardada en {dialog.FileName}.", DataEditorNotificationKind.Success);
    }

    private bool CanGenerateCSharpClass() => _table is not null && FindCSharpClassExporter() is not null;

    private bool TryGenerateCSharpClass(out string source)
    {
        source = string.Empty;
        var exporter = FindCSharpClassExporter();
        if (exporter is null || _table is null) return false;
        try
        {
            var result = CreateTableMetadataResult();
            if (result is null) return false;
            source = System.Text.Encoding.UTF8.GetString(exporter.Export(result));
            return !string.IsNullOrWhiteSpace(source);
        }
        catch (Exception exception)
        {
            SetStatus($"El complemento no pudo generar la clase C#: {exception.Message}", DataEditorNotificationKind.Error);
            return false;
        }
    }

    private ExporterDescriptor? FindCSharpClassExporter() => _pluginRegistry?.Exporters.FirstOrDefault(exporter =>
        string.Equals(exporter.FileExtension.TrimStart('.'), "cs", StringComparison.OrdinalIgnoreCase));

    private QueryResult? CreateTableMetadataResult()
    {
        if (_table is null) return null;
        var columns = _table.Columns.OrderBy(column => column.OrdinalPosition).ToList();
        return new QueryResult
        {
            Title = TableName,
            ColumnNames = columns.Select(column => column.Name).ToList(),
            ColumnDataTypes = columns.Select(column => (string?)column.DataType).ToList(),
            ColumnNullable = columns.Select(column => (bool?)column.IsNullable).ToList()
        };
    }

    // ── Paginación: cursor por PK; OFFSET queda solo como respaldo para tablas sin PK ──
    private async Task LoadPageAsync(PageNavigation navigation, bool reloadMetadata, bool clearStatus, CancellationToken cancellationToken)
    {
        IsLoading = true;
        if (clearStatus)
            StatusMessage = null;
        try
        {
            if (reloadMetadata || _table is null)
            {
                try
                {
                    _table = await _commandBus.SendAsync(
                        new LoadTableDetailCommand(_server.Connection, Database, Schema, TableName),
                        cancellationToken);
                    CopyCSharpClassCommand.NotifyCanExecuteChanged();
                    SaveCSharpClassCommand.NotifyCanExecuteChanged();
                    ExecuteTableDataPluginActionCommand.NotifyCanExecuteChanged();
                    TotalRowCount = Math.Max(0, _table.RowCount ?? 0);
                    IsRowCountEstimated = true;
                }
                catch (OperationCanceledException) { throw; }
                catch when (_table is not null)
                {
                    // Conserva los metadatos anteriores ante un fallo transitorio de refresco.
                }
            }

            // SELECT con lista de columnas explícita: los tipos que Npgsql no mapea nativamente
            // (txid_snapshot/pg_snapshot) se leen como texto (::text) para que se muestre su valor
            // en vez de fallar toda la consulta. Si no hay metadatos, se usa SELECT * (el provider
            // ya tolera esos tipos dejándolos null).
            var selectList = BuildSelectList();
            var orderTerms = BuildOrderTerms();
            var canUseCursor = orderTerms.Count > 0 && PrimaryKeyColumns().Count > 0;
            var targetPage = TargetPage(navigation);
            var reverseResult = false;
            var queryLimit = PageSize + 1;
            string selectSql;

            if (HasAdvancedFilter && _advancedFilterCountDirty)
            {
                var countResult = await _commandBus.SendAsync(new ExecuteQueryCommand(
                    _server.Connection,
                    new QueryText($"SELECT COUNT(*) FROM {QualifiedTableName}{BuildServerWhere()}"),
                    Database), cancellationToken);
                TotalRowCount = ReadExactCount(countResult);
                IsRowCountEstimated = false;
                _advancedFilterCountDirty = false;
                targetPage = 1;
            }

            if (canUseCursor)
            {
                // La última página necesita un total exacto para calcular tanto su tamaño
                // como la numeración absoluta. El conteo se ejecuta solo al pedir ese extremo;
                // la navegación normal continúa usando las estadísticas instantáneas.
                if (navigation == PageNavigation.Last)
                {
                    var countResult = await _commandBus.SendAsync(new ExecuteQueryCommand(
                        _server.Connection,
                        new QueryText($"SELECT COUNT(*) FROM {QualifiedTableName}{BuildServerWhere()}"),
                        Database), cancellationToken);
                    TotalRowCount = ReadExactCount(countResult);
                    IsRowCountEstimated = false;
                    targetPage = PageCount;
                    var rowsOnLastPage = TotalRowCount <= 0
                        ? PageSize
                        : (int)(TotalRowCount - (targetPage - 1) * PageSize);
                    queryLimit = Math.Max(1, rowsOnLastPage);
                }

                var cursor = navigation == PageNavigation.Next ? _lastCursor : _firstCursor;
                var seek = navigation switch
                {
                    PageNavigation.Next when cursor is not null => BuildSeekPredicate(orderTerms, cursor, after: true),
                    PageNavigation.Previous when cursor is not null => BuildSeekPredicate(orderTerms, cursor, after: false),
                    _ => null
                };
                reverseResult = navigation is PageNavigation.Previous or PageNavigation.Last;
                var orderBy = BuildOrderBy(orderTerms, reverseResult);
                selectSql = $"SELECT {selectList} FROM {QualifiedTableName}{BuildServerWhere(seek)} ORDER BY {orderBy} LIMIT {queryLimit}";
            }
            else
            {
                var orderBy = orderTerms.Count > 0 ? $" ORDER BY {BuildOrderBy(orderTerms, reverse: false)}" : string.Empty;
                var offset = Math.Max(0, (targetPage - 1) * PageSize);
                selectSql = $"SELECT {selectList} FROM {QualifiedTableName}{BuildServerWhere()}{orderBy} LIMIT {PageSize + 1} OFFSET {offset}";
                StatusMessage = "La tabla no tiene clave primaria; se usa paginación OFFSET, menos eficiente en páginas profundas.";
            }

            var dataResult = await _commandBus.SendAsync(new ExecuteQueryCommand(
                _server.Connection,
                new QueryText(selectSql),
                Database), cancellationToken);

            var rawRows = dataResult.Rows.Take(PageSize).ToList();
            if (reverseResult)
                rawRows.Reverse();

            var table = new DataTable();
            // Las columnas "StringBacked" (tipos complejos de PG: bytea, arrays, rangos, json,
            // uuid, geométricos, etc.) se almacenan como string con su representación literal de
            // PostgreSQL, para que la celda se pueda editar como texto. Las nativas (bool, enteros,
            // decimales, fechas/horas) conservan su tipo .NET y su valor crudo.
            var stringBacked = new bool[dataResult.ColumnNames.Count];
            for (var i = 0; i < dataResult.ColumnNames.Count; i++)
            {
                var name = dataResult.ColumnNames[i];
                var backed = PostgresColumnKind.IsStringBacked(LookupColumnMeta(name)?.DataType);
                stringBacked[i] = backed;
                table.Columns.Add(name, backed ? typeof(string) : InferColumnType(rawRows, i));
            }

            foreach (var row in rawRows)
            {
                table.Rows.Add(row.Select((value, i) =>
                {
                    if (value is null or DBNull) return DBNull.Value;
                    if (stringBacked[i])
                        return (string)PostgresValueConverter.Instance.Convert(value, typeof(string), null, CultureInfo.CurrentCulture);
                    return value;
                }).Select(v => v ?? DBNull.Value).ToArray());
            }

            // CRÍTICO: las filas cargadas de la BD deben quedar Unchanged, no Added. Sin esto,
            // al editar una fila existente su RowState seguía siendo Added y Confirm ejecutaba
            // INSERT en vez de UPDATE. AcceptChanges las marca como Unchanged; la edición las
            // pasa a Modified y la nueva fila (NewRow) queda Added.
            table.AcceptChanges();

            RowsView = table.DefaultView;
            RecomputeRowFilter(); // los filtros rápidos siguen siendo locales; el avanzado ya se aplicó en PostgreSQL

            CurrentPage = targetPage;
            CaptureCursors(dataResult.ColumnNames, rawRows, orderTerms);
            _hasNextPage = navigation switch
            {
                PageNavigation.Last => false,
                PageNavigation.Previous => true,
                _ => dataResult.Rows.Count > PageSize
            };

            // Una estadística antigua nunca debe impedir avanzar a una página que sí existe.
            if (_hasNextPage && TotalRowCount <= CurrentPage * PageSize)
                TotalRowCount = CurrentPage * PageSize + 1;
        }
        catch (OperationCanceledException) { }
        catch (Exception ex)
        {
            StatusMessage = $"Error al cargar datos: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
            OnPropertyChanged(nameof(PageCount));
            OnPropertyChanged(nameof(PageLabel));
            RefreshPaginationCommands();
        }
    }

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private Task FirstPageAsync() => LoadPageGatedAsync(PageNavigation.First);

    [RelayCommand(CanExecute = nameof(CanGoBack))]
    private Task PrevPageAsync() => LoadPageGatedAsync(PageNavigation.Previous);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private Task NextPageAsync() => LoadPageGatedAsync(PageNavigation.Next);

    [RelayCommand(CanExecute = nameof(CanGoForward))]
    private Task LastPageAsync() => LoadPageGatedAsync(PageNavigation.Last);

    /// <summary>
    /// Carga una página serializada por el semáforo del editor. Todas las cargas (Refrescar,
    /// paginación, cambio de tamaño de página, recarga tras INSERT/DELETE) pasan por aquí para que
    /// nunca se solapen dos consultas sobre la única NpgsqlConnection compartida.
    /// </summary>
    private async Task LoadPageGatedAsync(
        PageNavigation navigation = PageNavigation.Reload,
        bool reloadMetadata = false,
        bool clearStatus = true)
    {
        var cancellation = new CancellationTokenSource();
        var previous = Interlocked.Exchange(ref _loadCancellation, cancellation);
        previous?.Cancel();

        try
        {
            await _loadGate.WaitAsync(cancellation.Token);
            try { await LoadPageAsync(navigation, reloadMetadata, clearStatus, cancellation.Token); }
            finally { _loadGate.Release(); }
        }
        catch (OperationCanceledException) { }
        finally
        {
            Interlocked.CompareExchange(ref _loadCancellation, null, cancellation);
            cancellation.Dispose();
        }
    }

    private bool CanGoBack() => !IsLoading && CurrentPage > 1;
    private bool CanGoForward() => !IsLoading && _hasNextPage;

    private void RefreshPaginationCommands()
    {
        FirstPageCommand.NotifyCanExecuteChanged();
        PrevPageCommand.NotifyCanExecuteChanged();
        NextPageCommand.NotifyCanExecuteChanged();
        LastPageCommand.NotifyCanExecuteChanged();
    }

    private long TargetPage(PageNavigation navigation) => navigation switch
    {
        PageNavigation.Previous => Math.Max(1, CurrentPage - 1),
        PageNavigation.Next => CurrentPage + 1,
        PageNavigation.Last => PageCount,
        _ => 1
    };

    private static long ReadExactCount(QueryResult result)
    {
        if (result.Status == QueryExecutionStatus.Failed)
            throw new InvalidOperationException(result.ErrorMessage ?? "No se pudo contar las filas de la tabla.");
        if (result.Rows.Count == 0 || result.Rows[0].Count == 0 || result.Rows[0][0] is null or DBNull)
            throw new InvalidOperationException("PostgreSQL no devolvió el conteo de filas esperado.");
        return Math.Max(0, Convert.ToInt64(result.Rows[0][0], CultureInfo.InvariantCulture));
    }

    private static string Plain(long value) => value.ToString(CultureInfo.InvariantCulture);

    private List<DatabaseColumn> PrimaryKeyColumns()
    {
        if (_table is null) return [];

        // Respeta el orden real del índice PK (no el orden físico de las columnas) para que
        // PostgreSQL pueda satisfacer ORDER BY/seek directamente con su B-tree.
        var primaryIndexColumns = _table.Indexes.FirstOrDefault(index => index.IsPrimary)?.Columns;
        if (primaryIndexColumns is { Count: > 0 })
        {
            return primaryIndexColumns
                .Select(name => _table.Columns.FirstOrDefault(column =>
                    string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase)))
                .Where(column => column is not null)
                .Cast<DatabaseColumn>()
                .ToList();
        }

        var primaryConstraintColumns = _table.Constraints
            .FirstOrDefault(constraint => constraint.Type == ConstraintType.PrimaryKey)?.Columns;
        if (primaryConstraintColumns is { Count: > 0 })
        {
            return primaryConstraintColumns
                .Select(name => _table.Columns.FirstOrDefault(column =>
                    string.Equals(column.Name, name, StringComparison.OrdinalIgnoreCase)))
                .Where(column => column is not null)
                .Cast<DatabaseColumn>()
                .ToList();
        }

        return _table.Columns.Where(column => column.IsPrimaryKey)
            .OrderBy(column => column.OrdinalPosition)
            .ToList();
    }

    /// <summary>
    /// Produce un orden total y repetible. La columna elegida por el usuario va primero y las
    /// columnas de PK actúan como desempate; sin un orden total, dos páginas podrían repetir u
    /// omitir filas cuando existen valores duplicados.
    /// </summary>
    private List<OrderTerm> BuildOrderTerms()
    {
        var terms = new List<OrderTerm>();
        var selected = string.IsNullOrWhiteSpace(_sortColumn) ? null : LookupColumnMeta(_sortColumn);
        if (selected is not null)
            terms.Add(new OrderTerm(selected, _sortAscending));

        foreach (var key in PrimaryKeyColumns())
        {
            if (terms.All(term => !string.Equals(term.Column.Name, key.Name, StringComparison.OrdinalIgnoreCase)))
                terms.Add(new OrderTerm(key, true));
        }

        // Para una tabla sin PK al menos estabiliza visualmente el OFFSET con la primera columna.
        if (terms.Count == 0 && _table?.Columns.OrderBy(column => column.OrdinalPosition).FirstOrDefault() is { } first)
            terms.Add(new OrderTerm(first, true));

        return terms;
    }

    private static string BuildOrderBy(IReadOnlyList<OrderTerm> terms, bool reverse) =>
        string.Join(", ", terms.Select(term =>
        {
            var ascending = reverse ? !term.Ascending : term.Ascending;
            var nullPlacement = reverse ? "NULLS FIRST" : "NULLS LAST";
            return $"{QuoteIdentifier(term.Column.Name)} {(ascending ? "ASC" : "DESC")} {nullPlacement}";
        }));

    /// <summary>
    /// Predicado lexicográfico compatible con valores NULL y órdenes mixtos. PostgreSQL puede
    /// resolverlo con el índice de la PK, evitando recorrer el OFFSET de millones de filas.
    /// </summary>
    private string BuildSeekPredicate(IReadOnlyList<OrderTerm> terms, IReadOnlyList<object?> cursor, bool after)
    {
        // Ruta óptima para PK/UNIQUE no nullable con una sola dirección: PostgreSQL convierte la
        // comparación de fila directamente en Index Cond sobre el B-tree compuesto.
        if (terms.Count > 0 &&
            terms.All(term => !term.Column.IsNullable && term.Ascending == terms[0].Ascending) &&
            cursor.All(value => value is not null and not DBNull))
        {
            var columns = string.Join(", ", terms.Select(term => QuoteIdentifier(term.Column.Name)));
            var values = string.Join(", ", terms.Select((term, index) =>
                FormatLiteral(cursor[index], term.Column.DataType)));
            var greater = after == terms[0].Ascending;
            return $"({columns}) {(greater ? ">" : "<")} ({values})";
        }

        var alternatives = new List<string>();
        for (var index = 0; index < terms.Count; index++)
        {
            var prefixes = new List<string>();
            for (var prefix = 0; prefix < index; prefix++)
            {
                var prefixTerm = terms[prefix];
                prefixes.Add($"{QuoteIdentifier(prefixTerm.Column.Name)} IS NOT DISTINCT FROM " +
                             FormatLiteral(cursor[prefix], prefixTerm.Column.DataType));
            }

            var term = terms[index];
            var value = cursor[index];
            var column = QuoteIdentifier(term.Column.Name);
            string? comparison;
            if (after)
            {
                comparison = value is null or DBNull
                    ? null
                    : term.Ascending
                        ? $"({column} > {FormatLiteral(value, term.Column.DataType)} OR {column} IS NULL)"
                        : $"({column} < {FormatLiteral(value, term.Column.DataType)} OR {column} IS NULL)";
            }
            else
            {
                comparison = value is null or DBNull
                    ? $"{column} IS NOT NULL"
                    : term.Ascending
                        ? $"{column} < {FormatLiteral(value, term.Column.DataType)}"
                        : $"{column} > {FormatLiteral(value, term.Column.DataType)}";
            }

            if (comparison is null)
                continue;
            prefixes.Add(comparison);
            alternatives.Add($"({string.Join(" AND ", prefixes)})");
        }

        return alternatives.Count == 0 ? "FALSE" : string.Join(" OR ", alternatives);
    }

    private void CaptureCursors(
        IReadOnlyList<string> columnNames,
        IReadOnlyList<IReadOnlyList<object?>> rows,
        IReadOnlyList<OrderTerm> terms)
    {
        if (rows.Count == 0 || terms.Count == 0)
        {
            _firstCursor = null;
            _lastCursor = null;
            return;
        }

        var indexes = terms.Select(term =>
        {
            for (var index = 0; index < columnNames.Count; index++)
            {
                if (string.Equals(columnNames[index], term.Column.Name, StringComparison.OrdinalIgnoreCase))
                    return index;
            }
            return -1;
        }).ToArray();

        if (indexes.Any(index => index < 0))
        {
            _firstCursor = null;
            _lastCursor = null;
            return;
        }

        _firstCursor = indexes.Select(index => rows[0][index]).ToArray();
        _lastCursor = indexes.Select(index => rows[^1][index]).ToArray();
    }

    // ── CRUD directo con transacciones ──

    /// <summary>Nuevo registro: inserta una fila encima de la seleccionada y la marca para foco/edición.</summary>
    [RelayCommand]
    private void NewRow()
    {
        if (RowsView?.Table is not DataTable table)
        {
            SetStatus("No hay datos cargados para agregar un registro.", DataEditorNotificationKind.Warning);
            return;
        }

        var newRow = table.NewRow();
        var index = SelectedRow is null ? table.Rows.Count : table.Rows.IndexOf(SelectedRow.Row);
        if (index < 0) index = table.Rows.Count;

        table.Rows.InsertAt(newRow, index);
        PendingNewRowIndex = index;   // la vista lo observa para enfocar y BeginEdit
        SetStatus("Nuevo registro: edita y pulsa Confirmar (o Cancelar para descartar).",
            DataEditorNotificationKind.Information);
    }

    /// <summary>Confirmar: persiste la fila seleccionada (INSERT si es nueva, UPDATE si está modificada) en una transacción.</summary>
    [RelayCommand]
    private async Task ConfirmEditAsync()
    {
        if (RowsView?.Table is null || _table is null)
        {
            SetStatus("No hay datos cargados.", DataEditorNotificationKind.Warning);
            return;
        }

        var row = SelectedRow?.Row;
        if (row is null)
        {
            SetStatus("Selecciona una fila para confirmar.", DataEditorNotificationKind.Warning);
            return;
        }

        try
        {
            var pkColumns = _table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();

            switch (row.RowState)
            {
                case DataRowState.Added:
                    var requiredError = ValidateRequired(row);
                    if (requiredError is not null)
                    {
                        SetStatus($"Error de validación: {requiredError}", DataEditorNotificationKind.Error);
                        return;
                    }

                    var insError = await ExecuteTransactionalAsync(BuildInsert(row));
                    if (insError is not null)
                    {
                        SetStatus($"Error al insertar: {insError}", DataEditorNotificationKind.Error);
                        return;
                    }

                    row.AcceptChanges();
                    SetStatus("Registro insertado correctamente.", DataEditorNotificationKind.Success);
                    await LoadPageGatedAsync(clearStatus: false);
                    break;

                case DataRowState.Modified:
                    if (pkColumns.Count == 0)
                    {
                        SetStatus("La tabla no tiene PK; no se puede generar el UPDATE.",
                            DataEditorNotificationKind.Warning);
                        return;
                    }

                    var updError = await ExecuteTransactionalAsync(BuildUpdate(row, pkColumns));
                    if (updError is not null)
                    {
                        SetStatus($"Error al actualizar: {updError}", DataEditorNotificationKind.Error);
                        return;
                    }

                    row.AcceptChanges();
                    SetStatus("Registro actualizado correctamente.", DataEditorNotificationKind.Success);
                    break;

                default:
                    SetStatus("La fila no tiene cambios pendientes.", DataEditorNotificationKind.Information);
                    break;
            }
        }
        catch (Exception ex)
        {
            var operation = row.RowState == DataRowState.Added ? "insertar" : "actualizar";
            SetStatus($"Error al {operation}: {FriendlyExceptionMessage(ex)}", DataEditorNotificationKind.Error);
        }
    }

    /// <summary>Cancelar: descarta una fila nueva (la quita de la vista) o restaura los valores originales de una existente.</summary>
    [RelayCommand]
    private void CancelEdit()
    {
        var row = SelectedRow?.Row;
        if (row is null)
        {
            SetStatus("Selecciona una fila para cancelar.", DataEditorNotificationKind.Warning);
            return;
        }

        if (row.RowState == DataRowState.Added)
        {
            row.Delete(); // Added -> Detached: desaparece sin tocar la BD
            SetStatus("Registro nuevo descartado.", DataEditorNotificationKind.Information);
        }
        else
        {
            row.RejectChanges(); // restaura Original
            SetStatus("Cambios descartados.", DataEditorNotificationKind.Information);
        }
    }

    /// <summary>Eliminar: pide confirmación (diálogo moderno) y, si se confirma, ejecuta DELETE en una transacción.</summary>
    [RelayCommand]
    private async Task DeleteRowAsync()
    {
        if (_table is null) { SetStatus("No hay metadatos cargados.", DataEditorNotificationKind.Warning); return; }
        var row = SelectedRow?.Row;
        if (row is null) { SetStatus("Selecciona una fila para eliminar.", DataEditorNotificationKind.Warning); return; }

        var pkColumns = _table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();
        if (pkColumns.Count == 0)
        {
            SetStatus("La tabla no tiene PK; no se puede eliminar de forma segura.", DataEditorNotificationKind.Warning);
            return;
        }

        var dialog = new ConfirmDialogViewModel(
            "Eliminar registro",
            $"¿Eliminar el registro seleccionado de {Schema}.{TableName}? Esta acción no se puede deshacer.",
            confirmText: "Eliminar", kind: "DeleteForever", accentHex: "#C53030");
        new ConfirmDialogWindow(dialog) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialog.Result != ConfirmDialogResult.Confirmed) return;

        try
        {
            var where = string.Join(" AND ", pkColumns.Select(pk => $"{QuoteIdentifier(pk)} = {FormatLiteral(row[pk, DataRowVersion.Original], PgTypeOf(pk))}"));
            var error = await ExecuteTransactionalAsync($"DELETE FROM {QualifiedTableName} WHERE {where};");
            if (error is not null)
            {
                SetStatus($"Error al eliminar: {error}", DataEditorNotificationKind.Error);
                return;
            }

            SetStatus("Registro eliminado correctamente.", DataEditorNotificationKind.Success);
            await LoadPageGatedAsync(clearStatus: false);
        }
        catch (Exception ex)
        {
            SetStatus($"Error al eliminar: {FriendlyExceptionMessage(ex)}", DataEditorNotificationKind.Error);
        }
    }

    /// <summary>Ejecuta una sentencia dentro de BEGIN...COMMIT. Ante error envía ROLLBACK y devuelve el mensaje.</summary>
    private async Task<string?> ExecuteTransactionalAsync(string statement)
    {
        try
        {
            var script = $"BEGIN;{Environment.NewLine}{statement}{Environment.NewLine}COMMIT;";
            var results = await _commandBus.SendAsync(new ExecuteScriptCommand(_server.Connection, new QueryText(script), Database));
            var error = results.FirstOrDefault(r => r.Status == QueryExecutionStatus.Failed)?.ErrorMessage;
            if (error is not null)
            {
                // Salvaguarda: si el BEGIN abrió una tx que el COMMIT no cerró (p. ej. sentencia rota),
                // la cancelamos explícitamente para no dejar la conexión del pool en estado transaccional.
                await TryRollbackAsync();
            }
            return error;
        }
        catch (Exception ex)
        {
            await TryRollbackAsync();
            return FriendlyExceptionMessage(ex);
        }
    }

    private async Task TryRollbackAsync()
    {
        try
        {
            await _commandBus.SendAsync(new ExecuteScriptCommand(
                _server.Connection, new QueryText("ROLLBACK;"), Database));
        }
        catch { /* best-effort: preserva siempre el error original */ }
    }

    private static string FriendlyExceptionMessage(Exception exception)
    {
        var current = exception;
        while (current.InnerException is not null)
            current = current.InnerException;
        return string.IsNullOrWhiteSpace(current.Message)
            ? "La operación no pudo completarse."
            : current.Message;
    }

    private string? ValidateRequired(DataRow row)
    {
        if (_table is null) return null;
        // Las columnas autogeneradas (IDENTITY / SERIAL*) se excluyen: la BD les asigna su valor
        // al insertar, así que aunque sean NOT NULL no deben exigirse al usuario. Sin esto, una
        // tabla con PK serial/bigserial NOT NULL bloqueaba todo INSERT ("campo obligatorio vacío").
        var generated = GeneratedColumnNames();
        foreach (DataColumn col in row.Table.Columns)
        {
            if (generated.Contains(col.ColumnName)) continue;
            var meta = _table.Columns.FirstOrDefault(c => string.Equals(c.Name, col.ColumnName, StringComparison.OrdinalIgnoreCase));
            if (meta is { IsNullable: false })
            {
                var value = row[col];
                if (value is null or DBNull)
                    return $"El campo obligatorio \"{col.ColumnName}\" no puede estar vacío.";
                if (col.DataType == typeof(string) && string.IsNullOrWhiteSpace((string)value))
                    return $"El campo obligatorio \"{col.ColumnName}\" no puede estar vacío.";
            }
        }
        return null;
    }

    // ── Ordenación servidor ──

    /// <summary>
    /// Alterna el orden de la columna indicada: si ya era la columna activa, invierte la
    /// dirección (ASC↔DESC); si es una columna nueva, ordena ASC. La consulta se reinicia en
    /// la primera página y el orden se ejecuta en PostgreSQL, no sobre una muestra local.
    /// </summary>
    public void ApplyColumnSort(string columnName)
    {
        if (string.IsNullOrEmpty(columnName)) return;

        if (string.Equals(_sortColumn, columnName, StringComparison.Ordinal))
            _sortAscending = !_sortAscending;
        else
        {
            _sortColumn = columnName;
            _sortAscending = true;
        }

        // Avisa a la vista para que repinte la flecha de la cabecera.
        OnPropertyChanged(nameof(SortColumn));
        OnPropertyChanged(nameof(SortAscending));
        _ = LoadPageGatedAsync(PageNavigation.First);
    }

    // ── Filtros (cliente, sobre la página cargada) ──

    public void SetColumnFilter(string columnName, string? filterText)
    {
        if (string.IsNullOrWhiteSpace(filterText))
            _columnFilters.Remove(columnName);
        else
            _columnFilters[columnName] = filterText;

        RecomputeRowFilter();
    }

    public FilterBuilderDialogViewModel GetOrCreateAdvancedFilterDialog(IReadOnlyList<FilterColumnInfo> columns, string initialColumnName)
    {
        if (_advancedFilterDialog is null)
        {
            _advancedFilterDialog = new FilterBuilderDialogViewModel(columns, initialColumnName);
            _advancedFilterDialog.Applied += (_, filter) => _ = ApplyAdvancedFilterAsync(filter);
        }

        return _advancedFilterDialog;
    }

    private async Task ApplyAdvancedFilterAsync(FilterAppliedEventArgs filter)
    {
        _advancedFilterSql = filter.SqlPredicate;
        AdvancedFilterSummary = string.IsNullOrWhiteSpace(filter.SqlPredicate)
            ? "Sin filtro personalizado"
            : filter.Preview;
        _advancedFilterCountDirty = HasAdvancedFilter;
        OnPropertyChanged(nameof(HasAdvancedFilter));
        await LoadPageGatedAsync(PageNavigation.First, reloadMetadata: !HasAdvancedFilter);
    }

    [RelayCommand]
    private Task ClearAdvancedFilterAsync()
    {
        _advancedFilterDialog?.ResetConditions();
        return ApplyAdvancedFilterAsync(new FilterAppliedEventArgs(null, null, null, "Sin filtro"));
    }

    private void RecomputeRowFilter()
    {
        if (RowsView is null)
            return;

        var clauses = _columnFilters.Select(kvp =>
            $"Convert([{kvp.Key}], 'System.String') LIKE '%{kvp.Value.Replace("'", "''")}%'").ToList();

        RowsView.RowFilter = string.Join(" AND ", clauses);
    }

    private string BuildServerWhere(string? additionalPredicate = null)
    {
        if (string.IsNullOrWhiteSpace(_advancedFilterSql))
            return string.IsNullOrWhiteSpace(additionalPredicate) ? string.Empty : $" WHERE {additionalPredicate}";
        if (string.IsNullOrWhiteSpace(additionalPredicate))
            return $" WHERE ({_advancedFilterSql})";
        return $" WHERE ({_advancedFilterSql}) AND ({additionalPredicate})";
    }

    // ── DML builders (reutilizados por GenerateScript y por el CRUD directo) ──

    [RelayCommand]
    private void GenerateScript()
    {
        var table = RowsView?.Table;
        if (table is null || _table is null)
        {
            StatusMessage = "No hay datos cargados.";
            return;
        }

        var pkColumns = _table.Columns.Where(c => c.IsPrimaryKey).Select(c => c.Name).ToList();
        if (pkColumns.Count == 0)
        {
            StatusMessage = "La tabla no tiene clave primaria; no se puede generar el script de cambios.";
            return;
        }

        var changes = table.GetChanges();
        if (changes is null)
        {
            StatusMessage = "No hay cambios para generar.";
            return;
        }

        var statements = new List<string>();
        foreach (DataRow row in changes.Rows)
        {
            statements.Add(row.RowState switch
            {
                DataRowState.Added => BuildInsert(row),
                DataRowState.Modified => BuildUpdate(row, pkColumns),
                DataRowState.Deleted => BuildDelete(row, pkColumns),
                _ => string.Empty
            });
        }

        statements.RemoveAll(string.IsNullOrEmpty);
        if (statements.Count == 0)
        {
            StatusMessage = "No hay cambios para generar.";
            return;
        }

        _openScript(_server.Connection, string.Join(Environment.NewLine, statements), Database);
    }

    private static Type InferColumnType(List<IReadOnlyList<object?>> rows, int columnIndex)
    {
        Type? inferred = null;
        foreach (var row in rows)
        {
            var value = row[columnIndex];
            // Un valor nulo de BD puede llegar como null o como DBNull.Value. Si no se salta el
            // DBNull, su tipo (typeof(DBNull)) se infiere como tipo de columna y la grilla lanza
            // "invalid Type DBNull" al enlazar. Se ignoran ambos y se deduce del primer valor real.
            if (value is null or DBNull) continue;
            if (inferred is null) inferred = value.GetType();
            else if (inferred != value.GetType()) return typeof(string);
        }

        return inferred ?? typeof(string);
    }

    /// <summary>
    /// Tipos nativos de PostgreSQL que Npgsql 10 no mapea por defecto a ningún tipo .NET (la
    /// lectura lanza). Se excluyen del SELECT binario casteándolos a texto. Hoy: txid_snapshot
    /// (alias de pg_snapshot desde PG 18). Mantener esta lista pequeña y version-agnóstica.
    /// </summary>
    private static readonly HashSet<string> NpgsqlUnmappedTypes = new(StringComparer.OrdinalIgnoreCase)
    {
        "txid_snapshot",
        "pg_snapshot"
    };

    /// <summary>Lista de columnas para el SELECT; castea a ::text las que Npgsql no mapea.</summary>
    private string BuildSelectList()
    {
        if (_table is null || _table.Columns.Count == 0)
            return "*";

        return string.Join(", ", _table.Columns.Select(c =>
            NpgsqlUnmappedTypes.Contains(c.DataType)
                ? $"{QuoteIdentifier(c.Name)}::text AS {QuoteIdentifier(c.Name)}"
                : QuoteIdentifier(c.Name)));
    }

    private static string QuoteIdentifier(string name) => "\"" + name.Replace("\"", "\"\"") + "\"";

    private string QualifiedTableName => $"{QuoteIdentifier(Schema)}.{QuoteIdentifier(TableName)}";

    private string BuildInsert(DataRow row)
    {
        // Las columnas autogeneradas (IDENTITY / SERIAL*) son editables: si el usuario escribió un
        // valor explícito, se inserta; si las dejó vacías, se omiten y la BD las autogenera
        // (DEFAULT nextval / identity). El resto: se omiten las columnas con DEFAULT dejadas vacías.
        var generated = GeneratedColumnNames();
        var include = new List<DataColumn>();
        foreach (DataColumn col in row.Table.Columns)
        {
            var value = row[col];
            var isEmpty = value is null or DBNull
                          || (col.DataType == typeof(string) && string.IsNullOrWhiteSpace((string)value));

            if (generated.Contains(col.ColumnName))
            {
                if (!isEmpty)
                    include.Add(col);   // valor explícito del usuario → va en el INSERT
                continue;               // vacío → se omite; la BD lo autogenera
            }

            var meta = LookupColumnMeta(col.ColumnName);
            if (meta is not null && !string.IsNullOrWhiteSpace(meta.DefaultValue) && isEmpty)
                continue;

            include.Add(col);
        }

        if (include.Count == 0)
            return $"INSERT INTO {QualifiedTableName} DEFAULT VALUES;";

        var columnNames = string.Join(", ", include.Select(c => QuoteIdentifier(c.ColumnName)));
        var values = string.Join(", ", include.Select(c => FormatLiteral(row[c], PgTypeOf(c.ColumnName))));
        return $"INSERT INTO {QualifiedTableName} ({columnNames}) VALUES ({values});";
    }

    private DatabaseColumn? LookupColumnMeta(string columnName) =>
        _table?.Columns.FirstOrDefault(c => string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));

    /// <summary>Columnas autogeneradas por la BD (IDENTITY o tipos SERIAL*): solo lectura, el usuario no las teclea.</summary>
    public bool IsColumnGenerated(string columnName) => GeneratedColumnNames().Contains(columnName);

    /// <summary>
    /// Formato de presentación para columnas de fecha/hora según el tipo PostgreSQL.
    /// Punto único para ajustar los formatos por requisito.
    /// </summary>
    public string? DateFormatForColumn(string columnName)
    {
        var dataType = (LookupColumnMeta(columnName)?.DataType ?? string.Empty).ToLowerInvariant();
        if (dataType == "date") return "yyyy-MM-dd";
        if (dataType.StartsWith("timestamp")) return "yyyy-MM-dd HH:mm:ss";
        if (dataType.StartsWith("time")) return "HH:mm:ss";
        return null;
    }

    /// <summary>Tipo de dato PostgreSQL de la columna (para mostrarlo en la cabecera).</summary>
    public string? ColumnDataType(string columnName) => LookupColumnMeta(columnName)?.DataType;

    /// <summary>
    /// Contexto de una columna para el menú contextual de edición: admite NULL, tiene DEFAULT,
    /// tipo de dato y si es autogenerada. Determina qué opciones de autorrelleno mostrar.
    /// </summary>
    public ColumnCellContext? CellContextFor(string columnName)
    {
        var meta = LookupColumnMeta(columnName);
        if (meta is null) return null;
        return new ColumnCellContext(
            IsNullable: meta.IsNullable,
            HasDefault: !string.IsNullOrWhiteSpace(meta.DefaultValue),
            DataType: meta.DataType,
            IsGenerated: IsColumnGenerated(columnName));
    }

    private HashSet<string> GeneratedColumnNames()
    {
        if (_table is null) return new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        return _table.Columns
            .Where(c => c.IsIdentity || IsSerialType(c.DataType) || IsSerialDefault(c.DefaultValue))
            .Select(c => c.Name)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
    }

    /// <summary>
    /// Detecta columnas SERIAL/BIGSERIAL/SERIAL2 por su DEFAULT nextval(...) — en information_schema,
    /// su data_type es integer/bigint (no "serial"), así que el default es la pista fiable para
    /// tratarlas como autogeneradas (solo lectura + excluidas del INSERT).
    /// </summary>
    private static bool IsSerialDefault(string? defaultValue) =>
        defaultValue is not null && defaultValue.AsSpan().TrimStart().StartsWith("nextval(", StringComparison.OrdinalIgnoreCase);

    private static bool IsSerialType(string? dataType) => dataType?.ToLowerInvariant() is
        "serial" or "bigserial" or "smallserial" or "serial2" or "serial4" or "serial8";

    private string BuildUpdate(DataRow row, List<string> pkColumns)
    {
        var setClauses = new List<string>();
        foreach (DataColumn column in row.Table.Columns)
        {
            var original = row[column, DataRowVersion.Original];
            var current = row[column, DataRowVersion.Current];
            if (!Equals(original, current))
                setClauses.Add($"{QuoteIdentifier(column.ColumnName)} = {FormatLiteral(current, PgTypeOf(column.ColumnName))}");
        }

        var where = string.Join(" AND ", pkColumns.Select(pk => $"{QuoteIdentifier(pk)} = {FormatLiteral(row[pk, DataRowVersion.Original], PgTypeOf(pk))}"));
        return $"UPDATE {QualifiedTableName} SET {string.Join(", ", setClauses)} WHERE {where};";
    }

    private string BuildDelete(DataRow row, List<string> pkColumns)
    {
        var where = string.Join(" AND ", pkColumns.Select(pk => $"{QuoteIdentifier(pk)} = {FormatLiteral(row[pk, DataRowVersion.Original], PgTypeOf(pk))}"));
        return $"DELETE FROM {QualifiedTableName} WHERE {where};";
    }

    /// <summary>
    /// Convierte un valor de celda en un literal SQL de PostgreSQL. Para los tipos StringBacked
    /// (complejos) el valor ya es texto (el literal nativo que escribió el usuario o el formateado
    /// al cargar); se envía entre comillas y PostgreSQL lo interpreta según el tipo de la columna.
    /// Los numéricos usan cultura invariante; las fechas/horas, formato ISO para no depender de la región.
    /// </summary>
    private string FormatLiteral(object? value, string? pgType)
    {
        var backed = PostgresColumnKind.IsStringBacked(pgType);
        return value switch
        {
            null or DBNull => "NULL",
            bool b => b ? "TRUE" : "FALSE",
            DateOnly d => $"'{d:yyyy-MM-dd}'",
            TimeOnly t => $"'{t:HH:mm:ss.ffffff}'",
            DateTime dt => $"'{dt:yyyy-MM-dd HH:mm:ss.ffffff}'",
            DateTimeOffset dto => $"'{dto:yyyy-MM-dd HH:mm:ss.ffffff zzz}'",
            Guid g => $"'{g}'",
            string s when backed => string.IsNullOrWhiteSpace(s) ? "NULL" : QuoteLiteral(s),
            string s => QuoteLiteral(s),
            // Resguardo: un valor crudo de tipo complejo que no se hubiera convertido a string.
            _ when backed => QuoteLiteral(value.ToString() ?? string.Empty),
            _ => System.Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL"
        };
    }

    private static string QuoteLiteral(string s) => $"'{s.Replace("'", "''")}'";

    private string? PgTypeOf(string columnName) => LookupColumnMeta(columnName)?.DataType;
}
