namespace DBPilot.Plugins;

public sealed class PluginRegistry : IPluginRegistry
{
    private readonly List<ProviderRegistration> _providers = [];
    private readonly List<PanelDescriptor> _panels = [];
    private readonly List<CommandDescriptor> _commands = [];
    private readonly List<PluginVisualActionDescriptor> _visualActions = [];
    private readonly List<ExporterDescriptor> _exporters = [];
    private readonly List<DiagramDescriptor> _diagrams = [];
    private readonly List<AnalyzerDescriptor> _analyzers = [];

    public event EventHandler? Changed;

    public void RegisterProvider(ProviderRegistration registration) { _providers.Add(registration); OnChanged(); }
    public void RegisterPanel(PanelDescriptor panel) { _panels.Add(panel); OnChanged(); }
    public void RegisterCommand(CommandDescriptor command) { _commands.Add(command); OnChanged(); }
    public void RegisterVisualAction(PluginVisualActionDescriptor action) { _visualActions.Add(action); OnChanged(); }
    public void RegisterExporter(ExporterDescriptor exporter) { _exporters.Add(exporter); OnChanged(); }
    public void RegisterDiagram(DiagramDescriptor diagram) { _diagrams.Add(diagram); OnChanged(); }
    public void RegisterAnalyzer(AnalyzerDescriptor analyzer) { _analyzers.Add(analyzer); OnChanged(); }

    public IReadOnlyList<ProviderRegistration> Providers => _providers;
    public IReadOnlyList<PanelDescriptor> Panels => _panels;
    public IReadOnlyList<CommandDescriptor> Commands => _commands;
    public IReadOnlyList<PluginVisualActionDescriptor> VisualActions => _visualActions;
    public IReadOnlyList<ExporterDescriptor> Exporters => _exporters;
    public IReadOnlyList<DiagramDescriptor> Diagrams => _diagrams;
    public IReadOnlyList<AnalyzerDescriptor> Analyzers => _analyzers;

    public void RemoveContributions(PluginContributions contributions)
    {
        RemoveRange(_providers, contributions.Providers);
        RemoveRange(_panels, contributions.Panels);
        RemoveRange(_commands, contributions.Commands);
        RemoveRange(_visualActions, contributions.VisualActions);
        RemoveRange(_exporters, contributions.Exporters);
        RemoveRange(_diagrams, contributions.Diagrams);
        RemoveRange(_analyzers, contributions.Analyzers);
        OnChanged();
    }

    private static void RemoveRange<T>(List<T> target, IReadOnlyList<T> items)
    {
        foreach (var item in items)
            target.Remove(item);
    }

    private void OnChanged() => Changed?.Invoke(this, EventArgs.Empty);
}
