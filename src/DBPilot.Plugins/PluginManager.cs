using System.Reflection;
using System.Text.Json;
using Microsoft.Extensions.DependencyInjection;

namespace DBPilot.Plugins;

public sealed record PluginOperationResult(bool Succeeded, string Message);

/// <summary>Administrador seguro del ciclo de vida de complementos instalados por el usuario.</summary>
public sealed class PluginManager(IServiceProvider serviceProvider, PluginStateStore stateStore)
{
    private static readonly JsonSerializerOptions ManifestJsonOptions = new() { PropertyNameCaseInsensitive = true };
    private readonly List<LoadedPluginHandle> _loadedHandles = [];
    private readonly List<PluginInfo> _plugins = [];
    private readonly PluginStateStore _stateStore = stateStore;
    private readonly IServiceProvider _serviceProvider = serviceProvider;

    public event EventHandler? PluginsChanged;
    public IReadOnlyList<IDBPilotPlugin> LoadedPlugins => _loadedHandles.SelectMany(handle => handle.Instances).ToArray();
    public IReadOnlyList<PluginInfo> Plugins => _plugins;
    public string? PluginsDirectory { get; private set; }

    public void LoadFrom(string pluginsDirectory)
    {
        PluginsDirectory = Path.GetFullPath(pluginsDirectory);
        Directory.CreateDirectory(PluginsDirectory);
        _stateStore.Load();
        _plugins.Clear();

        var candidates = DiscoverPlugins(PluginsDirectory)
            .GroupBy(candidate => candidate.Info.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .Select(group => group.First()).ToList();
        var candidateById = candidates
            .Where(candidate => candidate.Info.Manifest.Id.Length > 0)
            .GroupBy(candidate => candidate.Info.Manifest.Id, StringComparer.OrdinalIgnoreCase)
            .ToDictionary(group => group.Key, group => group.First(), StringComparer.OrdinalIgnoreCase);
        foreach (var candidate in candidates)
            _plugins.Add(Activate(candidate, candidateById));
        OnPluginsChanged();
    }

    /// <summary>Habilita/deshabilita y reaplica los aportes sin necesitar cerrar DBPilot.</summary>
    public async Task<PluginOperationResult> SetEnabledAsync(string pluginId, bool enabled, CancellationToken cancellationToken = default)
    {
        if (_plugins.All(plugin => !string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase)))
            return new(false, "No se encontró el complemento seleccionado.");

        await _stateStore.SetEnabledAsync(pluginId, enabled, cancellationToken);
        ReloadInstalledPlugins();
        return new(true, enabled ? "Complemento habilitado y aportes registrados." : "Complemento deshabilitado y aportes retirados.");
    }

    /// <summary>Instala desde una DLL con DBPilotPluginAttribute o desde el plugin.json heredado.</summary>
    public async Task<PluginOperationResult> InstallAsync(string sourcePath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(PluginsDirectory))
            return new(false, "La carpeta de complementos aún no fue inicializada.");
        if (!File.Exists(sourcePath)) return new(false, "No se encontró la DLL o el plugin.json seleccionado.");
        var candidate = DiscoverInstallCandidate(sourcePath, out var error);
        if (candidate is null) return new(false, error!);
        var manifest = candidate.Info.Manifest;
        var sourceDirectory = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;

        var destinationDirectory = Path.Combine(PluginsDirectory, manifest.Id);
        try
        {
            if (!PathsEqual(sourceDirectory, destinationDirectory))
            {
                if (Directory.Exists(destinationDirectory))
                    return new(false, "Ya existe un complemento con ese identificador. Desinstálelo o actualícelo antes de instalar otra copia.");
                CopyDirectory(sourceDirectory, destinationDirectory, cancellationToken);
            }
            await _stateStore.SetEnabledAsync(manifest.Id, true, cancellationToken);
            ReloadInstalledPlugins();
            return new(true, "Complemento instalado, habilitado y cargado.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(false, $"No se pudo instalar el complemento: {exception.Message}");
        }
    }

