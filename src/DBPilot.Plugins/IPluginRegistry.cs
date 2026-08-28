namespace DBPilot.Plugins;

/// <summary>
/// Single point plugins use to contribute new providers, panels, commands,
/// exporters, diagrams and analyzers to the host application.
/// </summary>
public interface IPluginRegistry
{
    event EventHandler? Changed;
    void RegisterProvider(ProviderRegistration registration);
    void RegisterPanel(PanelDescriptor panel);
    void RegisterCommand(CommandDescriptor command);
    /// <summary>Registra una acción visual declarativa en una superficie soportada por DBPilot.</summary>
    void RegisterVisualAction(PluginVisualActionDescriptor action);
    void RegisterExporter(ExporterDescriptor exporter);
    void RegisterDiagram(DiagramDescriptor diagram);
    void RegisterAnalyzer(AnalyzerDescriptor analyzer);

    IReadOnlyList<ProviderRegistration> Providers { get; }
    IReadOnlyList<PanelDescriptor> Panels { get; }
    IReadOnlyList<CommandDescriptor> Commands { get; }
    IReadOnlyList<PluginVisualActionDescriptor> VisualActions { get; }
    IReadOnlyList<ExporterDescriptor> Exporters { get; }
    IReadOnlyList<DiagramDescriptor> Diagrams { get; }
    IReadOnlyList<AnalyzerDescriptor> Analyzers { get; }

    /// <summary>Retira aportes pertenecientes a un complemento descargado.</summary>
    void RemoveContributions(PluginContributions contributions);
}
