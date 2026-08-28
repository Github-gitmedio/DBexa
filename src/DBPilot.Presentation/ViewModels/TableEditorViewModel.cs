using System.Collections;
using System.Collections.ObjectModel;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Data;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Application.Scripting;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.Views;
using DBPilot.Plugins;
using DBPilot.Shared.Messaging;
using Microsoft.Win32;

namespace DBPilot.Presentation.ViewModels;

/// <summary>tableName: null means "new table" - RefreshAsync starts with empty Columns/Constraints instead of loading an existing one.</summary>
public delegate TableEditorViewModel TableEditorViewModelFactory(DatabaseServer server, string database, string schema, string? tableName);

/// <summary>
/// Docked "table properties" tab opened by right-clicking a Table node: Columns / Constraints / Script,
/// per modif.txt. Edits don't write to the database directly - they generate DDL that opens in a new
/// SQL editor tab (review-then-execute, same as the rest of the app).
/// </summary>
public partial class TableEditorViewModel : ObservableObject, IDocumentTabViewModel, IDatabaseContextDocument
{
    private readonly ICommandBus _commandBus;
    private readonly ITableScriptGenerator _scriptGenerator;
    private readonly DatabaseServer _server;
    private readonly Action<DatabaseConnection, string, string?> _openScript;
    private readonly EditorSettingsService? _editorSettings;
    private readonly IPluginRegistry? _pluginRegistry;
    private DatabaseTable? _table;

    public TableEditorViewModel(
        ICommandBus commandBus,
        ITableScriptGenerator scriptGenerator,
        DatabaseServer server,
        string database,
        string schema,
        string? tableName,
        Action<DatabaseConnection, string, string?> openScript,
        EditorSettingsService? editorSettings = null,
        IPluginRegistry? pluginRegistry = null)
    {
        _commandBus = commandBus;
        _scriptGenerator = scriptGenerator;
        _server = server;
        _openScript = openScript;
        _editorSettings = editorSettings;
        _pluginRegistry = pluginRegistry;
        Database = database;
        Schema = schema;
        IsNewTable = tableName is null;
        _tableName = tableName ?? string.Empty;
        _title = IsNewTable ? "Nueva tabla" : $"{tableName} (Properties)";
        ConstraintsView = new ListCollectionView(Constraints)
        {
            CustomSort = ConstraintDisplayComparer.Instance
        };

        // Carga diferida: solo se carga la pestaña visible por defecto (Columns = core). El resto
        // (Triggers/Permissions/Dependencies/Data) se carga la primera vez que se visita. Pasa por
        // el semáforo de carga para no solapar consultas en la conexión compartida.
        _ = EnsureTabLoadedAsync(SelectedTabIndex);
    }

    public string Database { get; }
    public string Schema { get; }

    DatabaseConnection IDatabaseContextDocument.ContextConnection => _server.Connection;
    string IDatabaseContextDocument.ContextDatabase => Database;
    string? IDatabaseContextDocument.ContextObject => $"{Schema}.{TableName}";

    /// <summary>True for a table being designed from scratch (Tables-folder "Nueva tabla") - Columns/Constraints start empty and GenerateScript emits a full CREATE TABLE instead of ALTER statements.</summary>
    [ObservableProperty] private bool _isNewTable;

    [ObservableProperty] private string _tableName;
    [ObservableProperty] private string _title;
    [ObservableProperty] private bool _isLoading;
    [ObservableProperty] private string _scriptText = string.Empty;
    [ObservableProperty] private string? _statusMessage;
    [ObservableProperty] private DataEditorNotificationKind _statusMessageKind;

    public bool IsStatusError => StatusMessageKind == DataEditorNotificationKind.Error;
    public bool IsStatusWarning => StatusMessageKind == DataEditorNotificationKind.Warning;
    public bool IsStatusSuccess => StatusMessageKind == DataEditorNotificationKind.Success;

    partial void OnStatusMessageChanged(string? value) => StatusMessageKind = InferStatusKind(value);

    partial void OnStatusMessageKindChanged(DataEditorNotificationKind value)
    {
        OnPropertyChanged(nameof(IsStatusError));
        OnPropertyChanged(nameof(IsStatusWarning));
        OnPropertyChanged(nameof(IsStatusSuccess));
    }

