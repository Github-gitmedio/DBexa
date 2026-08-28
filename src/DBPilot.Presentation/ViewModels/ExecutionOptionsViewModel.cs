using System.ComponentModel;
using System.Collections.ObjectModel;
using System.IO;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Application.AI;
using DBPilot.Plugins;
using DBPilot.Presentation.Services;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Edits execution and transaction behavior for one SQL editor. Changes are staged until the
/// user presses Aplicar, so Cancelar never changes the running editor's behavior.
/// </summary>
public partial class ExecutionOptionsViewModel : ObservableObject
{
    private readonly SqlEditorViewModel? _editor;
    private readonly EditorSettingsService _editorSettings;
    private readonly Action<bool>? _applyTheme;
    private readonly IAiAssistantSettingsService? _aiSettings;
    private readonly ISqlAssistantService? _sqlAssistantService;
    private readonly PluginManager? _pluginManager;
    private readonly ILocalizationService? _localization;

    public ExecutionOptionsViewModel(
        SqlEditorViewModel? editor,
        EditorSettingsService? editorSettings = null,
        bool isDarkTheme = true,
        Action<bool>? applyTheme = null,
        IAiAssistantSettingsService? aiSettings = null,
        ISqlAssistantService? sqlAssistantService = null,
        PluginManager? pluginManager = null,
        ILocalizationService? localization = null)
    {
        _editor = editor;
        _editorSettings = editorSettings ?? new EditorSettingsService();
        _applyTheme = applyTheme;
        _aiSettings = aiSettings;
        _sqlAssistantService = sqlAssistantService;
        _pluginManager = pluginManager;
        _localization = localization;
        IsDarkTheme = isDarkTheme;
        if (editor is not null)
        {
            PreferSelectedText = editor.PreferSelectedText;
            IncludeBuffersInExplain = editor.IncludeBuffersInExplain;
            IncludeVerboseInExplain = editor.IncludeVerboseInExplain;
            StartTransactionForExecution = editor.StartTransactionForExecution;
            CommitTransactionOnSuccess = editor.CommitTransactionOnSuccess;
            RollbackTransactionOnError = editor.RollbackTransactionOnError;
            ReadOnlyTransaction = editor.ReadOnlyTransaction;
            TransactionIsolationLevel = editor.TransactionIsolationLevel;
            StatementTimeoutSeconds = editor.StatementTimeoutSeconds;
            MaxResultRows = editor.MaxResultRows;
            editor.PropertyChanged += OnEditorPropertyChanged;
        }

        var preferences = _editorSettings.Current;
        UiLanguage = preferences.UiLanguage;
        DataPageSize = preferences.DataPageSize;
        if (editor is null)
            MaxResultRows = preferences.ResultPageSize;
        EditorFontFamilyName = preferences.FontFamily;
        EditorFontSize = preferences.FontSize;
        EditorLineSpacing = preferences.LineSpacing;
        EditorTabSize = preferences.TabSize;
        ConvertTabsToSpaces = preferences.ConvertTabsToSpaces;
        ShowLineNumbers = preferences.ShowLineNumbers;
        HighlightCurrentLine = preferences.HighlightCurrentLine;
        ShowIndentationGuides = preferences.ShowIndentationGuides;
        WordWrap = preferences.WordWrap;
        ShowWhitespace = preferences.ShowWhitespace;
        ShowEndOfLine = preferences.ShowEndOfLine;
        AllowScrollBelowDocument = preferences.AllowScrollBelowDocument;
        EditorCodeLeftPadding = preferences.CodeLeftPadding;
        EditorVerticalPadding = preferences.VerticalPadding;
        EditorRightPadding = preferences.RightPadding;
        EditorBottomPadding = preferences.BottomPadding;
        BookmarkGutterWidth = preferences.BookmarkGutterWidth;
        LineNumberRightPadding = preferences.LineNumberRightPadding;
        ShowToolbarNewConnection = preferences.ShowToolbarNewConnection;
        ShowToolbarNewQuery = preferences.ShowToolbarNewQuery;
        ShowToolbarOpen = preferences.ShowToolbarOpen;
        ShowToolbarSave = preferences.ShowToolbarSave;
        ShowToolbarExecute = preferences.ShowToolbarExecute;
        ShowToolbarExplain = preferences.ShowToolbarExplain;
        ShowToolbarValidate = preferences.ShowToolbarValidate;
        ShowToolbarStop = preferences.ShowToolbarStop;
        ShowToolbarHistory = preferences.ShowToolbarHistory;
        ShowToolbarServerStatus = preferences.ShowToolbarServerStatus;
        ShowToolbarUserManager = preferences.ShowToolbarUserManager;
        ShowToolbarRefreshExplorer = preferences.ShowToolbarRefreshExplorer;

        if (aiSettings is not null)
        {
            var ai = aiSettings.Current;
            AiProvider = ai.Provider;
            AiEndpoint = ai.Endpoint;
            AiModel = ai.Model;
            AiApiKey = ai.ApiKey;
            AiTemperature = ai.Temperature;
            AiMaxOutputTokens = ai.MaxOutputTokens;
            AiTimeoutSeconds = ai.TimeoutSeconds;
            AiSendActiveSql = ai.SendActiveSql;
            AiAnonymizeSqlLiterals = ai.AnonymizeSqlLiterals;
            AiUseDatabaseContext = ai.UseDatabaseContext;
            AiEnableDbaAgent = ai.EnableDbaAgent;
            AiAllowReadOnlyTools = ai.AllowReadOnlyTools;
            AiAllowRemoteResultSharing = ai.AllowRemoteResultSharing;
            AiPersistAgentHistory = ai.PersistAgentHistory;
            AiAgentStatementTimeoutSeconds = ai.AgentStatementTimeoutSeconds;
            AiAgentMaxRows = ai.AgentMaxRows;
            AiAgentMaxSteps = ai.AgentMaxSteps;
            AiAgentPlanTimeoutSeconds = ai.AgentPlanTimeoutSeconds;
            AiAgentMaxRetries = ai.AgentMaxRetries;
            AiAgentActionExpiryMinutes = ai.AgentActionExpiryMinutes;
            AiEnableSemanticMemory = ai.EnableSemanticMemory;
        }

        RefreshPlugins();
    }

