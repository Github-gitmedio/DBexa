using System.Collections.ObjectModel;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.RegularExpressions;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.AI;
using DBPilot.Domain.Enums;
using DBPilot.Presentation.Services;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Presentation adapter for the SQL assistant. Provider communication lives behind
/// ISqlAssistantService so the WPF view remains independent from Microsoft.Extensions.AI.
/// </summary>
public partial class SqlAssistantViewModel : ObservableObject, IDisposable
{
    private readonly Func<MainViewModel> _mainViewModel;
    private readonly ISqlAssistantService _assistantService;
    private readonly IAiAssistantSettingsService _settingsService;
    private CancellationTokenSource? _requestCancellation;
    private CancellationTokenSource? _historyLoadCancellation;
    private bool _isRefreshingHistory;
    private long _historyLoadVersion;
    private WeakReference<SqlEditorViewModel>? _lastInsertionEditor;
    private string? _lastInsertionPreviousSql;
    private string? _lastInsertionResultSql;
    private string? _slashSqlOverride;
    private Guid _conversationId = Guid.NewGuid();

    public SqlAssistantViewModel(
        Func<MainViewModel> mainViewModel,
        ISqlAssistantService assistantService,
        IAiAssistantSettingsService settingsService)
    {
        _mainViewModel = mainViewModel;
        _assistantService = assistantService;
        _settingsService = settingsService;
        _settingsService.SettingsChanged += OnSettingsChanged;
        ProviderStatusText = DescribeProvider();
        AddWelcomeMessage();
        _ = RefreshHistorySafeAsync();
    }

    public ObservableCollection<AssistantChatMessage> Messages { get; } = [];
    public ObservableCollection<DbaAgentConversationSummary> RecentConversations { get; } = [];

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private string _prompt = string.Empty;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    [NotifyCanExecuteChangedFor(nameof(CancelCommand))]
    private bool _isProcessing;

    [ObservableProperty]
    [NotifyCanExecuteChangedFor(nameof(SendCommand))]
    private bool _isLoadingConversation;

    [ObservableProperty] private string _providerStatusText = string.Empty;

    [ObservableProperty] private string _databaseContextStatusText = "Sin conexión de base activa";

    [ObservableProperty] private bool _hasPendingSqlSelection;

    [ObservableProperty] private string _pendingSqlSelectionStatus = string.Empty;

    /// <summary>
    /// Contenido íntegro adjunto desde el editor. El chip muestra solamente un resumen,
    /// mientras que el visor puede recuperar el SQL sin truncarlo ni modificarlo.
    /// </summary>
    public string PendingSqlSelectionContent => _slashSqlOverride ?? string.Empty;

    [ObservableProperty] private DbaAgentConversationSummary? _selectedConversation;

