using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Plugins;

/// <summary>
/// Extension points a plugin can contribute to. Each descriptor is intentionally
/// thin (name + factory/delegate) so the host application stays decoupled from
/// any specific plugin implementation.
/// </summary>
public sealed record PanelDescriptor(string Title, Type ViewModelType);

public sealed record CommandDescriptor(string Name, Func<Task> Execute);

/// <summary>Ubicaciones visuales públicas que DBPilot ofrece de forma estable a los complementos.</summary>
[Flags]
public enum PluginLocation
{
    None = 0,
    MainMenu = 1 << 0,
    MainToolbar = 1 << 1,
    SqlEditorToolbar = 1 << 2,
    SqlEditorContextMenu = 1 << 3,
    ExplorerDatabaseContextMenu = 1 << 4,
    ExplorerSchemaContextMenu = 1 << 5,
    ExplorerTableContextMenu = 1 << 6,
    TableDataToolbar = 1 << 7,
    TableDataContextMenu = 1 << 8,
    ResultsToolbar = 1 << 9,
    ResultsContextMenu = 1 << 10
}

/// <summary>Datos que la acción puede exigir antes de mostrarse o ejecutarse.</summary>
[Flags]
public enum PluginActionContextKind
{
    None = 0,
    Database = 1 << 0,
    Schema = 1 << 1,
    Table = 1 << 2,
    Column = 1 << 3,
    SqlText = 1 << 4,
    QueryResult = 1 << 5
}

/// <summary>Contexto independiente de WPF entregado por el host a una acción visual.</summary>
public sealed record PluginActionContext(
    PluginLocation Location,
    PluginActionContextKind AvailableContext,
    QueryResult? Result = null,
    string? Database = null,
    string? Schema = null,
    string? Table = null,
    string? Column = null,
    string? SqlText = null);

/// <summary>Salida segura y declarativa de una acción visual de complemento.</summary>
public sealed record PluginActionResult(
    string? Message = null,
    string? ClipboardText = null,
    string? SuggestedFileName = null);

/// <summary>
/// Acción insertable en una superficie visual del host. Icon usa el nombre de Material Design
/// (por ejemplo <c>LanguageCsharp</c> o <c>TableExport</c>) y se valida con un icono de reserva.
/// </summary>
public sealed record PluginVisualActionDescriptor
{
    /// <summary>
    /// Forma recomendada para autores de plugins: declaración compacta, explícita y sin WPF.
    /// </summary>
    public PluginVisualActionDescriptor(
        string id,
        string title,
        PluginLocation location,
        string icon,
        int order,
        Func<PluginActionContext, Task<PluginActionResult>> execute,
        string? toolTip = null,
        PluginActionContextKind requiredContext = PluginActionContextKind.None)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(title);
        ArgumentNullException.ThrowIfNull(execute);
        Id = id;
        Title = title;
        Location = location;
        Icon = string.IsNullOrWhiteSpace(icon) ? "PuzzleOutline" : icon;
        Order = order;
        Execute = execute;
        ToolTip = string.IsNullOrWhiteSpace(toolTip) ? title : toolTip;
        RequiredContext = requiredContext == PluginActionContextKind.None
            ? InferRequiredContext(location)
            : requiredContext;
    }

    public string Id { get; }
    public string Title { get; }
    public string ToolTip { get; }
    public PluginLocation Location { get; }
    public string Icon { get; }
    public int Order { get; }
    public PluginActionContextKind RequiredContext { get; }
    public Func<PluginActionContext, Task<PluginActionResult>> Execute { get; }

    public bool CanExecute(PluginActionContext context) =>
        (Location & context.Location) != 0 &&
        (context.AvailableContext & RequiredContext) == RequiredContext;

    private static PluginActionContextKind InferRequiredContext(PluginLocation location)
    {
        var context = PluginActionContextKind.None;
        if ((location & (PluginLocation.ResultsToolbar | PluginLocation.ResultsContextMenu | PluginLocation.TableDataToolbar | PluginLocation.TableDataContextMenu)) != 0)
            context |= PluginActionContextKind.QueryResult;
        if ((location & PluginLocation.ExplorerDatabaseContextMenu) != 0) context |= PluginActionContextKind.Database;
        if ((location & PluginLocation.ExplorerSchemaContextMenu) != 0) context |= PluginActionContextKind.Schema;
        if ((location & PluginLocation.ExplorerTableContextMenu) != 0) context |= PluginActionContextKind.Table;
        if ((location & (PluginLocation.SqlEditorToolbar | PluginLocation.SqlEditorContextMenu)) != 0) context |= PluginActionContextKind.SqlText;
        return context;
    }
}

public sealed record ExporterDescriptor(string Name, string FileExtension, Func<QueryResult, byte[]> Export);

public sealed record DiagramDescriptor(string Name, Type RendererType);

public sealed record AnalyzerDescriptor(string Name, Func<QueryText, IReadOnlyList<string>> Analyze);

public sealed record ProviderRegistration(DatabaseProviderType ProviderType, Func<IDatabaseProvider> Factory);

/// <summary>Conjunto de aportes asociados a una DLL para poder retirarlos sin afectar otras DLLs.</summary>
public sealed record PluginContributions(
    IReadOnlyList<ProviderRegistration> Providers,
    IReadOnlyList<PanelDescriptor> Panels,
    IReadOnlyList<CommandDescriptor> Commands,
    IReadOnlyList<ExporterDescriptor> Exporters,
    IReadOnlyList<DiagramDescriptor> Diagrams,
    IReadOnlyList<AnalyzerDescriptor> Analyzers)
{
    public IReadOnlyList<PluginVisualActionDescriptor> VisualActions { get; init; } = [];
    public static PluginContributions Empty { get; } = new([], [], [], [], [], []);
}
