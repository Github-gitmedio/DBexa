using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Presentation.Services;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Presentation.ViewModels;

public partial class MainViewModel : ObservableObject
{
    private readonly Func<QueryDocument?, SqlEditorViewModel> _editorFactory;
    private readonly IThemeService _themeService;
    private readonly IServiceScopeFactory _scopeFactory;
    private readonly QueryHistoryCoordinator _historyCoordinator;

    public MainViewModel(
        Func<QueryDocument?, SqlEditorViewModel> editorFactory,
        ObjectExplorerViewModel objectExplorer,
        ResultsViewModel results,
        IThemeService themeService,
        IServiceScopeFactory scopeFactory)
    {
        _editorFactory = editorFactory;
        _themeService = themeService;
        _scopeFactory = scopeFactory;
        ObjectExplorer = objectExplorer;
        ObjectExplorer.ConnectionsChanged += OnConnectionsChanged;
        Results = results;
        _historyCoordinator = new QueryHistoryCoordinator(scopeFactory);
        QueryHistory = new QueryHistoryViewModel(_historyCoordinator, OpenHistorySql);
        _isDarkTheme = themeService.IsDarkTheme;

        NewQuery();
        _ = ObjectExplorer.RefreshCommand.ExecuteAsync(null);
    }

    private async void OnConnectionsChanged(object? sender, ConnectionsChangedEventArgs e)
    {
        // Snapshot para evitar que una pestaña abierta/cerrada durante un await altere
        // la enumeración. Cada editor mantiene su propia base, como una consola profesional.
        var editors = Documents.OfType<SqlEditorViewModel>().ToArray();
        foreach (var editor in editors)
            await editor.SynchronizeAvailableConnectionsAsync(e.Connections);
    }

    public ObjectExplorerViewModel ObjectExplorer { get; }

    public ResultsViewModel Results { get; }

    public QueryHistoryViewModel QueryHistory { get; }

    public ObservableCollection<IDocumentTabViewModel> Documents { get; } = [];

    [ObservableProperty]
    private IDocumentTabViewModel? _activeDocument;

    [ObservableProperty]
    private bool _isDarkTheme;

    async partial void OnIsDarkThemeChanged(bool value)
    {
        _themeService.ApplyTheme(value);

        using var scope = _scopeFactory.CreateScope();
        await scope.ServiceProvider.GetRequiredService<ISettingsService>().SaveThemeAsync(value ? "Dark" : "Light");
    }

    [RelayCommand]
    private void NewQuery()
    {
        // Hereda la conexión/base de datos del editor SQL activo (si lo hay), igual que
        // "Generar SELECT" desde el explorador. Así una consulta nueva nace con el
        // contexto de ejecución (Connection + Database) ya asentado en el QueryDocument,
        // y Execute funciona sin depender de la carrera asíncrona de los comboboxes.
        if (ActiveDocument is SqlEditorViewModel active && active.Document.Connection is not null)
        {
            OpenSqlEditor(new QueryDocument
            {
                Title = "SQLQuery1.sql",
                Connection = active.Document.Connection,
                Database = active.Document.Database
            });
        }
        else
        {
            OpenSqlEditor(null);
        }
    }

    /// <summary>Opens generated DDL/DML (from the table/data editors) in a new, ready-to-run SQL tab.</summary>
    public void OpenScript(DatabaseConnection connection, string sqlText, string? database = null) =>
        OpenSqlEditor(new QueryDocument { Title = "Script.sql", SqlText = sqlText, Connection = connection, Database = database });

    /// <summary>Inserta una sugerencia del asistente en el editor SQL activo, o crea uno nuevo si no existe.</summary>
    public void InsertSqlInActiveEditor(string sqlText)
    {
        if (string.IsNullOrWhiteSpace(sqlText))
            return;

        if (ActiveDocument is SqlEditorViewModel editor)
        {
            editor.SqlText = string.IsNullOrWhiteSpace(editor.SqlText)
                ? sqlText
                : $"{editor.SqlText.TrimEnd()}{Environment.NewLine}{Environment.NewLine}{sqlText}";
            return;
        }

        OpenSqlEditor(new QueryDocument { Title = "Asistente.sql", SqlText = sqlText });
    }

    /// <summary>
    /// Ejecuta una propuesta del asistente en una consola propia. De esta manera el SQL que
    /// el usuario estuviera editando no se reemplaza ni se modifica; el resultado sigue el
    /// mismo circuito normal de <see cref="Results"/> (paginación, cancelación e historial).
    /// </summary>
    public async Task<QueryResult> ExecuteAssistantSqlAsync(string sqlText)
    {
        if (string.IsNullOrWhiteSpace(sqlText))
        {
            return new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = "La propuesta SQL está vacía."
            };
        }