    [RelayCommand(CanExecute = nameof(CanSend))]
    private async Task SendAsync()
    {
        var enteredText = Prompt.Trim();
        if (enteredText.Length == 0)
            return;

        Prompt = string.Empty;
        var slash = HandleSlashCommand(enteredText);
        if (slash.HandledLocally)
            return;
        var question = slash.AgentPrompt ?? enteredText;
        var history = CreateHistory();
        Messages.Add(new AssistantChatMessage("Tú", enteredText, isUser: true));
        var responseMessage = new AssistantChatMessage(
            "Asistente de IA", string.Empty, isUser: false, isProcessing: true);
        Messages.Add(responseMessage);

        _requestCancellation?.Dispose();
        _requestCancellation = new CancellationTokenSource();
        IsProcessing = true;
        var streamedContent = new StringBuilder();
        var publishInterval = Stopwatch.StartNew();

        void PublishBufferedContent()
        {
            var value = streamedContent.ToString();
            if (!string.Equals(responseMessage.Content, value, StringComparison.Ordinal))
                responseMessage.Content = value;
            publishInterval.Restart();
        }

        try
        {
            var request = CreateRequest(question, history);
            ResetPendingSqlSelection();
            DatabaseContextStatusText = DescribeDatabaseContext(request);
            await foreach (var update in _assistantService.StreamResponseAsync(request, _requestCancellation.Token))
            {
                if (update.ConversationId is { } conversationId)
                    _conversationId = conversationId;
                if (!string.IsNullOrEmpty(update.Content))
                    streamedContent.Append(update.Content);
                // Los proveedores locales suelen emitir un token por actualización. Publicar
                // cada token obligaba a WPF a medir de nuevo todo el mensaje (costo cuadrático).
                // Un refresco perceptualmente fluido cada ~70 ms mantiene libre el hilo visual.
                if (streamedContent.Length > 0 && (update.IsComplete || publishInterval.ElapsedMilliseconds >= 70))
                    PublishBufferedContent();
                if (!string.IsNullOrWhiteSpace(update.ProviderDisplayName))
                    responseMessage.Author = update.ProviderDisplayName;
                if (!string.IsNullOrWhiteSpace(update.SuggestedSql))
                    responseMessage.SuggestedSql = update.SuggestedSql;
                if (update.Activity is not null)
                    responseMessage.AddActivity(update.Activity);
                if (update.PendingAction is not null)
                    responseMessage.PendingAction = update.PendingAction;
                if (update.ActionResult is not null)
                    responseMessage.ActionResult = update.ActionResult;
                if (update.Plan is not null)
                    responseMessage.Plan = update.Plan;
            }

            PublishBufferedContent();

            if (string.IsNullOrWhiteSpace(responseMessage.Content))
                responseMessage.Content = "El proveedor finalizó sin devolver contenido.";
        }
        catch (OperationCanceledException) when (_requestCancellation?.IsCancellationRequested != true)
        {
            if (streamedContent.Length > 0) PublishBufferedContent();
            responseMessage.Content = string.IsNullOrWhiteSpace(responseMessage.Content)
                ? "El modelo excedió el tiempo configurado. Intente una solicitud más concreta o aumente el timeout en Configuración → IA."
                : responseMessage.Content + Environment.NewLine + "[El modelo excedió el tiempo configurado]";
        }
        catch (OperationCanceledException)
        {
            if (streamedContent.Length > 0) PublishBufferedContent();
            responseMessage.Content = string.IsNullOrWhiteSpace(responseMessage.Content)
                ? "Solicitud cancelada."
                : responseMessage.Content + Environment.NewLine + "[Solicitud cancelada]";
        }
        catch (Exception exception)
        {
            responseMessage.Content = FriendlyError(exception);
        }
        finally
        {
            await responseMessage.CompleteProcessingAsync();
            IsProcessing = false;
            _requestCancellation?.Dispose();
            _requestCancellation = null;
            await RefreshHistorySafeAsync();
        }
    }

    [RelayCommand(CanExecute = nameof(CanCancel))]
    private void Cancel() => _requestCancellation?.Cancel();