    private static DataEditorNotificationKind InferStatusKind(string? message)
    {
        if (string.IsNullOrWhiteSpace(message)) return DataEditorNotificationKind.Information;
        if (message.StartsWith("Error", StringComparison.OrdinalIgnoreCase))
            return DataEditorNotificationKind.Error;
        if (message.StartsWith("No hay", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("El nombre", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Agrega", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("Seleccione", StringComparison.OrdinalIgnoreCase) ||
            message.StartsWith("La columna", StringComparison.OrdinalIgnoreCase))
            return DataEditorNotificationKind.Warning;
        if (message.Contains("correctamente", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("creada", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("guardados", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("copiad", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("validada", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("preparad", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("añadida", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("modificada", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("eliminada", StringComparison.OrdinalIgnoreCase))
            return DataEditorNotificationKind.Success;
        return DataEditorNotificationKind.Information;
    }

    [RelayCommand]
    private void DismissStatus() => StatusMessage = null;

    // Pestaña activa del TabControl (enlazada en TableEditorView.xaml). "Abrir datos"
    // la usa para dejar visible la pestaña de Datos al abrir el editor unificado.
    [ObservableProperty] private int _selectedTabIndex;

    partial void OnTableNameChanged(string value)
    {
        if (IsNewTable)
            Title = string.IsNullOrWhiteSpace(value) ? "Nueva tabla" : value;
    }

    // Índices de las pestañas del TabControl — deben coincidir con el orden definido en
    // TableEditorView.xaml. Se exponen como const para que MainWindow ("Abrir datos") y
    // la carga diferida de Datos no dependan de un número mágico.
    public const int TabColumns = 0;
    public const int TabProperties = 1;
    public const int TabConstraints = 2;
    public const int TabIndexes = 3;
    public const int TabData = 4;
    public const int TabTriggers = 5;
    public const int TabPermissions = 6;
    public const int TabDependencies = 7;
    public const int TabDdl = 8;

    private DataEditorViewModel? _data;

    /// <summary>
    /// Editor de registros embebido como pestaña "Data". Construcción perezosa: el ctor de
    /// <see cref="DataEditorViewModel"/> dispara el <c>SELECT *</c>; postergarlo a la primera
    /// visita evita cargar todos los datos al abrir la tabla solo para ver columnas.
    /// </summary>
    public DataEditorViewModel Data =>
        _data ??= new DataEditorViewModel(_commandBus, _server, Database, Schema, TableName, _openScript, _editorSettings, _pluginRegistry);

    /// <summary>
    /// Se dispara cuando una tabla nueva se crea efectivamente en la BD (creación inmediata
    /// al añadir la primera columna con nombre válido). Lo suscribe MainWindow para refrescar
    /// la carpeta “Tables” del explorador y que la nueva tabla aparezca sin refresco manual.
    /// </summary>
    public event EventHandler? TableCreated;
    public event EventHandler<(string Schema, string Table)>? RelatedTableNavigationRequested;

    partial void OnSelectedTabIndexChanged(int value)
    {
        // Carga diferida por pestaña: al seleccionar una pestaña se dispara su carga la primera
        // vez (lazy loading); las visitas siguientes usan la caché hasta un refresco explícito.
        _ = EnsureTabLoadedAsync(value);
    }

    /// <summary>Deja activa la pestaña de Datos (la invoca "Abrir datos" del explorador).</summary>
    public void ActivateDataTab() => SelectedTabIndex = TabData;

    // ── Pestaña "Properties" (solo lectura): propiedades reales del catálogo PostgreSQL.
    public long? RowCountEstimate => _table?.RowCount;
    public int ColumnCount => _table?.Columns.Count ?? Columns.Count;
    public int ConstraintCount => _table?.Constraints.Count ?? Constraints.Count;
    public int IndexCount => _table?.Indexes.Count ?? 0;
    public string? TableComment => _table?.Comment;
    public string? TableOwner => _table?.Owner;
    public string TableKind => _table?.Kind ?? "Table";
    public string TablePersistence => _table?.Persistence ?? "Permanent";
    public string? TableTablespace => _table?.Tablespace;
    public string TableSize => FormatBytes(_table?.SizeBytes);
    public bool RowSecurityEnabled => _table?.RowSecurityEnabled ?? false;
    public bool RowSecurityForced => _table?.RowSecurityForced ?? false;
    public string? PartitionKeyDefinition => _table?.PartitionKeyDefinition;
    public string? PartitionBoundDefinition => _table?.PartitionBoundDefinition;

    private void NotifyTablePropertiesChanged()
    {
        OnPropertyChanged(nameof(RowCountEstimate));
        OnPropertyChanged(nameof(ColumnCount));
        OnPropertyChanged(nameof(ConstraintCount));
        OnPropertyChanged(nameof(IndexCount));
        OnPropertyChanged(nameof(TableComment));
        OnPropertyChanged(nameof(TableOwner));
        OnPropertyChanged(nameof(TableKind));
        OnPropertyChanged(nameof(TablePersistence));
        OnPropertyChanged(nameof(TableTablespace));
        OnPropertyChanged(nameof(TableSize));
        OnPropertyChanged(nameof(RowSecurityEnabled));
        OnPropertyChanged(nameof(RowSecurityForced));
        OnPropertyChanged(nameof(PartitionKeyDefinition));
        OnPropertyChanged(nameof(PartitionBoundDefinition));
    }

    private static string FormatBytes(long? bytes)
    {
        if (bytes is null) return "—";
        string[] units = ["B", "KB", "MB", "GB", "TB"];
        var value = (double)bytes.Value;
        var unit = 0;
        while (value >= 1024 && unit < units.Length - 1) { value /= 1024; unit++; }
        return $"{value:0.##} {units[unit]}";
    }

    /// <summary>Copia al portapapeles la definición (DDL) del trigger seleccionado.</summary>
    [RelayCommand]
    private void CopyTriggerDefinition()
    {
        if (SelectedTrigger is null || string.IsNullOrWhiteSpace(SelectedTrigger.Definition))
            return;
        Clipboard.SetText(SelectedTrigger.Definition);
        StatusMessage = "Definición del trigger copiada al portapapeles.";
    }

    /// <summary>Copia al portapapeles el DDL GRANT del permiso seleccionado.</summary>
    [RelayCommand]
    private void CopyPermissionDdl()
    {
        if (SelectedPermission is null || string.IsNullOrWhiteSpace(SelectedPermission.GrantDdl))
            return;
        Clipboard.SetText(SelectedPermission.GrantDdl);
        StatusMessage = "GRANT copiado al portapapeles.";
    }

    /// <summary>
    /// Sincronización en vivo tras cualquier alta/modificación/baja de columna: actualiza
    /// la pestaña Properties (recuentos) y, para tablas NUEVAS, regenera la vista previa
    /// DDL (CREATE) en tiempo real. Para tablas existentes la sincronización llega vía
    /// RefreshAsync tras ejecutar el DDL.
    /// </summary>
    private void OnColumnsChanged()
    {
        NotifyTablePropertiesChanged();
        if (IsNewTable)
        {
            ScriptText = !string.IsNullOrWhiteSpace(TableName) && Columns.Count > 0
                ? BuildCreateTableScript()
                : string.Empty;
        }
    }

    public ObservableCollection<ColumnRowViewModel> Columns { get; } = [];
    public ObservableCollection<ConstraintRowViewModel> Constraints { get; } = [];
    public ICollectionView ConstraintsView { get; }
    public ObservableCollection<string> AvailableRelatedTables { get; } = [];
    public ObservableCollection<ConstraintIssueViewModel> ConstraintIssues { get; } = [];
    public ObservableCollection<ConstraintDependencyItemViewModel> SelectedConstraintDependencies { get; } = [];
    public ObservableCollection<ConstraintRelationshipViewModel> ConstraintRelationships { get; } = [];
    public ObservableCollection<DatabaseIndex> Indexes { get; } = [];
    public ObservableCollection<DataTypeDefinition> AvailableDataTypes { get; } = [];
    public ObservableCollection<TriggerRowViewModel> Triggers { get; } = [];
    public ObservableCollection<PrivilegeRowViewModel> Permissions { get; } = [];
    public ObservableCollection<DependencyRowViewModel> Dependencies { get; } = [];
    public ObservableCollection<DependencyTreeNodeViewModel> DependenciesThisTableUses { get; } = [];
    public ObservableCollection<DependencyTreeNodeViewModel> ObjectsDependingOnThisTable { get; } = [];

    [ObservableProperty] private DependencyTreeNodeViewModel? _selectedDependencyNode;
    public string SelectedDependencyTitle => SelectedDependencyNode is null
        ? "Seleccione un objeto para ver su definición"
        : $"{SelectedDependencyNode.Kind} · {SelectedDependencyNode.QualifiedName}";
    public string SelectedDependencyDefinition => SelectedDependencyNode?.PreviewText ?? string.Empty;
    public int DependenciesThisTableUsesCount => Dependencies.Count(item =>
        string.Equals(item.Direction, "Esta tabla depende de", StringComparison.OrdinalIgnoreCase));
    public int ObjectsDependingOnThisTableCount => Dependencies.Count(item =>
        string.Equals(item.Direction, "Dependen de esta tabla", StringComparison.OrdinalIgnoreCase));

    partial void OnSelectedDependencyNodeChanged(DependencyTreeNodeViewModel? value)
    {
        OnPropertyChanged(nameof(SelectedDependencyTitle));
        OnPropertyChanged(nameof(SelectedDependencyDefinition));
    }

    [ObservableProperty] private TriggerRowViewModel? _selectedTrigger;
    [ObservableProperty] private PrivilegeRowViewModel? _selectedPermission;
    [ObservableProperty] private DatabaseIndex? _selectedIndex;
    [ObservableProperty] private ConstraintRowViewModel? _selectedConstraint;
    [ObservableProperty] private bool _isInspectingConstraint;
    [ObservableProperty] private string _constraintIntegritySummary = "Seleccione una restricción para inspeccionar su integridad.";
    [ObservableProperty] private bool _constraintIntegrityHasProblems;

    public int PrimaryKeyConstraintCount => Constraints.Count(c => c.Type == ConstraintType.PrimaryKey && !c.IsMarkedForDeletion);
    public int ForeignKeyConstraintCount => Constraints.Count(c => c.Type == ConstraintType.ForeignKey && !c.IsMarkedForDeletion);
    public int UniqueConstraintCount => Constraints.Count(c => c.Type == ConstraintType.Unique && !c.IsMarkedForDeletion);
    public int CheckConstraintCount => Constraints.Count(c => c.Type == ConstraintType.Check && !c.IsMarkedForDeletion);
    public int NotNullConstraintCount => Constraints.Count(c => c.Type == ConstraintType.NotNull && !c.IsMarkedForDeletion);
    public int ConstraintProblemCount => ConstraintIssues.Count;
    public string SelectedConstraintDdl => SelectedConstraint is null
        ? string.Empty
        : PostgresAlterStatementBuilder.AddConstraint(Schema, TableName, SelectedConstraint.ToDomain());

    partial void OnSelectedConstraintChanged(ConstraintRowViewModel? value)
    {
        ConstraintIntegrityHasProblems = value?.HasProblem == true;
        ConstraintIntegritySummary = value is null
            ? "Seleccione una restricción para inspeccionar su integridad."
            : value.ProblemSummary ?? $"{value.DisplayType} está correctamente definida en el catálogo.";
        RebuildSelectedConstraintDependencies();
        OnPropertyChanged(nameof(SelectedConstraintDdl));
        EditSelectedConstraintCommand.NotifyCanExecuteChanged();
        DeleteSelectedConstraintCommand.NotifyCanExecuteChanged();
        ValidateSelectedConstraintCommand.NotifyCanExecuteChanged();
        InspectSelectedConstraintCommand.NotifyCanExecuteChanged();
        OpenRelatedTableCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand]
    private void OpenIndexDefinition()
    {
        if (SelectedIndex is null) return;
        var definition = SelectedIndex.Definition;
        if (string.IsNullOrWhiteSpace(definition)) return;
        _openScript(_server.Connection, definition.TrimEnd().EndsWith(';') ? definition : $"{definition};", Database);
    }

    [RelayCommand]
    private void GenerateDropIndex()
    {
        if (SelectedIndex is null) return;
        _openScript(_server.Connection,
            $"DROP INDEX {QuoteIdentifier(Schema)}.{QuoteIdentifier(SelectedIndex.Name)};", Database);
    }

    [RelayCommand]
    private void CopyIndexDefinition()
    {
        if (string.IsNullOrWhiteSpace(SelectedIndex?.Definition)) return;
        Clipboard.SetText(SelectedIndex.Definition);
        StatusMessage = "DDL del índice copiado al portapapeles.";
    }

    public bool IsSameTable(string database, string schema, string tableName) =>
        string.Equals(Database, database, StringComparison.Ordinal) &&
        string.Equals(Schema, schema, StringComparison.Ordinal) &&
        string.Equals(TableName, tableName, StringComparison.Ordinal);

    // ── Carga diferida por pestaña (lazy loading + caché) ──
    // Cada pestaña administra su propio ciclo de carga: consulta la BD la primera vez que se
    // visita, cachea el resultado, y solo vuelve a consultar ante un refresco explícito o un
    // cambio que invalida la caché (p. ej. tras ejecutar DDL). Así se evita cargar de golpe todo
    // el catálogo al abrir la tabla y se reduce la dependencia entre pestañas.
    //
    // "Core" agrupa Columns/Constraints/Properties/DDL porque provienen de una única consulta
    // (LoadTableDetailCommand); Triggers/Permissions/Dependencies son consultas independientes y
    // Data gestiona su propio ciclo (DataEditorViewModel).
    private bool _coreLoaded;
    private bool _triggersLoaded;
    private bool _permissionsLoaded;
    private bool _dependenciesLoaded;
    private bool _dataLoaded;
    private bool _completeDdlLoaded;

    // Serializa las cargas de ESTE editor: solo una a la vez. Razón: todas las consultas del
    // editor (core, triggers, permisos, dependencias y la del Data embebido) comparten la ÚNICA
    // NpgsqlConnection de la conexión (ver ConnectionSessionManager), y Npgsql no admite comandos
    // concurrentes en una sola conexión (lanza NpgsqlOperationInProgressException). Sin este
    // semáforo, al hacer "Abrir datos" el core (catálogo de tipos) y el SELECT del Data chocaban
    // y la grilla quedaba vacía. Con él, el core termina antes de que empiece la carga del Data.
    private readonly SemaphoreSlim _loadGate = new(1, 1);

    /// <summary>
    /// Garantiza que la pestaña indicada tenga su información cargada (la primera vez) y la
    /// sirva desde caché en adelante. Es el punto único al que llama el cambio de pestaña.
    /// Adquiere el semáforo de carga para que las consultas no se solapen en la conexión compartida.
    /// </summary>
    private async Task EnsureTabLoadedAsync(int tab)
    {
        await _loadGate.WaitAsync();
        try
        {
            await LoadTabAsync(tab);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>Despacha la carga de una pestaña. Sin semáforo: lo adquiere quien lo llama.</summary>
    private async Task LoadTabAsync(int tab)
    {
        switch (tab)
        {
            case TabColumns:
            case TabProperties:
            case TabIndexes:
                await EnsureCoreLoadedAsync();
                break;
            case TabDdl:
                await EnsureCoreLoadedAsync();
                await EnsureCompleteDdlLoadedAsync();
                break;
            case TabConstraints:
                await EnsureCoreLoadedAsync();
                await EnsureConstraintContextLoadedAsync();
                break;
            case TabTriggers:
                await EnsureTriggersLoadedAsync();
                break;
            case TabPermissions:
                await EnsurePermissionsLoadedAsync();
                break;
            case TabDependencies:
                await EnsureDependenciesLoadedAsync();
                break;
            case TabData:
                await EnsureDataLoadedAsync();
                break;
        }
    }

    /// <summary>Carga core: catálogo de tipos + detalle de la tabla (Columns/Constraints/Properties/DDL).</summary>
    private async Task EnsureCoreLoadedAsync()
    {
        if (_coreLoaded) return;
        _coreLoaded = true; // se marca antes para evitar reentradas en cambios rápidos de pestaña
        IsLoading = true;
        StatusMessage = null;
        try
        {
            await RefreshDataTypeCatalogAsync();

            if (IsNewTable)
            {
                Columns.Clear();
                Constraints.Clear();
                Indexes.Clear();
                SelectedIndex = null;
                ScriptText = string.Empty;
                NotifyTablePropertiesChanged();
                return;
            }

            _table = await _commandBus.SendAsync(new LoadTableDetailCommand(_server.Connection, Database, Schema, TableName));

            Columns.Clear();
            foreach (var column in _table.Columns.OrderBy(c => c.OrdinalPosition))
                Columns.Add(new ColumnRowViewModel(
                    column,
                    LookupDataType,
                    LookupIsUnique,
                    ForeignKeyColumnResolver.Resolve(_table, column.Name)));

            Constraints.Clear();
            foreach (var constraint in _table.Constraints)
                Constraints.Add(new ConstraintRowViewModel(constraint));
            // PostgreSQL 18 también expone NOT NULL en pg_constraint; en versiones anteriores
            // se proyecta desde pg_attribute sin duplicar los que ya devolvió el catálogo.
            var catalogNotNullColumns = _table.Constraints
                .Where(constraint => constraint.Type == ConstraintType.NotNull)
                .SelectMany(constraint => constraint.Columns)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            foreach (var column in _table.Columns.Where(column => !column.IsNullable))
            {
                if (catalogNotNullColumns.Contains(column.Name)) continue;
                Constraints.Add(new ConstraintRowViewModel(new DatabaseConstraint
                {
                    Name = $"{TableName}_{column.Name}_not_null",
                    Type = ConstraintType.NotNull,
                    Columns = [column.Name],
                    Definition = "NOT NULL",
                    IsValidated = true
                }));
            }

            Indexes.Clear();
            foreach (var index in _table.Indexes.OrderBy(index => index.Name))
                Indexes.Add(index);
            SelectedIndex = Indexes.FirstOrDefault();

            ScriptText = _scriptGenerator.GenerateCreateScript(_table);
            NotifyTablePropertiesChanged();
        }
        catch (Exception ex)
        {
            // Carga fallida: mensaje claro en español, sin dejar la grilla en estado inconsistente.
            StatusMessage = $"Error al cargar la tabla: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private async Task EnsureTriggersLoadedAsync()
    {
        if (_triggersLoaded) return;
        _triggersLoaded = true;
        try
        {
            Triggers.Clear();
            if (IsNewTable) { SelectedTrigger = null; return; }

            var triggers = await _commandBus.SendAsync(new LoadTriggersCommand(_server.Connection, Database, Schema, TableName));
            foreach (var trigger in triggers)
                Triggers.Add(new TriggerRowViewModel(trigger));
            SelectedTrigger = Triggers.FirstOrDefault();
        }
        catch (Exception ex)
        {
            // Algunos catálogos/motores no exponen triggers: pestaña vacía + mensaje claro.
            Triggers.Clear();
            SelectedTrigger = null;
            StatusMessage = $"Error al cargar triggers: {ex.Message}";
        }
    }

    private bool _constraintContextLoaded;

    private async Task EnsureConstraintContextLoadedAsync()
    {
        if (_constraintContextLoaded) return;
        _constraintContextLoaded = true;
        try
        {
            AvailableRelatedTables.Clear();
            if (!IsNewTable)
            {
                var tables = await _commandBus.SendAsync(
                    new LoadTablesCommand(_server.Connection, Database));
                foreach (var table in tables.OrderBy(t => t.Schema).ThenBy(t => t.Name))
                    AvailableRelatedTables.Add($"{table.Schema}.{table.Name}");

                await EnsureDependenciesLoadedAsync();
            }
            RebuildConstraintInsights();
            SelectedConstraint ??= Constraints.FirstOrDefault();
        }
        catch (Exception ex)
        {
            _constraintContextLoaded = false;
            StatusMessage = $"Error al cargar relaciones de constraints: {ex.Message}";
        }
    }

    private async Task EnsurePermissionsLoadedAsync()
    {
        if (_permissionsLoaded) return;
        _permissionsLoaded = true;
        try
        {
            Permissions.Clear();
            if (IsNewTable) { SelectedPermission = null; return; }

            var privileges = await _commandBus.SendAsync(new LoadTablePrivilegesCommand(_server.Connection, Database, Schema, TableName));
            foreach (var row in privileges.GroupBy(p => (p.Grantee, p.IsGrantable)))
            {
                var grantee = row.Key.Grantee;
                var isGrantable = row.Key.IsGrantable;
                var privs = row.Select(p => p.Privilege).OrderBy(x => x).ToList();
                Permissions.Add(new PrivilegeRowViewModel(grantee, privs, isGrantable, Schema, TableName));
            }
            SelectedPermission = Permissions.FirstOrDefault();
        }
        catch (Exception ex)
        {
            Permissions.Clear();
            SelectedPermission = null;
            StatusMessage = $"Error al cargar permisos: {ex.Message}";
        }
    }

    private async Task EnsureDependenciesLoadedAsync()
    {
        if (_dependenciesLoaded) return;
        _dependenciesLoaded = true;
        IsLoading = true;
        try
        {
            Dependencies.Clear();
            if (IsNewTable) { RebuildDependencyTrees(); return; }

            var deps = await _commandBus.SendAsync(new LoadTableDependenciesCommand(_server.Connection, Database, Schema, TableName));
            foreach (var dep in deps)
                Dependencies.Add(new DependencyRowViewModel(dep));
            RebuildDependencyTrees();
        }
        catch (Exception ex)
        {
            // Sin dependencias o catálogo no disponible: pestaña vacía + mensaje claro.
            Dependencies.Clear();
            RebuildDependencyTrees();
            StatusMessage = $"Error al cargar dependencias: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    private void RebuildDependencyTrees()
    {
        DependenciesThisTableUses.Clear();
        foreach (var root in DependencyTreeBuilder.Build(Dependencies, "Esta tabla depende de"))
            DependenciesThisTableUses.Add(root);

        ObjectsDependingOnThisTable.Clear();
        foreach (var root in DependencyTreeBuilder.Build(Dependencies, "Dependen de esta tabla"))
            ObjectsDependingOnThisTable.Add(root);

        SelectedDependencyNode = DependenciesThisTableUses.SelectMany(FlattenDependencyTree)
                                     .FirstOrDefault(node => !node.IsGroup)
                                 ?? ObjectsDependingOnThisTable.SelectMany(FlattenDependencyTree)
                                     .FirstOrDefault(node => !node.IsGroup);
        OnPropertyChanged(nameof(DependenciesThisTableUsesCount));
        OnPropertyChanged(nameof(ObjectsDependingOnThisTableCount));
    }

    private static IEnumerable<DependencyTreeNodeViewModel> FlattenDependencyTree(DependencyTreeNodeViewModel root)
    {
        yield return root;
        foreach (var child in root.Children.SelectMany(FlattenDependencyTree))
            yield return child;
    }

    /// <summary>Reconstruye solamente el mapa de dependencias sin recargar las demás pestañas.</summary>
    [RelayCommand]
    private async Task RefreshDependenciesAsync()
    {
        await _loadGate.WaitAsync();
        try
        {
            _dependenciesLoaded = false;
            await EnsureDependenciesLoadedAsync();
        }
        finally
        {
            _loadGate.Release();
        }
    }

    private async Task EnsureDataLoadedAsync()
    {
        // La primera vez se construye el DataEditorViewModel (su ctor dispara la consulta); si la
        // caché quedó invalidada (p. ej. tras un refresco) y ya existía, se recarga explícitamente.
        var firstConstruction = _data is null;
        var data = Data;
        if (!firstConstruction && !_dataLoaded)
            await data.RefreshCommand.ExecuteAsync(null);
        _dataLoaded = true;
    }

    private async Task EnsureCompleteDdlLoadedAsync()
    {
        if (_completeDdlLoaded || IsNewTable) return;
        _completeDdlLoaded = true;
        IsLoading = true;
        try
        {
            ScriptText = await _commandBus.SendAsync(new LoadCompleteTableDefinitionCommand(
                _server.Connection, Database, Schema, TableName));
        }
        catch (Exception ex)
        {
            _completeDdlLoaded = false;
            StatusMessage = $"Error al cargar el DDL completo: {ex.Message}";
        }
        finally
        {
            IsLoading = false;
        }
    }

    /// <summary>
    /// Actualización explícita (botón Refrescar) o tras ejecutar DDL: invalida la caché de todas
    /// las pestañas, recarga core (Columns/Constraints/Properties/DDL, lo que muta al editar y lo
    /// que suele estar a la vista) y la pestaña visible. El resto recargará diferidamente la
    /// próxima vez que se visiten.
    /// </summary>
    [RelayCommand]
    private async Task RefreshAsync()
    {
        await _loadGate.WaitAsync();
        try
        {
            _coreLoaded = _triggersLoaded = _permissionsLoaded = _dependenciesLoaded = _dataLoaded = _completeDdlLoaded = false;
            _constraintContextLoaded = false;
            await EnsureCoreLoadedAsync();
            await LoadTabAsync(SelectedTabIndex);
        }
        finally
        {
            _loadGate.Release();
        }
    }

    /// <summary>
    /// Loads the static, per-engine JSON catalog (tiposdata.txt) and merges in whatever
    /// domains/enums/composite types exist in this schema, so the Data Type picker always
    /// reflects both the engine's built-in types and this database's own custom types.
    /// </summary>
    private async Task RefreshDataTypeCatalogAsync()
    {
        var catalog = await _commandBus.SendAsync(new LoadDataTypeCatalogCommand(_server.Connection.ProviderType));
        var userTypes = await _commandBus.SendAsync(new LoadTypesCommand(_server.Connection, Database, Schema));
        var domains = await _commandBus.SendAsync(new LoadDomainsCommand(_server.Connection, Database, Schema));

        AvailableDataTypes.Clear();
        foreach (var dataType in catalog)
            AvailableDataTypes.Add(dataType);

        foreach (var userType in userTypes)
        {
            AvailableDataTypes.Add(new DataTypeDefinition
            {
                Name = userType.Name,
                Category = "User-defined",
                Description = $"{userType.Category} type defined in schema \"{userType.Schema}\"",
                IsUserDefined = true
            });
        }

        foreach (var domain in domains)
        {
            AvailableDataTypes.Add(new DataTypeDefinition
            {
                Name = domain.Name,
                Category = "User-defined",
                Description = $"Domain based on {domain.BaseType}, defined in schema \"{domain.Schema}\"",
                IsUserDefined = true
            });
        }
    }

    private DataTypeDefinition? LookupDataType(string typeName)
    {
        if (string.IsNullOrWhiteSpace(typeName))
            return null;

        var normalized = typeName.Trim();
        return AvailableDataTypes.FirstOrDefault(d =>
            string.Equals(d.Name, normalized, StringComparison.OrdinalIgnoreCase) ||
            d.Aliases.Any(alias => string.Equals(alias, normalized, StringComparison.OrdinalIgnoreCase)));
    }

    /// <summary>True when a column participates in any UNIQUE index (covers both explicit UNIQUE constraints and bare unique indexes - Postgres backs both the same way).</summary>
    private bool LookupIsUnique(string columnName) =>
        _table?.Indexes.Any(i => i.IsUnique && i.Columns.Contains(columnName)) ?? false;

    [RelayCommand]
    private async Task AddColumnAsync()
    {
        var scratch = ColumnRowViewModel.CreateNew(LookupDataType, LookupIsUnique);
        var dialogVm = new ColumnEditDialogViewModel(scratch, AvailableDataTypes, Columns);
        new ColumnEditDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();

        if (dialogVm.Result != ColumnEditDialogResult.Saved) return;

        if (IsNewTable)
        {
            Columns.Add(scratch);

            // Creación inmediata: en cuanto la tabla nueva tiene nombre y al menos una
            // columna, se crea en la BD sin necesidad de Guardar. Las siguientes altas ya
            // entran por la rama de tabla existente (ALTER ADD inmediato).
            if (!string.IsNullOrWhiteSpace(TableName))
            {
                var createError = await ExecuteScriptAsync(BuildCreateTableScript());
                if (createError is not null)
                {
                    StatusMessage = $"Error al crear la tabla: {createError}";
                    Columns.Remove(scratch);
                    return;
                }

                IsNewTable = false;
                Title = $"{TableName} (Properties)";
                await RefreshAsync(); // alinea _table y la grilla con la BD recién creada
                StatusMessage = $"Tabla \"{TableName}\" creada.";
                TableCreated?.Invoke(this, EventArgs.Empty); // refresca el explorador
            }
            else
            {
                OnColumnsChanged(); // aún sin nombre: solo vista previa DDL en vivo
            }
            return;
        }

        var error = await ExecuteScriptAsync(PostgresAlterStatementBuilder.AddColumn(Schema, TableName, scratch.ToDomain()));
        if (error is not null)
        {
            StatusMessage = $"Error al añadir la columna: {error}";
            return;
        }

        await RefreshAsync();
        StatusMessage = $"Columna \"{scratch.Name}\" añadida.";
    }

    [RelayCommand]
    private async Task EditColumnAsync(ColumnRowViewModel? row)
    {
        if (row is null) return;

        var scratch = row.CloneForEditing();
        var dialogVm = new ColumnEditDialogViewModel(scratch, AvailableDataTypes, Columns, editing: row);
        new ColumnEditDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();

        switch (dialogVm.Result)
        {
            case ColumnEditDialogResult.Saved:
                row.CopyEditableFieldsFrom(scratch);
                // Tabla existente: aplica el ALTER a la BD al instante para mantener grilla
                // y datos sincronizados. Tabla nueva: la grilla ya está viva vía INPC.
                if (!row.IsNew && row.Original is not null && row.IsDirty)
                {
                    var script = string.Join(Environment.NewLine,
                        PostgresAlterStatementBuilder.AlterColumn(Schema, TableName, row.Original, row.ToDomain()));
                    var error = await ExecuteScriptAsync(script);
                    if (error is not null)
                        StatusMessage = $"Error al modificar la columna: {error}";
                    else
                    {
                        await RefreshAsync();
                        StatusMessage = $"Columna \"{row.Name}\" modificada.";
                    }
                }
                else OnColumnsChanged();
                break;

            case ColumnEditDialogResult.Deleted:
                await DeleteColumnNowAsync(row);
                break;
        }
    }

    [RelayCommand]
    private void RenameColumn(ColumnRowViewModel? row)
    {
        if (row is null) return;

        var dialogVm = new RenameColumnDialogViewModel(row, Columns);
        new RenameColumnDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
    }

    [RelayCommand]
    private async Task DropColumnDirectAsync(ColumnRowViewModel? row)
    {
        if (row is null) return;

        var confirm = AppDialog.Show(
            $"¿Seguro que quieres borrar la columna \"{row.Name}\"?", "Drop Column",
            AppDialogButtons.YesNo, AppDialogKind.Warning);
        if (confirm == AppDialogResult.Yes)
            await DeleteColumnNowAsync(row);
    }

    /// <summary>
    /// Elimina la columna: la quita de la grilla al instante y, si la tabla ya existe en
    /// la BD, ejecuta el DROP COLUMN inmediatamente (antes abría un script en otra pestaña,
    /// lo que dejaba la grilla y la BD dessincronizadas). Para tablas nuevas solo muta el
    /// borrador en memoria.
    /// </summary>
    private async Task DeleteColumnNowAsync(ColumnRowViewModel row)
    {
        var name = row.Original?.Name ?? row.Name;
        Columns.Remove(row);

        if (!row.IsNew && row.Original is not null)
        {
            var error = await ExecuteScriptAsync(
                PostgresAlterStatementBuilder.DropColumn(Schema, TableName, row.Original.Name));
            if (error is not null)
            {
                StatusMessage = $"Error al eliminar la columna: {error}";
                return;
            }
            await RefreshAsync();
            StatusMessage = $"Columna \"{name}\" eliminada.";
        }
        else
        {
            OnColumnsChanged();
        }
    }

    [RelayCommand]
    private async Task DuplicateColumnAsync(ColumnRowViewModel? row)
    {
        if (row is null) return;

        var copy = row.CloneForEditing();
        copy.Name = NextAvailableCopyName(row.Name);
        var dialogVm = new ColumnEditDialogViewModel(copy, AvailableDataTypes, Columns);
        new ColumnEditDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();

        if (dialogVm.Result != ColumnEditDialogResult.Saved) return;

        if (IsNewTable)
        {
            Columns.Add(copy);
            OnColumnsChanged();
            return;
        }

        // Tabla existente: aplica el ADD a la BD al instante (mismo criterio que añadir).
        var error = await ExecuteScriptAsync(PostgresAlterStatementBuilder.AddColumn(Schema, TableName, copy.ToDomain()));
        if (error is not null)
        {
            StatusMessage = $"Error al duplicar la columna: {error}";
            return;
        }
        await RefreshAsync();
        StatusMessage = $"Columna \"{copy.Name}\" añadida.";
    }

    private string NextAvailableCopyName(string baseName)
    {
        var candidate = $"{baseName}_copy";
        var suffix = 2;
        while (Columns.Any(c => string.Equals(c.Name, candidate, StringComparison.OrdinalIgnoreCase)))
        {
            candidate = $"{baseName}_copy{suffix}";
            suffix++;
        }
        return candidate;
    }

    [RelayCommand]
    private void ReorderColumns()
    {
        var dialogVm = new ReorderColumnsDialogViewModel(Columns);
        new ReorderColumnsDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();

        if (!dialogVm.Applied) return;

        var reordered = dialogVm.Items.ToList();
        Columns.Clear();
        foreach (var column in reordered)
            Columns.Add(column);

        OnColumnsChanged();
    }

    [RelayCommand]
    private void CopyColumnNames() =>
        System.Windows.Clipboard.SetText(string.Join(", ", Columns.Select(c => c.Name)));

    [RelayCommand]
    private void ExportColumnList()
    {
        var dialog = new SaveFileDialog { FileName = $"{TableName}_columns.csv", Filter = "CSV files (*.csv)|*.csv|All files (*.*)|*.*" };
        if (dialog.ShowDialog() != true) return;

        var lines = new List<string> { "Name,DataType,Length,Precision,Scale,Nullable,Default,Identity,PrimaryKey,Unique,Comment" };
        lines.AddRange(Columns.Select(c => string.Join(",",
            CsvField(c.Name), CsvField(c.DataType), c.MaxLength, c.NumericPrecision, c.NumericScale,
            c.IsNullable, CsvField(c.DefaultValue), c.IsIdentity, c.IsPrimaryKey, c.IsUnique, CsvField(c.Comment))));

        File.WriteAllLines(dialog.FileName, lines);
    }

    private static string CsvField(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;
        return value.Contains(',') || value.Contains('"') || value.Contains('\n')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
    }

    [RelayCommand]
    private void GenerateColumnScript()
    {
        if (IsNewTable)
        {
            GenerateCreateTableScript();
            return;
        }

        EmitScript(BuildColumnStatements(), "No hay cambios de columnas para generar.");
    }

    [RelayCommand]
    private async Task SaveChangesAsync()
    {
        if (IsNewTable)
        {
            if (string.IsNullOrWhiteSpace(TableName))
            {
                StatusMessage = "El nombre de la tabla es obligatorio.";
                return;
            }

            if (Columns.Count == 0)
            {
                StatusMessage = "Agrega al menos una columna.";
                return;
            }

            var createError = await ExecuteScriptAsync(BuildCreateTableScript());
            if (createError is not null)
            {
                StatusMessage = $"Error al crear la tabla: {createError}";
                return;
            }

            IsNewTable = false;
            Title = $"{TableName} (Properties)";
            StatusMessage = $"Tabla \"{TableName}\" creada correctamente.";
            await RefreshAsync();
            return;
        }

        var statements = new List<string>();
        statements.AddRange(BuildColumnStatements());
        statements.AddRange(BuildConstraintStatements());
        if (statements.Count == 0)
        {
            StatusMessage = "No hay cambios para guardar.";
            return;
        }

        var saveError = await ExecuteScriptAsync(string.Join(Environment.NewLine, statements));
        await RefreshAsync();
        StatusMessage = saveError is null ? "Cambios guardados correctamente." : $"Error al guardar: {saveError}";
    }

    private async Task<string?> ExecuteScriptAsync(string script)
    {
        var results = await _commandBus.SendAsync(new ExecuteScriptCommand(_server.Connection, new QueryText(script), Database));
        return results.FirstOrDefault(r => r.Status == QueryExecutionStatus.Failed)?.ErrorMessage;
    }

    private List<string> BuildColumnStatements()
    {
        var statements = new List<string>();
        foreach (var row in Columns)
        {
            if (row.IsNew)
                statements.Add(PostgresAlterStatementBuilder.AddColumn(Schema, TableName, row.ToDomain()));
            else if (row.IsDirty && row.Original is not null)
                statements.AddRange(PostgresAlterStatementBuilder.AlterColumn(Schema, TableName, row.Original, row.ToDomain()));
        }
        return statements;
    }

    private List<string> BuildConstraintStatements()
    {
        var statements = new List<string>();
        foreach (var row in Constraints)
        {
            if (row.IsMarkedForDeletion && !row.IsNew && row.Original is not null)
            {
                statements.Add(row.Original.Type == ConstraintType.NotNull
                    ? PostgresAlterStatementBuilder.DropNotNull(Schema, TableName, row.Original.Columns.Single())
                    : PostgresAlterStatementBuilder.DropConstraint(Schema, TableName, row.Original.Name));
            }
            else if (row.IsNew)
                statements.Add(PostgresAlterStatementBuilder.AddConstraint(Schema, TableName, row.ToDomain()));
            else if (row.IsDirty && row.Original is not null)
            {
                if (row.Original.Type == ConstraintType.NotNull || row.Type == ConstraintType.NotNull)
                {
                    if (row.Original.Type == ConstraintType.NotNull)
                        statements.Add(PostgresAlterStatementBuilder.DropNotNull(
                            Schema, TableName, row.Original.Columns.Single()));
                    statements.Add(PostgresAlterStatementBuilder.AddConstraint(Schema, TableName, row.ToDomain()));
                }
                else
                {
                    statements.AddRange(PostgresAlterStatementBuilder.ModifyConstraint(
                        Schema, TableName, row.Original, row.ToDomain()));
                }
            }
        }
        return statements;
    }

    /// <summary>Builds a full CREATE TABLE from the columns/constraints entered so far - reuses the same generator Phase 1 built for existing tables, just fed an in-memory table instead of one loaded from the database.</summary>
    private void GenerateCreateTableScript()
    {
        if (string.IsNullOrWhiteSpace(TableName))
        {
            StatusMessage = "El nombre de la tabla es obligatorio.";
            return;
        }

        if (Columns.Count == 0)
        {
            StatusMessage = "Agrega al menos una columna.";
            return;
        }

        _openScript(_server.Connection, BuildCreateTableScript(), Database);
    }

    private string BuildCreateTableScript()
    {
        var columns = Columns.Select(c => c.ToDomain()).ToList();
        foreach (var notNull in Constraints.Where(c => c.Type == ConstraintType.NotNull && !c.IsMarkedForDeletion))
        {
            foreach (var columnName in notNull.ToDomain().Columns)
            {
                var column = columns.FirstOrDefault(c =>
                    string.Equals(c.Name, columnName, StringComparison.OrdinalIgnoreCase));
                if (column is not null) column.IsNullable = false;
            }
        }

        var transientTable = new DatabaseTable
        {
            Name = new ObjectName(TableName),
            Schema = new SchemaName(Schema),
            Columns = columns,
            Constraints = Constraints.Where(c => c.Type != ConstraintType.NotNull)
                .Select(c => c.ToDomain()).ToList()
        };

        return _scriptGenerator.GenerateCreateScript(transientTable);
    }

    [RelayCommand]
    private async Task AddConstraintAsync()
    {
        var row = ConstraintRowViewModel.CreateNew();
        var dialogVm = new ConstraintEditDialogViewModel(
            row, Columns.Select(c => c.Name), AvailableRelatedTables, Constraints,
            LoadRelatedColumnNamesAsync, tableName: TableName);
        new ConstraintEditDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogVm.Result != ConstraintEditDialogResult.Saved) return;

        Constraints.Add(row);
        SelectedConstraint = row;
        RebuildConstraintInsights();
        StatusMessage = $"Restricción «{row.Name}» preparada. Use Aplicar cambios para ejecutarla.";
        await Task.CompletedTask;
    }

    private bool HasSelectedConstraint() => SelectedConstraint is not null;

    [RelayCommand(CanExecute = nameof(HasSelectedConstraint))]
    private async Task EditSelectedConstraintAsync()
    {
        if (SelectedConstraint is not { } selected) return;
        var scratch = selected.CloneForEditing();
        var dialogVm = new ConstraintEditDialogViewModel(
            scratch, Columns.Select(c => c.Name), AvailableRelatedTables, Constraints,
            LoadRelatedColumnNamesAsync, selected, TableName);
        new ConstraintEditDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogVm.Result != ConstraintEditDialogResult.Saved) return;

        selected.CopyEditableValuesFrom(scratch);
        RebuildConstraintInsights();
        OnPropertyChanged(nameof(SelectedConstraintDdl));
        StatusMessage = $"Cambios de «{selected.Name}» preparados para aplicar.";
        await Task.CompletedTask;
    }

    [RelayCommand(CanExecute = nameof(HasSelectedConstraint))]
    private void DeleteSelectedConstraint()
    {
        if (SelectedConstraint is not { } row) return;
        var dialog = new ConfirmDialogViewModel(
            "Eliminar restricción",
            $"¿Preparar la eliminación de «{row.Name}»? El cambio se ejecutará al pulsar Aplicar cambios.",
            confirmText: "Eliminar", kind: "DeleteOutline", accentHex: "#C53030");
        new ConfirmDialogWindow(dialog) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialog.Result != ConfirmDialogResult.Confirmed) return;

        RemoveConstraint(row);
        SelectedConstraint = Constraints.FirstOrDefault(c => !c.IsMarkedForDeletion) ?? Constraints.FirstOrDefault();
        RebuildConstraintInsights();
        StatusMessage = row.IsNew
            ? "La restricción nueva fue descartada."
            : $"Eliminación de «{row.Name}» preparada para aplicar.";
    }

    [RelayCommand]
    private void RemoveConstraint(ConstraintRowViewModel? row)
    {
        if (row is null) return;
        if (row.IsNew) Constraints.Remove(row);
        else row.IsMarkedForDeletion = !row.IsMarkedForDeletion;
        RebuildConstraintInsights();
    }

    [RelayCommand]
    private void GenerateConstraintScript()
    {
        EmitScript(BuildConstraintStatements(), "No hay cambios de restricciones para generar.");
    }

    private async Task<IReadOnlyList<string>> LoadRelatedColumnNamesAsync(string qualifiedName)
    {
        var (schema, table) = ParseQualifiedName(qualifiedName);
        var detail = await _commandBus.SendAsync(new LoadTableDetailCommand(
            _server.Connection, Database, schema, table));
        return detail.Columns.OrderBy(column => column.OrdinalPosition).Select(column => column.Name).ToList();
    }

    private void RebuildConstraintInsights()
    {
        ConstraintsView.Refresh();
        ConstraintIssues.Clear();
        ConstraintRelationships.Clear();

        var active = Constraints.Where(c => !c.IsMarkedForDeletion).ToList();
        foreach (var duplicate in active.GroupBy(c => c.Name, StringComparer.OrdinalIgnoreCase).Where(g => g.Count() > 1))
            ConstraintIssues.Add(new ConstraintIssueViewModel(
                "Error", "Nombre duplicado", $"Existen {duplicate.Count()} restricciones llamadas «{duplicate.Key}».", duplicate.Key));

        foreach (var constraint in active)
        {
            if (constraint.HasProblem)
                ConstraintIssues.Add(new ConstraintIssueViewModel(
                    constraint.IsValidated ? "Advertencia" : "Error",
                    constraint.DisplayType,
                    constraint.ProblemSummary ?? "Revise la definición.",
                    constraint.Name));

            if (constraint.IsForeignKey && !string.IsNullOrWhiteSpace(constraint.ReferencedTable))
            {
                ConstraintRelationships.Add(new ConstraintRelationshipViewModel(
                    "Saliente",
                    $"{Schema}.{TableName}",
                    constraint.ColumnsSummary,
                    constraint.Name,
                    constraint.ReferencedTable!,
                    constraint.ReferencedColumnsText ?? "—",
                    constraint.ActionSummary,
                    constraint.ReferencedTable!,
                    false));
            }
        }

        foreach (var incoming in Dependencies.Where(dependency =>
                     dependency.Kind.Equals("Clave foránea", StringComparison.OrdinalIgnoreCase) &&
                     dependency.Direction.Equals("Dependen de esta tabla", StringComparison.OrdinalIgnoreCase) &&
                     !string.IsNullOrWhiteSpace(dependency.ParentName)))
        {
            var source = $"{incoming.Schema}.{incoming.ParentName}";
            ConstraintRelationships.Add(new ConstraintRelationshipViewModel(
                "Entrante", source, "—", incoming.Name,
                $"{Schema}.{TableName}", "—", "Referencia esta tabla", source, true));
        }

        NotifyConstraintSummaryChanged();
        RebuildSelectedConstraintDependencies();
    }

    private sealed class ConstraintDisplayComparer : IComparer
    {
        public static ConstraintDisplayComparer Instance { get; } = new();

        public int Compare(object? x, object? y)
        {
            if (ReferenceEquals(x, y)) return 0;
            if (x is not ConstraintRowViewModel left) return -1;
            if (y is not ConstraintRowViewModel right) return 1;

            var typeComparison = TypeOrder(left.Type).CompareTo(TypeOrder(right.Type));
            return typeComparison != 0
                ? typeComparison
                : StringComparer.OrdinalIgnoreCase.Compare(left.Name, right.Name);
        }

        private static int TypeOrder(ConstraintType type) => type switch
        {
            ConstraintType.PrimaryKey => 0,
            ConstraintType.ForeignKey => 1,
            ConstraintType.Unique => 2,
            ConstraintType.Check => 3,
            ConstraintType.NotNull => 4,
            ConstraintType.Exclusion => 5,
            _ => 6
        };
    }

    private void RebuildSelectedConstraintDependencies()
    {
        SelectedConstraintDependencies.Clear();
        if (SelectedConstraint is not { } selected) return;

        foreach (var column in selected.ToDomain().Columns)
            SelectedConstraintDependencies.Add(new ConstraintDependencyItemViewModel(
                "Columna", column, $"Columna local {Schema}.{TableName}.{column}"));

        if (selected.IsForeignKey && !string.IsNullOrWhiteSpace(selected.ReferencedTable))
        {
            var referenced = selected.ToDomain().ReferencedColumns ?? [];
            SelectedConstraintDependencies.Add(new ConstraintDependencyItemViewModel(
                "Tabla relacionada", selected.ReferencedTable!,
                $"{selected.ColumnsSummary} → {string.Join(", ", referenced)}", selected.ReferencedTable));
        }

        foreach (var index in Indexes.Where(index =>
                     string.Equals(index.Name, selected.Name, StringComparison.OrdinalIgnoreCase) ||
                     index.Columns.SequenceEqual(selected.ToDomain().Columns, StringComparer.OrdinalIgnoreCase)))
            SelectedConstraintDependencies.Add(new ConstraintDependencyItemViewModel(
                "Índice", index.Name, index.Definition ?? string.Join(", ", index.Columns)));

        foreach (var dependency in Dependencies.Where(dependency =>
                     dependency.Name.Equals(selected.Name, StringComparison.OrdinalIgnoreCase) ||
                     dependency.Definition?.Contains(selected.Name, StringComparison.OrdinalIgnoreCase) == true))
            SelectedConstraintDependencies.Add(new ConstraintDependencyItemViewModel(
                dependency.Kind, dependency.QualifiedName,
                dependency.Definition ?? dependency.Direction,
                dependency.ParentName is null ? null : $"{dependency.Schema}.{dependency.ParentName}"));
    }

    private void NotifyConstraintSummaryChanged()
    {
        OnPropertyChanged(nameof(ConstraintCount));
        OnPropertyChanged(nameof(PrimaryKeyConstraintCount));
        OnPropertyChanged(nameof(ForeignKeyConstraintCount));
        OnPropertyChanged(nameof(UniqueConstraintCount));
        OnPropertyChanged(nameof(CheckConstraintCount));
        OnPropertyChanged(nameof(NotNullConstraintCount));
        OnPropertyChanged(nameof(ConstraintProblemCount));
        OnPropertyChanged(nameof(SelectedConstraintDdl));
    }

    private string? BuildIntegrityInspectionSql(ConstraintRowViewModel row)
    {
        var constraint = row.ToDomain();
        var localTable = $"{QuoteIdentifier(Schema)}.{QuoteIdentifier(TableName)}";
        var columns = constraint.Columns.Select(QuoteIdentifier).ToList();
        if (columns.Count == 0) return null;

        return constraint.Type switch
        {
            ConstraintType.NotNull => $"SELECT COUNT(*) FROM {localTable} WHERE {columns[0]} IS NULL;",
            ConstraintType.PrimaryKey => BuildDuplicateInspection(localTable, columns, includeNulls: true),
            ConstraintType.Unique => BuildDuplicateInspection(localTable, columns, includeNulls: false),
            ConstraintType.ForeignKey when !string.IsNullOrWhiteSpace(constraint.ReferencedTable) =>
                BuildForeignKeyInspection(localTable, constraint),
            ConstraintType.Check when ExtractCheckExpression(constraint.CheckExpression) is { Length: > 0 } expression =>
                $"SELECT COUNT(*) FROM {localTable} WHERE NOT ({expression});",
            _ => null
        };
    }

    private static string BuildDuplicateInspection(string table, IReadOnlyList<string> columns, bool includeNulls)
    {
        var list = string.Join(", ", columns);
        var nullFilter = includeNulls
            ? string.Empty
            : $" WHERE {string.Join(" AND ", columns.Select(column => $"{column} IS NOT NULL"))}";
        return $"SELECT COUNT(*) FROM (SELECT {list} FROM {table}{nullFilter} GROUP BY {list} HAVING COUNT(*) > 1) AS violations;";
    }

    private string BuildForeignKeyInspection(string localTable, DatabaseConstraint constraint)
    {
        var (refSchema, refTable) = ParseQualifiedName(constraint.ReferencedTable!);
        var referencedTable = $"{QuoteIdentifier(refSchema)}.{QuoteIdentifier(refTable)}";
        var referencedColumns = constraint.ReferencedColumns ?? [];
        if (constraint.Columns.Count != referencedColumns.Count || referencedColumns.Count == 0)
            throw new InvalidOperationException("Las columnas locales y referenciadas no coinciden.");

        var localNotNull = string.Join(" AND ", constraint.Columns.Select(column => $"l.{QuoteIdentifier(column)} IS NOT NULL"));
        var join = string.Join(" AND ", constraint.Columns.Zip(referencedColumns,
            (local, referenced) => $"r.{QuoteIdentifier(referenced)} = l.{QuoteIdentifier(local)}"));
        return $"SELECT COUNT(*) FROM {localTable} AS l WHERE {localNotNull} AND NOT EXISTS (SELECT 1 FROM {referencedTable} AS r WHERE {join});";
    }

    private static string? ExtractCheckExpression(string? definition)
    {
        if (string.IsNullOrWhiteSpace(definition)) return null;
        var text = definition.Trim();
        if (!text.StartsWith("CHECK", StringComparison.OrdinalIgnoreCase)) return text;
        var open = text.IndexOf('(');
        var close = text.LastIndexOf(')');
        return open >= 0 && close > open ? text[(open + 1)..close] : text;
    }

    private (string Schema, string Table) ParseQualifiedName(string qualifiedName)
    {
        var cleaned = qualifiedName.Trim();
        var dot = cleaned.LastIndexOf('.');
        return dot < 0
            ? (Schema, Unquote(cleaned))
            : (Unquote(cleaned[..dot]), Unquote(cleaned[(dot + 1)..]));
    }

    private static string Unquote(string identifier)
    {
        var value = identifier.Trim();
        return value.Length >= 2 && value[0] == '"' && value[^1] == '"'
            ? value[1..^1].Replace("\"\"", "\"")
            : value;
    }

    [RelayCommand(CanExecute = nameof(CanValidateSelectedConstraint))]
    private async Task ValidateSelectedConstraintAsync()
    {
        if (SelectedConstraint is not { SupportsValidation: true, IsNew: false } row) return;
        var sql = $"ALTER TABLE {QuoteIdentifier(Schema)}.{QuoteIdentifier(TableName)} VALIDATE CONSTRAINT {QuoteIdentifier(row.Name)};";
        var error = await ExecuteScriptAsync(sql);
        if (error is not null)
        {
            ConstraintIntegrityHasProblems = true;
            ConstraintIntegritySummary = $"No se pudo validar: {error}";
            StatusMessage = $"Error al validar «{row.Name}»: {error}";
            return;
        }

        row.IsValidated = true;
        ConstraintIntegrityHasProblems = false;
        ConstraintIntegritySummary = "PostgreSQL validó todos los registros existentes correctamente.";
        StatusMessage = $"Restricción «{row.Name}» validada.";
        RebuildConstraintInsights();
    }

    private bool CanValidateSelectedConstraint() =>
        SelectedConstraint is { SupportsValidation: true, IsNew: false, IsMarkedForDeletion: false } && !IsInspectingConstraint;

    [RelayCommand(CanExecute = nameof(HasSelectedConstraint))]
    private async Task InspectSelectedConstraintAsync()
    {
        if (SelectedConstraint is not { } row) return;
        if (row.IsNew || row.IsMarkedForDeletion)
        {
            ConstraintIntegrityHasProblems = row.HasProblem;
            ConstraintIntegritySummary = row.ProblemSummary ?? "La restricción todavía no existe en PostgreSQL.";
            return;
        }

        IsInspectingConstraint = true;
        ValidateSelectedConstraintCommand.NotifyCanExecuteChanged();
        try
        {
            var sql = BuildIntegrityInspectionSql(row);
            if (sql is null)
            {
                ConstraintIntegrityHasProblems = !row.IsValidated;
                ConstraintIntegritySummary = row.IsValidated
                    ? "La restricción está activa y validada por PostgreSQL."
                    : "La restricción figura como NOT VALID.";
                return;
            }

            var result = await _commandBus.SendAsync(new ExecuteQueryCommand(
                _server.Connection, new QueryText(sql), Database));
            if (result.Status == QueryExecutionStatus.Failed)
                throw new InvalidOperationException(result.ErrorMessage ?? "PostgreSQL no pudo inspeccionar la restricción.");
            var violations = result.Rows.Count == 0 || result.Rows[0].Count == 0
                ? 0L
                : Convert.ToInt64(result.Rows[0][0] ?? 0, System.Globalization.CultureInfo.InvariantCulture);
            ConstraintIntegrityHasProblems = violations > 0;
            ConstraintIntegritySummary = violations == 0
                ? "Integridad comprobada: no se encontraron registros que infrinjan la restricción."
                : $"Se detectaron {violations} registro(s) que requieren revisión.";
        }
        catch (Exception ex)
        {
            ConstraintIntegrityHasProblems = true;
            ConstraintIntegritySummary = $"Error al inspeccionar integridad: {ex.Message}";
        }
        finally
        {
            IsInspectingConstraint = false;
            ValidateSelectedConstraintCommand.NotifyCanExecuteChanged();
        }
    }

    [RelayCommand(CanExecute = nameof(CanOpenRelatedTable))]
    private void OpenRelatedTable(string? qualifiedName = null)
    {
        qualifiedName ??= SelectedConstraint?.ReferencedTable;
        if (string.IsNullOrWhiteSpace(qualifiedName)) return;
        var (schema, table) = ParseQualifiedName(qualifiedName);
        RelatedTableNavigationRequested?.Invoke(this, (schema, table));
    }

    private bool CanOpenRelatedTable(string? qualifiedName = null) =>
        !string.IsNullOrWhiteSpace(qualifiedName ?? SelectedConstraint?.ReferencedTable);

    [RelayCommand]
    private void NavigateColumnConstraint(ColumnRowViewModel? column)
    {
        if (column is null) return;
        var constraint = Constraints.FirstOrDefault(c => !c.IsMarkedForDeletion &&
            c.ToDomain().Columns.Contains(column.Name, StringComparer.OrdinalIgnoreCase));
        if (constraint is null)
        {
            StatusMessage = $"La columna «{column.Name}» no pertenece a una restricción.";
            return;
        }
        SelectedConstraint = constraint;
        SelectedTabIndex = TabConstraints;
    }

    [RelayCommand]
    private void SelectRelationshipConstraint(ConstraintRelationshipViewModel? relationship)
    {
        if (relationship is null) return;
        if (relationship.IsIncoming)
        {
            OpenRelatedTable(relationship.RelatedTable);
            return;
        }
        SelectedConstraint = Constraints.FirstOrDefault(c =>
            string.Equals(c.Name, relationship.ConstraintName, StringComparison.OrdinalIgnoreCase));
    }

    private void EmitScript(List<string> statements, string emptyMessage)
    {
        if (statements.Count == 0)
        {
            StatusMessage = emptyMessage;
            return;
        }

        _openScript(_server.Connection, string.Join(Environment.NewLine, statements), Database);
    }

    [RelayCommand]
    private void CopyScript()
    {
        if (!string.IsNullOrEmpty(ScriptText))
            Clipboard.SetText(ScriptText);
    }

    [RelayCommand]
    private void SaveScript()
    {
        var dialog = new SaveFileDialog { FileName = $"{TableName}.sql", Filter = "SQL files (*.sql)|*.sql|All files (*.*)|*.*" };
        if (dialog.ShowDialog() == true)
            File.WriteAllText(dialog.FileName, ScriptText);
    }

    [RelayCommand]
    private void ExecuteScript()
    {
        if (!string.IsNullOrWhiteSpace(ScriptText))
            _openScript(_server.Connection, ScriptText, Database);
    }

    private static string QuoteIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"")}\"";
}
