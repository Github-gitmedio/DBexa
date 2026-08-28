using System.IO;
using DBPilot.AI;
using DBPilot.Application;
using DBPilot.Application.AI;
using DBPilot.Application.Explorer;
using DBPilot.Application.Diagrams;
using DBPilot.Application.Scripting;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure;
using DBPilot.Infrastructure.Logging;
using DBPilot.Plugins;
using DBPilot.Presentation.Behaviors;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.ViewModels;
using DBPilot.Providers;
using DBPilot.Shared.Messaging;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Hosting;

namespace DBPilot.Presentation;

public partial class App : System.Windows.Application
{
    private IHost? _host;

    public static string AppDataDirectory { get; } = ApplicationDataMigration.GetCurrentDirectory();

    protected override async void OnStartup(System.Windows.StartupEventArgs e)
    {
        base.OnStartup(e);

        // Without this, any unhandled exception on the UI thread (e.g. a XAML load error in a
        // dialog) terminates the process silently - no dialog, no Event Viewer entry a user would
        // think to check. Showing it and marking Handled keeps the app alive so the rest of the
        // session isn't lost over one bad dialog.
        DispatcherUnhandledException += (_, args) =>
        {
            LogUnhandledUiException(args.Exception);
            try
            {
                AppDialog.Show(args.Exception.ToString(), "Error inesperado",
                    AppDialogButtons.Ok, AppDialogKind.Error);
            }
            catch (Exception dialogError)
            {
                System.Diagnostics.Debug.WriteLine($"No se pudo mostrar el diálogo de error: {dialogError}");
            }
            args.Handled = true;
        };

        try
        {
            ApplicationDataMigration.Migrate(
                ApplicationDataMigration.GetLegacyDirectory(), AppDataDirectory);
        }
        catch (Exception migrationError) when (migrationError is IOException or UnauthorizedAccessException)
        {
            // La migración mejora la continuidad, pero nunca debe impedir iniciar DBexa.
            System.Diagnostics.Debug.WriteLine($"No se pudieron migrar todos los datos de DBPilot: {migrationError.Message}");
            Directory.CreateDirectory(AppDataDirectory);
        }

        _host = Host.CreateDefaultBuilder()
            .ConfigureServices(services =>
            {
                var dbPath = Path.Combine(AppDataDirectory, ProductBrand.MetadataDatabaseFileName);

                services.AddApplication();
                services.AddInfrastructure($"Data Source={dbPath}");
                services.AddProviders();
                services.AddPlugins(AppDataDirectory);
                services.AddAi(AppDataDirectory);
                // Sustituye la validación estructural del agente por el mismo AST y catálogo
                // semántico utilizado por los editores SQL. La última inscripción es la activa.
                services.AddSingleton<IAgentSqlValidator, DbaAgentAstSqlValidator>();

                services.AddSingleton<IThemeService, ThemeService>();
                services.AddSingleton<ILocalizationService, LocalizationService>();
                services.AddSingleton(new SqlScriptWorkspaceService(AppDataDirectory));
                services.AddSingleton(new EditorSettingsService(AppDataDirectory));
                services.AddSingleton(new SqlParameterSetService(AppDataDirectory));
                services.AddSingleton(new ExecutionPlanHistoryService(AppDataDirectory));
                services.AddSingleton<SqlGlobalReferenceService>();
                services.AddSingleton<SqlOpenDocumentRegistry>();

                services.AddSingleton<MainViewModel>();
                services.AddSingleton<SqlAssistantViewModel>(sp => new SqlAssistantViewModel(
                    () => sp.GetRequiredService<MainViewModel>(),
                    sp.GetRequiredService<ISqlAssistantService>(),
                    sp.GetRequiredService<IAiAssistantSettingsService>()));
                services.AddTransient<ObjectExplorerViewModel>(sp => new ObjectExplorerViewModel(
                    sp.GetRequiredService<ICommandBus>(),
                    sp.GetRequiredService<ITableScriptGenerator>(),
                    sp.GetRequiredService<IAuditLog>(),
                    sp.GetRequiredService<IConnectionSessionManager>(),
                    (connection, sql, db) => sp.GetRequiredService<MainViewModel>().OpenScript(connection, sql, db)));
                services.AddSingleton<ResultsViewModel>(sp => new ResultsViewModel(
                    sp.GetRequiredService<EditorSettingsService>(),
                    sp.GetRequiredService<ExecutionPlanHistoryService>(),
                    sp.GetRequiredService<IPluginRegistry>()));
                services.AddTransient<Func<QueryDocument?, SqlEditorViewModel>>(
                    sp => document => new SqlEditorViewModel(
                        sp.GetRequiredService<ICommandBus>(),
                        () => sp.GetRequiredService<MainViewModel>().ObjectExplorer,
                        document,
                        sp.GetRequiredService<EditorSettingsService>(),
                        sp.GetRequiredService<SqlParameterSetService>(),
                        sp.GetRequiredService<IQueryPerformanceService>(),
                        sp.GetRequiredService<IPostgreSqlEngineeringService>(),
                        sp.GetRequiredService<SqlGlobalReferenceService>(),
                        sp.GetRequiredService<SqlScriptWorkspaceService>(),
                        sp.GetRequiredService<SqlOpenDocumentRegistry>()));
                services.AddTransient<TableEditorViewModelFactory>(sp =>
                    (server, database, schema, tableName) => new TableEditorViewModel(
                        sp.GetRequiredService<ICommandBus>(),
                        sp.GetRequiredService<ITableScriptGenerator>(),
                        server, database, schema, tableName,
                        (connection, sql, db) => sp.GetRequiredService<MainViewModel>().OpenScript(connection, sql, db),
                        sp.GetRequiredService<EditorSettingsService>(),
                        sp.GetRequiredService<IPluginRegistry>()));
                services.AddTransient<DataEditorViewModelFactory>(sp =>
                    (server, database, schema, tableName) => new DataEditorViewModel(
                        sp.GetRequiredService<ICommandBus>(),
                        server, database, schema, tableName,
                        (connection, sql, db) => sp.GetRequiredService<MainViewModel>().OpenScript(connection, sql, db),
                        sp.GetRequiredService<EditorSettingsService>(),
                        sp.GetRequiredService<IPluginRegistry>()));
                services.AddTransient<DatabaseDiagramViewModelFactory>(sp =>
                    (server, database, scope, schema, table) => new DatabaseDiagramViewModel(
                        sp.GetRequiredService<ICommandBus>(), server, database, scope, schema, table));
                services.AddTransient<ServerStatusViewModelFactory>(sp =>
                    (server, database) => new ServerStatusViewModel(
                        sp.GetRequiredService<ICommandBus>(), server, database));
                services.AddTransient<UserManagerViewModelFactory>(sp =>
                    (server, database) => new UserManagerViewModel(
                        sp.GetRequiredService<ICommandBus>(), server, database));
                services.AddTransient<ConnectionDialogViewModel>();

                services.AddSingleton<MainWindow>();
            })
            .ConfigureLogging(logging => logging.AddDBPilotLogging(Path.Combine(AppDataDirectory, "logs")))
            .Build();

        await _host.StartAsync();
        await _host.Services.EnsureDatabaseCreatedAsync();
        await _host.Services.GetRequiredService<IAiAssistantSettingsService>().LoadAsync();

        // Los complementos son opcionales y se cargan antes de crear la ventana principal.
        // PluginManager aísla manifiestos, DLLs y errores de inicialización defectuosos.
        var pluginsDirectory = Path.Combine(AppDataDirectory, "Plugins");
        InstallBundledExamplePlugins(pluginsDirectory);
        _host.Services.GetRequiredService<PluginManager>().LoadFrom(pluginsDirectory);

        using (var scope = _host.Services.CreateScope())
        {
            var settings = await scope.ServiceProvider.GetRequiredService<ISettingsService>().GetSettingsAsync();
            _host.Services.GetRequiredService<IThemeService>().ApplyTheme(settings.Theme != "Light");
        }

        var editorSettings = _host.Services.GetRequiredService<EditorSettingsService>();
        await editorSettings.LoadAsync();
        var localization = _host.Services.GetRequiredService<ILocalizationService>();
        localization.SetLanguage(editorSettings.Current.UiLanguage);
        UiLocalization.Initialize(localization);
        AvalonEditTheme.Initialize(editorSettings);

        var mainWindow = _host.Services.GetRequiredService<MainWindow>();
        mainWindow.Show();
    }