    [RelayCommand]
    private void InsertSuggestion(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql))
            return;

        var main = _mainViewModel();
        var previousEditor = GetActiveSqlEditor(main);
        var previousSql = previousEditor?.SqlText ?? string.Empty;
        main.InsertSqlInActiveEditor(sql);
        var targetEditor = GetActiveSqlEditor(main);
        if (targetEditor is not null)
        {
            _lastInsertionEditor = new WeakReference<SqlEditorViewModel>(targetEditor);
            _lastInsertionPreviousSql = previousEditor is null ? string.Empty : previousSql;
            _lastInsertionResultSql = targetEditor.SqlText;
        }
        Messages.Add(new AssistantChatMessage(
            ProductBrand.Name,
            "Agregué la sugerencia al final de la pestaña SQL activa sin reemplazar su contenido. Revísela antes de ejecutarla.",
            isUser: false));
    }

    /// <summary>
    /// Ejecuta un bloque SQL producido por el asistente sin alterar el contenido del editor
    /// activo. Las sentencias no estrictamente de lectura requieren confirmación explícita.
    /// </summary>
    [RelayCommand]
    private async Task ExecuteSuggestionAsync(string? sql)
    {
        if (string.IsNullOrWhiteSpace(sql) || IsProcessing)
            return;

        if (!IsReadOnlyStatement(sql))
        {
            var approval = AppDialog.Show(
                "La propuesta puede modificar datos o estructura. Se abrirá en una pestaña SQL independiente y se ejecutará con la conexión activa.\n\n" +
                $"{Limit(sql, 1200)}\n\n¿Desea continuar?",
                "Ejecutar propuesta del asistente", AppDialogButtons.YesNo, AppDialogKind.Warning);
            if (approval != AppDialogResult.Yes)
                return;
        }

        var status = new AssistantChatMessage(ProductBrand.Name, string.Empty, isUser: false, isProcessing: true);
        status.BeginProcessing("Ejecutando la propuesta en una pestaña SQL independiente…");
        Messages.Add(status);
        try
        {
            var result = await _mainViewModel().ExecuteAssistantSqlAsync(sql);
            status.Content = result.Status switch
            {
                QueryExecutionStatus.Completed =>
                    $"Consulta ejecutada. Los resultados están disponibles en la pestaña **Resultados** " +
                    $"({result.Rows.Count} fila(s) cargada(s)).",
                QueryExecutionStatus.Cancelled => "La ejecución de la propuesta fue cancelada.",
                _ => $"No se pudo ejecutar la propuesta: {result.ErrorMessage ?? "PostgreSQL no devolvió un resultado válido."}"
            };
        }
        catch (Exception exception)
        {
            status.Content = FriendlyError(exception);
        }
        finally
        {
            await status.CompleteProcessingAsync();
        }
    }

    [RelayCommand]
    private static void CopyContent(string? content)
    {
        if (string.IsNullOrEmpty(content)) return;
        try
        {
            System.Windows.Clipboard.SetText(content);
        }
        catch
        {
            // El portapapeles puede estar temporalmente ocupado por otro proceso.
            // Copiar con Ctrl+C dentro del editor/grilla sigue disponible.
        }
    }

    [RelayCommand]
    private void ClearConversation()
    {
        _requestCancellation?.Cancel();
        ClearPendingSqlSelection();
        _conversationId = Guid.NewGuid();
        SelectedConversation = null;
        Messages.Clear();
        AddWelcomeMessage();
    }

    [RelayCommand]
    private async Task PreviewActionAsync(AssistantChatMessage? message)
    {
        if (message?.PendingAction is not { } action || IsProcessing) return;
        var answer = AppDialog.Show(
            $"{ProductBrand.Name} ejecutará la acción dentro de una transacción y finalizará con ROLLBACK.\n\n" +
            $"Riesgo: {RiskText(action.Risk)}\n\n{Limit(action.Sql, 1800)}\n\n" +
            "Los triggers y funciones externas pueden tener efectos que PostgreSQL no pueda revertir. ¿Desea continuar?",
            "Probar acción con ROLLBACK", AppDialogButtons.YesNo, AppDialogKind.Warning);
        if (answer != AppDialogResult.Yes) return;
        await ExecutePendingActionAsync(message, DbaAgentExecutionMode.PreviewRollback);
    }

    [RelayCommand]
    private async Task ApproveActionAsync(AssistantChatMessage? message)
    {
        if (message?.PendingAction is not { } action || IsProcessing) return;
        var answer = AppDialog.Show(
            $"Esta operación se aplicará a PostgreSQL y finalizará con COMMIT.\n\n" +
            $"Riesgo: {RiskText(action.Risk)}\nBase activa: {DatabaseContextStatusText}\n\n" +
            $"{Limit(action.Sql, 1800)}\n\n¿Confirma explícitamente la ejecución?",
            "Aprobar acción del agente", AppDialogButtons.YesNo, AppDialogKind.Warning);
        if (answer != AppDialogResult.Yes) return;
        await ExecutePendingActionAsync(message, DbaAgentExecutionMode.ApplyCommit);
    }

    [RelayCommand]
    private async Task RejectActionAsync(AssistantChatMessage? message)
    {
        if (message?.PendingAction is not { } action) return;
        await _assistantService.RejectActionAsync(action.Id);
        message.Content += Environment.NewLine + Environment.NewLine + "[Acción rechazada; no se ejecutó SQL.]";
        message.PendingAction = null;
    }

    [RelayCommand]
    private async Task RefreshHistoryAsync() => await RefreshHistorySafeAsync();

    [RelayCommand]
    private async Task LoadSelectedConversationAsync()
    {
        var selected = SelectedConversation;
        if (selected is null || IsProcessing) return;
        _historyLoadCancellation?.Cancel();
        _historyLoadCancellation?.Dispose();
        _historyLoadCancellation = new CancellationTokenSource();
        var cancellationToken = _historyLoadCancellation.Token;
        var version = Interlocked.Increment(ref _historyLoadVersion);
        IsLoadingConversation = true;
        try
        {
            var turns = await _assistantService.LoadConversationAsync(selected.Id, cancellationToken);
            var plan = await _assistantService.LoadPlanAsync(selected.Id, cancellationToken);
            var restored = new List<AssistantChatMessage>(turns.Count);
            foreach (var turn in turns)
            {
                cancellationToken.ThrowIfCancellationRequested();
                var message = new AssistantChatMessage(turn.Author, turn.Content,
                    turn.Role == AiConversationRole.User, turn.SuggestedSql, isProcessing: true);
                message.ProcessingText = "Restaurando contenido guardado…";
                await message.CompleteProcessingAsync();
                restored.Add(message);
            }
            if (version != Interlocked.Read(ref _historyLoadVersion) || SelectedConversation?.Id != selected.Id)
                return;
            if (plan is not null && restored.LastOrDefault(message => !message.IsUser) is { } assistant)
                assistant.Plan = plan;

            Messages.Clear();
            _conversationId = selected.Id;
            DatabaseContextStatusText = string.IsNullOrWhiteSpace(selected.Database)
                ? "Conversación restaurada · sin base registrada"
                : $"Conversación restaurada · {selected.Database}";
            foreach (var message in restored)
            {
                Messages.Add(message);
                if (Messages.Count % 20 == 0)
                {
                    if (System.Windows.Application.Current?.Dispatcher.CheckAccess() == true)
                        await System.Windows.Threading.Dispatcher.Yield(
                            System.Windows.Threading.DispatcherPriority.Background);
                    else
                        await Task.Yield();
                }
            }
            if (Messages.Count == 0) AddWelcomeMessage();
        }
        catch (OperationCanceledException) { }
        catch (Exception exception)
        {
            Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                $"No se pudo recuperar la conversación completa: {FriendlyError(exception)}", false));
        }
        finally
        {
            if (version == Interlocked.Read(ref _historyLoadVersion)) IsLoadingConversation = false;
        }
    }

    [RelayCommand]
    private async Task ExportTraceAsync()
    {
        var dialog = new Microsoft.Win32.SaveFileDialog
        {
            Title = "Exportar trazabilidad del agente",
            Filter = "JSON (*.json)|*.json",
            FileName = $"dbpilot-agent-trace-{_conversationId:N}.json",
            AddExtension = true,
            DefaultExt = ".json"
        };
        if (dialog.ShowDialog() != true) return;
        var plan = await _assistantService.LoadPlanAsync(_conversationId);
        var audit = await _assistantService.ListAuditAsync(_conversationId, 2000);
        var payload = JsonSerializer.Serialize(new
        {
            exportedAt = DateTimeOffset.Now,
            conversationId = _conversationId,
            plan,
            audit
        }, new JsonSerializerOptions { WriteIndented = true });
        await File.WriteAllTextAsync(dialog.FileName, payload);
    }

    [RelayCommand]
    private async Task DeleteSelectedConversationAsync()
    {
        if (SelectedConversation is null || IsProcessing) return;
        if (AppDialog.Show("¿Desea eliminar esta conversación del historial local del agente?",
                "Eliminar conversación", AppDialogButtons.YesNo, AppDialogKind.Warning) != AppDialogResult.Yes)
            return;
        var id = SelectedConversation.Id;
        await _assistantService.DeleteConversationAsync(id);
        if (_conversationId == id) ClearConversation();
        await RefreshHistorySafeAsync();
    }

    [RelayCommand]
    private async Task ExecuteSlashCommandAsync(string? command)
    {
        if (IsProcessing || IsLoadingConversation || string.IsNullOrWhiteSpace(command)) return;
        Prompt = command.Trim();
        await SendAsync();
    }

    private bool CanSend() => !IsProcessing && !IsLoadingConversation && !string.IsNullOrWhiteSpace(Prompt);
    private bool CanCancel() => IsProcessing;

    /// <summary>
    /// Adjunta una selección como contexto pendiente. No envía ninguna solicitud:
    /// el usuario conserva el control y escribe la tarea específica en el compositor.
    /// </summary>
    public bool PrepareSqlSelection(string selectedSql)
    {
        if (string.IsNullOrWhiteSpace(selectedSql))
            return false;

        _slashSqlOverride = selectedSql;
        HasPendingSqlSelection = true;
        PendingSqlSelectionStatus = $"SQL seleccionado adjunto · {selectedSql.Length} caracteres";
        OnPropertyChanged(nameof(PendingSqlSelectionContent));
        return true;
    }

    [RelayCommand]
    private void ClearPendingSqlSelection() => ResetPendingSqlSelection();

    private void ResetPendingSqlSelection()
    {
        _slashSqlOverride = null;
        HasPendingSqlSelection = false;
        PendingSqlSelectionStatus = string.Empty;
        OnPropertyChanged(nameof(PendingSqlSelectionContent));
    }

    private SqlAssistantRequest CreateRequest(string question, IReadOnlyList<AiConversationTurn> history)
    {
        var main = _mainViewModel();
        var editor = GetActiveSqlEditor(main);
        var activeSql = _slashSqlOverride ??
                        (editor?.SelectedSqlText is { Length: > 0 } selected ? selected : editor?.SqlText);
        var documentContext = main.ActiveDocument as IDatabaseContextDocument;
        var connection = documentContext?.ContextConnection ?? editor?.Document.Connection;
        var database = documentContext?.ContextDatabase ?? editor?.Document.Database ?? connection?.Database;
        var activeObject = documentContext?.ContextObject;
        return new SqlAssistantRequest(
            question,
            activeSql,
            database,
            connection?.ProviderType.ToString() ?? "PostgreSQL",
            history,
            connection,
            activeObject,
            _conversationId);
    }

    private IReadOnlyList<AiConversationTurn> CreateHistory() => Messages
        .Where(message => !string.IsNullOrWhiteSpace(message.Content))
        .TakeLast(10)
        .Select(message => new AiConversationTurn(
            message.IsUser ? AiConversationRole.User : AiConversationRole.Assistant,
            message.Content))
        .ToArray();

    private void AddWelcomeMessage() => Messages.Add(new AssistantChatMessage(
        ProductBrand.Name,
        _settingsService.Current.Provider == AiProviderKind.Local
            ? "El asistente SQL local está activo. Puedo explicar la consulta, revisar riesgos y preparar SQL sin enviar datos fuera del equipo."
            : "El agente especialista PostgreSQL está listo. Puede verificar el catálogo de la base activa; el SQL sólo se enviará según la privacidad configurada y nunca se ejecutará automáticamente.",
        isUser: false));

    private void OnSettingsChanged(object? sender, EventArgs e)
    {
        ProviderStatusText = DescribeProvider();
        Messages.Add(new AssistantChatMessage(ProductBrand.Name, $"Proveedor activo: {ProviderStatusText}.", isUser: false));
    }

    private string DescribeProvider()
    {
        var settings = _settingsService.Current;
        return settings.Provider == AiProviderKind.Local
            ? "Local · sin conexión externa"
            : $"{settings.Model} · {settings.Endpoint}";
    }

    private string DescribeDatabaseContext(SqlAssistantRequest request)
    {
        if (!_settingsService.Current.UseDatabaseContext)
            return "Contexto PostgreSQL desactivado en Configuración → IA";
        if (request.Connection is null || string.IsNullOrWhiteSpace(request.Database))
            return "Sin conexión de base activa";
        return $"Agente PostgreSQL · {request.Connection.Name} · {request.Database}";
    }

    private static string FriendlyError(Exception exception)
    {
        if (exception is TimeoutException)
            return "El proveedor de IA excedió el tiempo de espera configurado.";
        var message = exception.Message;
        if (message.Contains("401", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Unauthorized", StringComparison.OrdinalIgnoreCase))
            return "El proveedor rechazó la credencial configurada. Revise Configuración → IA.";
        if (message.Contains("404", StringComparison.OrdinalIgnoreCase))
            return "No se encontró el modelo o endpoint configurado. Revise Configuración → IA.";
        if (message.Contains("timed out", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("timeout", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("Retry failed", StringComparison.OrdinalIgnoreCase) ||
            message.Contains("operation was canceled", StringComparison.OrdinalIgnoreCase))
            return $"El modelo local tardó más de lo permitido. {ProductBrand.Name} redujo el contexto para las siguientes solicitudes; también puede aumentar el timeout en Configuración → IA.";
        return $"No se pudo obtener una respuesta del asistente: {message}";
    }

    private async Task ExecutePendingActionAsync(AssistantChatMessage message, DbaAgentExecutionMode mode)
    {
        if (message.PendingAction is not { } action) return;
        _requestCancellation?.Dispose();
        _requestCancellation = new CancellationTokenSource();
        IsProcessing = true;
        message.BeginProcessing(mode == DbaAgentExecutionMode.PreviewRollback
            ? "Probando la acción en una transacción reversible…"
            : "Aplicando la acción aprobada y verificando el resultado…");
        try
        {
            var result = await _assistantService.ExecuteActionAsync(action.Id, mode, _requestCancellation.Token);
            message.ActionResult = result;
            message.Content += Environment.NewLine + Environment.NewLine + result.Summary +
                               (string.IsNullOrWhiteSpace(result.Verification)
                                   ? string.Empty : Environment.NewLine + result.Verification);
            if (result.Status != DbaAgentActionStatus.PreviewedAndRolledBack)
                message.PendingAction = null;
        }
        catch (OperationCanceledException)
        {
            message.Content += Environment.NewLine + Environment.NewLine + "[Acción cancelada; se solicitó ROLLBACK.]";
        }
        catch (Exception exception)
        {
            message.Content += Environment.NewLine + Environment.NewLine + FriendlyError(exception);
        }
        finally
        {
            await message.CompleteProcessingAsync();
            IsProcessing = false;
            _requestCancellation?.Dispose();
            _requestCancellation = null;
            await RefreshHistorySafeAsync();
        }
    }

    private async Task RefreshHistorySafeAsync()
    {
        try
        {
            var selectedId = SelectedConversation?.Id;
            var conversations = await _assistantService.ListConversationsAsync(int.MaxValue);
            _isRefreshingHistory = true;
            RecentConversations.Clear();
            foreach (var conversation in conversations) RecentConversations.Add(conversation);
            SelectedConversation = selectedId is { } id
                ? RecentConversations.FirstOrDefault(item => item.Id == id)
                : null;
        }
        catch
        {
            // El historial nunca debe impedir utilizar el chat.
        }
        finally { _isRefreshingHistory = false; }
    }

    partial void OnSelectedConversationChanged(DbaAgentConversationSummary? value)
    {
        if (_isRefreshingHistory || value is null || IsProcessing || value.Id == _conversationId) return;
        _ = LoadSelectedConversationAsync();
    }

    private SlashCommandDecision HandleSlashCommand(string input)
    {
        if (!input.StartsWith("/", StringComparison.Ordinal)) return new(false, null);
        var command = input.Split(' ', 2, StringSplitOptions.RemoveEmptyEntries)[0].ToLowerInvariant();
        switch (command)
        {
            case "/help":
                Messages.Add(new AssistantChatMessage(ProductBrand.Name, """
                    Comandos rápidos disponibles:

                    - `/compact`: compacta el contexto visible de una conversación larga sin borrar el historial persistente.
                    - `/review`: revisa el último SQL sugerido o el SQL del editor activo mediante AST, catálogo y agente.
                    - `/diff`: compara el SQL activo con la última propuesta del asistente.
                    - `/undo`: revierte únicamente la última inserción del asistente si el editor no fue modificado después.
                    - `/help`: muestra esta ayuda.

                    `/undo` no revierte operaciones que ya recibieron `COMMIT` en PostgreSQL.
                    """, false));
                return new(true, null);
            case "/compact":
                CompactVisibleConversation();
                return new(true, null);
            case "/diff":
                ShowSqlDiff();
                return new(true, null);
            case "/undo":
                UndoLastInsertion();
                return new(true, null);
            case "/review":
                var sql = LatestSuggestedSql() ?? GetActiveSqlEditor(_mainViewModel())?.SqlText;
                if (string.IsNullOrWhiteSpace(sql))
                {
                    Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                        "No existe SQL sugerido ni un editor SQL activo para revisar.", false));
                    return new(true, null);
                }
                _slashSqlOverride = sql;
                return new(false,
                    $"Revisa exhaustivamente el SQL activo proporcionado por {ProductBrand.Name}. Valida objetos y tipos contra " +
                    "el catálogo, identifica riesgos, errores semánticos y problemas de rendimiento. Propón " +
                    "correcciones seguras y no ejecutes cambios automáticamente.");
            default:
                Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                    $"El comando `{command}` no existe. Escriba `/help` para consultar los comandos disponibles.", false));
                return new(true, null);
        }
    }

    private void CompactVisibleConversation()
    {
        if (Messages.Any(message => message.PendingAction is not null))
        {
            Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                "No compacté el contexto porque existe una acción pendiente de aprobación. Apruébela o rechácela primero.", false));
            return;
        }
        var source = Messages.Where(message => !string.IsNullOrWhiteSpace(message.Content)).ToArray();
        if (source.Length <= 4)
        {
            Messages.Add(new AssistantChatMessage(ProductBrand.Name, "La conversación todavía es corta; no necesita compactación.", false));
            return;
        }
        var summary = string.Join(Environment.NewLine, source.TakeLast(24).Select(message =>
            $"- {message.Author}: {SingleLine(message.Content, 360)}"));
        var latestSql = LatestSuggestedSql();
        Messages.Clear();
        Messages.Add(new AssistantChatMessage(ProductBrand.Name, $"""
            Contexto compactado localmente. El historial completo permanece guardado y puede recuperarse desde el selector.

            {summary}
            {(string.IsNullOrWhiteSpace(latestSql) ? string.Empty : $"\nÚltimo SQL sugerido:\n```sql\n{latestSql}\n```")}
            """, false, latestSql));
    }

    private void ShowSqlDiff()
    {
        var current = GetActiveSqlEditor(_mainViewModel())?.SqlText;
        var suggested = LatestSuggestedSql();
        if (string.IsNullOrWhiteSpace(current) || string.IsNullOrWhiteSpace(suggested))
        {
            Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                "Para usar `/diff` debe existir SQL en el editor activo y una sugerencia SQL reciente.", false));
            return;
        }
        var diff = BuildLineDiff(current, suggested);
        Messages.Add(new AssistantChatMessage(ProductBrand.Name, $"""
            Comparación entre el editor activo y la última sugerencia (`-` editor, `+` propuesta):

            ```diff
            {diff}
            ```
            """, false));
    }

    private void UndoLastInsertion()
    {
        if (_lastInsertionEditor is null || !_lastInsertionEditor.TryGetTarget(out var editor) ||
            _lastInsertionResultSql is null || _lastInsertionPreviousSql is null)
        {
            Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                "No existe una inserción reciente del asistente que pueda revertirse.", false));
            return;
        }
        if (!string.Equals(editor.SqlText, _lastInsertionResultSql, StringComparison.Ordinal))
        {
            Messages.Add(new AssistantChatMessage(ProductBrand.Name,
                "No se aplicó `/undo` porque el editor cambió después de la inserción. Así se evita perder modificaciones manuales.", false));
            return;
        }
        editor.SqlText = _lastInsertionPreviousSql;
        _lastInsertionEditor = null;
        _lastInsertionPreviousSql = null;
        _lastInsertionResultSql = null;
        Messages.Add(new AssistantChatMessage(ProductBrand.Name,
            "Se revirtió la última inserción del asistente en el editor. No se modificó ninguna transacción de PostgreSQL.", false));
    }

    private string? LatestSuggestedSql() => Messages.Reverse()
        .Select(message => message.SuggestedSql)
        .FirstOrDefault(sql => !string.IsNullOrWhiteSpace(sql));

    private static SqlEditorViewModel? GetActiveSqlEditor(MainViewModel main) =>
        main.ActiveDocument as SqlEditorViewModel ?? main.Documents.OfType<SqlEditorViewModel>()
            .LastOrDefault(candidate => candidate.Document.Connection is not null);

    private static bool IsReadOnlyStatement(string sql)
    {
        // WITH puede contener CTE de INSERT/UPDATE/DELETE; por seguridad no se asume como
        // sólo lectura. El parser y la validación PostgreSQL siguen participando al ejecutar.
        var normalized = Regex.Replace(sql, @"/\*.*?\*/|--[^\r\n]*", string.Empty,
            RegexOptions.Singleline | RegexOptions.CultureInvariant).TrimStart();
        return Regex.IsMatch(normalized, @"^(SELECT|SHOW|EXPLAIN|VALUES|TABLE)\b",
            RegexOptions.IgnoreCase | RegexOptions.CultureInvariant);
    }

    private static string BuildLineDiff(string original, string revised)
    {
        var left = original.Replace("\r\n", "\n").Split('\n');
        var right = revised.Replace("\r\n", "\n").Split('\n');
        if (left.Length * (long)right.Length > 160_000)
            return $"- {SingleLine(original, 3000)}{Environment.NewLine}+ {SingleLine(revised, 3000)}";
        var lengths = new int[left.Length + 1, right.Length + 1];
        for (var i = left.Length - 1; i >= 0; i--)
            for (var j = right.Length - 1; j >= 0; j--)
                lengths[i, j] = left[i] == right[j] ? lengths[i + 1, j + 1] + 1
                    : Math.Max(lengths[i + 1, j], lengths[i, j + 1]);
        var result = new List<string>();
        var x = 0; var y = 0;
        while (x < left.Length && y < right.Length)
        {
            if (left[x] == right[y]) { result.Add("  " + left[x]); x++; y++; }
            else if (lengths[x + 1, y] >= lengths[x, y + 1]) result.Add("- " + left[x++]);
            else result.Add("+ " + right[y++]);
        }
        while (x < left.Length) result.Add("- " + left[x++]);
        while (y < right.Length) result.Add("+ " + right[y++]);
        return string.Join(Environment.NewLine, result);
    }

    private static string SingleLine(string value, int maxLength)
    {
        var line = string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries));
        return line.Length <= maxLength ? line : line[..maxLength] + "…";
    }

    private sealed record SlashCommandDecision(bool HandledLocally, string? AgentPrompt);

    private static string RiskText(DbaAgentRisk risk) => risk switch
    {
        DbaAgentRisk.DataChange => "Modificación de datos",
        DbaAgentRisk.SchemaChange => "Cambio de esquema",
        DbaAgentRisk.Administrative => "Operación administrativa",
        DbaAgentRisk.Destructive => "Destructiva",
        DbaAgentRisk.Prohibited => "No permitida",
        _ => "Sólo lectura"
    };

    private static string Limit(string value, int length) => value.Length <= length ? value : value[..length] + "…";

    public void Dispose()
    {
        _settingsService.SettingsChanged -= OnSettingsChanged;
        _requestCancellation?.Cancel();
        _requestCancellation?.Dispose();
        _historyLoadCancellation?.Cancel();
        _historyLoadCancellation?.Dispose();
    }
}

