using System.Text.Json.Serialization;

namespace DBPilot.Plugins;

/// <summary>
/// Declaración distribuible de un complemento. Se almacena en plugin.json junto a la DLL principal.
/// </summary>
public sealed class PluginManifest
{
    public string Id { get; init; } = string.Empty;
    public string Name { get; init; } = string.Empty;
    public string Version { get; init; } = "0.0.0";
    public string Author { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string EntryAssembly { get; init; } = string.Empty;
    public string MinimumDbPilotVersion { get; init; } = "1.0.0";
    public string? MaximumDbPilotVersion { get; init; }
    public string? Sha256 { get; init; }
    public string? SigningCertificateThumbprint { get; init; }
    public List<string> Permissions { get; init; } = [];
    public List<PluginDependency> Dependencies { get; init; } = [];

    [JsonIgnore]
    public PluginMetadata Metadata => new(Name, Version, Author, Description);
}

public sealed class PluginDependency
{
    public string Id { get; init; } = string.Empty;
    public string MinimumVersion { get; init; } = "0.0.0";
}

public enum PluginLoadStatus
{
    Available,
    Loaded,
    Disabled,
    Warning,
    Blocked,
    Failed
}

/// <summary>Estado observable de cada complemento descubierto, incluso si no pudo cargarse.</summary>
public sealed record PluginInfo(
    PluginManifest Manifest,
    string ManifestPath,
    string AssemblyPath,
    PluginLoadStatus Status,
    string Message,
    bool IsEnabled,
    IReadOnlyList<string> Contributions);
