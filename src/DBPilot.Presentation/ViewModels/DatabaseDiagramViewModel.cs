using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Diagrams;
using DBPilot.Domain.Entities;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.ViewModels;

public delegate DatabaseDiagramViewModel DatabaseDiagramViewModelFactory(
    DatabaseServer server,
    string database,
    ERDiagramScope scope,
    string? schema,
    string? table);

/// <summary>Documento independiente del diagrama ER para una base, esquema o tabla.</summary>
public partial class DatabaseDiagramViewModel : ObservableObject, IDocumentTabViewModel, IDisposable
{
    private readonly ICommandBus _commandBus;
    private CancellationTokenSource? _loadCancellation;

    public DatabaseDiagramViewModel(
        ICommandBus commandBus,
        DatabaseServer server,
        string database,
        ERDiagramScope scope,
        string? schema,
        string? table)
    {
        _commandBus = commandBus;
        Server = server;
        Database = database;
        Scope = scope;
        Schema = schema;
        Table = table;
        if (scope == ERDiagramScope.Table && !string.IsNullOrWhiteSpace(schema) && !string.IsNullOrWhiteSpace(table))
            _selectedQualifiedTable = $"{schema}.{table}";
        Title = scope switch
        {
            ERDiagramScope.Database => $"{database} (Diagrama)",
            ERDiagramScope.Schema => $"{schema} (Diagrama)",
            _ => $"{table} (Diagrama)"
        };
    }

    public string Title { get; }
    public DatabaseServer Server { get; }
    public string Database { get; }
    public ERDiagramScope Scope { get; }
    public string? Schema { get; }
    public string? Table { get; }

    public string ScopeDescription => Scope switch
    {
        ERDiagramScope.Database => $"Base de datos: {Database}",
        ERDiagramScope.Schema => $"Esquema: {Schema}",
        _ => $"Tabla: {Schema}.{Table} y sus relaciones directas"
    };

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasDiagram))]
    [NotifyPropertyChangedFor(nameof(TableCount))]
    [NotifyPropertyChangedFor(nameof(RelationshipCount))]
    private ERDiagramResult? _diagram;

    [ObservableProperty]
    private bool _isLoading;

    [ObservableProperty]
    private string _statusText = "Preparando diagrama...";

    [ObservableProperty]
    private string? _errorMessage;

    [ObservableProperty]
    private string _searchText = string.Empty;

    [ObservableProperty]
    private string? _selectedQualifiedTable;

    [ObservableProperty]
    private string? _selectedRelationshipDescription;

    public bool HasDiagram => Diagram is { Tables.Count: > 0 };
    public int TableCount => Diagram?.Tables.Count ?? 0;
    public int RelationshipCount => Diagram?.Relationships.Count ?? 0;

    public bool IsSameScope(Guid connectionId, string database, ERDiagramScope scope, string? schema, string? table) =>
        Server.Connection.Id == connectionId &&
        string.Equals(Database, database, StringComparison.OrdinalIgnoreCase) &&
        Scope == scope &&
        string.Equals(Schema ?? string.Empty, schema ?? string.Empty, StringComparison.OrdinalIgnoreCase) &&
        string.Equals(Table ?? string.Empty, table ?? string.Empty, StringComparison.OrdinalIgnoreCase);

    public event EventHandler<(string Schema, string Table)>? TableNavigationRequested;

    [RelayCommand]
    public async Task LoadAsync()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = new CancellationTokenSource();
        var cancellationToken = _loadCancellation.Token;

        IsLoading = true;
        ErrorMessage = null;
        StatusText = Scope == ERDiagramScope.Table
            ? "Buscando relaciones directas de la tabla..."
            : "Leyendo tablas, columnas y claves foráneas...";

        try
        {
            Diagram = await _commandBus.SendAsync(new GenerateERDiagramCommand(
                Server.Connection, Database, Scope, Schema, Table), cancellationToken);
            StatusText = Diagram.Tables.Count == 0
                ? "No se encontraron tablas para este alcance."
                : $"{Diagram.Tables.Count} tabla(s) · {Diagram.Relationships.Count} relación(es)";
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            StatusText = "Carga del diagrama cancelada.";
        }
        catch (Exception ex)
        {
            ErrorMessage = ex.Message;
            StatusText = "No se pudo generar el diagrama.";
        }
        finally
        {
            IsLoading = false;
        }
    }

    [RelayCommand]
    private void CancelLoad() => _loadCancellation?.Cancel();

    public void NavigateToTable(string qualifiedTable)
    {
        var separator = qualifiedTable.IndexOf('.');
        if (separator <= 0 || separator == qualifiedTable.Length - 1)
            return;

        TableNavigationRequested?.Invoke(this,
            (qualifiedTable[..separator], qualifiedTable[(separator + 1)..]));
    }

    public void Dispose()
    {
        _loadCancellation?.Cancel();
        _loadCancellation?.Dispose();
        _loadCancellation = null;
    }
}
