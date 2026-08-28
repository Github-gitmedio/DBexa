using System.IO;
using System.Text.Json;

namespace DBPilot.Presentation.Services;

/// <summary>Preferencias visuales y de escritura compartidas por todos los AvalonEdit.</summary>
public sealed record EditorPreferences
{
    /// <summary>Idioma de la interfaz: "es" o "en".</summary>
    public string UiLanguage { get; init; } = "es";
    public int DataPageSize { get; init; } = 50;
    public int ResultPageSize { get; init; } = 1000;
    public string FontFamily { get; init; } = "JetBrains Mono";
    public double FontSize { get; init; } = 12;
    public double LineSpacing { get; init; } = 1.5;
    public int TabSize { get; init; } = 4;
    public bool ConvertTabsToSpaces { get; init; } = true;
    public bool ShowLineNumbers { get; init; } = true;
    public bool HighlightCurrentLine { get; init; } = true;
    public bool ShowIndentationGuides { get; init; } = true;
    public bool WordWrap { get; init; }
    public bool ShowWhitespace { get; init; }
    public bool ShowEndOfLine { get; init; }
    public bool AllowScrollBelowDocument { get; init; }
    /// <summary>Separación entre el último canal lateral y el primer carácter.</summary>
    public double CodeLeftPadding { get; init; } = 8;
    /// <summary>Separación superior del texto y de los canales laterales.</summary>
    public double VerticalPadding { get; init; } = 4;
    public double RightPadding { get; init; } = 8;
    public double BottomPadding { get; init; } = 4;
    public double BookmarkGutterWidth { get; init; } = 14;
    public double LineNumberRightPadding { get; init; } = 4;

    // Visibilidad de comandos de la barra principal. Las acciones siguen disponibles
    // desde menús, atajos y contexto: esta preferencia sólo controla la densidad visual.
    public bool ShowToolbarNewConnection { get; init; } = true;
    public bool ShowToolbarNewQuery { get; init; } = true;
    public bool ShowToolbarOpen { get; init; } = true;
    public bool ShowToolbarSave { get; init; } = true;
    public bool ShowToolbarExecute { get; init; } = true;
    public bool ShowToolbarExplain { get; init; } = true;
    public bool ShowToolbarValidate { get; init; } = true;
    public bool ShowToolbarStop { get; init; } = true;
    public bool ShowToolbarHistory { get; init; } = true;
    public bool ShowToolbarServerStatus { get; init; } = true;
    public bool ShowToolbarUserManager { get; init; } = true;
    public bool ShowToolbarRefreshExplorer { get; init; } = true;
}

/// <summary>
/// Mantiene y persiste las preferencias globales del editor. Puede construirse sin ruta en
/// pruebas; en la aplicación escribe editor-settings.json dentro de %LOCALAPPDATA%\DBexa.
/// </summary>
public sealed class EditorSettingsService
{
    private readonly string? _settingsPath;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    public EditorSettingsService(string? appDataDirectory = null)
    {
        if (string.IsNullOrWhiteSpace(appDataDirectory))
            return;

        Directory.CreateDirectory(appDataDirectory);
        _settingsPath = Path.Combine(appDataDirectory, "editor-settings.json");
    }

    public EditorPreferences Current { get; private set; } = new();

    public event EventHandler<EditorPreferences>? SettingsChanged;

    /// <summary>
    /// Suscripción sin retención fuerte para documentos/pestañas que deben reaccionar a cambios
    /// globales. Al cerrarse una pestaña, el propio manejador se elimina en la próxima aplicación.
    /// </summary>
    public void RegisterWeak<T>(T target, Action<T, EditorPreferences> apply) where T : class
    {
        var weakTarget = new WeakReference<T>(target);
        EventHandler<EditorPreferences>? handler = null;
        handler = (_, preferences) =>
        {
            if (weakTarget.TryGetTarget(out var current))
                apply(current, preferences);
            else
                SettingsChanged -= handler;
        };
        SettingsChanged += handler;
    }

    public async Task LoadAsync(CancellationToken cancellationToken = default)
    {
        if (_settingsPath is null || !File.Exists(_settingsPath))
            return;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            await using var stream = File.OpenRead(_settingsPath);
            var loaded = await JsonSerializer.DeserializeAsync<EditorPreferences>(stream, JsonOptions, cancellationToken);
            if (loaded is not null)
                SetCurrent(loaded);
        }
        catch (JsonException)
        {
            // Un archivo dañado no impide iniciar; se conservan los valores predeterminados.
        }
        catch (IOException)
        {
            // La configuración visual es auxiliar y nunca debe impedir abrir DBexa.
        }
        finally
        {
            _gate.Release();
        }
    }

    public async Task ApplyAsync(EditorPreferences preferences, CancellationToken cancellationToken = default)
    {
        SetCurrent(preferences);
        if (_settingsPath is null)
            return;

        await _gate.WaitAsync(cancellationToken);
        try
        {
            var temporaryPath = _settingsPath + ".tmp";
            await using (var stream = new FileStream(temporaryPath, FileMode.Create, FileAccess.Write, FileShare.None))
                await JsonSerializer.SerializeAsync(stream, Current, JsonOptions, cancellationToken);
            File.Move(temporaryPath, _settingsPath, overwrite: true);
        }
        finally
        {
            _gate.Release();
        }
    }

    private void SetCurrent(EditorPreferences preferences)
    {
        Current = Normalize(preferences);
        SettingsChanged?.Invoke(this, Current);
    }

    public static EditorPreferences Normalize(EditorPreferences value) => value with
    {
        UiLanguage = string.Equals(value.UiLanguage, "en", StringComparison.OrdinalIgnoreCase) ? "en" : "es",
        DataPageSize = Math.Clamp(value.DataPageSize, 1, 10_000),
        ResultPageSize = value.ResultPageSize <= 0 ? 1000 : Math.Clamp(value.ResultPageSize, 1, 1_000_000),
        FontFamily = string.IsNullOrWhiteSpace(value.FontFamily) ? "JetBrains Mono" : value.FontFamily.Trim(),
        FontSize = Math.Clamp(value.FontSize, 8, 32),
        LineSpacing = Math.Clamp(value.LineSpacing, 1, 3),
        TabSize = Math.Clamp(value.TabSize, 1, 8),
        CodeLeftPadding = Math.Clamp(value.CodeLeftPadding, 0, 48),
        VerticalPadding = Math.Clamp(value.VerticalPadding, 0, 24),
        RightPadding = Math.Clamp(value.RightPadding, 0, 48),
        BottomPadding = Math.Clamp(value.BottomPadding, 0, 24),
        BookmarkGutterWidth = Math.Clamp(value.BookmarkGutterWidth, 8, 24),
        LineNumberRightPadding = Math.Clamp(value.LineNumberRightPadding, 1, 12)
    };
}