public partial class AssistantChatMessage : ObservableObject
{
    public AssistantChatMessage(
        string author,
        string content,
        bool isUser,
        string? suggestedSql = null,
        bool isProcessing = false)
    {
        _author = author;
        _content = content;
        IsUser = isUser;
        _suggestedSql = suggestedSql;
        _isProcessing = isProcessing;
        _isStreamingContent = isProcessing;
        _processingText = isProcessing ? "Preparando el contexto y planificando la respuesta…" : string.Empty;
        if (!isProcessing)
            RebuildContentBlocks();
    }

    [ObservableProperty] private string _author;
    [ObservableProperty] private string _content;
    [ObservableProperty] private string? _suggestedSql;
    [ObservableProperty] private PendingDbaAction? _pendingAction;
    [ObservableProperty] private DbaAgentActionResult? _actionResult;
    [ObservableProperty] private DbaAgentPlan? _plan;
    [ObservableProperty] private bool _isProcessing;
    [ObservableProperty] private bool _isStreamingContent;
    [ObservableProperty] private string _processingText;
    public ObservableCollection<DbaAgentActivity> Activities { get; } = [];
    public ObservableCollection<AssistantContentBlock> ContentBlocks { get; } = [];
    public ObservableCollection<AssistantTableContentBlock> ResultBlocks { get; } = [];
    public bool IsUser { get; }

