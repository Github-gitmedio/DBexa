namespace DBPilot.Plugins;

/// <summary>
/// Metadatos declarativos de un complemento. Debe aplicarse a cada clase que implemente
/// <see cref="IDBPilotPlugin"/>; DBPilot los lee directamente de la DLL, sin ejecutar Initialize.
/// </summary>
[AttributeUsage(AttributeTargets.Class, AllowMultiple = false, Inherited = false)]
public sealed class DBPilotPluginAttribute(string id, string name, string version) : Attribute
{
    public string Id { get; } = id;
    public string Name { get; } = name;
    public string Version { get; } = version;
    public string Author { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string MinimumDbPilotVersion { get; init; } = "1.0.0";
    public string? MaximumDbPilotVersion { get; init; }
    public string[] Permissions { get; init; } = [];

    /// <summary>Dependencias con formato "id@versión-mínima", por ejemplo "acme.base@1.2.0".</summary>
    public string[] Dependencies { get; init; } = [];

    internal PluginManifest ToManifest(string assemblyPath) => new()
    {
        Id = Id,
        Name = Name,
        Version = Version,
        Author = Author,
        Description = Description,
        EntryAssembly = Path.GetFileName(assemblyPath),
        MinimumDbPilotVersion = MinimumDbPilotVersion,
        MaximumDbPilotVersion = MaximumDbPilotVersion,
        Permissions = [.. Permissions],
        Dependencies = Dependencies.Select(ParseDependency).ToList()
    };

    private static PluginDependency ParseDependency(string value)
    {
        var separator = value.LastIndexOf('@');
        return separator > 0
            ? new PluginDependency { Id = value[..separator], MinimumVersion = value[(separator + 1)..] }
            : new PluginDependency { Id = value, MinimumVersion = "0.0.0" };
    }
}
