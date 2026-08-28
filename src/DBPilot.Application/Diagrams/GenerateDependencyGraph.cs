using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Diagrams;

public sealed record GenerateDependencyGraphCommand(DatabaseConnection Connection, string Schema) : ICommand<DependencyGraphResult>;

public sealed class GenerateDependencyGraphCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<GenerateDependencyGraphCommand, DependencyGraphResult>
{
    public async Task<DependencyGraphResult> HandleAsync(GenerateDependencyGraphCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectAsync(command.Connection, cancellationToken);
        var metadataProvider = (IMetadataProvider)provider;

        var nodes = new List<DependencyNode>();
        var edges = new List<DependencyEdge>();

        var tables = await provider.GetTablesAsync(command.Schema, cancellationToken);
        foreach (var table in tables)
        {
            nodes.Add(new DependencyNode(table.Schema, table.Name, nameof(ObjectType.Table)));
        }

        var views = await provider.GetViewsAsync(command.Schema, cancellationToken);
        foreach (var view in views)
        {
            nodes.Add(new DependencyNode(view.Schema, view.Name, nameof(ObjectType.View)));

            var detail = await metadataProvider.GetViewDetailAsync(view.Schema, view.Name, cancellationToken);
            foreach (var referencedTable in tables.Where(t => detail.Definition.Contains(t.Name, StringComparison.OrdinalIgnoreCase)))
            {
                edges.Add(new DependencyEdge($"{view.Schema}.{view.Name}", $"{referencedTable.Schema}.{referencedTable.Name}"));
            }
        }

        return new DependencyGraphResult(nodes, edges);
    }
}