        var sourceEditor = ActiveDocument as SqlEditorViewModel
            ?? Documents.OfType<SqlEditorViewModel>()
                .LastOrDefault(candidate => candidate.Document.Connection is not null);
        var context = ActiveDocument as IDatabaseContextDocument
            ?? Documents.OfType<IDatabaseContextDocument>().LastOrDefault();
        var connection = sourceEditor?.Document.Connection ?? context?.ContextConnection;
        var database = sourceEditor?.Document.Database ?? context?.ContextDatabase ?? connection?.Database;
        if (connection is null || string.IsNullOrWhiteSpace(database))
        {
            return new QueryResult
            {
                Status = QueryExecutionStatus.Failed,
                ErrorMessage = "No hay una conexión y base de datos activas para ejecutar la propuesta del asistente."
            };
        }

        // Se abre una pestaña independiente para que ejecutar desde el chat sea reversible a
        // nivel de documento y para conservar sin cambios el editor desde el cual se consultó.
        var editor = OpenSqlEditor(new QueryDocument
        {
            Title = "IA · ejecutar.sql",
            SqlText = sqlText,
            Connection = connection,
            Database = database
        });
        QueryResult? executionResult = null;
        editor.QueryExecuted += (_, result) => executionResult = result;

        // No se inicia la consulta hasta que la pestaña refleja la conexión y base que
        // entregó el contexto del asistente. Evita que los ComboBox queden sin selección
        // o apunten visualmente a otra base mientras PostgreSQL usa el documento correcto.
        await editor.SynchronizeContextSelectorsAsync();
        await editor.ExecuteCommand.ExecuteAsync(null);

        return executionResult ?? new QueryResult
        {
            Status = QueryExecutionStatus.Failed,
            ErrorMessage = "La ejecución no devolvió un resultado."
        };
    }

    public SqlEditorViewModel OpenQueryDocument(QueryDocument document) => OpenSqlEditor(document);

    private SqlEditorViewModel OpenSqlEditor(QueryDocument? document)
    {
        var editor = _editorFactory(document);
        editor.QueryExecuted += (_, result) =>
        {
            Results.Display(
                result,
                editor.CanLoadResultPages ? editor.LoadResultPageAsync : null,
                editor.CreateResultExportSource(),
                editor.CanLoadResultPages ? editor.ApplyResultFilterAsync : null,
                editor.CreateResultEditSource());
            if (result.IncludeInHistory)
                _ = RecordHistoryAsync(editor, result);
        };

        Documents.Add(editor);
        ActiveDocument = editor;
        return editor;
    }

    private async Task RecordHistoryAsync(SqlEditorViewModel editor, QueryResult result)
    {
        var connection = editor.Document.Connection;
        try
        {
            await _historyCoordinator.RecordAsync(new QueryHistoryEntry
            {
                ExecutedAt = DateTime.UtcNow,
                ConnectionId = connection?.Id,
                ConnectionName = connection?.Name ?? "Sin conexión",
                UserName = connection?.Username,
                SqlText = result.SourceSql ?? editor.SqlText,
                Duration = result.Duration,
                Succeeded = result.Status == DBPilot.Domain.Enums.QueryExecutionStatus.Completed,
                ErrorMessage = result.ErrorMessage
            });
        }
        catch
        {
            // El historial es auxiliar: un fallo de almacenamiento local nunca debe ocultar
            // ni cambiar el resultado real devuelto por PostgreSQL.
        }
    }

    private void OpenHistorySql(string sql, Guid? connectionId, bool execute) =>
        _ = OpenHistorySqlAsync(sql, connectionId, execute);

    private async Task OpenHistorySqlAsync(string sql, Guid? connectionId, bool execute)
    {
        var connection = ObjectExplorer.Servers
            .Select(node => node.Tag)
            .OfType<DatabaseServer>()
            .Select(server => server.Connection)
            .FirstOrDefault(item => item.Id == connectionId);
        if (connection is null && connectionId is not null)
        {
            using var scope = _scopeFactory.CreateScope();
            var servers = await scope.ServiceProvider.GetRequiredService<DBPilot.Shared.Messaging.ICommandBus>()
                .SendAsync(new LoadServersCommand());
            connection = servers.Select(server => server.Connection)
                .FirstOrDefault(item => item.Id == connectionId);
        }
        var editor = OpenSqlEditor(new QueryDocument
        {
            Title = execute ? "Reejecutar.sql" : "Historial.sql",
            SqlText = sql,
            Connection = connection,
            Database = connection?.Database
        });
        if (execute)
            _ = editor.ExecuteCommand.ExecuteAsync(null);
    }

    [RelayCommand]
    private void CloseDocument(IDocumentTabViewModel? document)
    {
        if (document is null) return;

        if (document is IDisposable disposable)
            disposable.Dispose();
        Documents.Remove(document);
        if (ActiveDocument == document)
            ActiveDocument = Documents.FirstOrDefault();
    }

    public void OpenDocument(IDocumentTabViewModel document)
    {
        Documents.Add(document);
        ActiveDocument = document;
    }
}