    public IReadOnlyList<string> TransactionIsolationLevels => _editor?.TransactionIsolationLevels ??
        ["READ COMMITTED", "REPEATABLE READ", "SERIALIZABLE"];
    public IReadOnlyList<int> PageSizeChoices { get; } = [25, 50, 100, 500, 1000];
    public IReadOnlyList<string> FontFamilies { get; } =
    [
        "JetBrains Mono", "Cascadia Mono", "Cascadia Code", "Consolas",
        "Courier New", "Lucida Console"
    ];
    public IReadOnlyList<UiLanguageOption> Languages => _localization?.Languages ??
        [new("es", "Español / Spanish"), new("en", "Inglés / English")];

    public bool IsTransactionActive => _editor?.IsTransactionActive ?? false;
    public bool HasSqlEditor => _editor is not null;
    public IReadOnlyList<AiProviderOption> AiProviders { get; } =
    [
        new(AiProviderKind.Local, "Asistente SQL local", "RobotOutline"),
        new(AiProviderKind.OpenAiCompatible, "OpenAI compatible", "CloudOutline")
    ];
    public bool IsRemoteAiProvider => AiProvider == AiProviderKind.OpenAiCompatible;
    public ObservableCollection<PluginItemViewModel> Plugins { get; } = [];
    public string PluginsDirectory => _pluginManager?.PluginsDirectory ??
        Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
            ProductBrand.AppDataDirectoryName, "Plugins");
    public bool HasPlugins => Plugins.Count > 0;

    [ObservableProperty] private bool _preferSelectedText;
    [ObservableProperty] private bool _includeBuffersInExplain;
    [ObservableProperty] private bool _includeVerboseInExplain;
    [ObservableProperty] private bool _startTransactionForExecution;
    [ObservableProperty] private bool _commitTransactionOnSuccess;
    [ObservableProperty] private bool _rollbackTransactionOnError;
    [ObservableProperty] private bool _readOnlyTransaction;
    [ObservableProperty] private string _transactionIsolationLevel = "READ COMMITTED";
    [ObservableProperty] private int _statementTimeoutSeconds;
    [ObservableProperty] private int _maxResultRows = 1000;
    [ObservableProperty] private int _dataPageSize = 50;
    [ObservableProperty] private string _uiLanguage = "es";
    [ObservableProperty] private string _editorFontFamilyName = "JetBrains Mono";
    [ObservableProperty] private double _editorFontSize = 12;
    [ObservableProperty] private double _editorLineSpacing = 1.5;
    [ObservableProperty] private int _editorTabSize = 4;
    [ObservableProperty] private bool _convertTabsToSpaces = true;
    [ObservableProperty] private bool _showLineNumbers = true;
    [ObservableProperty] private bool _highlightCurrentLine = true;
    [ObservableProperty] private bool _showIndentationGuides = true;
    [ObservableProperty] private bool _wordWrap;
    [ObservableProperty] private bool _showWhitespace;
    [ObservableProperty] private bool _showEndOfLine;
    [ObservableProperty] private bool _allowScrollBelowDocument;
    [ObservableProperty] private double _editorCodeLeftPadding = 8;
    [ObservableProperty] private double _editorVerticalPadding = 4;
    [ObservableProperty] private double _editorRightPadding = 8;
    [ObservableProperty] private double _editorBottomPadding = 4;
    [ObservableProperty] private double _bookmarkGutterWidth = 14;
    [ObservableProperty] private double _lineNumberRightPadding = 4;
    [ObservableProperty] private bool _showToolbarNewConnection = true;
    [ObservableProperty] private bool _showToolbarNewQuery = true;
    [ObservableProperty] private bool _showToolbarOpen = true;
    [ObservableProperty] private bool _showToolbarSave = true;
    [ObservableProperty] private bool _showToolbarExecute = true;
    [ObservableProperty] private bool _showToolbarExplain = true;
    [ObservableProperty] private bool _showToolbarValidate = true;
    [ObservableProperty] private bool _showToolbarStop = true;
    [ObservableProperty] private bool _showToolbarHistory = true;
    [ObservableProperty] private bool _showToolbarServerStatus = true;
    [ObservableProperty] private bool _showToolbarUserManager = true;
    [ObservableProperty] private bool _showToolbarRefreshExplorer = true;
    [ObservableProperty] private bool _isDarkTheme = true;
    [ObservableProperty] private string _validationMessage = string.Empty;
    [ObservableProperty] private AiProviderKind _aiProvider;
    [ObservableProperty] private string _aiEndpoint = "http://localhost:11434/v1";
    [ObservableProperty] private string _aiModel = "qwen2.5-coder:3b";
    [ObservableProperty] private string _aiApiKey = string.Empty;
    [ObservableProperty] private double _aiTemperature = 0.15;
    [ObservableProperty] private int _aiMaxOutputTokens = 768;
    [ObservableProperty] private int _aiTimeoutSeconds = 120;
    [ObservableProperty] private bool _aiSendActiveSql = true;
    [ObservableProperty] private bool _aiAnonymizeSqlLiterals = true;
    [ObservableProperty] private bool _aiUseDatabaseContext = true;
    [ObservableProperty] private bool _aiEnableDbaAgent = true;
    [ObservableProperty] private bool _aiAllowReadOnlyTools = true;
    [ObservableProperty] private bool _aiAllowRemoteResultSharing;
    [ObservableProperty] private bool _aiPersistAgentHistory = true;
    [ObservableProperty] private int _aiAgentStatementTimeoutSeconds = 15;
    [ObservableProperty] private int _aiAgentMaxRows = 200;
    [ObservableProperty] private int _aiAgentMaxSteps = 8;
    [ObservableProperty] private int _aiAgentPlanTimeoutSeconds = 45;
    [ObservableProperty] private int _aiAgentMaxRetries = 1;
    [ObservableProperty] private int _aiAgentActionExpiryMinutes = 20;
    [ObservableProperty] private bool _aiEnableSemanticMemory = true;
    [ObservableProperty] private bool _isTestingAi;
    [ObservableProperty] private string _aiTestMessage = string.Empty;
    [ObservableProperty] private PluginItemViewModel? _selectedPlugin;

    partial void OnAiProviderChanged(AiProviderKind value) => OnPropertyChanged(nameof(IsRemoteAiProvider));

    public event EventHandler? RequestClose;

    [RelayCommand]
    private async Task ApplyAsync()
    {
        if (!ValidateOptions())
            return;

        if (_editor is not null)
        {
            _editor.PreferSelectedText = PreferSelectedText;
            _editor.IncludeBuffersInExplain = IncludeBuffersInExplain;
            _editor.IncludeVerboseInExplain = IncludeVerboseInExplain;
            _editor.StartTransactionForExecution = StartTransactionForExecution;
            _editor.CommitTransactionOnSuccess = CommitTransactionOnSuccess;
            _editor.RollbackTransactionOnError = RollbackTransactionOnError;
            _editor.ReadOnlyTransaction = ReadOnlyTransaction;
            _editor.TransactionIsolationLevel = TransactionIsolationLevel;
            _editor.StatementTimeoutSeconds = StatementTimeoutSeconds;
            _editor.MaxResultRows = MaxResultRows;
        }

        try
        {
            await _editorSettings.ApplyAsync(new EditorPreferences
            {
                UiLanguage = UiLanguage,
                DataPageSize = DataPageSize,
                ResultPageSize = MaxResultRows,
                FontFamily = EditorFontFamilyName,
                FontSize = EditorFontSize,
                LineSpacing = EditorLineSpacing,
                TabSize = EditorTabSize,
                ConvertTabsToSpaces = ConvertTabsToSpaces,
                ShowLineNumbers = ShowLineNumbers,
                HighlightCurrentLine = HighlightCurrentLine,
                ShowIndentationGuides = ShowIndentationGuides,
                WordWrap = WordWrap,
                ShowWhitespace = ShowWhitespace,
                ShowEndOfLine = ShowEndOfLine,
                AllowScrollBelowDocument = AllowScrollBelowDocument,
                CodeLeftPadding = EditorCodeLeftPadding,
                VerticalPadding = EditorVerticalPadding,
                RightPadding = EditorRightPadding,
                BottomPadding = EditorBottomPadding,
                BookmarkGutterWidth = BookmarkGutterWidth,
                LineNumberRightPadding = LineNumberRightPadding,
                ShowToolbarNewConnection = ShowToolbarNewConnection,
                ShowToolbarNewQuery = ShowToolbarNewQuery,
                ShowToolbarOpen = ShowToolbarOpen,
                ShowToolbarSave = ShowToolbarSave,
                ShowToolbarExecute = ShowToolbarExecute,
                ShowToolbarExplain = ShowToolbarExplain,
                ShowToolbarValidate = ShowToolbarValidate,
                ShowToolbarStop = ShowToolbarStop,
                ShowToolbarHistory = ShowToolbarHistory,
                ShowToolbarServerStatus = ShowToolbarServerStatus,
                ShowToolbarUserManager = ShowToolbarUserManager,
                ShowToolbarRefreshExplorer = ShowToolbarRefreshExplorer
            });
            if (_aiSettings is not null)
                await _aiSettings.SaveAsync(CreateAiSettings());
            _applyTheme?.Invoke(IsDarkTheme);
            _localization?.SetLanguage(UiLanguage);
            CloseRequested();
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or ArgumentException)
        {
            ValidationMessage = $"No se pudo guardar la configuración: {exception.Message}";
        }
    }

    [RelayCommand(CanExecute = nameof(CanTestAiConnection))]
    private async Task TestAiConnectionAsync()
    {
        if (_sqlAssistantService is null)
            return;

        IsTestingAi = true;
        AiTestMessage = "Comprobando proveedor…";
        TestAiConnectionCommand.NotifyCanExecuteChanged();
        try
        {
            var result = await _sqlAssistantService.TestConnectionAsync(CreateAiSettings());
            AiTestMessage = result.Message;
        }
        finally
        {
            IsTestingAi = false;
            TestAiConnectionCommand.NotifyCanExecuteChanged();
        }
    }

    private bool CanTestAiConnection() => !IsTestingAi && _sqlAssistantService is not null;

    [RelayCommand]
    private void ResetToolbar()
    {
        ShowToolbarNewConnection = true;
        ShowToolbarNewQuery = true;
        ShowToolbarOpen = true;
        ShowToolbarSave = true;
        ShowToolbarExecute = true;
        ShowToolbarExplain = true;
        ShowToolbarValidate = true;
        ShowToolbarStop = true;
        ShowToolbarHistory = true;
        ShowToolbarServerStatus = true;
        ShowToolbarUserManager = true;
        ShowToolbarRefreshExplorer = true;
    }

    [RelayCommand]
    private void RefreshPlugins()
    {
        Plugins.Clear();
        if (_pluginManager is null)
        {
            OnPropertyChanged(nameof(HasPlugins));
            return;
        }

        foreach (var plugin in _pluginManager.Plugins)
            Plugins.Add(new PluginItemViewModel(plugin));
        OnPropertyChanged(nameof(HasPlugins));
        OnPropertyChanged(nameof(PluginsDirectory));
    }

    [RelayCommand]
    private async Task TogglePluginAsync(PluginItemViewModel? plugin)
    {
        if (_pluginManager is null || plugin is null)
            return;

        var result = await _pluginManager.SetEnabledAsync(plugin.Id, !plugin.IsEnabled);
        RefreshPlugins();
        ValidationMessage = result.Message;
    }

    [RelayCommand]
    private async Task InstallPluginAsync()
    {
        if (_pluginManager is null) return;
        var dialog = new Microsoft.Win32.OpenFileDialog
        {
            Title = "Seleccionar complemento de DBexa",
            Filter = "DLL de complemento (*.dll)|*.dll|Manifiesto heredado (plugin.json)|plugin.json|Todos los archivos (*.*)|*.*",
            CheckFileExists = true,
            Multiselect = false
        };
        if (dialog.ShowDialog() != true) return;

        var result = await _pluginManager.InstallAsync(dialog.FileName);
        RefreshPlugins();
        ValidationMessage = result.Message;
    }

    [RelayCommand]
    private async Task UninstallPluginAsync(PluginItemViewModel? plugin)
    {
        if (_pluginManager is null || plugin is null) return;
        var confirmation = AppDialog.Show(
            $"Se eliminará «{plugin.Name}» y se retirarán sus comandos, paneles y exportadores. ¿Desea continuar?",
            "Desinstalar complemento", AppDialogButtons.YesNo, AppDialogKind.Warning);
        if (confirmation != AppDialogResult.Yes) return;

        var result = await _pluginManager.UninstallAsync(plugin.Id);
        RefreshPlugins();
        ValidationMessage = result.Message;
    }

    [RelayCommand]
    private void OpenPluginsFolder()
    {
        Directory.CreateDirectory(PluginsDirectory);
        try
        {
            System.Diagnostics.Process.Start(new System.Diagnostics.ProcessStartInfo
            {
                FileName = PluginsDirectory,
                UseShellExecute = true
            });
        }
        catch (Exception exception)
        {
            ValidationMessage = $"No se pudo abrir la carpeta de complementos: {exception.Message}";
        }
    }

    private AiAssistantSettings CreateAiSettings() => new()
    {
        Provider = AiProvider,
        Endpoint = AiEndpoint,
        Model = AiModel,
        ApiKey = AiApiKey,
        Temperature = AiTemperature,
        MaxOutputTokens = AiMaxOutputTokens,
        TimeoutSeconds = AiTimeoutSeconds,
        SendActiveSql = AiSendActiveSql,
        AnonymizeSqlLiterals = AiAnonymizeSqlLiterals,
        UseDatabaseContext = AiUseDatabaseContext,
        EnableDbaAgent = AiEnableDbaAgent,
        AllowReadOnlyTools = AiAllowReadOnlyTools,
        AllowRemoteResultSharing = AiAllowRemoteResultSharing,
        PersistAgentHistory = AiPersistAgentHistory,
        AgentStatementTimeoutSeconds = AiAgentStatementTimeoutSeconds,
        AgentMaxRows = AiAgentMaxRows,
        AgentMaxSteps = AiAgentMaxSteps,
        AgentPlanTimeoutSeconds = AiAgentPlanTimeoutSeconds,
        AgentMaxRetries = AiAgentMaxRetries,
        AgentActionExpiryMinutes = AiAgentActionExpiryMinutes,
        EnableSemanticMemory = AiEnableSemanticMemory
    };

    [RelayCommand]
    private void Cancel() => CloseRequested();

    [RelayCommand(CanExecute = nameof(CanBegin))]
    private async Task BeginAsync()
    {
        if (!ValidateOptions())
            return;
        if (_editor is null)
            return;
        ApplyPendingOptions();
        await _editor.BeginTransactionCommand.ExecuteAsync(null);
        OnPropertyChanged(nameof(IsTransactionActive));
        BeginCommand.NotifyCanExecuteChanged();
        CommitCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCommit))]
    private async Task CommitAsync()
    {
        if (_editor is null) return;
        await _editor.CommitTransactionCommand.ExecuteAsync(null);
        OnPropertyChanged(nameof(IsTransactionActive));
        BeginCommand.NotifyCanExecuteChanged();
        CommitCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }

    [RelayCommand(CanExecute = nameof(CanCommit))]
    private async Task RollbackAsync()
    {
        if (_editor is null) return;
        await _editor.RollbackTransactionCommand.ExecuteAsync(null);
        OnPropertyChanged(nameof(IsTransactionActive));
        BeginCommand.NotifyCanExecuteChanged();
        CommitCommand.NotifyCanExecuteChanged();
        RollbackCommand.NotifyCanExecuteChanged();
    }

    private bool CanBegin() => _editor is { IsExecuting: false, IsTransactionActive: false } && _editor.Document.Connection is not null;
    private bool CanCommit() => _editor is { IsExecuting: false, IsTransactionActive: true } && _editor.Document.Connection is not null;

    private void ApplyPendingOptions()
    {
        if (_editor is null) return;
        _editor.ReadOnlyTransaction = ReadOnlyTransaction;
        _editor.TransactionIsolationLevel = TransactionIsolationLevel;
        _editor.StatementTimeoutSeconds = StatementTimeoutSeconds;
        _editor.MaxResultRows = MaxResultRows;
    }

    private bool ValidateOptions()
    {
        if (StatementTimeoutSeconds is not (>= 0 and <= 86400))
        {
            ValidationMessage = "El límite de tiempo debe estar entre 0 y 86.400 segundos.";
            return false;
        }

        if (MaxResultRows is not (>= 0 and <= 1_000_000))
        {
            ValidationMessage = "El máximo de filas debe estar entre 0 y 1.000.000.";
            return false;
        }

        if (DataPageSize is not (>= 1 and <= 10_000))
        {
            ValidationMessage = "Los registros por página de Data deben estar entre 1 y 10.000.";
            return false;
        }

        if (string.IsNullOrWhiteSpace(EditorFontFamilyName))
        {
            ValidationMessage = "Seleccione o escriba una familia de fuente válida.";
            return false;
        }

        if (EditorFontSize is not (>= 8 and <= 32))
        {
            ValidationMessage = "El tamaño de fuente debe estar entre 8 y 32 puntos.";
            return false;
        }

        if (EditorLineSpacing is not (>= 1 and <= 3))
        {
            ValidationMessage = "El interlineado debe estar entre 1 y 3.";
            return false;
        }

        if (EditorTabSize is not (>= 1 and <= 8))
        {
            ValidationMessage = "El tamaño de tabulación debe estar entre 1 y 8 espacios.";
            return false;
        }

        if (EditorCodeLeftPadding is not (>= 0 and <= 48) ||
            EditorRightPadding is not (>= 0 and <= 48) ||
            EditorVerticalPadding is not (>= 0 and <= 24) ||
            EditorBottomPadding is not (>= 0 and <= 24))
        {
            ValidationMessage = "Los márgenes deben estar dentro de los rangos permitidos.";
            return false;
        }

        if (BookmarkGutterWidth is not (>= 8 and <= 24) ||
            LineNumberRightPadding is not (>= 1 and <= 12))
        {
            ValidationMessage = "Los anchos de la barra lateral deben estar dentro de los rangos permitidos.";
            return false;
        }

        try
        {
            AiAssistantSettingsValidator.Validate(CreateAiSettings());
        }
        catch (ArgumentException exception)
        {
            ValidationMessage = exception.Message;
            return false;
        }

        ValidationMessage = string.Empty;
        return true;
    }

    private void OnEditorPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName is nameof(SqlEditorViewModel.IsTransactionActive) or nameof(SqlEditorViewModel.IsExecuting))
        {
            OnPropertyChanged(nameof(IsTransactionActive));
            BeginCommand.NotifyCanExecuteChanged();
            CommitCommand.NotifyCanExecuteChanged();
            RollbackCommand.NotifyCanExecuteChanged();
        }
    }

    private void CloseRequested()
    {
        if (_editor is not null)
            _editor.PropertyChanged -= OnEditorPropertyChanged;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }
}

