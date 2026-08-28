using System.Collections.Specialized;
using System.ComponentModel;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Interop;
using System.Windows.Media;
using System.Windows.Threading;
using AvalonDock;
using DBPilot.Application.AI;
using DBPilot.Application.Sql;
using DBPilot.Application.Diagrams;
using DBPilot.Domain.Entities;
using DBPilot.Plugins;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.ViewModels;
using DBPilot.Presentation.Views;
using DBPilot.Shared.Messaging;
using MahApps.Metro.Controls;
using AvalonDock.Layout;
using MaterialDesignThemes.Wpf;
using Microsoft.Win32;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Presentation;

public partial class MainWindow : MetroWindow
{
    private const int WmNcLeftButtonDoubleClick = 0x00A3;
    private const int HitTestCaption = 2;

    private readonly Dictionary<IDocumentTabViewModel, LayoutDocument> _documentMap = [];
    private readonly MainViewModel _viewModel;
    private readonly IServiceProvider _serviceProvider;
    private readonly SqlScriptWorkspaceService _scriptWorkspace;
    private readonly EditorSettingsService _editorSettings;
    private readonly IAiAssistantSettingsService _aiSettings;
    private readonly ISqlAssistantService _sqlAssistantService;
    private readonly SqlAssistantViewModel _sqlAssistant;
    private readonly DispatcherTimer _recoveryTimer;
    private readonly HashSet<IDocumentTabViewModel> _documentClosePrompts = [];
    private readonly HashSet<IDocumentTabViewModel> _approvedDocumentClosures = [];
    private bool _windowCloseReviewRunning;
    private bool _windowCloseApproved;
    private bool _isSavingRecovery;
    private HwndSource? _windowMessageSource;

    /// <summary>Visibilidad observable de los comandos de la barra principal.</summary>
    public ToolbarOptionsViewModel ToolbarOptions { get; }

    public MainWindow(
        MainViewModel viewModel,
        SqlAssistantViewModel sqlAssistant,
        IServiceProvider serviceProvider,
        IThemeService themeService,
        SqlScriptWorkspaceService scriptWorkspace,
        EditorSettingsService editorSettings,
        IAiAssistantSettingsService aiSettings,
        ISqlAssistantService sqlAssistantService)
    {
        InitializeComponent();
        DataContext = viewModel;
        _viewModel = viewModel;
        _serviceProvider = serviceProvider;
        _scriptWorkspace = scriptWorkspace;
        _editorSettings = editorSettings;
        _aiSettings = aiSettings;
        _sqlAssistantService = sqlAssistantService;
        _sqlAssistant = sqlAssistant;
        ToolbarOptions = new ToolbarOptionsViewModel(_editorSettings.Current);
        _editorSettings.SettingsChanged += OnEditorSettingsChanged;
        _recoveryTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(3) };
        _recoveryTimer.Tick += OnRecoveryTimerTick;

        // AvalonDock overwrites DataContext on LayoutAnchorable containers with its own
        // layout model objects, breaking inherited DataContext for static pane content.
        // Assigning a local value here (higher priority than inheritance) bypasses that.
        ObjectExplorerViewControl.DataContext = viewModel.ObjectExplorer;
        QueryHistoryViewControl.DataContext = viewModel.QueryHistory;
        ResultsViewControl.DataContext = viewModel.Results;
        AiAssistantViewControl.DataContext = sqlAssistant;
        viewModel.Results.MessageNavigationRequested += OnMessageNavigationRequested;

        themeService.RegisterDockingManager(DockManager);

        viewModel.Documents.CollectionChanged += OnDocumentsChanged;
        foreach (var document in viewModel.Documents)
            AddDocument(document);

        viewModel.ObjectExplorer.TablePropertiesRequested += OnTablePropertiesRequested;
        viewModel.ObjectExplorer.EditDataRequested += OnEditDataRequested;
        viewModel.ObjectExplorer.NewTableRequested += OnNewTableRequested;
        viewModel.ObjectExplorer.DiagramRequested += OnDiagramRequested;
        viewModel.PropertyChanged += OnViewModelPropertyChanged;
        DockManager.DocumentClosed += OnDocumentClosed;
        DockManager.ActiveContentChanged += OnActiveContentChanged;
        SourceInitialized += OnMainWindowSourceInitialized;
        Loaded += OnMainWindowLoaded;
        Closing += OnMainWindowClosing;
        Closed += OnMainWindowClosed;
        PreviewKeyDown += OnMainWindowPreviewKeyDown;
        AddHandler(SqlEditorView.SendSelectionToAssistantRequestedEvent,
            new RoutedEventHandler(OnSendSelectionToAssistantRequested));

