using DBPilot.Application.Scripting;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

/// <summary>
/// Loads the complete recreatable DDL shown by Table Properties: the selected table plus
/// triggers, policies and every descendant partition. It is intentionally lazy because a
/// partition tree can contain many catalog objects.
/// </summary>
public sealed record LoadCompleteTableDefinitionCommand(
    DatabaseConnection Connection,
    string Database,
    string Schema,
    string Table) : ICommand<string>;

public sealed class LoadCompleteTableDefinitionCommandHandler(
    IConnectionSessionManager sessions,
    ITableScriptGenerator scriptGenerator)
    : ICommandHandler<LoadCompleteTableDefinitionCommand, string>
{
    public async Task<string> HandleAsync(
        LoadCompleteTableDefinitionCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection, command.Database, cancellationToken);
        var metadata = (IMetadataProvider)provider;
        var scripts = new List<string>();
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        await AppendTableTreeAsync(metadata, command.Schema, command.Table, scripts, visited, cancellationToken);
        return string.Join($"{Environment.NewLine}{Environment.NewLine}", scripts.Where(script => !string.IsNullOrWhiteSpace(script)));
    }

    private async Task AppendTableTreeAsync(
        IMetadataProvider metadata,
        string schema,
        string tableName,
        ICollection<string> scripts,
        ISet<string> visited,
        CancellationToken cancellationToken)
    {
        var qualifiedName = $"{schema}.{tableName}";
        if (!visited.Add(qualifiedName)) return;

        var table = await metadata.GetTableDetailAsync(schema, tableName, cancellationToken);
        table.Triggers = (await metadata.GetTriggersAsync(schema, tableName, cancellationToken)).ToList();
        table.Policies = (await metadata.GetPoliciesAsync(schema, tableName, cancellationToken)).ToList();
        scripts.Add(scriptGenerator.GenerateCreateScript(table));

        var partitions = await metadata.GetPartitionsAsync(schema, tableName, cancellationToken);
        foreach (var partition in partitions.OrderBy(item => item.Schema).ThenBy(item => item.Name))
            await AppendTableTreeAsync(metadata, partition.Schema, partition.Name, scripts, visited, cancellationToken);
    }
}