    protected override async void OnExit(System.Windows.ExitEventArgs e)
    {
        if (_host is not null)
        {
            _host.Services.GetRequiredService<PluginManager>().ShutdownAll();
            await _host.StopAsync();
            _host.Dispose();
        }

        base.OnExit(e);
    }

    private static void LogUnhandledUiException(Exception exception)
    {
        try
        {
            var logDirectory = Path.Combine(AppDataDirectory, "logs");
            Directory.CreateDirectory(logDirectory);
            var entry = $"[{DateTimeOffset.Now:O}] Excepción no controlada en UI{Environment.NewLine}" +
                        exception + Environment.NewLine + new string('-', 80) + Environment.NewLine;
            File.AppendAllText(Path.Combine(logDirectory, "ui-errors.log"), entry);
        }
        catch
        {
            // El registro de diagnóstico nunca debe sustituir ni ocultar la excepción original.
        }
    }

    /// <summary>
    /// Instala el exportador de clase C# únicamente cuando no existe aún en el directorio del
    /// usuario. A partir de ahí se comporta como cualquier DLL externa: se puede deshabilitar,
    /// actualizar manualmente o sustituir sin que el host sobrescriba la decisión del usuario.
    /// </summary>
    private static void InstallBundledExamplePlugins(string pluginsDirectory)
    {
        try
        {
            const string pluginId = "dbpilot.table-class-exporter";
            var destinationDirectory = Path.Combine(pluginsDirectory, pluginId);
            var destinationAssembly = Path.Combine(destinationDirectory, "DBPilot.TableClassExporter.Plugin.dll");
            if (File.Exists(destinationAssembly)) return;

            var sourceAssembly = Path.Combine(AppContext.BaseDirectory, "DBPilot.TableClassExporter.Plugin.dll");
            if (!File.Exists(sourceAssembly)) return;

            Directory.CreateDirectory(destinationDirectory);
            File.Copy(sourceAssembly, destinationAssembly, overwrite: false);
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            // Es un ejemplo opcional: no debe bloquear la carga de plugins ni el inicio de DBexa.
            System.Diagnostics.Debug.WriteLine($"No se pudo instalar el complemento de ejemplo: {exception.Message}");
        }
    }
}