        // El asistente es una superficie voluntaria: no debe ocupar espacio al iniciar.
        // Hide conserva su instancia, historial y DataContext para mostrarla sin recrearla.
        AiAssistantAnchorable.Hide();
    }

    private void OnEditorSettingsChanged(object? sender, EditorPreferences preferences)
    {
        if (Dispatcher.HasShutdownStarted || Dispatcher.HasShutdownFinished)
            return;

        if (Dispatcher.CheckAccess())
            ToolbarOptions.Apply(preferences);
        else
            _ = Dispatcher.BeginInvoke(() => ToolbarOptions.Apply(preferences));
    }

    private void OnMainWindowClosed(object? sender, EventArgs e)
    {
        if (_windowMessageSource is not null)
        {
            _windowMessageSource.RemoveHook(OnWindowMessage);
            _windowMessageSource = null;
        }

        _editorSettings.SettingsChanged -= OnEditorSettingsChanged;
        _viewModel.Results.MessageNavigationRequested -= OnMessageNavigationRequested;
    }

    private void OnMainWindowSourceInitialized(object? sender, EventArgs e)
    {
        SourceInitialized -= OnMainWindowSourceInitialized;
        _windowMessageSource = PresentationSource.FromVisual(this) as HwndSource;
        _windowMessageSource?.AddHook(OnWindowMessage);
    }

    private IntPtr OnWindowMessage(
        IntPtr windowHandle,
        int message,
        IntPtr hitTestResult,
        IntPtr parameter,
        ref bool handled)
    {
        // WindowChrome convierte la superficie libre de la barra en área no cliente.
        // Ese doble clic no siempre llega a MouseLeftButtonDown de WPF, por lo que se
        // atiende WM_NCLBUTTONDBLCLK. Los menús y botones son área cliente y no entran aquí.
        if (message == WmNcLeftButtonDoubleClick &&
            hitTestResult.ToInt32() == HitTestCaption &&
            ResizeMode is not ResizeMode.NoResize and not ResizeMode.CanMinimize)
        {
            ToggleMaximizedState();
            handled = true;
        }

        return IntPtr.Zero;
    }

    private void OnMessageNavigationRequested(object? sender, ResultMessageItem message)
    {
        if (message.EditorSessionId is not { } editorSessionId || message.Line is not { } line)
            return;

        var editor = _viewModel.Documents.OfType<SqlEditorViewModel>()
            .FirstOrDefault(candidate => candidate.Document.Id == editorSessionId);
        if (editor is null)
            return;

        _viewModel.ActiveDocument = editor;
        _ = Dispatcher.BeginInvoke(() =>
        {
            var editorView = FindVisualChild<SqlEditorView>(DockManager,
                candidate => ReferenceEquals(candidate.DataContext, editor));
            editorView?.NavigateToMessageLocation(line, message.Column ?? 1);
        }, DispatcherPriority.Loaded);
    }

    // ── Menú principal y ciclo de vida de scripts ──────────────────────────

    private void OnMinimizeWindowClick(object sender, RoutedEventArgs e) =>
        SystemCommands.MinimizeWindow(this);

    private void OnMaximizeRestoreWindowClick(object sender, RoutedEventArgs e)
        => ToggleMaximizedState();

    private void ToggleMaximizedState()
    {
        if (WindowState == WindowState.Maximized)
            SystemCommands.RestoreWindow(this);
        else
            SystemCommands.MaximizeWindow(this);
    }

    private void OnCloseWindowClick(object sender, RoutedEventArgs e) =>
        SystemCommands.CloseWindow(this);

    private void OnTitleBarMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ChangedButton != MouseButton.Left || e.ClickCount != 2 ||
            ResizeMode is ResizeMode.NoResize or ResizeMode.CanMinimize ||
            IsInteractiveTitleBarElement(e.OriginalSource as DependencyObject))
        {
            return;
        }

        ToggleMaximizedState();

        e.Handled = true;
    }

    private bool IsInteractiveTitleBarElement(DependencyObject? element)
    {
        for (var current = element;
             current is not null && !ReferenceEquals(current, CustomTitleBar);
             current = VisualTreeHelper.GetParent(current) ?? LogicalTreeHelper.GetParent(current))
        {
            if (current is IInputElement inputElement &&
                System.Windows.Shell.WindowChrome.GetIsHitTestVisibleInChrome(inputElement))
                return true;
        }

        return false;
    }

    private void OnTitleBarMouseRightButtonUp(object sender, MouseButtonEventArgs e)
    {
        SystemCommands.ShowSystemMenu(this, PointToScreen(e.GetPosition(this)));
        e.Handled = true;
    }

    private void OnHamburgerMenuClick(object sender, RoutedEventArgs e)
    {
        var expanded = HamburgerMenuButton.IsChecked == true;
        NavigationMenuStrip.Visibility = expanded ? Visibility.Visible : Visibility.Collapsed;
        if (expanded)
            Dispatcher.BeginInvoke(() => ScriptFileMenuItem.IsSubmenuOpen = true, DispatcherPriority.Input);
    }

    private void OnMainWindowPreviewMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (NavigationMenuStrip.Visibility != Visibility.Visible)
            return;

        // Los submenús de Menu se alojan en Popups independientes; IsMouseOver conserva
        // la interacción con ellos. Sólo un clic realmente exterior repliega la barra.
        if (HamburgerMenuButton.IsMouseOver || NavigationMenuStrip.IsMouseOver ||
            ScriptFileMenuItem.IsMouseOver || EngineeringMenuItem.IsMouseOver || HelpMenuItem.IsMouseOver)
            return;

        CloseNavigationMenu();
    }

    private void OnMainWindowDeactivated(object? sender, EventArgs e) =>
        CloseNavigationMenu();

    private void OnNewScriptMenuClick(object sender, RoutedEventArgs e)
    {
        _viewModel.NewQueryCommand.Execute(null);
        CloseNavigationMenu();
    }

    private async void OnOpenScriptMenuClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        await OpenScriptsWithDialogAsync();
    }

    private async void OnSaveScriptMenuClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        if (_viewModel.ActiveDocument is SqlEditorViewModel editor)
            await SaveScriptAsync(editor, forceSaveAs: false);
    }

    private async void OnSaveScriptAsMenuClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        if (_viewModel.ActiveDocument is SqlEditorViewModel editor)
            await SaveScriptAsync(editor, forceSaveAs: true);
    }

    private async void OnRecentScriptsSubmenuOpened(object sender, RoutedEventArgs e)
    {
        RecentScriptsMenuItem.Items.Clear();
        var paths = await _scriptWorkspace.GetRecentFilesAsync();
        if (paths.Count == 0)
        {
            RecentScriptsMenuItem.Items.Add(new MenuItem { Header = "No hay archivos recientes", IsEnabled = false });
            return;
        }

        foreach (var path in paths)
        {
            var item = new MenuItem
            {
                Header = Path.GetFileName(path),
                ToolTip = path,
                Icon = new PackIcon { Kind = PackIconKind.FileDocumentOutline, Width = 16, Height = 16 }
            };
            item.Click += async (_, _) =>
            {
                CloseNavigationMenu();
                await OpenScriptAsync(path);
            };
            RecentScriptsMenuItem.Items.Add(item);
        }
    }

    private void OnEngineeringMenuClick(object sender, RoutedEventArgs e) =>
        CloseNavigationMenu();

    private void OnAboutDbPilotClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        new AboutDialogWindow { Owner = this }.ShowDialog();
    }

    private void CloseNavigationMenu()
    {
        ScriptFileMenuItem.IsSubmenuOpen = false;
        EngineeringMenuItem.IsSubmenuOpen = false;
        HelpMenuItem.IsSubmenuOpen = false;
        HamburgerMenuButton.IsChecked = false;
        NavigationMenuStrip.Visibility = Visibility.Collapsed;
    }

    private async Task OpenScriptsWithDialogAsync()
    {
        var dialog = new OpenFileDialog
        {
            Title = "Abrir script SQL",
            Filter = "Scripts SQL (*.sql)|*.sql|Archivos de texto (*.txt)|*.txt|Todos los archivos (*.*)|*.*",
            Multiselect = true,
            CheckFileExists = true
        };
        if (dialog.ShowDialog(this) != true)
            return;

        foreach (var fileName in dialog.FileNames)
            await OpenScriptAsync(fileName);
    }

    private async Task<bool> OpenScriptAsync(string filePath)
    {
        if (!File.Exists(filePath))
        {
            await _scriptWorkspace.RemoveRecentFileAsync(filePath);
            AppDialog.Show(this, $"El archivo ya no existe:{Environment.NewLine}{filePath}",
                "Abrir script", AppDialogButtons.Ok, AppDialogKind.Warning);
            return false;
        }

        var fullPath = Path.GetFullPath(filePath);
        var existing = _viewModel.Documents.OfType<SqlEditorViewModel>()
            .FirstOrDefault(editor => string.Equals(editor.Document.FilePath, fullPath, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            _viewModel.ActiveDocument = existing;
            await _scriptWorkspace.AddRecentFileAsync(fullPath);
            return true;
        }

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
            var document = await bus.SendAsync(new LoadQueryCommand(fullPath));
            if (_viewModel.ActiveDocument is SqlEditorViewModel active)
            {
                document.Connection = active.Document.Connection;
                document.Database = active.Document.Database;
            }
            _viewModel.OpenQueryDocument(document);
            await _scriptWorkspace.AddRecentFileAsync(fullPath);
            return true;
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, $"No se pudo abrir el script.{Environment.NewLine}{ex.Message}",
                "Abrir script", AppDialogButtons.Ok, AppDialogKind.Error);
            return false;
        }
    }

    private async Task<bool> SaveScriptAsync(SqlEditorViewModel editor, bool forceSaveAs)
    {
        var filePath = editor.Document.FilePath;
        if (forceSaveAs || string.IsNullOrWhiteSpace(filePath))
        {
            var dialog = new SaveFileDialog
            {
                Title = forceSaveAs ? "Guardar script como" : "Guardar script",
                FileName = string.IsNullOrWhiteSpace(filePath) ? editor.Title : Path.GetFileName(filePath),
                InitialDirectory = string.IsNullOrWhiteSpace(filePath) ? null : Path.GetDirectoryName(filePath),
                DefaultExt = ".sql",
                AddExtension = true,
                OverwritePrompt = true,
                Filter = "Scripts SQL (*.sql)|*.sql|Archivos de texto (*.txt)|*.txt|Todos los archivos (*.*)|*.*"
            };
            if (dialog.ShowDialog(this) != true)
                return false;
            filePath = dialog.FileName;
        }

        try
        {
            using var scope = _serviceProvider.CreateScope();
            var bus = scope.ServiceProvider.GetRequiredService<ICommandBus>();
            await bus.SendAsync(new SaveQueryCommand(editor.Document, filePath));
            editor.MarkSaved();
            await _scriptWorkspace.AddRecentFileAsync(filePath);
            ScheduleRecoverySnapshot();
            return true;
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, $"No se pudo guardar el script.{Environment.NewLine}{ex.Message}",
                "Guardar script", AppDialogButtons.Ok, AppDialogKind.Error);
            return false;
        }
    }

    private async void OnMainWindowPreviewKeyDown(object sender, KeyEventArgs e)
    {
        var modifiers = Keyboard.Modifiers;
        if (modifiers == ModifierKeys.Control && e.Key == Key.N)
        {
            e.Handled = true;
            _viewModel.NewQueryCommand.Execute(null);
        }
        else if (modifiers == ModifierKeys.Control && e.Key == Key.O)
        {
            e.Handled = true;
            await OpenScriptsWithDialogAsync();
        }
        else if (modifiers == (ModifierKeys.Control | ModifierKeys.Shift) && e.Key == Key.S)
        {
            e.Handled = true;
            if (_viewModel.ActiveDocument is SqlEditorViewModel editor)
                await SaveScriptAsync(editor, forceSaveAs: true);
        }
        else if (modifiers == ModifierKeys.Control && e.Key == Key.S)
        {
            e.Handled = true;
            if (_viewModel.ActiveDocument is SqlEditorViewModel editor)
                await SaveScriptAsync(editor, forceSaveAs: false);
        }
    }

    // Sincronización inversa: AvalonDock → ViewModel. Sin este handler, al hacer clic
    // en una pestaña de consulta distinta, ActiveDocument quedaba apuntando a la
    // pestaña anterior y Execute corría contra el editor equivocado (p. ej. vacío),
    // por lo que la consulta no devolvía datos aunque se viera escrita en pantalla.
    private void OnActiveContentChanged(object? sender, EventArgs e)
    {
        if (DockManager.ActiveContent is LayoutDocument { Content: IDocumentTabViewModel doc }
            && !ReferenceEquals(_viewModel.ActiveDocument, doc))
        {
            _viewModel.ActiveDocument = doc;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(MainViewModel.ActiveDocument) &&
            _viewModel.ActiveDocument is not null &&
            _documentMap.TryGetValue(_viewModel.ActiveDocument, out var layoutDocument))
        {
            layoutDocument.IsActive = true;
        }
    }

    // The dock's own close button (X) detaches the LayoutDocument without telling the
    // ViewModel, so without this, MainViewModel.Documents would keep a "ghost" reference
    // and re-clicking "Properties..." on the same table couldn't tell it was already closed.
    private void OnDocumentClosed(object? sender, DocumentClosedEventArgs e)
    {
        if (e.Document.Content is IDocumentTabViewModel document)
            _viewModel.CloseDocumentCommand.Execute(document);
    }

    private void OnExecuteClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ActiveDocument is not SqlEditorViewModel editorVm)
            return;
        CaptureActiveEditorSelection(editorVm);
        _ = editorVm.ExecuteCommand.ExecuteAsync(null);
    }

    private void OnExplainAnalyzeClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ActiveDocument is not SqlEditorViewModel editorVm)
            return;
        CaptureActiveEditorSelection(editorVm);
        _viewModel.Results.ActiveTabIndex = 2;
        _ = editorVm.ExplainAnalyzeCommand.ExecuteAsync(null);
    }

    private void OnCancelExecutionClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel.ActiveDocument is SqlEditorViewModel editorVm)
            editorVm.CancelExecutionCommand.Execute(null);
        _viewModel.Results.CancelPreparation();
    }

    private void OnValidateSqlClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        if (_viewModel.ActiveDocument is not SqlEditorViewModel editorVm)
            return;

        CaptureActiveEditorSelection(editorVm);
        _ = editorVm.ValidateAgainstServerCommand.ExecuteAsync(null);
    }

    private void OnToggleQueryHistoryClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        if (QueryHistoryAnchorable.IsHidden)
            QueryHistoryAnchorable.Show();
        else
            QueryHistoryAnchorable.IsActive = true;

        _ = _viewModel.QueryHistory.RefreshCommand.ExecuteAsync(null);
    }

    private void CaptureActiveEditorSelection(SqlEditorViewModel editorVm)
    {
        // La selección se obtiene del control visible, no de otra pestaña conservada por AvalonDock.
        if (FindActiveEditorView() is { } editorView)
        {
            editorVm.SelectedSqlText = editorView.SelectedText;
            editorVm.SelectedSqlStartOffset = editorView.SelectedStartOffset;
        }
    }

    // Walks the visual tree of the active LayoutDocument to find the SqlEditorView it contains.
    private SqlEditorView? FindActiveEditorView()
    {
        // El editor visible se halla emparejando su DataContext con el documento activo.
        // Antes se devolvía el primer SqlEditorView del árbol, que con varias pestañas
        // podía ser el equivocado y capturaba la selección de otra consulta.
        if (_viewModel.ActiveDocument is not SqlEditorViewModel activeVm)
            return null;

        return FindVisualChild<SqlEditorView>(DockManager, v => ReferenceEquals(v.DataContext, activeVm));
    }

    private static T? FindVisualChild<T>(DependencyObject parent, Func<T, bool>? predicate = null) where T : DependencyObject
    {
        for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
        {
            var child = VisualTreeHelper.GetChild(parent, i);
            if (child is T match && (predicate is null || predicate(match)))
                return match;
            var found = FindVisualChild(child, predicate);
            if (found is not null)
                return found;
        }
        return null;
    }

    private void OnNewConnectionClick(object sender, RoutedEventArgs e)
    {
        var dialogViewModel = _serviceProvider.GetRequiredService<ConnectionDialogViewModel>();
        var dialog = new ConnectionDialogWindow(dialogViewModel) { Owner = this };
        dialog.ShowDialog();

        if (dialogViewModel.SavedConnection is not null)
            _ = _viewModel.ObjectExplorer.RefreshCommand.ExecuteAsync(null);
    }

    // ToolBar inferior (pill)

    private void OnToggleExplorerClick(object sender, RoutedEventArgs e)
    {
        // AvalonDock: Hide() repliega el explorador (auto-hide), Show() lo restaura.
        if (ObjectExplorerAnchorable.IsHidden)
            ObjectExplorerAnchorable.Show();
        else
            ObjectExplorerAnchorable.Hide();
    }

    private void OnAiAssistantClick(object sender, RoutedEventArgs e)
    {
        if (AiAssistantAnchorable.IsHidden)
        {
            AiAssistantAnchorable.Show();
            AiAssistantAnchorable.IsSelected = true;
            AiAssistantAnchorable.IsActive = true;
            AiAssistantViewControl.FocusPrompt();
        }
        else
            AiAssistantAnchorable.Hide();
    }

    private void OnShowResultsClick(object sender, RoutedEventArgs e)
    {
        if (ResultsAnchorable.IsHidden)
            ResultsAnchorable.Show();

        // Si el panel estaba auto-oculto, seleccionarlo y activarlo despliega su flyout;
        // si ya estaba visible, simplemente recibe el foco sin perder resultados.
        ResultsAnchorable.IsSelected = true;
        ResultsAnchorable.IsActive = true;
    }

    private void OnSendSelectionToAssistantRequested(object sender, RoutedEventArgs e)
    {
        if (e.OriginalSource is not SqlEditorView editorView ||
            editorView.DataContext is not SqlEditorViewModel editorViewModel ||
            string.IsNullOrWhiteSpace(editorView.SelectedText))
            return;

        _viewModel.ActiveDocument = editorViewModel;
        editorViewModel.SelectedSqlText = editorView.SelectedText;
        _sqlAssistant.PrepareSqlSelection(editorView.SelectedText);

        e.Handled = true;
    }

    private void OnSettingsClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        // La configuración visual y de paginación es global y debe abrir desde cualquier
        // documento. Si hay un editor SQL disponible, también habilita sus opciones propias.
        var editorVm = _viewModel.ActiveDocument as SqlEditorViewModel
                       ?? _viewModel.Documents.OfType<SqlEditorViewModel>().LastOrDefault();

        new ExecutionOptionsWindow(new ExecutionOptionsViewModel(
            editorVm,
            _editorSettings,
            _viewModel.IsDarkTheme,
            isDark => _viewModel.IsDarkTheme = isDark,
            _aiSettings,
            _sqlAssistantService,
            _serviceProvider.GetRequiredService<PluginManager>(),
            _serviceProvider.GetRequiredService<ILocalizationService>())) { Owner = this }.ShowDialog();
    }

    private void OnServerStatusClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        var contextDocument = _viewModel.ActiveDocument as IDatabaseContextDocument
            ?? _viewModel.Documents.OfType<IDatabaseContextDocument>().LastOrDefault();
        var connection = contextDocument?.ContextConnection;
        var database = contextDocument?.ContextDatabase;

        var server = _viewModel.ObjectExplorer.Servers
            .Select(node => node.Tag)
            .OfType<DatabaseServer>()
            .FirstOrDefault(item => connection is not null && item.Connection.Id == connection.Id);

        server ??= _viewModel.ObjectExplorer.Servers.Select(node => node.Tag).OfType<DatabaseServer>().FirstOrDefault();
        if (server is null)
        {
            AppDialog.Show(this, "Conéctese primero a un servidor PostgreSQL para consultar su estado.",
                "Estado del servidor", AppDialogButtons.Ok, AppDialogKind.Information);
            return;
        }

        database ??= server.Connection.Database;
        if (string.IsNullOrWhiteSpace(database))
        {
            AppDialog.Show(this, "Seleccione una base de datos antes de abrir el estado del servidor.",
                "Estado del servidor", AppDialogButtons.Ok, AppDialogKind.Information);
            return;
        }

        var existing = _viewModel.Documents.OfType<ServerStatusViewModel>()
            .FirstOrDefault(document => document.Server.Connection.Id == server.Connection.Id &&
                string.Equals(document.Database, database, StringComparison.OrdinalIgnoreCase));
        if (existing is not null)
        {
            _viewModel.ActiveDocument = existing;
            return;
        }

        var factory = _serviceProvider.GetRequiredService<ServerStatusViewModelFactory>();
        _viewModel.OpenDocument(factory(server, database));
    }

    private void OnUserManagerClick(object sender, RoutedEventArgs e)
    {
        CloseNavigationMenu();
        var context = _viewModel.ActiveDocument as IDatabaseContextDocument;
        var server = _viewModel.ObjectExplorer.Servers.Select(node => node.Tag).OfType<DatabaseServer>()
            .FirstOrDefault(item => context?.ContextConnection is { } contextConnection &&
                item.Connection.Id == contextConnection.Id)
            ?? _viewModel.ObjectExplorer.Servers.Select(node => node.Tag).OfType<DatabaseServer>().FirstOrDefault();
        var database = context?.ContextDatabase ?? server?.Connection.Database;
        if (server is null || string.IsNullOrWhiteSpace(database))
        {
            AppDialog.Show(this, "Conéctese a una base PostgreSQL antes de administrar usuarios y roles.", "Usuarios y roles", AppDialogButtons.Ok, AppDialogKind.Information);
            return;
        }
        var existing = _viewModel.Documents.OfType<UserManagerViewModel>().FirstOrDefault(x =>
            x.Server.Connection.Id == server.Connection.Id && string.Equals(x.Database, database, StringComparison.OrdinalIgnoreCase));
        if (existing is not null) { _viewModel.ActiveDocument = existing; return; }
        _viewModel.OpenDocument(_serviceProvider.GetRequiredService<UserManagerViewModelFactory>()(server, database));
    }

    private void OnTablePropertiesRequested(object? sender, TreeNodeViewModel node) =>
        OpenUnifiedTableEditor(node, focusData: false);

    private void OnEditDataRequested(object? sender, TreeNodeViewModel node) =>
        OpenUnifiedTableEditor(node, focusData: true);

    private void OnDiagramRequested(object? sender, TreeNodeViewModel node)
    {
        DatabaseServer server;
        string database;
        string? schema;
        string? table;
        ERDiagramScope scope;

        switch (node.Tag)
        {
            case DatabaseNodeContext context:
                server = context.Server;
                database = context.Database;
                schema = null;
                table = null;
                scope = ERDiagramScope.Database;
                break;
            case SchemaNodeContext context:
                server = context.Server;
                database = context.Database;
                schema = context.Schema;
                table = null;
                scope = ERDiagramScope.Schema;
                break;
            case TableNodeContext context:
                server = context.Server;
                database = context.Database;
                schema = context.Table.Schema;
                table = context.Table.Name;
                scope = ERDiagramScope.Table;
                break;
            default:
                return;
        }

        var existing = _viewModel.Documents.OfType<DatabaseDiagramViewModel>()
            .FirstOrDefault(document => document.IsSameScope(
                server.Connection.Id, database, scope, schema, table));
        if (existing is not null)
        {
            _viewModel.ActiveDocument = existing;
            return;
        }

        var factory = _serviceProvider.GetRequiredService<DatabaseDiagramViewModelFactory>();
        var diagram = factory(server, database, scope, schema, table);
        diagram.TableNavigationRequested += (_, target) =>
            OpenUnifiedTableEditor(server, database, target.Schema, target.Table, focusData: false);
        _viewModel.OpenDocument(diagram);
    }

    // Abre (o reutiliza) el editor de tabla UNIFICADO para la tabla del nodo.
    // "Propiedades" entra por la pestaña Columns; "Abrir datos" deja activa la pestaña Data.
    // Antes "Abrir datos" abría un DataEditorViewModel como documento aparte; ahora ambos
    // confluyen en el mismo documento (un solo editor por tabla, como pide Mejora.txt).
    private void OpenUnifiedTableEditor(TreeNodeViewModel node, bool focusData)
    {
        if (node.Tag is not TableNodeContext context)
            return;

        OpenUnifiedTableEditor(context.Server, context.Database, context.Table.Schema, context.Table.Name, focusData);
    }

    private void OpenUnifiedTableEditor(
        DatabaseServer server, string database, string schema, string tableName, bool focusData)
    {

        var existing = _viewModel.Documents.OfType<TableEditorViewModel>()
            .FirstOrDefault(d => d.IsSameTable(database, schema, tableName));

        if (existing is not null)
        {
            if (focusData) existing.ActivateDataTab();
            _viewModel.ActiveDocument = existing;
            return;
        }

        var factory = _serviceProvider.GetRequiredService<TableEditorViewModelFactory>();
        var editor = factory(server, database, schema, tableName);
        editor.RelatedTableNavigationRequested += (_, target) =>
            OpenUnifiedTableEditor(server, database, target.Schema, target.Table, focusData: false);
        if (focusData) editor.ActivateDataTab();
        _viewModel.OpenDocument(editor);
    }

    private void OnNewTableRequested(object? sender, (DatabaseServer Server, string Database, string Schema) request)
    {
        var nameDialog = new TextInputDialogViewModel("Nueva tabla", "Nombre de la tabla");
        new TextInputDialogWindow(nameDialog) { Owner = this }.ShowDialog();
        if (nameDialog.Result != TextInputDialogResult.Saved) return;

        var factory = _serviceProvider.GetRequiredService<TableEditorViewModelFactory>();
        var editor = factory(request.Server, request.Database, request.Schema, null);
        editor.RelatedTableNavigationRequested += (_, target) =>
            OpenUnifiedTableEditor(request.Server, request.Database, target.Schema, target.Table, focusData: false);
        editor.TableName = nameDialog.Value;
        // Creación inmediata: al añadir la primera columna se crea la tabla en la BD y se
        // dispara TableCreated; refrescamos la carpeta "Tables" para que aparezca al instante.
        editor.TableCreated += (_, _) =>
            _ = _viewModel.ObjectExplorer.RefreshTablesAsync(editor.Database, editor.Schema);
        _viewModel.OpenDocument(editor);
    }

    private void OnDocumentsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.NewItems is not null)
            foreach (IDocumentTabViewModel document in e.NewItems)
                AddDocument(document);

        if (e.OldItems is not null)
            foreach (IDocumentTabViewModel document in e.OldItems)
                RemoveDocument(document);

        ScheduleRecoverySnapshot();
    }

    private void AddDocument(IDocumentTabViewModel document)
    {
        var layoutDocument = new LayoutDocument
        {
            Title = document.Title,
            Content = document
        };

        document.PropertyChanged += (_, args) =>
        {
            if (args.PropertyName == nameof(IDocumentTabViewModel.Title))
                layoutDocument.Title = document.Title;
        };
        document.PropertyChanged += OnDocumentPropertyChanged;
        layoutDocument.Closing += OnLayoutDocumentClosing;

        _documentMap[document] = layoutDocument;
        DocumentPane.Children.Add(layoutDocument);
        layoutDocument.IsActive = true;
    }

    private void RemoveDocument(IDocumentTabViewModel document)
    {
        document.PropertyChanged -= OnDocumentPropertyChanged;
        if (_documentMap.Remove(document, out var layoutDocument))
        {
            layoutDocument.Closing -= OnLayoutDocumentClosing;
            DocumentPane.Children.Remove(layoutDocument);
        }
    }

    private void OnDocumentPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (sender is SqlEditorViewModel &&
            e.PropertyName is nameof(SqlEditorViewModel.SqlText) or nameof(SqlEditorViewModel.IsDirty))
            ScheduleRecoverySnapshot();
    }

    private void ScheduleRecoverySnapshot()
    {
        if (_windowCloseApproved)
            return;
        _recoveryTimer.Stop();
        _recoveryTimer.Start();
    }

    private async void OnRecoveryTimerTick(object? sender, EventArgs e)
    {
        _recoveryTimer.Stop();
        await PersistRecoverySnapshotAsync();
    }

    private async Task PersistRecoverySnapshotAsync()
    {
        if (_isSavingRecovery || _windowCloseApproved)
            return;

        _isSavingRecovery = true;
        try
        {
            var savedAt = DateTime.UtcNow;
            var entries = _viewModel.Documents.OfType<SqlEditorViewModel>()
                .Where(editor => editor.IsDirty)
                .Select(editor => new SqlScriptRecoveryEntry(
                    editor.Title,
                    editor.SqlText,
                    editor.Document.FilePath,
                    savedAt))
                .ToArray();
            await _scriptWorkspace.SaveRecoveryAsync(entries);
        }
        catch (Exception)
        {
            // La recuperación es auxiliar: un error de disco no debe interrumpir la edición.
        }
        finally
        {
            _isSavingRecovery = false;
        }
    }

    private async void OnMainWindowLoaded(object sender, RoutedEventArgs e)
    {
        Loaded -= OnMainWindowLoaded;
        IReadOnlyList<SqlScriptRecoveryEntry> entries;
        try
        {
            entries = await _scriptWorkspace.GetRecoveryAsync();
        }
        catch (Exception)
        {
            return;
        }

        if (entries.Count == 0)
            return;

        var latest = entries.Max(entry => entry.SavedAtUtc).ToLocalTime();
        var answer = AppDialog.Show(this,
            $"DBPilot encontró {entries.Count} borrador(es) de una sesión que no terminó normalmente.{Environment.NewLine}" +
            $"Última recuperación: {latest:g}{Environment.NewLine}{Environment.NewLine}¿Desea restaurarlos?",
            "Recuperar scripts", AppDialogButtons.YesNo, AppDialogKind.Question);

        if (answer != AppDialogResult.Yes)
        {
            await _scriptWorkspace.ClearRecoveryAsync();
            return;
        }

        var initial = _viewModel.Documents.OfType<SqlEditorViewModel>().FirstOrDefault(editor =>
            !editor.IsDirty && string.IsNullOrWhiteSpace(editor.SqlText) && string.IsNullOrWhiteSpace(editor.Document.FilePath));
        if (initial is not null)
            _viewModel.CloseDocumentCommand.Execute(initial);

        foreach (var entry in entries)
        {
            _viewModel.OpenQueryDocument(new QueryDocument
            {
                Title = string.IsNullOrWhiteSpace(entry.Title) ? "Recuperado.sql" : entry.Title,
                SqlText = entry.SqlText,
                FilePath = entry.FilePath,
                IsDirty = true,
                ModifiedDate = entry.SavedAtUtc
            });
        }
        ScheduleRecoverySnapshot();
    }

    private async void OnLayoutDocumentClosing(object? sender, CancelEventArgs e)
    {
        if (sender is not LayoutDocument { Content: IDocumentTabViewModel document } layoutDocument)
            return;

        if (_approvedDocumentClosures.Remove(document))
            return;
        if (document is not SqlEditorViewModel { IsDirty: true } editor)
            return;

        e.Cancel = true;
        if (!_documentClosePrompts.Add(document))
            return;

        try
        {
            if (!await ConfirmCloseScriptAsync(editor))
                return;

            _approvedDocumentClosures.Add(document);
            // El cierre original ya se canceló para poder esperar el guardado. Al quitar el
            // documento del ViewModel se reutiliza el flujo normal que sincroniza AvalonDock.
            _viewModel.CloseDocumentCommand.Execute(document);
        }
        finally
        {
            _documentClosePrompts.Remove(document);
        }
    }

    private async Task<bool> ConfirmCloseScriptAsync(SqlEditorViewModel editor)
    {
        var answer = AppDialog.Show(this,
            $"El script «{editor.Title}» tiene cambios sin guardar.{Environment.NewLine}{Environment.NewLine}¿Desea guardarlos antes de cerrar?",
            "Cambios sin guardar", AppDialogButtons.YesNoCancel, AppDialogKind.Warning);
        return answer switch
        {
            AppDialogResult.Yes => await SaveScriptAsync(editor, forceSaveAs: false),
            AppDialogResult.No => true,
            _ => false
        };
    }

    private async void OnMainWindowClosing(object? sender, CancelEventArgs e)
    {
        if (_windowCloseApproved)
            return;

        e.Cancel = true;
        if (_windowCloseReviewRunning)
            return;

        _windowCloseReviewRunning = true;
        try
        {
            foreach (var editor in _viewModel.Documents.OfType<SqlEditorViewModel>().Where(item => item.IsDirty).ToArray())
            {
                if (!await ConfirmCloseScriptAsync(editor))
                    return;
            }

            _recoveryTimer.Stop();
            await _scriptWorkspace.ClearRecoveryAsync();
            foreach (var document in _viewModel.Documents)
                _approvedDocumentClosures.Add(document);
            _windowCloseApproved = true;
            // Nunca vuelva a invocar Close() dentro del propio evento Closing. Si la limpieza
            // no necesitó E/S, los await anteriores pueden completarse de forma síncrona y WPF
            // todavía considera que la primera operación de cierre está en curso. Diferir la
            // segunda llamada permite que el cierre cancelado termine antes de confirmarlo.
            _ = Dispatcher.BeginInvoke(new Action(Close), DispatcherPriority.Background);
        }
        catch (Exception ex)
        {
            AppDialog.Show(this, $"No se pudo completar el cierre seguro.{Environment.NewLine}{ex.Message}",
                "Cerrar DBPilot", AppDialogButtons.Ok, AppDialogKind.Error);
        }
        finally
        {
            _windowCloseReviewRunning = false;
        }
    }
}