    public string PendingRiskText => PendingAction?.Risk switch
    {
        DbaAgentRisk.DataChange => "Riesgo: modificación de datos",
        DbaAgentRisk.SchemaChange => "Riesgo: cambio de esquema",
        DbaAgentRisk.Administrative => "Riesgo: operación administrativa",
        DbaAgentRisk.Destructive => "Riesgo: operación destructiva",
        DbaAgentRisk.Prohibited => "Riesgo: operación no permitida",
        _ => "Riesgo: sólo lectura"
    };

    public string ActionStatusText => ActionResult?.Status switch
    {
        DbaAgentActionStatus.PendingApproval => "Pendiente de aprobación",
        DbaAgentActionStatus.Rejected => "Acción rechazada",
        DbaAgentActionStatus.PreviewedAndRolledBack => "Prueba completada con ROLLBACK",
        DbaAgentActionStatus.Applied => "Acción aplicada con COMMIT",
        DbaAgentActionStatus.Failed => "La acción falló",
        DbaAgentActionStatus.Cancelled => "Acción cancelada",
        _ => "Resultado de la acción"
    };

    public void BeginProcessing(string text, bool streamContent = false)
    {
        ProcessingText = text;
        IsStreamingContent = streamContent;
        IsProcessing = true;
    }

    public void AddActivity(DbaAgentActivity activity)
    {
        Activities.Add(activity);
        ProcessingText = string.IsNullOrWhiteSpace(activity.Detail) ? activity.Title : activity.Detail;
    }

