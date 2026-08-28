using System.Text;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using DBPilot.Application.Explorer;
using DBPilot.Application.Scripting;
using DBPilot.Application.Sql;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Domain.ValueObjects;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.Highlighting;
using DBPilot.Presentation.ViewModels;
using DBPilot.Shared.Messaging;

namespace DBPilot.Presentation.Views;

public partial class DatabaseEngineeringWindow : Window
{
    private readonly SqlEditorViewModel _editor = null!;
    private readonly ICommandBus _commandBus = null!;
    private readonly IPostgreSqlEngineeringService _engineering = null!;
    private readonly SqlGlobalReferenceService _global = null!;
    private readonly SqlScriptWorkspaceService _workspace = null!;
    private readonly SqlOpenDocumentRegistry? _openDocuments;
    private Guid? _debugSessionId;
    private CancellationTokenSource? _debugOperationCancellation;
    private bool _updatingDebugStack;

    /// <summary>Constructor usado por XAML y pruebas de composición visual.</summary>
    public DatabaseEngineeringWindow()
    {
        InitializeComponent();
        RoutineSource.SyntaxHighlighting = VsCodeSqlHighlighting.Definition;
        Closed += EngineeringWindowClosed;
    }

    public DatabaseEngineeringWindow(SqlEditorViewModel editor, ICommandBus commandBus,
        IPostgreSqlEngineeringService engineering, SqlGlobalReferenceService global,
        SqlScriptWorkspaceService workspace, SqlOpenDocumentRegistry? openDocuments) : this()
    {
        _editor = editor;
        _commandBus = commandBus;
        _engineering = engineering;
        _global = global;
        _workspace = workspace;
        _openDocuments = openDocuments;
        TargetDatabase.Text = editor.Document.Database;
        DataTargetDatabase.Text = editor.Document.Database;
    }