    /// <summary>Retira aportes, ejecuta Shutdown y elimina los archivos del complemento.</summary>
    public async Task<PluginOperationResult> UninstallAsync(string pluginId, CancellationToken cancellationToken = default)
    {
        var info = _plugins.FirstOrDefault(plugin => string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
        if (info is null) return new(false, "No se encontró el complemento seleccionado.");
        var dependent = _plugins.FirstOrDefault(plugin => plugin.Manifest.Dependencies.Any(dependency =>
            string.Equals(dependency.Id, pluginId, StringComparison.OrdinalIgnoreCase)) && plugin.IsEnabled);
        if (dependent is not null)
            return new(false, $"No se puede desinstalar: '{dependent.Manifest.Name}' depende de este complemento.");
        if (string.IsNullOrWhiteSpace(PluginsDirectory)) return new(false, "La carpeta de complementos no está disponible.");

        var pluginDirectory = Path.GetFullPath(Path.GetDirectoryName(info.ManifestPath)!);
        if (!IsChildDirectory(PluginsDirectory, pluginDirectory))
            return new(false, "La ruta del complemento no es válida para desinstalar.");

        try
        {
            Deactivate(pluginId);
            Directory.Delete(pluginDirectory, recursive: true);
            await _stateStore.SetEnabledAsync(pluginId, true, cancellationToken); // si se reinstala, queda habilitado.
            _plugins.RemoveAll(plugin => string.Equals(plugin.Manifest.Id, pluginId, StringComparison.OrdinalIgnoreCase));
            OnPluginsChanged();
            return new(true, "Complemento desinstalado. Sus comandos, paneles y exportadores fueron retirados.");
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            return new(false, $"Se retiraron los aportes, pero no se pudieron eliminar todos los archivos: {exception.Message}");
        }
    }

    public void ShutdownAll()
    {
        foreach (var handle in _loadedHandles.AsEnumerable().Reverse().ToArray())
            ShutdownHandle(handle);
        _loadedHandles.Clear();
    }

    private void ReloadInstalledPlugins()
    {
        ShutdownAll();
        if (PluginsDirectory is not null) LoadFrom(PluginsDirectory);
    }

    private IReadOnlyList<PluginCandidate> DiscoverPlugins(string pluginsDirectory)
    {
        var results = new List<PluginCandidate>();
        IEnumerable<string> manifestPaths;

        try { manifestPaths = Directory.EnumerateFiles(pluginsDirectory, "plugin.json", SearchOption.AllDirectories); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            results.Add(new PluginCandidate(InvalidInfo(pluginsDirectory, $"No se pudo inspeccionar la carpeta: {exception.Message}")));
            return results;
        }

        var legacyAssemblies = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var manifestPath in manifestPaths)
        {
            var manifest = TryReadManifest(manifestPath, out var readError);
            if (manifest is null)
            {
                results.Add(new PluginCandidate(InvalidInfo(manifestPath, readError!)));
                continue;
            }

            var directory = Path.GetDirectoryName(manifestPath)!;
            var assemblyPath = Path.GetFullPath(Path.Combine(directory, manifest.EntryAssembly));
            legacyAssemblies.Add(assemblyPath);
            results.Add(CreateCandidate(manifest, manifestPath, assemblyPath));
        }

        try
        {
            foreach (var assemblyPath in Directory.EnumerateFiles(pluginsDirectory, "*.dll", SearchOption.AllDirectories))
            {
                var fullPath = Path.GetFullPath(assemblyPath);
                if (legacyAssemblies.Contains(fullPath)) continue;
                results.AddRange(DiscoverAttributeCandidates(fullPath));
            }
        }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException)
        {
            results.Add(new PluginCandidate(InvalidInfo(pluginsDirectory, $"No se pudieron leer DLLs de complementos: {exception.Message}")));
        }
        return results;
    }

    private PluginInfo Activate(PluginCandidate candidate, IReadOnlyDictionary<string, PluginCandidate> candidates)
    {
        var info = candidate.Info;
        if (!info.IsEnabled || info.Status == PluginLoadStatus.Blocked || info.Status == PluginLoadStatus.Failed)
            return info;
        var dependencyError = ValidateDependencies(info.Manifest, candidates);
        if (dependencyError is not null) return info with { Status = PluginLoadStatus.Blocked, Message = dependencyError };

        var registry = _serviceProvider.GetRequiredService<IPluginRegistry>();
        var before = CaptureCounts(registry);
        var instances = new List<IDBPilotPlugin>();
        try
        {
            var assembly = Assembly.LoadFrom(info.AssemblyPath);
            var types = assembly.GetTypes().Where(type => typeof(IDBPilotPlugin).IsAssignableFrom(type) && !type.IsAbstract && !type.IsInterface &&
                (candidate.PluginTypeName is null || string.Equals(type.FullName, candidate.PluginTypeName, StringComparison.Ordinal))).ToList();
            if (types.Count == 0) return info with { Status = PluginLoadStatus.Blocked, Message = "La DLL no implementa IDBPilotPlugin." };
            foreach (var type in types)
            {
                var instance = (IDBPilotPlugin)ActivatorUtilities.CreateInstance(_serviceProvider, type);
                instance.Initialize();
                instances.Add(instance);
            }
            var additions = CaptureAdditions(registry, before);
            _loadedHandles.Add(new LoadedPluginHandle(info.Manifest.Id, instances, additions));
            return info with
            {
                Status = string.IsNullOrEmpty(info.Message) ? PluginLoadStatus.Loaded : PluginLoadStatus.Warning,
                Contributions = Describe(additions)
            };
        }
        catch (ReflectionTypeLoadException exception)
        {
            CleanupFailedActivation(registry, before, instances);
            var detail = string.Join(" ", exception.LoaderExceptions.Where(error => error is not null).Select(error => error!.Message).Take(2));
            return info with { Status = PluginLoadStatus.Failed, Message = $"No se pudo cargar la DLL o una dependencia: {detail}" };
        }
        catch (Exception exception)
        {
            CleanupFailedActivation(registry, before, instances);
            return info with { Status = PluginLoadStatus.Failed, Message = $"Error aislado al iniciar el complemento: {exception.Message}" };
        }
    }

    private void Deactivate(string pluginId)
    {
        foreach (var handle in _loadedHandles.Where(handle => string.Equals(handle.Id, pluginId, StringComparison.OrdinalIgnoreCase)).ToArray())
        {
            ShutdownHandle(handle);
            _loadedHandles.Remove(handle);
        }
    }

    private void ShutdownHandle(LoadedPluginHandle handle)
    {
        foreach (var plugin in handle.Instances.AsEnumerable().Reverse())
        {
            try { plugin.Shutdown(); }
            catch { /* el cierre de un plugin no puede impedir a DBPilot continuar */ }
        }
        _serviceProvider.GetRequiredService<IPluginRegistry>().RemoveContributions(handle.Contributions);
    }

    private static void CleanupFailedActivation(IPluginRegistry registry, ContributionCounts before, IEnumerable<IDBPilotPlugin> instances)
    {
        foreach (var plugin in instances.Reverse())
            try { plugin.Shutdown(); } catch { }
        registry.RemoveContributions(CaptureAdditions(registry, before));
    }

    private static PluginContributions CaptureAdditions(IPluginRegistry registry, ContributionCounts before) => new(
        registry.Providers.Skip(before.Providers).ToArray(), registry.Panels.Skip(before.Panels).ToArray(),
        registry.Commands.Skip(before.Commands).ToArray(), registry.Exporters.Skip(before.Exporters).ToArray(),
        registry.Diagrams.Skip(before.Diagrams).ToArray(), registry.Analyzers.Skip(before.Analyzers).ToArray())
    {
        VisualActions = registry.VisualActions.Skip(before.VisualActions).ToArray()
    };

    private static ContributionCounts CaptureCounts(IPluginRegistry registry) => new(
        registry.Providers.Count, registry.Panels.Count, registry.Commands.Count, registry.Exporters.Count, registry.Diagrams.Count, registry.Analyzers.Count,
        registry.VisualActions.Count);

    private static string[] Describe(PluginContributions contributions) =>
    [
        .. contributions.Commands.Select(item => $"Comando: {item.Name}"), .. contributions.VisualActions.Select(item => $"Acción visual: {item.Title}"), .. contributions.Panels.Select(item => $"Panel: {item.Title}"),
        .. contributions.Exporters.Select(item => $"Exportador: {item.Name}"), .. contributions.Diagrams.Select(item => $"Diagrama: {item.Name}"),
        .. contributions.Analyzers.Select(item => $"Analizador: {item.Name}"), .. contributions.Providers.Select(item => $"Proveedor: {item.ProviderType}")
    ];

    private static string? ValidateDependencies(PluginManifest manifest, IReadOnlyDictionary<string, PluginCandidate> candidates)
    {
        foreach (var dependency in manifest.Dependencies)
        {
            if (!candidates.TryGetValue(dependency.Id, out var candidate)) return $"Falta el complemento requerido '{dependency.Id}'.";
            if (!candidate.Info.IsEnabled) return $"El complemento requerido '{dependency.Id}' está deshabilitado.";
            if (!Version.TryParse(dependency.MinimumVersion, out var required) || !Version.TryParse(candidate.Info.Manifest.Version, out var actual) || PluginManifestValidator.Normalize(actual) < PluginManifestValidator.Normalize(required))
                return $"'{dependency.Id}' requiere versión {dependency.MinimumVersion} o superior.";
        }
        return null;
    }

    private static PluginManifest? TryReadManifest(string path, out string? error)
    {
        try { error = null; return JsonSerializer.Deserialize<PluginManifest>(File.ReadAllText(path), ManifestJsonOptions) ?? throw new JsonException("El manifiesto está vacío."); }
        catch (Exception exception) when (exception is IOException or UnauthorizedAccessException or JsonException)
        { error = $"Manifiesto inválido: {exception.Message}"; return null; }
    }

    private PluginCandidate? DiscoverInstallCandidate(string sourcePath, out string? error)
    {
        error = null;
        if (string.Equals(Path.GetFileName(sourcePath), "plugin.json", StringComparison.OrdinalIgnoreCase))
        {
            var manifest = TryReadManifest(sourcePath, out error);
            if (manifest is null) return null;
            var directory = Path.GetDirectoryName(Path.GetFullPath(sourcePath))!;
            var assemblyPath = Path.GetFullPath(Path.Combine(directory, manifest.EntryAssembly));
            var candidate = CreateCandidate(manifest, sourcePath, assemblyPath);
            if (candidate.Info.Status == PluginLoadStatus.Blocked) { error = candidate.Info.Message; return null; }
            return candidate;
        }

        if (!string.Equals(Path.GetExtension(sourcePath), ".dll", StringComparison.OrdinalIgnoreCase))
        {
            error = "Seleccione una DLL de complemento o un plugin.json heredado.";
            return null;
        }
        var candidates = DiscoverAttributeCandidates(Path.GetFullPath(sourcePath));
        if (candidates.Count == 0)
        {
            error = "La DLL no contiene una clase IDBPilotPlugin con el atributo DBPilotPlugin.";
            return null;
        }
        if (candidates.Count > 1)
        {
            error = "La DLL contiene varios plugins. Instale cada complemento en una DLL independiente.";
            return null;
        }
        if (candidates[0].Info.Status == PluginLoadStatus.Blocked)
        {
            error = candidates[0].Info.Message;
            return null;
        }
        return candidates[0];
    }

    private PluginCandidate CreateCandidate(PluginManifest manifest, string manifestPath, string assemblyPath, string? pluginTypeName = null)
    {
        var validPath = IsChildPath(Path.GetDirectoryName(manifestPath)!, assemblyPath);
        var validation = validPath
            ? PluginManifestValidator.ValidateStructure(manifest, assemblyPath, HostVersion())
            : "EntryAssembly debe ubicarse dentro de la carpeta del complemento.";
        var enabled = _stateStore.IsEnabled(manifest.Id);
        var status = !enabled ? PluginLoadStatus.Disabled : validation is null ? PluginLoadStatus.Available : PluginLoadStatus.Blocked;
        var message = !enabled ? "Deshabilitado por el usuario." : validation ?? PluginManifestValidator.SignatureWarning(manifest);
        return new PluginCandidate(new PluginInfo(manifest, manifestPath, assemblyPath, status, message, enabled, []), pluginTypeName);
    }

    private List<PluginCandidate> DiscoverAttributeCandidates(string assemblyPath)
    {
        var candidates = new List<PluginCandidate>();
        try
        {
            var assembly = Assembly.LoadFrom(assemblyPath);
            foreach (var type in assembly.GetTypes().Where(type => typeof(IDBPilotPlugin).IsAssignableFrom(type) && !type.IsAbstract && !type.IsInterface))
            {
                var attribute = type.GetCustomAttribute<DBPilotPluginAttribute>();
                if (attribute is not null)
                    candidates.Add(CreateCandidate(attribute.ToManifest(assemblyPath), assemblyPath, assemblyPath, type.FullName));
            }
        }
        catch (ReflectionTypeLoadException exception)
        {
            var detail = string.Join(" ", exception.LoaderExceptions.Where(item => item is not null).Select(item => item!.Message).Take(2));
            candidates.Add(new PluginCandidate(InvalidInfo(assemblyPath, $"No se pudieron leer los metadatos del plugin: {detail}")));
        }
        catch (Exception exception) when (exception is BadImageFormatException or FileLoadException or FileNotFoundException)
        {
            // Las DLL dependientes que no son plugins se ignoran; una DLL de plugin inválida se
            // reportará al intentar instalarla explícitamente.
        }
        return candidates;
    }

    private static void CopyDirectory(string source, string destination, CancellationToken cancellationToken)
    {
        Directory.CreateDirectory(destination);
        foreach (var directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
            Directory.CreateDirectory(Path.Combine(destination, Path.GetRelativePath(source, directory)));
        foreach (var file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            cancellationToken.ThrowIfCancellationRequested();
            File.Copy(file, Path.Combine(destination, Path.GetRelativePath(source, file)), overwrite: false);
        }
    }

    private static bool IsChildDirectory(string parent, string child) => IsChildPath(parent, child) && !PathsEqual(parent, child);
    private static bool IsChildPath(string parent, string child) => Path.GetFullPath(child).StartsWith(Path.GetFullPath(parent).TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase);
    private static bool PathsEqual(string first, string second) => string.Equals(Path.GetFullPath(first).TrimEnd(Path.DirectorySeparatorChar), Path.GetFullPath(second).TrimEnd(Path.DirectorySeparatorChar), StringComparison.OrdinalIgnoreCase);
    private static Version HostVersion() => typeof(PluginManager).Assembly.GetName().Version ?? new Version(1, 0);
    private void OnPluginsChanged() => PluginsChanged?.Invoke(this, EventArgs.Empty);
    private static PluginInfo InvalidInfo(string path, string message) => new(new PluginManifest { Id = Path.GetFileName(path), Name = Path.GetFileName(path) }, path, string.Empty, PluginLoadStatus.Failed, message, false, []);
    private sealed record PluginCandidate(PluginInfo Info, string? PluginTypeName = null);
    private sealed record ContributionCounts(int Providers, int Panels, int Commands, int Exporters, int Diagrams, int Analyzers, int VisualActions);
    private sealed record LoadedPluginHandle(string Id, IReadOnlyList<IDBPilotPlugin> Instances, PluginContributions Contributions);
}