    public async Task CompleteProcessingAsync()
    {
        ProcessingText = "Organizando texto, código y resultados…";
        var content = Content;
        var suggestedSql = SuggestedSql;
        var blocks = await Task.Run(() => AssistantContentParser.Parse(content, suggestedSql));

        ContentBlocks.Clear();
        IsStreamingContent = false;
        foreach (var block in blocks)
        {
            ContentBlocks.Add(block);
            // Da oportunidad a WPF de crear cada editor o grilla sin monopolizar un frame.
            if (System.Windows.Application.Current?.Dispatcher.CheckAccess() == true)
                await System.Windows.Threading.Dispatcher.Yield(
                    System.Windows.Threading.DispatcherPriority.Background);
            else
                await Task.Yield();
        }

        IsProcessing = false;
        ProcessingText = string.Empty;
    }

    private void RebuildContentBlocks()
    {
        ContentBlocks.Clear();
        foreach (var block in AssistantContentParser.Parse(Content, SuggestedSql))
            ContentBlocks.Add(block);
    }

    private void RebuildResultBlocks()
    {
        ResultBlocks.Clear();
        foreach (var block in AssistantContentParser.FromQueryResult(ActionResult?.Result))
            ResultBlocks.Add(block);
    }

    partial void OnContentChanged(string value)
    {
        if (!IsProcessing) RebuildContentBlocks();
    }

    partial void OnSuggestedSqlChanged(string? value)
    {
        if (!IsProcessing) RebuildContentBlocks();
    }

    partial void OnPendingActionChanged(PendingDbaAction? value) => OnPropertyChanged(nameof(PendingRiskText));

    partial void OnActionResultChanged(DbaAgentActionResult? value)
    {
        OnPropertyChanged(nameof(ActionStatusText));
        RebuildResultBlocks();
    }
}
