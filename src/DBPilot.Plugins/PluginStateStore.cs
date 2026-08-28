using System.Text.Json;

namespace DBPilot.Plugins;

/// <summary>Persiste únicamente las decisiones del usuario. Nunca guarda DLLs ni credenciales.</summary>
public sealed class PluginStateStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };
    private readonly string _path;
    private PluginStateDocument _current = new();

    public PluginStateStore(string appDataDirectory)
    {
        _path = Path.Combine(appDataDirectory, "plugin-state.json");
    }

    public bool IsEnabled(string pluginId) => !_current.DisabledPluginIds.Contains(pluginId, StringComparer.OrdinalIgnoreCase);

    public void Load()
    {
        try
        {
            if (!File.Exists(_path)) return;
            _current = JsonSerializer.Deserialize<PluginStateDocument>(File.ReadAllText(_path), JsonOptions) ?? new PluginStateDocument();
        }
        catch (JsonException)
        {
            // Un archivo de preferencias dañado no debe impedir iniciar DBPilot.
            _current = new PluginStateDocument();
        }
    }

    public async Task SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (enabled)
            _current.DisabledPluginIds.RemoveAll(id => string.Equals(id, pluginId, StringComparison.OrdinalIgnoreCase));
        else if (!_current.DisabledPluginIds.Contains(pluginId, StringComparer.OrdinalIgnoreCase))
            _current.DisabledPluginIds.Add(pluginId);

        Directory.CreateDirectory(Path.GetDirectoryName(_path)!);
        await using var stream = File.Create(_path);
        await JsonSerializer.SerializeAsync(stream, _current, JsonOptions, cancellationToken);
    }

    private sealed class PluginStateDocument
    {
        public List<string> DisabledPluginIds { get; init; } = [];
    }
}