public sealed record AiProviderOption(AiProviderKind Value, string DisplayName, string IconKind);

public sealed class PluginItemViewModel(PluginInfo plugin)
{
    public string Id => plugin.Manifest.Id;
    public string Name => plugin.Manifest.Name;
    public string Version => plugin.Manifest.Version;
    public string Author => string.IsNullOrWhiteSpace(plugin.Manifest.Author) ? "No especificado" : plugin.Manifest.Author;
    public bool IsEnabled => plugin.IsEnabled;
    public string Status => plugin.Status switch
    {
        PluginLoadStatus.Loaded => "Cargado",
        PluginLoadStatus.Disabled => "Deshabilitado",
        PluginLoadStatus.Warning => "Cargado con advertencia",
        PluginLoadStatus.Available => "Disponible",
        PluginLoadStatus.Blocked => "Bloqueado",
        PluginLoadStatus.Failed => "Error",
        _ => "Disponible"
    };
    public string Details => string.IsNullOrWhiteSpace(plugin.Message) ? "Sin incidencias." : plugin.Message;
    public string Permissions => plugin.Manifest.Permissions.Count == 0 ? "Sin permisos declarados" : string.Join(", ", plugin.Manifest.Permissions);
    public string Contributions => plugin.Contributions.Count == 0 ? "Sin aportes registrados" : string.Join(" · ", plugin.Contributions);
}