    private async void SearchUsagesClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var identifier = SearchIdentifier.Text.Trim();
        var current = new SqlWorkspaceDocument(_editor.Document.Id, _editor.Title,
            _editor.Document.FilePath, _editor.SqlText);
        var documents = _openDocuments?.Snapshot() ?? [current];
        var recent = await _workspace.GetRecentFilesAsync();
        var openPaths = documents.Select(item => item.FilePath).Where(path => !string.IsNullOrWhiteSpace(path))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var references = _global.Find(identifier, documents,
            recent.Where(path => !openPaths.Contains(path))).ToList();
        if (_editor.Document.Connection is { } connection && !string.IsNullOrWhiteSpace(identifier))
        {
            var database = await _engineering.SearchSourcesAsync(connection, _editor.Document.Database,
                _editor.Document.Id, identifier);
            references.AddRange(database.Select(item => new SqlGlobalReference(
                $"{item.Schema}.{item.Identity}", item.Kind, 0, 0, 0, 0,
                $"{item.MatchCount} coincidencia(s) en la definición", false)));
        }
        SearchResults.ItemsSource = references;
        StatusText.Text = $"{references.Count} uso(s) encontrado(s).";
    });

    private async void RenameCurrentClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var current = new SqlWorkspaceDocument(_editor.Document.Id, _editor.Title,
                _editor.Document.FilePath, _editor.SqlText);
            var documents = _openDocuments?.Snapshot() ?? [current];
            var recent = await _workspace.GetRecentFilesAsync();
            var openPaths = documents.Select(item => item.FilePath).Where(path => !string.IsNullOrWhiteSpace(path))
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var preview = _global.PreviewRename(SearchIdentifier.Text.Trim(), RenameIdentifier.Text.Trim(), documents,
                recent.Where(path => !openPaths.Contains(path)));
            if (preview.UpdatedDocuments.Count == 0 && preview.UpdatedFiles.Count == 0)
            {
                StatusText.Text = "No se encontraron referencias editables.";
                return;
            }
            if (AppDialog.Show($"Se cambiarán {preview.References.Count} referencia(s) en " +
                               $"{preview.UpdatedDocuments.Count} editor(es) y {preview.UpdatedFiles.Count} archivo(s). ¿Continuar?",
                    "Vista previa de refactorización", AppDialogButtons.YesNo, AppDialogKind.Question) != AppDialogResult.Yes)
                return;
            _openDocuments?.Apply(preview.UpdatedDocuments);
            if (_openDocuments is null && preview.UpdatedDocuments.TryGetValue(current.Id, out var updated))
                _editor.SqlText = updated;
            SqlGlobalReferenceService.ApplyFiles(preview);
            SearchResults.ItemsSource = preview.References;
            StatusText.Text = "Refactorización global aplicada.";
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void BuildVisualSqlClick(object sender, RoutedEventArgs e)
    {
        try
        {
            var tables = Lines(BuilderTables.Text).Select(ParseTable).ToArray();
            var columns = Lines(BuilderColumns.Text).Select(ParseColumn).ToArray();
            var joins = Lines(BuilderJoins.Text).Select(ParseJoin).ToArray();
            var filters = Lines(BuilderFilters.Text).Select(ParseFilter).ToArray();
            BuilderSql.Text = VisualQueryBuilderService.Build(new VisualQueryDefinition(
                tables, columns, joins, filters, [], 1000));
            StatusText.Text = "SQL visual generado y validado.";
        }
        catch (Exception ex) { ShowError(ex.Message); }
    }

    private void InsertBuiltSqlClick(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(BuilderSql.Text)) return;
        _editor.SqlText = string.IsNullOrWhiteSpace(_editor.SqlText) ? BuilderSql.Text :
            $"{_editor.SqlText.TrimEnd()}\n\n{BuilderSql.Text}";
        StatusText.Text = "SQL insertado en el editor.";
    }

    private async void AnalyzeRoutineClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var context = RequireConnection();
        var identity = ParseRoutineIdentity(RoutineIdentity.Text);
        var result = await _engineering.AnalyzeRoutineAsync(context.Connection, context.Database,
            _editor.Document.Id, identity.Schema, identity.Routine, identity.Arguments);
        var text = new StringBuilder(result.CapabilityMessage).AppendLine().AppendLine()
            .AppendLine($"plpgsql_check: {(result.PlPgSqlCheckAvailable ? "disponible" : "no instalado")}")
            .AppendLine($"Depurador pldbgapi: {(result.DebuggerAvailable ? "disponible" : "no instalado")}")
            .AppendLine($"Variables: {string.Join(", ", result.Variables)}").AppendLine();
        foreach (var diagnostic in result.Diagnostics)
            text.AppendLine($"L{diagnostic.Line} [{diagnostic.Level}] {diagnostic.Message} {diagnostic.Detail} {diagnostic.Hint}");
        if (!result.DebuggerAvailable)
            text.AppendLine("\nInstale pldbgapi/pldebugger en el servidor para habilitar breakpoints y pasos controlados; el análisis estático y plpgsql_check permanecen operativos.");
        RoutineOutput.Text = text.ToString();
        DebuggerCapabilityText.Text = result.CapabilityMessage;
        DebuggerCapabilityIcon.Kind = result.DebuggerAvailable
            ? MaterialDesignThemes.Wpf.PackIconKind.CheckCircleOutline
            : MaterialDesignThemes.Wpf.PackIconKind.InformationOutline;
        DebuggerDetailsTabs.SelectedIndex = 4;
    });

    private async void DebugRoutineClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var context = RequireConnection();
        var result = await _engineering.DebugInvocationAsync(context.Connection, context.Database,
            _editor.Document.Id, RoutineInvocation.Text);
        var text = new StringBuilder();
        foreach (var message in result.Messages) text.AppendLine(message);
        if (!string.IsNullOrWhiteSpace(result.ErrorMessage)) text.AppendLine(result.ErrorMessage);
        if (result.ColumnNames.Count > 0)
        {
            text.AppendLine(string.Join(" | ", result.ColumnNames));
            foreach (var row in result.Rows.Take(100)) text.AppendLine(string.Join(" | ", row.Select(value => value ?? "NULL")));
        }
        RoutineOutput.Text = text.ToString();
        StatusText.Text = result.Status == DBPilot.Domain.Enums.QueryExecutionStatus.Completed
            ? "Invocación de depuración finalizada." : "La invocación terminó con error.";
    });

    private async void StartDebuggerClick(object sender, RoutedEventArgs e)
    {
        await RunDebuggerActionAsync(async cancellationToken =>
        {
            var context = RequireConnection();
            var identity = ParseRoutineIdentity(RoutineIdentity.Text);
            if (string.IsNullOrWhiteSpace(RoutineInvocation.Text))
                throw new InvalidOperationException("Indique la invocación SELECT, CALL o DO que debe alcanzar la rutina.");
            StatusText.Text = "Preparando dos sesiones aisladas y esperando el primer breakpoint…";
            var snapshot = await _engineering.StartDebugSessionAsync(context.Connection, context.Database,
                _editor.Document.Id, identity.Schema, identity.Routine, identity.Arguments,
                RoutineInvocation.Text, cancellationToken);
            ApplyDebugSnapshot(snapshot);
            if (snapshot.State == PlPgSqlDebugState.Unavailable)
                DebuggerDetailsTabs.SelectedIndex = 4;
        });
    }

    private async void DebugContinueClick(object sender, RoutedEventArgs e) =>
        await ExecuteDebugCommandAsync(PlPgSqlDebugCommand.Continue, "Continuando hasta el siguiente breakpoint…");

    private async void DebugStepIntoClick(object sender, RoutedEventArgs e) =>
        await ExecuteDebugCommandAsync(PlPgSqlDebugCommand.StepInto, "Entrando en la siguiente llamada PL/pgSQL…");

    private async void DebugStepOverClick(object sender, RoutedEventArgs e) =>
        await ExecuteDebugCommandAsync(PlPgSqlDebugCommand.StepOver, "Ejecutando la siguiente instrucción…");

    private async void DebugStepOutClick(object sender, RoutedEventArgs e) =>
        await ExecuteDebugCommandAsync(PlPgSqlDebugCommand.StepOut, "Saliendo al frame llamador…");

    private async Task ExecuteDebugCommandAsync(PlPgSqlDebugCommand command, string status)
    {
        if (_debugSessionId is not { } sessionId) return;
        await RunDebuggerActionAsync(async cancellationToken =>
        {
            StatusText.Text = status;
            var snapshot = await _engineering.ExecuteDebugCommandAsync(sessionId, command, cancellationToken);
            // Detener puede finalizar la sesión mientras este comando libera la conexión.
            if (_debugSessionId == sessionId) ApplyDebugSnapshot(snapshot);
        });
    }

    private async void DebugStopClick(object sender, RoutedEventArgs e)
    {
        _debugOperationCancellation?.Cancel();
        if (_debugSessionId is not { } sessionId)
        {
            StatusText.Text = "Inicio de depuración cancelado.";
            return;
        }
        DebugStopButton.IsEnabled = false;
        BusyProgress.Visibility = Visibility.Visible;
        try
        {
            StatusText.Text = "Deteniendo el destino PL/pgSQL…";
            var snapshot = await _engineering.StopDebugSessionAsync(sessionId);
            if (_debugSessionId == sessionId) ApplyDebugSnapshot(snapshot);
        }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { BusyProgress.Visibility = Visibility.Collapsed; }
    }

    private async void AddBreakpointClick(object sender, RoutedEventArgs e) => await ChangeBreakpointAsync(true);
    private async void RemoveBreakpointClick(object sender, RoutedEventArgs e) => await ChangeBreakpointAsync(false);

    private async Task ChangeBreakpointAsync(bool enabled)
    {
        if (_debugSessionId is not { } sessionId) return;
        if (!int.TryParse(BreakpointLine.Text, out var line) || line <= 0)
        {
            ShowError("Indique un número de línea mayor que cero.");
            return;
        }
        await RunDebuggerActionAsync(async cancellationToken =>
        {
            var snapshot = await _engineering.SetDebugBreakpointAsync(sessionId, line, enabled, cancellationToken);
            if (_debugSessionId == sessionId) ApplyDebugSnapshot(snapshot);
        });
    }

    private async void SetVariableClick(object sender, RoutedEventArgs e)
    {
        if (_debugSessionId is not { } sessionId ||
            DebugVariables.SelectedItem is not PlPgSqlDebugVariable variable) return;
        await RunDebuggerActionAsync(async cancellationToken =>
        {
            var snapshot = await _engineering.SetDebugVariableAsync(sessionId, variable.Name,
                variable.DeclarationLine, DebugVariableValue.Text, cancellationToken);
            if (_debugSessionId == sessionId) ApplyDebugSnapshot(snapshot);
        });
    }

    private async void DebugStackSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (_updatingDebugStack || _debugSessionId is not { } sessionId ||
            DebugStack.SelectedItem is not PlPgSqlDebugStackFrame frame) return;
        await RunDebuggerActionAsync(async cancellationToken =>
        {
            var snapshot = await _engineering.SelectDebugFrameAsync(sessionId, frame.Level, cancellationToken);
            if (_debugSessionId == sessionId) ApplyDebugSnapshot(snapshot);
        });
    }

    private async Task RunDebuggerActionAsync(Func<CancellationToken, Task> operation)
    {
        if (_debugOperationCancellation is not null) return;
        using var cancellation = new CancellationTokenSource();
        _debugOperationCancellation = cancellation;
        BusyProgress.Visibility = Visibility.Visible;
        UpdateDebugButtons(false, true);
        // Durante el arranque todavía no hay ID, pero Detener debe cancelar la espera del NOTICE.
        DebugStopButton.IsEnabled = true;
        try { await operation(cancellation.Token); }
        catch (OperationCanceledException) { StatusText.Text = "Operación de depuración cancelada."; }
        catch (Exception ex) { ShowError(ex.Message); }
        finally
        {
            if (ReferenceEquals(_debugOperationCancellation, cancellation)) _debugOperationCancellation = null;
            BusyProgress.Visibility = Visibility.Collapsed;
            UpdateDebugButtons(_debugSessionId.HasValue, _debugSessionId.HasValue);
        }
    }

    private void ApplyDebugSnapshot(PlPgSqlDebugSnapshot snapshot)
    {
        DebuggerCapabilityText.Text = snapshot.Capabilities.Message;
        DebuggerCapabilityIcon.Kind = snapshot.Capabilities.CanStep
            ? MaterialDesignThemes.Wpf.PackIconKind.CheckCircleOutline
            : MaterialDesignThemes.Wpf.PackIconKind.InformationOutline;
        var active = snapshot.SessionId.HasValue && snapshot.State is PlPgSqlDebugState.Paused or PlPgSqlDebugState.Running or PlPgSqlDebugState.Starting;
        _debugSessionId = active ? snapshot.SessionId : null;
        _updatingDebugStack = true;
        DebugStack.ItemsSource = snapshot.Stack;
        DebugVariables.ItemsSource = snapshot.Variables;
        DebugBreakpoints.ItemsSource = snapshot.Breakpoints;
        _updatingDebugStack = false;
        RoutineSource.Text = snapshot.Location?.Source ?? string.Empty;
        DebugLocationText.Text = snapshot.Location is { } location
            ? $"{location.TargetName} · línea {location.Line} · OID {location.FunctionOid}"
            : StateLabel(snapshot.State);
        var sourceLine = snapshot.Location?.Line ?? 0;
        if (sourceLine > 0 && RoutineSource.LineCount >= sourceLine)
        {
            RoutineSource.TextArea.Caret.Line = sourceLine;
            RoutineSource.ScrollToLine(sourceLine);
        }
        var output = new StringBuilder();
        foreach (var message in snapshot.Messages) output.AppendLine(message);
        if (!string.IsNullOrWhiteSpace(snapshot.ErrorMessage)) output.AppendLine(snapshot.ErrorMessage);
        if (snapshot.InvocationResult is { } result)
        {
            foreach (var message in result.Messages) output.AppendLine(message);
            if (!string.IsNullOrWhiteSpace(result.ErrorMessage)) output.AppendLine(result.ErrorMessage);
            if (result.ColumnNames.Count > 0)
            {
                output.AppendLine(string.Join(" | ", result.ColumnNames));
                foreach (var row in result.Rows.Take(100))
                    output.AppendLine(string.Join(" | ", row.Select(value => value ?? "NULL")));
            }
        }
        if (output.Length > 0)
            RoutineOutput.Text = string.IsNullOrWhiteSpace(RoutineOutput.Text)
                ? output.ToString() : $"{RoutineOutput.Text.TrimEnd()}\n\n{output}";
        StatusText.Text = snapshot.ErrorMessage ?? StateLabel(snapshot.State);
        UpdateDebugButtons(snapshot.CanControl, active);
    }

    private void UpdateDebugButtons(bool canControl, bool active)
    {
        DebugContinueButton.IsEnabled = canControl;
        DebugStepIntoButton.IsEnabled = canControl;
        DebugStepOverButton.IsEnabled = canControl;
        DebugStepOutButton.IsEnabled = canControl;
        AddBreakpointButton.IsEnabled = canControl;
        RemoveBreakpointButton.IsEnabled = canControl;
        SetVariableButton.IsEnabled = canControl;
        DebugStopButton.IsEnabled = active;
        StartDebuggerButton.IsEnabled = !active;
        RunIsolatedButton.IsEnabled = !active;
    }

    private static string StateLabel(PlPgSqlDebugState state) => state switch
    {
        PlPgSqlDebugState.Paused => "Depuración pausada",
        PlPgSqlDebugState.Running => "Depuración en ejecución",
        PlPgSqlDebugState.Completed => "Depuración finalizada",
        PlPgSqlDebugState.Cancelled => "Depuración cancelada",
        PlPgSqlDebugState.Failed => "La depuración terminó con error",
        PlPgSqlDebugState.Unavailable => "Depuración paso a paso no disponible",
        _ => "Preparando depurador"
    };

    private async void EngineeringWindowClosed(object? sender, EventArgs e)
    {
        _debugOperationCancellation?.Cancel();
        if (_debugSessionId is { } sessionId && _engineering is not null)
        {
            try { await _engineering.StopDebugSessionAsync(sessionId); }
            catch { /* La ventana ya cerró; la sesión dedicada se limpia en el servicio. */ }
        }
    }

    private async void CompareSchemasClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var context = RequireConnection();
        var target = TargetDatabase.Text.Trim();
        if (string.IsNullOrWhiteSpace(target)) throw new InvalidOperationException("Indique la base destino.");
        var sourceSnapshot = await _engineering.CaptureSchemaAsync(context.Connection, context.Database,
            _editor.Document.Id);
        var targetSnapshot = await _engineering.CaptureSchemaAsync(context.Connection, target,
            _editor.Document.Id);
        var differences = DatabaseComparisonEngine.Compare(sourceSnapshot, targetSnapshot);
        SchemaCompareOutput.Text = differences.Count == 0 ? "Los esquemas son equivalentes." :
            string.Join("\n\n", differences.Select(item =>
                $"-- {item.Kind}: {item.ObjectKind} {item.Schema}.{item.Name}\n-- {item.Summary}\n{item.SynchronizationSql}"));
        StatusText.Text = $"Comparación finalizada: {differences.Count} diferencia(s).";
    });

    private async void CompareDataClick(object sender, RoutedEventArgs e) => await GuardAsync(async () =>
    {
        var context = RequireConnection();
        var targetDatabase = DataTargetDatabase.Text.Trim();
        var table = NormalizeQualifiedTable(DataTable.Text);
        var keys = DataKeys.Text.Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (keys.Length == 0) throw new InvalidOperationException("Indique una o más columnas clave.");
        var source = await LoadRowsAsync(context.Connection, context.Database, table);
        var target = await LoadRowsAsync(context.Connection, targetDatabase, table);
        var sourceRows = Dictionaries(source);
        var targetRows = Dictionaries(target);
        var result = DatabaseComparisonEngine.CompareRows(table, keys, sourceRows, targetRows) with
        {
            IsTruncated = source.HasMoreRows || target.HasMoreRows || source.IsTruncated || target.IsTruncated
        };
        DataCompareOutput.Text = $"Origen: {result.SourceRows} · Destino: {result.TargetRows} · Diferencias: {result.Differences.Count}" +
                                 (result.IsTruncated ? " · Muestra limitada a 10.000 filas" : string.Empty) +
                                 $"\n\n{result.SynchronizationSql}";
        StatusText.Text = "Comparación de datos finalizada.";
    });

    private Task<QueryResult> LoadRowsAsync(DatabaseConnection connection, string database, string table)
        => _commandBus.SendAsync(new ExecuteQueryCommand(connection,
            new QueryText($"SELECT * FROM {table} ORDER BY 1"), database, MaxRows: 10_001,
            SessionId: _editor.Document.Id));

    private static IReadOnlyList<IReadOnlyDictionary<string, object?>> Dictionaries(QueryResult result)
        => result.Rows.Take(10_000).Select(row => (IReadOnlyDictionary<string, object?>)result.ColumnNames
            .Select((name, index) => (name, Value: index < row.Count ? row[index] : null))
            .ToDictionary(item => item.name, item => item.Value, StringComparer.OrdinalIgnoreCase)).ToArray();

    private (DatabaseConnection Connection, string Database) RequireConnection()
    {
        var connection = _editor.Document.Connection ?? throw new InvalidOperationException("Seleccione una conexión.");
        var database = _editor.Document.Database ?? connection.Database ?? throw new InvalidOperationException("Seleccione una base de datos.");
        return (connection, database);
    }

    private async Task GuardAsync(Func<Task> operation)
    {
        BusyProgress.Visibility = Visibility.Visible;
        IsEnabled = false;
        try { await operation(); }
        catch (Exception ex) { ShowError(ex.Message); }
        finally { IsEnabled = true; BusyProgress.Visibility = Visibility.Collapsed; }
    }

    private void ShowError(string message)
    {
        StatusText.Text = message;
        AppDialog.Show(message, "Ingeniería PostgreSQL", AppDialogButtons.Ok, AppDialogKind.Error);
    }

    private static IEnumerable<string> Lines(string value) => value.Split(['\r', '\n'], StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
    private static VisualQueryTable ParseTable(string line)
    {
        var match = Regex.Match(line, @"^(?<schema>[A-Za-z_][\w$]*)\.(?<table>[A-Za-z_][\w$]*)\s+(?<alias>[A-Za-z_][\w$]*)$");
        if (!match.Success) throw new InvalidOperationException($"Tabla inválida: {line}");
        return new(match.Groups["schema"].Value, match.Groups["table"].Value, match.Groups["alias"].Value);
    }
    private static VisualQueryColumn ParseColumn(string line)
    {
        var match = Regex.Match(line, @"^(?:(?<agg>[A-Za-z_][\w$]*)\()?(?<alias>[A-Za-z_][\w$]*)\.(?<column>[A-Za-z_][\w$]*)(?:\))?(?:\s+AS\s+(?<output>[A-Za-z_][\w$]*))?$", RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidOperationException($"Columna inválida: {line}");
        return new(match.Groups["alias"].Value, match.Groups["column"].Value,
            match.Groups["output"].Success ? match.Groups["output"].Value : null,
            match.Groups["agg"].Success ? match.Groups["agg"].Value : null);
    }
    private static VisualQueryJoin ParseJoin(string line)
    {
        var match = Regex.Match(line, @"^(?<kind>INNER|LEFT|RIGHT|FULL|CROSS)\s+(?<la>\w+)\.(?<lc>\w+)\s*=\s*(?<ra>\w+)\.(?<rc>\w+)$", RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidOperationException($"JOIN inválido: {line}");
        return new(match.Groups["la"].Value, match.Groups["lc"].Value, match.Groups["ra"].Value,
            match.Groups["rc"].Value, match.Groups["kind"].Value);
    }
    private static VisualQueryFilter ParseFilter(string line)
    {
        var match = Regex.Match(line, @"^(?<alias>\w+)\.(?<column>\w+)\s+(?<op>=|<>|>=|<=|>|<|ILIKE|LIKE|IS NULL|IS NOT NULL)\s*:?(?<parameter>\w*)$", RegexOptions.IgnoreCase);
        if (!match.Success) throw new InvalidOperationException($"Filtro inválido: {line}");
        return new(match.Groups["alias"].Value, match.Groups["column"].Value,
            match.Groups["op"].Value, match.Groups["parameter"].Value);
    }
    private static string NormalizeQualifiedTable(string value)
    {
        var match = Regex.Match(value.Trim(), @"^(?<schema>[A-Za-z_][\w$]*)\.(?<table>[A-Za-z_][\w$]*)$");
        if (!match.Success) throw new InvalidOperationException("Use esquema.tabla sin expresiones.");
        return $"\"{match.Groups["schema"].Value}\".\"{match.Groups["table"].Value}\"";
    }

    private static (string Schema, string Routine, string? Arguments) ParseRoutineIdentity(string value)
    {
        var match = Regex.Match(value.Trim(),
            @"^(?<schema>[A-Za-z_][\w$]*)\.(?<routine>[A-Za-z_][\w$]*)(?:\((?<arguments>.*)\))?$");
        if (!match.Success) throw new InvalidOperationException("Use esquema.rutina(tipos de argumentos).");
        return (match.Groups["schema"].Value, match.Groups["routine"].Value,
            match.Groups["arguments"].Success ? match.Groups["arguments"].Value.Trim() : null);
    }
}
