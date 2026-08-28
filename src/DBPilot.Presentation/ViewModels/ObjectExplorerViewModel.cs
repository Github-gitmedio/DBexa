using System.Collections.ObjectModel;
using System.IO;
using System.Text;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Connections;
using DBPilot.Application.Explorer;
using DBPilot.Application.Export;
using DBPilot.Application.Scripting;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Exceptions;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.Views;
using DBPilot.Shared.Messaging;
using Microsoft.Win32;

namespace DBPilot.Presentation.ViewModels;

public enum TableScriptKind { Create, Drop, Alter, Select, Insert }
public enum TableExportFormat { Sql, Csv, Json, Xml, Excel }
public enum TableImportFormat { Csv, Json, Excel }

public sealed class ConnectionsChangedEventArgs(IReadOnlyList<DatabaseServer> connections) : EventArgs
{
    public IReadOnlyList<DatabaseServer> Connections { get; } = connections;
}

public partial class ObjectExplorerViewModel(
    ICommandBus commandBus,
    ITableScriptGenerator scriptGenerator,
    IAuditLog auditLog,
    IConnectionSessionManager sessions,
    Action<DatabaseConnection, string, string?> openScript) : ObservableObject
{
    // Cada nodo hereda un menú contextual grande. Mantener una ventana visual acotada
    // evita que WPF cree cientos de plantillas al mismo tiempo; el contador conserva el
    // total real y permite al usuario refinar sin perder resultados del índice.
    private const int SearchResultDisplayLimit = 120;
    private readonly Dictionary<(Guid ServerId, string Database), IReadOnlyList<ExplorerCatalogObjectInfo>> _searchCatalogCache = [];
    private CancellationTokenSource? _searchCancellation;
    private long _searchVersion;
    private bool _searchModeActive;
    private readonly Dictionary<Guid, TreeConnectionState> _connectionStates = [];

    /// <summary>Raised when the user picks "Nueva tabla" on the Tables folder - only MainWindow can open a new docked tab with no existing row to dedupe against.</summary>
    public event EventHandler<(DatabaseServer Server, string Database, string Schema)>? NewTableRequested;
    /// <summary>
    /// Notifica una instantánea completa después de refrescar los perfiles. El editor SQL
    /// consume esta señal para mantener sus ComboBox sincronizados con el Explorador.
    /// </summary>
    public event EventHandler<ConnectionsChangedEventArgs>? ConnectionsChanged;
    public ObservableCollection<TreeNodeViewModel> Servers { get; } = [];
    public ObservableCollection<TreeNodeViewModel> SearchResults { get; } = [];

    public IEnumerable<TreeNodeViewModel> ExplorerNodes => HasSearchText ? SearchResults : Servers;
    public bool HasSearchText => !string.IsNullOrWhiteSpace(SearchText);

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private bool _isSearching;

    [ObservableProperty]
    private string _searchStatus = string.Empty;

    partial void OnSearchTextChanged(string value)
    {
        var hasSearchText = !string.IsNullOrWhiteSpace(value);
        // ExplorerNodes no debe notificarse por cada tecla. Volver a enlazar el TreeView
        // completo destruía y recreaba todos sus contenedores en cada pulsación.
        if (_searchModeActive != hasSearchText)
        {
            _searchModeActive = hasSearchText;
            OnPropertyChanged(nameof(HasSearchText));
            OnPropertyChanged(nameof(ExplorerNodes));
        }

        _searchCancellation?.Cancel();

        if (!hasSearchText)
        {
            SearchResults.Clear();
            SearchStatus = string.Empty;
            IsSearching = false;
            return;
        }

        var cancellation = new CancellationTokenSource();
        _searchCancellation = cancellation;
        _ = SearchExplorerAsync(value.Trim(), ++_searchVersion, cancellation);
    }

    [RelayCommand]
    private void ClearSearch() => SearchText = string.Empty;

    private async Task SearchExplorerAsync(string query, long version, CancellationTokenSource cancellation)
    {
        var cancellationToken = cancellation.Token;
        try
        {
            IsSearching = true;
            SearchStatus = "Buscando objetos…";
            await Task.Delay(220, cancellationToken);

            if (query.Length < 2)
            {
                if (version == _searchVersion)
                {
                    SearchResults.Clear();
                    SearchStatus = "Escriba al menos 2 caracteres para buscar.";
                }
                return;
            }

            var catalogs = new List<(DatabaseServer Server, string Database, IReadOnlyList<ExplorerCatalogObjectInfo> Objects)>();
            foreach (var (server, database) in GetSearchDatabases())
            {
                cancellationToken.ThrowIfCancellationRequested();
                var objects = await LoadSearchCatalogAsync(server, database, cancellationToken);
                catalogs.Add((server, database, objects));
            }

            var matches = await Task.Run(() => catalogs
                .SelectMany(catalog => catalog.Objects.Select(item => new
                {
                    catalog.Server,
                    catalog.Database,
                    Item = item,
                    Rank = ObjectExplorerSearchMatcher.Rank(item, query)
                }))
                .Where(result => result.Rank < int.MaxValue)
                .OrderBy(result => result.Rank)
                .ThenBy(result => result.Item.Schema, StringComparer.CurrentCultureIgnoreCase)
                .ThenBy(result => result.Item.Name, StringComparer.CurrentCultureIgnoreCase)
                .ToArray(), cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (version != _searchVersion)
                return;

            // Crear los ViewModels y todas sus colecciones fuera del Dispatcher evita que
            // cada AddChild dispare una medición/layout del TreeView visible.
            var resultRoots = await Task.Run(() => BuildSearchResultTree(matches
                .Take(SearchResultDisplayLimit)
                .Select(result => (result.Server, result.Database, result.Item))), cancellationToken);

            cancellationToken.ThrowIfCancellationRequested();
            if (version != _searchVersion)
                return;

            SearchResults.Clear();
            foreach (var root in resultRoots)
                SearchResults.Add(root);

            SearchStatus = matches.Length switch
            {
                0 => "No se encontraron objetos.",
                > SearchResultDisplayLimit => $"{matches.Length} objetos encontrados · mostrando los primeros {SearchResultDisplayLimit}. Refine la búsqueda.",
                1 => "1 objeto encontrado.",
                _ => $"{matches.Length} objetos encontrados."
            };
        }
        catch (OperationCanceledException)
        {
            // Comportamiento normal cuando el usuario continúa escribiendo.
        }
        catch (Exception ex)
        {
            if (version == _searchVersion)
            {
                SearchResults.Clear();
                SearchStatus = $"No se pudo buscar: {ex.Message}";
            }
        }
        finally
        {
            if (version == _searchVersion)
            {
                IsSearching = false;
                _searchCancellation = null;
            }
            cancellation.Dispose();
        }
    }

    private IReadOnlyList<(DatabaseServer Server, string Database)> GetSearchDatabases()
    {
        var databases = new List<(DatabaseServer, string)>();
        foreach (var serverNode in Servers)
        {
            if (serverNode.Tag is not DatabaseServer server)
                continue;

            foreach (var databaseNode in serverNode.Children)
                if (databaseNode.Tag is DatabaseNodeContext context)
                    databases.Add((server, context.Database));

            // En un árbol recién abierto todavía no existen nodos Database. La base del
            // perfil sigue siendo buscable sin obligar al usuario a expandir primero.
            if (!databases.Any(item => item.Item1.Id == server.Id) &&
                !string.IsNullOrWhiteSpace(server.Connection.Database))
                databases.Add((server, server.Connection.Database!));
        }

        return databases
            .DistinctBy(item => (item.Item1.Id, item.Item2.ToUpperInvariant()))
            .ToArray();
    }

    private async Task<IReadOnlyList<ExplorerCatalogObjectInfo>> LoadSearchCatalogAsync(
        DatabaseServer server,
        string database,
        CancellationToken cancellationToken)
    {
        var key = (server.Id, database.ToUpperInvariant());
        if (_searchCatalogCache.TryGetValue(key, out var cached))
            return cached;

        var loaded = (await commandBus.SendAsync(
            new LoadExplorerSearchCatalogCommand(server.Connection, database), cancellationToken)).ToArray();
        _searchCatalogCache[key] = loaded;
        return loaded;
    }

    private static IReadOnlyList<TreeNodeViewModel> BuildSearchResultTree(
        IEnumerable<(DatabaseServer Server, string Database, ExplorerCatalogObjectInfo Item)> matches)
    {
        var roots = new List<TreeNodeViewModel>();
        foreach (var serverGroup in matches.GroupBy(match => match.Server.Id))
        {
            var server = serverGroup.First().Server;
            var serverNode = new TreeNodeViewModel(server.Name, NodeKind.Server, tag: server)
            {
                IsExpanded = true,
                ConnectionState = server.IsConnected
                    ? TreeConnectionState.Connected
                    : TreeConnectionState.Disconnected
            };
            roots.Add(serverNode);

            foreach (var databaseGroup in serverGroup.GroupBy(match => match.Database, StringComparer.OrdinalIgnoreCase))
            {
                var database = databaseGroup.Key;
                var databaseNode = new TreeNodeViewModel(database, NodeKind.Database,
                    tag: new DatabaseNodeContext(server, database)) { IsExpanded = true };
                serverNode.AddChild(databaseNode);

                foreach (var schemaGroup in databaseGroup.GroupBy(match => match.Item.Schema, StringComparer.OrdinalIgnoreCase))
                {
                    var schema = schemaGroup.Key;
                    var schemaNode = new TreeNodeViewModel(
                        string.IsNullOrWhiteSpace(schema) ? "Objetos del servidor" : schema,
                        string.IsNullOrWhiteSpace(schema) ? NodeKind.ObjectFolder : NodeKind.Schema,
                        tag: string.IsNullOrWhiteSpace(schema) ? null : new SchemaNodeContext(server, database, schema))
                    {
                        IsExpanded = true
                    };
                    databaseNode.AddChild(schemaNode);

                    foreach (var kindGroup in schemaGroup.GroupBy(match => GetSearchKind(match.Item.Kind).Folder))
                    {
                        var firstKind = GetSearchKind(kindGroup.First().Item.Kind);
                        var folderNode = new TreeNodeViewModel(kindGroup.Key, firstKind.FolderKind,
                            tag: firstKind.FolderKind == NodeKind.TablesFolder
                                ? new SchemaNodeContext(server, database, schema)
                                : null)
                        {
                            IsExpanded = true
                        };
                        schemaNode.AddChild(folderNode);

                        foreach (var match in kindGroup)
                            folderNode.AddChild(CreateSearchLeaf(server, database, match.Item));
                    }
                }
            }
        }

        return roots;
    }

    private static TreeNodeViewModel CreateSearchLeaf(
        DatabaseServer server,
        string database,
        ExplorerCatalogObjectInfo item)
    {
        var searchKind = GetSearchKind(item.Kind);
        var suffix = !string.IsNullOrWhiteSpace(item.IdentityArguments)
            ? $"({item.IdentityArguments})"
            : !string.IsNullOrWhiteSpace(item.ParentName)
                ? $"  · {item.ParentName}"
                : string.Empty;

        if (searchKind.NodeKind == NodeKind.Table)
        {
            var table = new TableInfo(item.Schema, item.Name, Kind: item.Kind,
                IsPartition: !string.IsNullOrWhiteSpace(item.ParentName), ParentName: item.ParentName);
            return new TreeNodeViewModel(item.Name + suffix, NodeKind.Table,
                tag: new TableNodeContext(server, database, table));
        }

        if (searchKind.NodeKind == NodeKind.Schema)
            return new TreeNodeViewModel(item.Name, NodeKind.Schema,
                tag: new SchemaNodeContext(server, database, item.Name));

        return new TreeNodeViewModel(item.Name + suffix, searchKind.NodeKind,
            tag: new ExplorerObjectNodeContext(server, database, item.Schema, item.Name,
                searchKind.NodeKind, item, item.IdentityArguments, item.ParentName));
    }

    private static (string Folder, NodeKind FolderKind, NodeKind NodeKind) GetSearchKind(string kind) => kind switch
    {
        "Table" or "PartitionedTable" or "ForeignTable" => ("Tablas", NodeKind.TablesFolder, NodeKind.Table),
        "View" => ("Vistas", NodeKind.ObjectFolder, NodeKind.View),
        "MaterializedView" => ("Vistas materializadas", NodeKind.ObjectFolder, NodeKind.MaterializedView),
        "Function" => ("Funciones", NodeKind.ObjectFolder, NodeKind.Function),
        "Procedure" => ("Procedimientos", NodeKind.ObjectFolder, NodeKind.Procedure),
        "Trigger" => ("Triggers", NodeKind.ObjectFolder, NodeKind.Trigger),
        "Sequence" => ("Secuencias", NodeKind.ObjectFolder, NodeKind.Sequence),
        "Domain" => ("Dominios", NodeKind.ObjectFolder, NodeKind.Domain),
        "UserType" => ("Tipos", NodeKind.ObjectFolder, NodeKind.UserType),
        "Index" => ("Índices", NodeKind.ObjectFolder, NodeKind.Index),
        "Constraint" => ("Constraints", NodeKind.ObjectFolder, NodeKind.Constraint),
        "Policy" => ("Políticas RLS", NodeKind.ObjectFolder, NodeKind.Policy),
        "Extension" => ("Extensiones", NodeKind.ObjectFolder, NodeKind.Extension),
        "Schema" => ("Esquemas", NodeKind.ObjectFolder, NodeKind.Schema),
        "Column" => ("Columnas", NodeKind.ColumnsFolder, NodeKind.Column),
        "Language" => ("Lenguajes", NodeKind.ObjectFolder, NodeKind.Language),
        "Role" => ("Roles", NodeKind.ObjectFolder, NodeKind.Role),
        "User" => ("Usuarios", NodeKind.ObjectFolder, NodeKind.User),
        "Tablespace" => ("Tablespaces", NodeKind.ObjectFolder, NodeKind.Tablespace),
        "ForeignDataWrapper" => ("Foreign Data Wrappers", NodeKind.ObjectFolder, NodeKind.ForeignDataWrapper),
        "ForeignServer" => ("Foreign Servers", NodeKind.ObjectFolder, NodeKind.ForeignServer),
        "EventTrigger" => ("Event Triggers", NodeKind.ObjectFolder, NodeKind.EventTrigger),
        "Publication" => ("Publicaciones", NodeKind.ObjectFolder, NodeKind.Publication),
        "Subscription" => ("Suscripciones", NodeKind.ObjectFolder, NodeKind.Subscription),
        _ => ("Otros", NodeKind.ObjectFolder, NodeKind.ObjectFolder)
    };

    /// <summary>Raised when the user picks "Properties" on a Table node, for MainWindow to open an editor tab.</summary>
    public event EventHandler<TreeNodeViewModel>? TablePropertiesRequested;

    /// <summary>Raised when the user picks "Editar datos" on a Table node, for MainWindow to open a data editor tab.</summary>
    public event EventHandler<TreeNodeViewModel>? EditDataRequested;

    /// <summary>Solicita un diagrama ER según el alcance del nodo (base, esquema o tabla).</summary>
    public event EventHandler<TreeNodeViewModel>? DiagramRequested;

    [RelayCommand]
    private void OpenTableProperties(TreeNodeViewModel? node)
    {
        if (node is not null)
            TablePropertiesRequested?.Invoke(this, node);
    }

    [RelayCommand]
    private void OpenEditData(TreeNodeViewModel? node)
    {
        if (node is not null)
            EditDataRequested?.Invoke(this, node);
    }

    [RelayCommand]
    private void ShowDiagram(TreeNodeViewModel? node)
    {
        if (node?.Kind is NodeKind.Database or NodeKind.Schema or NodeKind.Table)
            DiagramRequested?.Invoke(this, node);
    }

    [RelayCommand]
    private async Task RefreshAsync()
    {
        _searchCatalogCache.Clear();
        Servers.Clear();

        var servers = (await commandBus.SendAsync(new LoadServersCommand())).ToArray();
        foreach (var server in servers)
            Servers.Add(BuildServerNode(server));

        OnPropertyChanged(nameof(ExplorerNodes));
        if (HasSearchText)
            OnSearchTextChanged(SearchText);

        ConnectionsChanged?.Invoke(this,
            new ConnectionsChangedEventArgs(servers.ToArray()));
    }

    [RelayCommand]
    private async Task RefreshNode(TreeNodeViewModel? node)
    {
        if (node is null) return;
        _searchCatalogCache.Clear();
        await node.RefreshAsync();
        if (HasSearchText)
            OnSearchTextChanged(SearchText);
    }

    /// <summary>
    /// Refresca SOLO la carpeta “Tables” del esquema indicado para que los cambios
    /// estructurales (tabla nueva/eliminada/renombrada) se reflejen en el árbol sin
    /// perder el estado de expansión del resto. Si la ruta no está cargada (nodos
    /// colapsados), cae a un refresco completo como salvaguarda.
    /// </summary>
    public async Task RefreshTablesAsync(string database, string schema)
    {
        var folder = FindTablesFolder(database, schema);
        if (folder is not null)
        {
            await folder.RefreshAsync();
            return;
        }

        await RefreshAsync();
    }

    private TreeNodeViewModel? FindTablesFolder(string database, string schema)
    {
        // Server > Database(database) > "Schemas" > Schema(schema) > "Tables"
        foreach (var server in Servers)
            foreach (var db in server.Children)
            {
                if (!string.Equals(db.Title, database, StringComparison.OrdinalIgnoreCase)) continue;
                foreach (var schemasFolder in db.Children)
                {
                    if (schemasFolder.Kind != NodeKind.SchemaFolder) continue;
                    foreach (var schemaNode in schemasFolder.Children)
                    {
                        if (!string.Equals(schemaNode.Title, schema, StringComparison.OrdinalIgnoreCase)) continue;
                        foreach (var folder in schemaNode.Children)
                            if (folder.Kind == NodeKind.TablesFolder) return folder;
                    }
                }
            }

        return null;
    }

    private static TableNodeContext? AsTableContext(TreeNodeViewModel? node) => node?.Tag as TableNodeContext;

    [RelayCommand]
    private void RenameTable(TreeNodeViewModel? node)
    {
        var ctx = AsTableContext(node);
        if (ctx is null) return;

        var dialogViewModel = new RenameTableDialogViewModel(ctx.Table.Name);
        var window = new RenameTableDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow };
        window.ShowDialog();
        if (dialogViewModel.Result != RenameTableDialogResult.Saved) return;

        var script = PostgresAlterStatementBuilder.RenameTable(ctx.Table.Schema, ctx.Table.Name, dialogViewModel.NewName);
        auditLog.Record("RenameTable", $"{ctx.Table.Schema}.{ctx.Table.Name} -> {dialogViewModel.NewName}");
        openScript(ctx.Server.Connection, script, ctx.Database);
    }

    [RelayCommand]
    private async Task DropTableAsync(TreeNodeViewModel? node)
    {
        var ctx = AsTableContext(node);
        if (ctx is null) return;

        // Diálogo moderno: comprueba dependencias (FKs, vistas, funciones, ...) antes de
        // confirmar, para que el usuario decida informado. Reemplaza al MessageBox simple.
        var dialogVm = new DropTableDialogViewModel(commandBus, ctx.Server.Connection, ctx.Database, ctx.Table.Schema, ctx.Table.Name);
        var window = new DropTableDialogWindow(dialogVm) { Owner = System.Windows.Application.Current.MainWindow };
        window.ShowDialog();
        if (dialogVm.Result != DropTableDialogResult.Confirmed) return;

        // Ejecuta el DROP inmediatamente (antes abría un script en otra pestaña, lo que ni
        // eliminaba la tabla ni actualizaba el árbol).
        var script = PostgresAlterStatementBuilder.DropTable(ctx.Table.Schema, ctx.Table.Name);
        var results = await commandBus.SendAsync(
            new ExecuteScriptCommand(ctx.Server.Connection, new QueryText(script), ctx.Database));
        var error = results.FirstOrDefault(r => r.Status == QueryExecutionStatus.Failed)?.ErrorMessage;
        if (error is not null)
        {
            AppDialog.Show($"No se pudo eliminar la tabla:\n{error}", "Eliminar tabla",
                AppDialogButtons.Ok, AppDialogKind.Warning);
            return;
        }

        auditLog.Record("DropTable", $"{ctx.Table.Schema}.{ctx.Table.Name}");

        // Refresca la carpeta "Tables" del esquema por (database, schema): así la tabla
        // eliminada desaparece del árbol tanto si el origen fue un nodo real del explorador
        // como un nodo sintético creado desde el editor SQL (cuyo RefreshAsync sería no-op).
        await RefreshTablesAsync(ctx.Database, ctx.Table.Schema);
    }

    [RelayCommand]
    private void TruncateTable(TreeNodeViewModel? node)
    {
        var ctx = AsTableContext(node);
        if (ctx is null) return;

        var confirmed = AppDialog.Show(
            $"¿Truncar la tabla \"{ctx.Table.Schema}\".\"{ctx.Table.Name}\"? Se eliminarán TODOS los datos de la tabla. Esta acción no se puede deshacer.",
            "Truncar tabla", AppDialogButtons.YesNo, AppDialogKind.Warning) == AppDialogResult.Yes;
        if (!confirmed) return;

        var script = PostgresAlterStatementBuilder.TruncateTable(ctx.Table.Schema, ctx.Table.Name);
        auditLog.Record("TruncateTable", $"{ctx.Table.Schema}.{ctx.Table.Name}");
        openScript(ctx.Server.Connection, script, ctx.Database);
    }

    [RelayCommand]
    private async Task GenerateTableScript((TreeNodeViewModel? Node, TableScriptKind Kind) args)
    {
        var ctx = AsTableContext(args.Node);
        if (ctx is null) return;

        if (args.Kind == TableScriptKind.Drop)
        {
            openScript(ctx.Server.Connection, PostgresAlterStatementBuilder.DropTable(ctx.Table.Schema, ctx.Table.Name), ctx.Database);
            return;
        }

        if (args.Kind == TableScriptKind.Alter)
        {
            openScript(ctx.Server.Connection,
                $"ALTER TABLE {QuoteId(ctx.Table.Schema)}.{QuoteId(ctx.Table.Name)}{Environment.NewLine}    /* ... */;", ctx.Database);
            return;
        }

        var table = await commandBus.SendAsync(new LoadTableDetailCommand(ctx.Server.Connection, ctx.Database, ctx.Table.Schema, ctx.Table.Name));
        var script = args.Kind switch
        {
            TableScriptKind.Create => scriptGenerator.GenerateCreateScript(table),
            TableScriptKind.Select => scriptGenerator.GenerateSelectScript(table),
            TableScriptKind.Insert => scriptGenerator.GenerateInsertScript(table),
            _ => string.Empty
        };

        openScript(ctx.Server.Connection, script, ctx.Database);
    }

    [RelayCommand]
    private async Task ExportTable((TreeNodeViewModel? Node, TableExportFormat Format) args)
    {
        var ctx = AsTableContext(args.Node);
        if (ctx is null) return;

        var (extension, filterLabel) = args.Format switch
        {
            TableExportFormat.Sql => ("sql", "SQL files (*.sql)"),
            TableExportFormat.Csv => ("csv", "CSV files (*.csv)"),
            TableExportFormat.Json => ("json", "JSON files (*.json)"),
            TableExportFormat.Xml => ("xml", "XML files (*.xml)"),
            TableExportFormat.Excel => ("xlsx", "Excel files (*.xlsx)"),
            _ => ("txt", "All files (*.*)")
        };

        var dialog = new SaveFileDialog
        {
            FileName = $"{ctx.Table.Name}.{extension}",
            Filter = $"{filterLabel}|*.{extension}|All files (*.*)|*.*"
        };
        if (dialog.ShowDialog() != true) return;

        var data = await commandBus.SendAsync(new ExecuteQueryCommand(
            ctx.Server.Connection, new QueryText($"SELECT * FROM {QuoteId(ctx.Table.Schema)}.{QuoteId(ctx.Table.Name)}"), ctx.Database));

        switch (args.Format)
        {
            case TableExportFormat.Csv:
                TableDataExportWriter.WriteCsv(dialog.FileName, data.ColumnNames, data.Rows);
                break;
            case TableExportFormat.Json:
                TableDataExportWriter.WriteJson(dialog.FileName, data.ColumnNames, data.Rows);
                break;
            case TableExportFormat.Xml:
                TableDataExportWriter.WriteXml(dialog.FileName, "Row", data.ColumnNames, data.Rows);
                break;
            case TableExportFormat.Excel:
                TableDataExportWriter.WriteExcel(dialog.FileName, ctx.Table.Name, data.ColumnNames, data.Rows);
                break;
            case TableExportFormat.Sql:
                var table = await commandBus.SendAsync(new LoadTableDetailCommand(ctx.Server.Connection, ctx.Database, ctx.Table.Schema, ctx.Table.Name));
                var createScript = scriptGenerator.GenerateCreateScript(table);
                TableDataExportWriter.WriteSql(dialog.FileName, createScript, ctx.Table.Schema, ctx.Table.Name, data.ColumnNames, data.Rows);
                break;
        }
    }

    [RelayCommand]
    private void ImportTableData((TreeNodeViewModel? Node, TableImportFormat Format) args)
    {
        var ctx = AsTableContext(args.Node);
        if (ctx is null) return;

        var filter = args.Format switch
        {
            TableImportFormat.Csv => "CSV files (*.csv)|*.csv",
            TableImportFormat.Json => "JSON files (*.json)|*.json",
            TableImportFormat.Excel => "Excel files (*.xlsx)|*.xlsx",
            _ => "All files (*.*)|*.*"
        };

        var dialog = new OpenFileDialog { Filter = $"{filter}|All files (*.*)|*.*" };
        if (dialog.ShowDialog() != true) return;

        var (columns, rows) = args.Format switch
        {
            TableImportFormat.Csv => TableDataImportReader.ReadCsv(dialog.FileName),
            TableImportFormat.Json => TableDataImportReader.ReadJson(dialog.FileName),
            TableImportFormat.Excel => TableDataImportReader.ReadExcel(dialog.FileName),
            _ => ([], [])
        };

        if (columns.Count == 0 || rows.Count == 0) return;

        var qualifiedName = $"{QuoteId(ctx.Table.Schema)}.{QuoteId(ctx.Table.Name)}";
        var columnList = string.Join(", ", columns.Select(QuoteId));
        var statements = rows.Select(row =>
            $"INSERT INTO {qualifiedName} ({columnList}) VALUES ({string.Join(", ", row.Select(TableDataExportWriter.FormatSqlLiteral))});");

        openScript(ctx.Server.Connection, string.Join(Environment.NewLine, statements), ctx.Database);
    }

    [RelayCommand]
    private void CopyTableName(TreeNodeViewModel? node)
    {
        var ctx = AsTableContext(node);
        if (ctx is not null)
            Clipboard.SetText(ctx.Table.Name);
    }

    [RelayCommand]
    private void CopyFullTableName(TreeNodeViewModel? node)
    {
        var ctx = AsTableContext(node);
        if (ctx is not null)
            Clipboard.SetText($"{ctx.Table.Schema}.{ctx.Table.Name}");
    }

    [RelayCommand]
    private async Task OpenObjectDefinitionAsync(TreeNodeViewModel? node)
    {
        if(node?.Tag is not ExplorerObjectNodeContext ctx) return;
        if(ctx.Metadata is ServerCatalogObjectInfo serverObject)
        {
            if(string.IsNullOrWhiteSpace(serverObject.Definition))
                await ShowObjectPropertiesAsync(node);
            else
                openScript(ctx.Server.Connection,serverObject.Definition,ctx.Database);
            return;
        }
        if(ctx.Kind is NodeKind.Column or NodeKind.Constraint or NodeKind.Lock or NodeKind.Setting)
        {
            await ShowObjectPropertiesAsync(node);
            return;
        }
        var definition=await commandBus.SendAsync(new LoadObjectDefinitionCommand(ctx.Server.Connection,ctx.Database,
            ctx.Kind.ToString(),ctx.Schema,ctx.Name,ctx.IdentityArguments,ctx.ParentName));
        if(definition is null || string.IsNullOrWhiteSpace(definition.Definition))
        {
            AppDialog.Show("No se encontró una definición legible para este objeto.", "Definición");
            return;
        }
        openScript(ctx.Server.Connection,definition.Definition,ctx.Database);
    }

    [RelayCommand]
    private async Task ShowObjectPropertiesAsync(TreeNodeViewModel? node)
    {
        if(node?.Tag is SessionNodeContext sessionContext)
        {
            var s=sessionContext.Session;
            AppDialog.Show($"PID: {s.ProcessId}\nUsuario: {s.User}\nBase: {s.Database}\nEstado: {s.State}\nAplicación: {s.Application}\nCliente: {s.ClientAddress}\nEspera: {s.WaitEventType} / {s.WaitEvent}\n\nConsulta:\n{s.Query}",
                "Propiedades de sesión");
            return;
        }
        if(node?.Tag is not ExplorerObjectNodeContext ctx) return;

        string details=ctx.Metadata switch
        {
            DatabaseColumn c=>$"Columna: {c.Name}\nTipo: {c.DataType}\nNullable: {c.IsNullable}\nIdentity: {c.IsIdentity}\nDefault: {c.DefaultValue}\nComentario: {c.Comment}",
            DatabaseConstraint c=>$"Constraint: {c.Name}\nTipo: {c.Type}\nColumnas: {string.Join(", ",c.Columns)}\nDefinición: {c.Definition}",
            DatabaseIndexInfo i=>$"Índice: {i.Name}\nMétodo: {i.AccessMethod}\nÚnico: {i.IsUnique}\nPrimario: {i.IsPrimary}\nVálido: {i.IsValid}\nTamaño: {FormatBytes(i.SizeBytes)}\n\n{i.Definition}",
            RowSecurityPolicyInfo p=>$"Política: {p.Name}\nComando: {p.Command}\nPermisiva: {p.IsPermissive}\nRoles: {string.Join(", ",p.Roles)}\nUSING: {p.UsingExpression}\nWITH CHECK: {p.CheckExpression}",
            TablePartitionInfo p=>$"Partición: {p.Schema}.{p.Name}\nPadre: {p.ParentSchema}.{p.ParentName}\nLímite: {p.BoundDefinition}\nFilas estimadas: {p.EstimatedRows}\nTamaño: {FormatBytes(p.SizeBytes)}",
            RoleInfo r=>$"Rol: {r.Name}\nLogin: {r.CanLogin}\nSuperusuario: {r.IsSuperuser}\nCREATEDB: {r.CanCreateDatabase}\nCREATEROLE: {r.CanCreateRole}\nReplicación: {r.CanReplicate}\nBypass RLS: {r.CanBypassRowSecurity}\nMiembro de: {string.Join(", ",r.MemberOf??[])}",
            DatabaseLockInfo l=>$"PID: {l.ProcessId}\nUsuario: {l.User}\nTipo: {l.LockType}\nModo: {l.Mode}\nConcedido: {l.Granted}\nRelación: {l.Relation}\nPágina/Tupla: {l.Page}/{l.Tuple}\nTransacción: {l.TransactionId ?? l.VirtualTransactionId}\nInicio de espera: {l.WaitStartedAt}\n\nConsulta:\n{l.Query}",
            DatabaseSettingInfo s=>$"Parámetro: {s.Name}\nValor: {s.Value} {s.Unit}\nCategoría: {s.Category}\nContexto: {s.Context}\nTipo: {s.ValueType}\nOrigen: {s.Source}\nReinicio pendiente: {s.PendingRestart}\nValor inicial: {s.BootValue}\nValor de reinicio: {s.ResetValue}\nRango: {s.Minimum} .. {s.Maximum}\nOpciones: {string.Join(", ",s.EnumValues)}\n\n{s.Description}",
            ServerCatalogObjectInfo o=>$"Objeto: {o.Name}\nTipo: {o.Kind}\nPropietario: {o.Owner}\nComentario: {o.Comment}\n{o.Properties}\n\n{o.Definition}",
            _=>string.Empty
        };
        if(string.IsNullOrWhiteSpace(details))
        {
            var definition=await commandBus.SendAsync(new LoadObjectDefinitionCommand(ctx.Server.Connection,ctx.Database,
                ctx.Kind.ToString(),ctx.Schema,ctx.Name,ctx.IdentityArguments,ctx.ParentName));
            details=definition is null?ctx.Metadata?.ToString()??ctx.Name:
                $"Objeto: {definition.Schema}.{definition.Name}\nTipo: {definition.ObjectKind}\nPropietario: {definition.Owner}\nTamaño: {FormatBytes(definition.SizeBytes)}\nComentario: {definition.Comment}\n{definition.Properties}";
        }
        AppDialog.Show(details, "Propiedades");
    }

    [RelayCommand]
    private void GenerateDropObject(TreeNodeViewModel? node)
    {
        if(node?.Tag is not ExplorerObjectNodeContext ctx) return;
        var qualified=string.IsNullOrEmpty(ctx.Schema)?QuoteId(ctx.Name):$"{QuoteId(ctx.Schema)}.{QuoteId(ctx.Name)}";
        var sql=ctx.Kind switch
        {
            NodeKind.View=>$"DROP VIEW {qualified};",
            NodeKind.MaterializedView=>$"DROP MATERIALIZED VIEW {qualified};",
            NodeKind.Function=>$"DROP FUNCTION {qualified}({ctx.IdentityArguments});",
            NodeKind.Procedure=>$"DROP PROCEDURE {qualified}({ctx.IdentityArguments});",
            NodeKind.Trigger when ctx.ParentName is not null=>$"DROP TRIGGER {QuoteId(ctx.Name)} ON {QuoteId(ctx.Schema)}.{QuoteId(ctx.ParentName)};",
            NodeKind.Sequence=>$"DROP SEQUENCE {qualified};",
            NodeKind.UserType=>$"DROP TYPE {qualified};",
            NodeKind.Domain=>$"DROP DOMAIN {qualified};",
            NodeKind.Extension=>$"DROP EXTENSION {QuoteId(ctx.Name)};",
            NodeKind.Language=>$"DROP LANGUAGE {QuoteId(ctx.Name)};",
            NodeKind.Role or NodeKind.User=>$"DROP ROLE {QuoteId(ctx.Name)};",
            NodeKind.Index=>$"DROP INDEX {qualified};",
            NodeKind.Policy when ctx.ParentName is not null=>$"DROP POLICY {QuoteId(ctx.Name)} ON {QuoteId(ctx.Schema)}.{QuoteId(ctx.ParentName)};",
            NodeKind.Partition=>$"DROP TABLE {qualified};",
            NodeKind.Tablespace=>$"DROP TABLESPACE {QuoteId(ctx.Name)};",
            NodeKind.ForeignDataWrapper=>$"DROP FOREIGN DATA WRAPPER {QuoteId(ctx.Name)};",
            NodeKind.ForeignServer=>$"DROP SERVER {QuoteId(ctx.Name)};",
            NodeKind.EventTrigger=>$"DROP EVENT TRIGGER {QuoteId(ctx.Name)};",
            NodeKind.Publication=>$"DROP PUBLICATION {QuoteId(ctx.Name)};",
            NodeKind.Subscription=>$"DROP SUBSCRIPTION {QuoteId(ctx.Name)};",
            _=>null
        };
        if(sql is not null) openScript(ctx.Server.Connection,sql,ctx.Database);
    }

    [RelayCommand]
    private void RefreshMaterializedView(TreeNodeViewModel? node)
    {
        if(node?.Tag is ExplorerObjectNodeContext {Kind:NodeKind.MaterializedView} ctx)
            openScript(ctx.Server.Connection,$"REFRESH MATERIALIZED VIEW {QuoteId(ctx.Schema)}.{QuoteId(ctx.Name)};",ctx.Database);
    }

    [RelayCommand]
    private async Task ShowDatabaseStatisticsAsync(TreeNodeViewModel? node)
    {
        if(node?.Tag is not ExplorerObjectNodeContext ctx) return;
        var stats=await commandBus.SendAsync(new LoadDatabaseStatisticsCommand(ctx.Server.Connection,ctx.Database));
        if(stats is null) return;
        var total=stats.BlocksHit+stats.BlocksRead;
        var hitRatio=total==0?0:100d*stats.BlocksHit/total;
        AppDialog.Show($"Base: {stats.Database}\nTamaño: {FormatBytes(stats.SizeBytes)}\nConexiones: {stats.ActiveConnections}\nCommits: {stats.TransactionsCommitted:N0}\nRollbacks: {stats.TransactionsRolledBack:N0}\nCache hit: {hitRatio:N2}%\nTemporales: {stats.TemporaryFiles:N0} archivos / {FormatBytes(stats.TemporaryBytes)}\nReinicio estadísticas: {stats.StatisticsResetAt}",
            "Estadísticas de base de datos");
    }

    [RelayCommand]
    private void OpenMaintenanceScript(TreeNodeViewModel? node)
    {
        if(node?.Tag is not ExplorerObjectNodeContext ctx) return;
        var script=$"-- Mantenimiento de {QuoteId(ctx.Database)}\nVACUUM (VERBOSE, ANALYZE);\n\n-- Ejecute por separado si necesita reconstruir todos los índices:\nREINDEX DATABASE {QuoteId(ctx.Database)};";
        openScript(ctx.Server.Connection,script,ctx.Database);
    }

    [RelayCommand]
    private void OpenSettingScript(TreeNodeViewModel? node)
    {
        if(node?.Tag is not ExplorerObjectNodeContext {Metadata:DatabaseSettingInfo setting} ctx) return;
        var value=setting.Value.Replace("'","''");
        var script=$"-- Revise el contexto ({setting.Context}) antes de ejecutar.\nALTER SYSTEM SET {QuoteId(setting.Name)} = '{value}';\nSELECT pg_reload_conf();\n\n-- Para volver al valor predeterminado:\n-- ALTER SYSTEM RESET {QuoteId(setting.Name)};";
        openScript(ctx.Server.Connection,script,ctx.Database);
    }

    [RelayCommand]
    private async Task ControlSessionAsync((TreeNodeViewModel? Node,bool Terminate) args)
    {
        if(args.Node?.Tag is not SessionNodeContext ctx) return;
        var action=args.Terminate?"terminar":"cancelar la consulta de";
        if (AppDialog.Show($"¿{action} la sesión PID {ctx.Session.ProcessId}?", "Control de sesiones",
                AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes) return;
        var success=await commandBus.SendAsync(new ControlSessionCommand(ctx.Server.Connection,ctx.Database,ctx.Session.ProcessId,args.Terminate));
        AppDialog.Show(success ? "Operación solicitada correctamente." : "PostgreSQL rechazó la operación.",
            "Control de sesiones", AppDialogButtons.Ok, success ? AppDialogKind.Information : AppDialogKind.Warning);
        if(args.Node.Parent is not null) await args.Node.Parent.RefreshAsync();
    }

    [RelayCommand]
    private void CopyObjectName(TreeNodeViewModel? node)
    {
        if(node?.Tag is ExplorerObjectNodeContext ctx)
            Clipboard.SetText(string.IsNullOrEmpty(ctx.Schema)?ctx.Name:$"{ctx.Schema}.{ctx.Name}");
    }

    private static string QuoteId(string value)=>$"\"{value.Replace("\"","\"\"")}\"";
    private static string FormatBytes(long? bytes)
    {
        if(bytes is null) return "—";
        string[] units=["B","KB","MB","GB","TB"];
        var value=(double)bytes.Value;
        var unit=0;
        while(value>=1024&&unit<units.Length-1){value/=1024;unit++;}
        return $"{value:N2} {units[unit]}";
    }

    // ----- Server (Conexión) node -----

    [RelayCommand]
    private async Task NewConnection()
    {
        var dialogViewModel = new ConnectionDialogViewModel(commandBus);
        new ConnectionDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.SavedConnection is not null)
            await RefreshAsync();
    }

    [RelayCommand]
    private async Task EditConnection(TreeNodeViewModel? node)
    {
        if (node?.Tag is not DatabaseServer server) return;

        var dialogViewModel = new ConnectionDialogViewModel(commandBus, server.Connection, asNewCopy: false);
        new ConnectionDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.SavedConnection is not null)
            await RefreshAsync();
    }

    [RelayCommand]
    private async Task DuplicateConnection(TreeNodeViewModel? node)
    {
        if (node?.Tag is not DatabaseServer server) return;

        var dialogViewModel = new ConnectionDialogViewModel(commandBus, server.Connection, asNewCopy: true);
        new ConnectionDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.SavedConnection is not null)
            await RefreshAsync();
    }

    [RelayCommand]
    private async Task DeleteConnection(TreeNodeViewModel? node)
    {
        if (node?.Tag is not DatabaseServer server) return;

        var confirmed = AppDialog.Show(
            $"¿Eliminar la conexión \"{server.Name}\"?", "Eliminar conexión",
            AppDialogButtons.YesNo, AppDialogKind.Warning) == AppDialogResult.Yes;
        if (!confirmed) return;

        await sessions.CloseAsync(server.Connection.Id);
        await commandBus.SendAsync(new DeleteConnectionCommand(server.Connection.Id));
        auditLog.Record("DeleteConnection", server.Name);
        await RefreshAsync();
    }

    [RelayCommand]
    private async Task ConnectServer(TreeNodeViewModel? node)
    {
        if (node?.Tag is not DatabaseServer server) return;

        SetServerConnectionState(node, TreeConnectionState.Connecting);
        try
        {
            await sessions.GetOrConnectAsync(server.Connection);
            SetServerConnectionState(node, TreeConnectionState.Connected);
            node.IsExpanded = true;
        }
        catch (DatabaseConnectionException ex)
        {
            SetServerConnectionState(node, TreeConnectionState.Error);
            ShowConnectionError(ex);
        }
    }

    [RelayCommand]
    private async Task TestServerConnection(TreeNodeViewModel? node)
    {
        if (node?.Tag is not DatabaseServer server) return;

        SetServerConnectionState(node, TreeConnectionState.Connecting);
        try
        {
            await sessions.GetOrConnectAsync(server.Connection);
            SetServerConnectionState(node, TreeConnectionState.Connected);
            AppDialog.Show("Conexión exitosa.", "Probar conexión");
        }
        catch (DatabaseConnectionException ex)
        {
            SetServerConnectionState(node, TreeConnectionState.Error);
            ShowConnectionError(ex);
        }
        catch (Exception ex)
        {
            SetServerConnectionState(node, TreeConnectionState.Error);
            AppDialog.Show($"No se pudo conectar: {ex.Message}", "Probar conexión",
                AppDialogButtons.Ok, AppDialogKind.Warning);
        }
    }

    [RelayCommand]
    private async Task DisconnectServer(TreeNodeViewModel? node)
    {
        if (node?.Tag is not DatabaseServer server) return;

        await sessions.CloseAsync(server.Connection.Id);
        SetServerConnectionState(node, TreeConnectionState.Disconnected);
        await RefreshAsync();
    }

    private void SetServerConnectionState(TreeNodeViewModel node, TreeConnectionState state)
    {
        node.ConnectionState = state;
        if (node.Tag is not DatabaseServer server)
            return;

        server.IsConnected = state == TreeConnectionState.Connected;
        _connectionStates[server.Connection.Id] = state;
    }

    // ----- Database (Base de Datos) node -----

    private static DatabaseNodeContext? AsDatabaseContext(TreeNodeViewModel? node) => node?.Tag as DatabaseNodeContext;

    [RelayCommand]
    private void NewDatabase(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var dialogViewModel = new TextInputDialogViewModel("Nueva base de datos", "Nombre de la base de datos");
        new TextInputDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;

        openScript(ctx.Server.Connection, PostgresDatabaseStatementBuilder.CreateDatabase(dialogViewModel.Value), null);
    }

    [RelayCommand]
    private void RenameDatabase(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var dialogViewModel = new TextInputDialogViewModel("Modificar base de datos", "Nuevo nombre", ctx.Database);
        new TextInputDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;

        auditLog.Record("RenameDatabase", $"{ctx.Database} -> {dialogViewModel.Value}");
        openScript(ctx.Server.Connection, PostgresDatabaseStatementBuilder.RenameDatabase(ctx.Database, dialogViewModel.Value), null);
    }

    [RelayCommand]
    private void DuplicateDatabase(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var dialogViewModel = new TextInputDialogViewModel("Duplicar base de datos", "Nombre de la copia", $"{ctx.Database}_copy");
        new TextInputDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;

        openScript(ctx.Server.Connection, PostgresDatabaseStatementBuilder.DuplicateDatabase(ctx.Database, dialogViewModel.Value), null);
    }

    [RelayCommand]
    private void DropDatabase(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var confirmed = AppDialog.Show(
            $"¿Eliminar la base de datos \"{ctx.Database}\"? Esta acción no se puede deshacer y falla si hay conexiones activas a ella.",
            "Eliminar base de datos", AppDialogButtons.YesNo, AppDialogKind.Warning) == AppDialogResult.Yes;
        if (!confirmed) return;

        auditLog.Record("DropDatabase", ctx.Database);
        openScript(ctx.Server.Connection, PostgresDatabaseStatementBuilder.DropDatabase(ctx.Database), null);
    }

    [RelayCommand]
    private void BackupDatabase(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var viewModel = new DatabaseBackupRestoreViewModel(ctx.Database, isRestore: false,
            async (configuration, cancellationToken) =>
        {
            var options = new DatabaseBackupOptions(
                configuration.FilePath,
                configuration.Format,
                configuration.IncludeBlobs,
                configuration.IncludePrivileges,
                configuration.IncludeOwner,
                configuration.Content,
                configuration.CompressionLevel,
                configuration.Jobs,
                configuration.CreateDatabase,
                configuration.UseColumnInserts,
                configuration.ParsedSchemas,
                configuration.ParsedTables,
                configuration.ParsedExcludedSchemas,
                configuration.ParsedExcludedTables,
                string.IsNullOrWhiteSpace(configuration.ToolDirectory) ? null : configuration.ToolDirectory,
                configuration);
            var result = await commandBus.SendAsync(new BackupDatabaseCommand(
                ctx.Server.Connection, ctx.Database, options), cancellationToken);
            auditLog.Record(result.Success ? "BackupDatabase" : "BackupDatabaseFailed", ctx.Database);
            return result;
        }, cancellationToken => LoadBackupObjectCatalogAsync(ctx.Server.Connection, ctx.Database, cancellationToken));
        new DatabaseBackupRestoreWindow(viewModel)
        {
            Owner = System.Windows.Application.Current.MainWindow
        }.ShowDialog();
    }

    [RelayCommand]
    private void RestoreDatabase(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var viewModel = new DatabaseBackupRestoreViewModel(ctx.Database, isRestore: true,
            async (configuration, cancellationToken) =>
        {
            var confirmed = AppDialog.Show(
                $"Se restaurará el respaldo sobre \"{ctx.Database}\". Con restauración segura, DBexa validará una base temporal antes de reemplazarla. ¿Desea continuar?",
                "Confirmar restauración", AppDialogButtons.YesNo, AppDialogKind.Warning) == AppDialogResult.Yes;
            if (!confirmed)
                return new DatabaseToolResult(false, string.Empty, "Restauración cancelada por el usuario.");

            var options = new DatabaseRestoreOptions(
                configuration.FilePath,
                configuration.Format,
                configuration.CleanBeforeRestore,
                configuration.ExitOnError,
                configuration.Jobs,
                configuration.IncludePrivileges,
                configuration.IncludeOwner,
                configuration.CreateDatabase,
                configuration.SingleTransaction,
                configuration.VerifyAfterRestore,
                configuration.AllowVersionMismatch,
                string.IsNullOrWhiteSpace(configuration.Role) ? null : configuration.Role,
                configuration.ParsedSchemas,
                configuration.ParsedTables,
                string.IsNullOrWhiteSpace(configuration.ToolDirectory) ? null : configuration.ToolDirectory,
                configuration);
            var result = await commandBus.SendAsync(new RestoreDatabaseCommand(
                ctx.Server.Connection, ctx.Database, options), cancellationToken);
            auditLog.Record(result.Success ? "RestoreDatabase" : "RestoreDatabaseFailed", ctx.Database);
            if (result.Success && node is not null) await node.RefreshAsync();
            return result;
        }, cancellationToken => LoadBackupObjectCatalogAsync(ctx.Server.Connection, ctx.Database, cancellationToken));
        new DatabaseBackupRestoreWindow(viewModel)
        {
            Owner = System.Windows.Application.Current.MainWindow
        }.ShowDialog();
    }

    private async Task<DatabaseBackupObjectCatalog> LoadBackupObjectCatalogAsync(
        DatabaseConnection connection, string database, CancellationToken cancellationToken)
    {
        var schemas = (await commandBus.SendAsync(
            new LoadSchemasCommand(connection, database), cancellationToken)).ToList();
        var objects = (await commandBus.SendAsync(
            new LoadBackupCatalogObjectsCommand(connection, database), cancellationToken)).ToList();
        return new DatabaseBackupObjectCatalog(schemas, [], objects);
    }

    private static string BuildToolMessage(DatabaseToolResult result)
    {
        if (result.Success || string.IsNullOrWhiteSpace(result.Details)) return result.Message;
        const int maximumDetailsLength = 2500;
        var details = result.Details.Length <= maximumDetailsLength
            ? result.Details
            : result.Details[^maximumDetailsLength..];
        return $"{result.Message}\n\n{details}";
    }

    [RelayCommand]
    private async Task GenerateDatabaseScript(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        var script = new StringBuilder();
        foreach (var (schema, tableName) in await ListAllTablesAsync(ctx.Server, ctx.Database))
        {
            var table = await commandBus.SendAsync(new LoadTableDetailCommand(ctx.Server.Connection, ctx.Database, schema, tableName));
            script.AppendLine(scriptGenerator.GenerateCreateScript(table));
            script.AppendLine();
        }

        openScript(ctx.Server.Connection, script.ToString(), ctx.Database);
    }

    [RelayCommand]
    private void DatabaseProperties(TreeNodeViewModel? node)
    {
        var ctx = AsDatabaseContext(node);
        if (ctx is null) return;

        AppDialog.Show(
            $"Nombre: {ctx.Database}\nMotor: {ctx.Server.ProviderType}\nServidor: {ctx.Server.Connection.Host}:{ctx.Server.Connection.Port}",
            "Propiedades de la base de datos");
    }

    // ----- Schema (Esquema) node -----

    private static SchemaNodeContext? AsSchemaContext(TreeNodeViewModel? node) => node?.Tag as SchemaNodeContext;

    [RelayCommand]
    private void NewSchema(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        var dialogViewModel = new TextInputDialogViewModel("Nuevo esquema", "Nombre del esquema");
        new TextInputDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;

        openScript(ctx.Server.Connection, PostgresSchemaStatementBuilder.CreateSchema(dialogViewModel.Value), ctx.Database);
    }

    [RelayCommand]
    private void RenameSchema(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        var dialogViewModel = new TextInputDialogViewModel("Modificar esquema", "Nuevo nombre", ctx.Schema);
        new TextInputDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;

        auditLog.Record("RenameSchema", $"{ctx.Schema} -> {dialogViewModel.Value}");
        openScript(ctx.Server.Connection, PostgresSchemaStatementBuilder.RenameSchema(ctx.Schema, dialogViewModel.Value), ctx.Database);
    }

    [RelayCommand]
    private void TransferSchemaOwner(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        var dialogViewModel = new TextInputDialogViewModel("Transferir propietario", "Nuevo propietario (rol)");
        new TextInputDialogWindow(dialogViewModel) { Owner = System.Windows.Application.Current.MainWindow }.ShowDialog();
        if (dialogViewModel.Result != TextInputDialogResult.Saved) return;

        auditLog.Record("TransferSchemaOwner", $"{ctx.Schema} -> {dialogViewModel.Value}");
        openScript(ctx.Server.Connection, PostgresSchemaStatementBuilder.TransferOwner(ctx.Schema, dialogViewModel.Value), ctx.Database);
    }

    [RelayCommand]
    private void DropSchema(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        var confirmed = AppDialog.Show(
            $"¿Eliminar el esquema \"{ctx.Schema}\"? Esta acción no se puede deshacer.",
            "Eliminar esquema", AppDialogButtons.YesNo, AppDialogKind.Warning) == AppDialogResult.Yes;
        if (!confirmed) return;

        auditLog.Record("DropSchema", ctx.Schema);
        openScript(ctx.Server.Connection, PostgresSchemaStatementBuilder.DropSchema(ctx.Schema), ctx.Database);
    }

    [RelayCommand]
    private async Task SchemaProperties(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        var tables = await commandBus.SendAsync(new LoadTablesCommand(ctx.Server.Connection, ctx.Database, ctx.Schema));
        AppDialog.Show(
            $"Esquema: {ctx.Schema}\nBase de datos: {ctx.Database}\nTablas: {tables.Count()}",
            "Propiedades del esquema");
    }

    // ----- Tables folder node -----

    [RelayCommand]
    private void NewTable(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        NewTableRequested?.Invoke(this, (ctx.Server, ctx.Database, ctx.Schema));
    }

    [RelayCommand]
    private void ImportTable(TreeNodeViewModel? node)
    {
        var ctx = AsSchemaContext(node);
        if (ctx is null) return;

        var dialog = new OpenFileDialog { Filter = "CSV files (*.csv)|*.csv|JSON files (*.json)|*.json|Excel files (*.xlsx)|*.xlsx|All files (*.*)|*.*" };
        if (dialog.ShowDialog() != true) return;

        var extension = Path.GetExtension(dialog.FileName).ToLowerInvariant();
        var (columns, rows) = extension switch
        {
            ".csv" => TableDataImportReader.ReadCsv(dialog.FileName),
            ".json" => TableDataImportReader.ReadJson(dialog.FileName),
            ".xlsx" => TableDataImportReader.ReadExcel(dialog.FileName),
            _ => ([], [])
        };

        if (columns.Count == 0 || rows.Count == 0) return;

        var tableName = Path.GetFileNameWithoutExtension(dialog.FileName);
        var qualifiedName = $"{QuoteId(ctx.Schema)}.{QuoteId(tableName)}";
        var columnDefinitions = columns.Select((name, i) => $"    {QuoteId(name)} {InferPostgresType(rows.Select(r => r[i]))}");

        var script = new StringBuilder();
        script.AppendLine($"CREATE TABLE {qualifiedName} (");
        script.AppendLine(string.Join(",\n", columnDefinitions));
        script.AppendLine(");");
        script.AppendLine();

        var columnList = string.Join(", ", columns.Select(QuoteId));
        foreach (var row in rows)
            script.AppendLine($"INSERT INTO {qualifiedName} ({columnList}) VALUES ({string.Join(", ", row.Select(TableDataExportWriter.FormatSqlLiteral))});");

        openScript(ctx.Server.Connection, script.ToString(), ctx.Database);
    }

    /// <summary>
    /// Best-effort type guess from imported file values (everything arrives as text from CSV/JSON/Excel) -
    /// the user is expected to review the generated CREATE TABLE before running it, same as every
    /// other generated script in this app.
    /// </summary>
    private static string InferPostgresType(IEnumerable<string?> values)
    {
        var nonNull = values.Where(v => !string.IsNullOrEmpty(v)).ToList();
        if (nonNull.Count == 0) return "text";

        if (nonNull.All(v => long.TryParse(v, out _))) return "bigint";
        if (nonNull.All(v => decimal.TryParse(v, out _))) return "numeric";
        if (nonNull.All(v => DateTime.TryParse(v, out _))) return "timestamp";
        if (nonNull.All(v => bool.TryParse(v, out _))) return "boolean";
        return "text";
    }

    private async Task<List<(string Schema, string Table)>> ListAllTablesAsync(DatabaseServer server, string database)
    {
        var schemas = await commandBus.SendAsync(new LoadSchemasCommand(server.Connection, database));
        var result = new List<(string Schema, string Table)>();
        foreach (var schema in schemas)
        {
            var tables = await commandBus.SendAsync(new LoadTablesCommand(server.Connection, database, schema));
            result.AddRange(tables.Select(t => (schema, t.Name)));
        }

        return result;
    }

    private TreeNodeViewModel BuildServerNode(DatabaseServer server)
    {
        var node = new TreeNodeViewModel(server.Name, NodeKind.Server,
            () => LoadDatabasesAsync(server), server);
        if (_connectionStates.TryGetValue(server.Connection.Id, out var state))
            node.ConnectionState = state;
        server.IsConnected = node.ConnectionState == TreeConnectionState.Connected;
        node.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName != nameof(TreeNodeViewModel.ConnectionState))
                return;
            _connectionStates[server.Connection.Id] = node.ConnectionState;
            server.IsConnected = node.ConnectionState == TreeConnectionState.Connected;
        };
        return node;
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadDatabasesAsync(DatabaseServer server)
    {
        try
        {
            var databases = await commandBus.SendAsync(new LoadDatabasesCommand(server.Connection));
            return databases.Select(db => new TreeNodeViewModel(db, NodeKind.Database, () => LoadDatabaseFoldersAsync(server, db), new DatabaseNodeContext(server, db)));
        }
        catch (DatabaseConnectionException ex)
        {
            ShowConnectionError(ex);
            throw;
        }
    }

    private static void ShowConnectionError(DatabaseConnectionException exception)
    {
        var dialog = new ConnectionErrorDialogWindow(exception)
        {
            Owner = System.Windows.Application.Current.MainWindow
        };
        dialog.ShowDialog();
    }

    // Database > catálogo y administración operativa.
    private Task<IEnumerable<TreeNodeViewModel>> LoadDatabaseFoldersAsync(DatabaseServer server, string database)
    {
        IEnumerable<TreeNodeViewModel> folders =
        [
            new("Schemas", NodeKind.SchemaFolder, () => LoadSchemasAsync(server, database)),
            new("Extensions", NodeKind.ObjectFolder, () => LoadExtensionsAsync(server, database)),
            new("Languages", NodeKind.ObjectFolder, () => LoadLanguagesAsync(server, database)),
            new("Tablespaces",NodeKind.ObjectFolder,()=>LoadServerObjectsAsync(server,database,"Tablespace",NodeKind.Tablespace)),
            new("Foreign Data Wrappers",NodeKind.ObjectFolder,()=>LoadServerObjectsAsync(server,database,"ForeignDataWrapper",NodeKind.ForeignDataWrapper)),
            new("Foreign Servers",NodeKind.ObjectFolder,()=>LoadServerObjectsAsync(server,database,"ForeignServer",NodeKind.ForeignServer)),
            new("Event Triggers",NodeKind.ObjectFolder,()=>LoadServerObjectsAsync(server,database,"EventTrigger",NodeKind.EventTrigger)),
            new("Publicaciones",NodeKind.ObjectFolder,()=>LoadServerObjectsAsync(server,database,"Publication",NodeKind.Publication)),
            new("Suscripciones",NodeKind.ObjectFolder,()=>LoadServerObjectsAsync(server,database,"Subscription",NodeKind.Subscription)),
            new("Security", NodeKind.ObjectFolder, () => LoadSecurityFoldersAsync(server, database)),
            new("Administración",NodeKind.ObjectFolder,()=>LoadAdministrationFoldersAsync(server,database))
        ];

        return Task.FromResult(folders);
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadSchemasAsync(DatabaseServer server, string database)
    {
        var schemas = await commandBus.SendAsync(new LoadSchemasCommand(server.Connection, database));
        return schemas.Select(schema =>
            new TreeNodeViewModel(schema, NodeKind.Schema, () => LoadSchemaFoldersAsync(server, database, schema), new SchemaNodeContext(server, database, schema)));
    }

    private Task<IEnumerable<TreeNodeViewModel>> LoadSchemaFoldersAsync(DatabaseServer server, string database, string schema)
    {
        IEnumerable<TreeNodeViewModel> folders =
        [
            new("Tables", NodeKind.TablesFolder, () => LoadTablesAsync(server, database, schema), new SchemaNodeContext(server, database, schema)),
            new("Views", NodeKind.ObjectFolder, () => LoadViewsAsync(server, database, schema)),
            new("Materialized Views", NodeKind.ObjectFolder, () => LoadMaterializedViewsAsync(server, database, schema)),
            new("Functions", NodeKind.ObjectFolder, () => LoadFunctionsAsync(server, database, schema)),
            new("Procedures", NodeKind.ObjectFolder, () => LoadProceduresAsync(server, database, schema)),
            new("Triggers", NodeKind.ObjectFolder, () => LoadSchemaTriggersAsync(server, database, schema)),
            new("Sequences", NodeKind.ObjectFolder, () => LoadSequencesAsync(server, database, schema)),
            new("Types", NodeKind.ObjectFolder, () => LoadTypesAsync(server, database, schema)),
            new("Domains", NodeKind.ObjectFolder, () => LoadDomainsAsync(server, database, schema))
        ];

        return Task.FromResult(folders);
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadTablesAsync(DatabaseServer server, string database, string schema)
    {
        var tables = await commandBus.SendAsync(new LoadTablesCommand(server.Connection, database, schema));
        return tables.Where(t=>!t.IsPartition).Select(t => new TreeNodeViewModel(
            t.Name,NodeKind.Table,
            ()=>LoadTableFoldersAsync(server,database,t),new TableNodeContext(server,database,t)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadViewsAsync(DatabaseServer server, string database, string schema)
    {
        var views = await commandBus.SendAsync(new LoadViewsCommand(server.Connection, database, schema));
        return views.Select(v => new TreeNodeViewModel(v.Name,NodeKind.View,tag:
            new ExplorerObjectNodeContext(server,database,v.Schema,v.Name,NodeKind.View,v)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadMaterializedViewsAsync(DatabaseServer server, string database, string schema)
    {
        var views = await commandBus.SendAsync(new LoadMaterializedViewsCommand(server.Connection, database, schema));
        return views.Select(v => new TreeNodeViewModel(v.Name,NodeKind.MaterializedView,tag:
            new ExplorerObjectNodeContext(server,database,v.Schema,v.Name,NodeKind.MaterializedView,v)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadFunctionsAsync(DatabaseServer server, string database, string schema)
    {
        var functions = await commandBus.SendAsync(new LoadFunctionsCommand(server.Connection, database, schema));
        return functions.Select(f => new TreeNodeViewModel(string.IsNullOrEmpty(f.Signature)?f.Name:f.Signature,NodeKind.Function,tag:
            new ExplorerObjectNodeContext(server,database,f.Schema,f.Name,NodeKind.Function,f,f.IdentityArguments)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadProceduresAsync(DatabaseServer server, string database, string schema)
    {
        var procedures = await commandBus.SendAsync(new LoadProceduresCommand(server.Connection, database, schema));
        return procedures.Select(p => new TreeNodeViewModel(string.IsNullOrEmpty(p.Signature)?p.Name:p.Signature,NodeKind.Procedure,tag:
            new ExplorerObjectNodeContext(server,database,p.Schema,p.Name,NodeKind.Procedure,p,p.IdentityArguments)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadSchemaTriggersAsync(DatabaseServer server, string database, string schema)
    {
        var triggers = await commandBus.SendAsync(new LoadTriggersCommand(server.Connection, database, schema));
        return triggers.GroupBy(t=>new{Schema=t.Schema.Value,Name=t.Name.Value,t.TableName}).Select(g=>g.First()).Select(t =>
            new TreeNodeViewModel($"{t.Name.Value} ({t.TableName})",NodeKind.Trigger,tag:
                new ExplorerObjectNodeContext(server,database,t.Schema.Value,t.Name.Value,NodeKind.Trigger,t,ParentName:t.TableName)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadSequencesAsync(DatabaseServer server, string database, string schema)
    {
        var sequences = await commandBus.SendAsync(new LoadSequencesCommand(server.Connection, database, schema));
        return sequences.Select(s => new TreeNodeViewModel(s.Name,NodeKind.Sequence,tag:
            new ExplorerObjectNodeContext(server,database,s.Schema,s.Name,NodeKind.Sequence,s)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadTypesAsync(DatabaseServer server, string database, string schema)
    {
        var types = await commandBus.SendAsync(new LoadTypesCommand(server.Connection, database, schema));
        return types.Select(t => new TreeNodeViewModel(t.Name,NodeKind.UserType,tag:
            new ExplorerObjectNodeContext(server,database,t.Schema,t.Name,NodeKind.UserType,t)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadDomainsAsync(DatabaseServer server, string database, string schema)
    {
        var domains = await commandBus.SendAsync(new LoadDomainsCommand(server.Connection, database, schema));
        return domains.Select(d => new TreeNodeViewModel(d.Name,NodeKind.Domain,tag:
            new ExplorerObjectNodeContext(server,database,d.Schema,d.Name,NodeKind.Domain,d)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadExtensionsAsync(DatabaseServer server, string database)
    {
        var extensions = await commandBus.SendAsync(new LoadExtensionsCommand(server.Connection, database));
        return extensions.Select(e => new TreeNodeViewModel(e.Name,NodeKind.Extension,tag:
            new ExplorerObjectNodeContext(server,database,e.Schema,e.Name,NodeKind.Extension,e)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadLanguagesAsync(DatabaseServer server, string database)
    {
        var languages = await commandBus.SendAsync(new LoadLanguagesCommand(server.Connection, database));
        return languages.Select(l => new TreeNodeViewModel(l.Name,NodeKind.Language,tag:
            new ExplorerObjectNodeContext(server,database,string.Empty,l.Name,NodeKind.Language,l)));
    }

    private Task<IEnumerable<TreeNodeViewModel>> LoadSecurityFoldersAsync(DatabaseServer server, string database)
    {
        IEnumerable<TreeNodeViewModel> folders =
        [
            new("Roles", NodeKind.ObjectFolder, () => LoadRolesAsync(server, database)),
            new("Users", NodeKind.ObjectFolder, () => LoadUsersAsync(server, database))
        ];

        return Task.FromResult(folders);
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadRolesAsync(DatabaseServer server, string database)
    {
        var roles = await commandBus.SendAsync(new LoadRolesCommand(server.Connection, database));
        return roles.Select(r => new TreeNodeViewModel(r.Name,NodeKind.Role,tag:
            new ExplorerObjectNodeContext(server,database,string.Empty,r.Name,NodeKind.Role,r)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadUsersAsync(DatabaseServer server, string database)
    {
        var users = await commandBus.SendAsync(new LoadUsersCommand(server.Connection, database));
        return users.Select(u => new TreeNodeViewModel(u.Name,NodeKind.User,tag:
            new ExplorerObjectNodeContext(server,database,string.Empty,u.Name,NodeKind.User,u)));
    }

    private Task<IEnumerable<TreeNodeViewModel>> LoadTableFoldersAsync(DatabaseServer server,string database,TableInfo table)
    {
        IEnumerable<TreeNodeViewModel> folders=
        [
            new("Columns",NodeKind.ColumnsFolder,()=>LoadColumnsAsync(server,database,table)),
            new("Constraints",NodeKind.ConstraintsFolder,()=>LoadConstraintsAsync(server,database,table)),
            new("Indexes",NodeKind.IndexesFolder,()=>LoadIndexesAsync(server,database,table)),
            new("Policies (RLS)",NodeKind.PoliciesFolder,()=>LoadPoliciesAsync(server,database,table)),
            new("Partitions",NodeKind.PartitionsFolder,()=>LoadPartitionsAsync(server,database,table)),
            new("Triggers",NodeKind.ObjectFolder,()=>LoadTableTriggersAsync(server,database,table))
        ];
        return Task.FromResult(folders);
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadColumnsAsync(DatabaseServer server,string database,TableInfo table)
    {
        var detail=await commandBus.SendAsync(new LoadTableDetailCommand(server.Connection,database,table.Schema,table.Name));
        return detail.Columns.Select(c=>new TreeNodeViewModel($"{c.Name}  {c.DataType}",NodeKind.Column,tag:
            new ExplorerObjectNodeContext(server,database,table.Schema,c.Name,NodeKind.Column,c,ParentName:table.Name)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadConstraintsAsync(DatabaseServer server,string database,TableInfo table)
    {
        var detail=await commandBus.SendAsync(new LoadTableDetailCommand(server.Connection,database,table.Schema,table.Name));
        return detail.Constraints.Select(c=>new TreeNodeViewModel($"{c.Name}  [{c.Type}]",NodeKind.Constraint,tag:
            new ExplorerObjectNodeContext(server,database,table.Schema,c.Name,NodeKind.Constraint,c,ParentName:table.Name)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadIndexesAsync(DatabaseServer server,string database,TableInfo table)
    {
        var indexes=await commandBus.SendAsync(new LoadIndexesCommand(server.Connection,database,table.Schema,table.Name));
        return indexes.Select(i=>new TreeNodeViewModel($"{i.Name}  [{i.AccessMethod}]",NodeKind.Index,tag:
            new ExplorerObjectNodeContext(server,database,i.Schema,i.Name,NodeKind.Index,i,ParentName:i.Table)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadPoliciesAsync(DatabaseServer server,string database,TableInfo table)
    {
        var policies=await commandBus.SendAsync(new LoadPoliciesCommand(server.Connection,database,table.Schema,table.Name));
        return policies.Select(p=>new TreeNodeViewModel($"{p.Name}  [{p.Command}]",NodeKind.Policy,tag:
            new ExplorerObjectNodeContext(server,database,p.Schema,p.Name,NodeKind.Policy,p,ParentName:p.Table)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadPartitionsAsync(DatabaseServer server,string database,TableInfo table)
    {
        var partitions=await commandBus.SendAsync(new LoadPartitionsCommand(server.Connection,database,table.Schema,table.Name));
        return partitions.Select(p=>new TreeNodeViewModel(p.Name,NodeKind.Partition,
            p.IsPartitioned?()=>LoadPartitionsAsync(server,database,new TableInfo(p.Schema,p.Name,Kind:"PartitionedTable")):null,
            new ExplorerObjectNodeContext(server,database,p.Schema,p.Name,NodeKind.Partition,p,ParentName:p.ParentName)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadTableTriggersAsync(DatabaseServer server,string database,TableInfo table)
    {
        var triggers=await commandBus.SendAsync(new LoadTriggersCommand(server.Connection,database,table.Schema,table.Name));
        return triggers.GroupBy(t=>t.Name.Value).Select(g=>g.First()).Select(t=>new TreeNodeViewModel(t.Name.Value,NodeKind.Trigger,tag:
            new ExplorerObjectNodeContext(server,database,table.Schema,t.Name.Value,NodeKind.Trigger,t,ParentName:table.Name)));
    }

    private Task<IEnumerable<TreeNodeViewModel>> LoadAdministrationFoldersAsync(DatabaseServer server,string database)
    {
        var context=new ExplorerObjectNodeContext(server,database,string.Empty,database,NodeKind.Database);
        IEnumerable<TreeNodeViewModel> nodes=
        [
            new("Sessions",NodeKind.SessionsFolder,()=>LoadSessionsAsync(server,database)),
            new("Bloqueos",NodeKind.LocksFolder,()=>LoadLocksAsync(server,database)),
            new("Configuración del servidor",NodeKind.SettingsFolder,()=>LoadSettingsAsync(server,database)),
            new("Estadísticas",NodeKind.Statistics,tag:context),
            new("Mantenimiento",NodeKind.Maintenance,tag:context)
        ];
        return Task.FromResult(nodes);
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadSessionsAsync(DatabaseServer server,string database)
    {
        var sessionsInfo=await commandBus.SendAsync(new LoadSessionsCommand(server.Connection,database));
        return sessionsInfo.Select(s=>new TreeNodeViewModel($"PID {s.ProcessId} · {s.User} · {s.State}",NodeKind.Session,tag:
            new SessionNodeContext(server,database,s)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadLocksAsync(DatabaseServer server,string database)
    {
        var locks=await commandBus.SendAsync(new LoadLocksCommand(server.Connection,database));
        return locks.Select((l,index)=>new TreeNodeViewModel(
            $"{(l.Granted?"CONCEDIDO":"ESPERA")} · PID {l.ProcessId?.ToString()??"—"} · {l.Mode} · {l.Relation??l.LockType}",
            NodeKind.Lock,tag:new ExplorerObjectNodeContext(server,database,string.Empty,$"lock-{index}",NodeKind.Lock,l)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadSettingsAsync(DatabaseServer server,string database)
    {
        var settings=await commandBus.SendAsync(new LoadSettingsCommand(server.Connection,database));
        return settings.Select(s=>new TreeNodeViewModel(
            $"{s.Name} = {s.Value}{(string.IsNullOrEmpty(s.Unit)?string.Empty:$" {s.Unit}")}",NodeKind.Setting,
            tag:new ExplorerObjectNodeContext(server,database,string.Empty,s.Name,NodeKind.Setting,s)));
    }

    private async Task<IEnumerable<TreeNodeViewModel>> LoadServerObjectsAsync(
        DatabaseServer server,string database,string objectKind,NodeKind nodeKind)
    {
        var objects=await commandBus.SendAsync(new LoadServerObjectsCommand(server.Connection,database,objectKind));
        return objects.Select(o=>new TreeNodeViewModel(o.Name,nodeKind,tag:
            new ExplorerObjectNodeContext(server,database,string.Empty,o.Name,nodeKind,o)));
    }
}
