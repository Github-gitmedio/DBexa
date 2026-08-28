using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Diagrams;

public sealed record GenerateERDiagramCommand(
    DatabaseConnection Connection,
    string Database,
    ERDiagramScope Scope,
    string? Schema = null,
    string? Table = null) : ICommand<ERDiagramResult>;

public sealed class GenerateERDiagramCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<GenerateERDiagramCommand, ERDiagramResult>
{
    public async Task<ERDiagramResult> HandleAsync(GenerateERDiagramCommand command, CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(command.Connection, command.Database, cancellationToken);
        var metadataProvider = (IMetadataProvider)provider;

        var requestedSchema = command.Scope == ERDiagramScope.Schema ? command.Schema : null;
        var tableSummaries = (await provider.GetTablesAsync(requestedSchema, cancellationToken)).ToList();

        var tables = new List<DatabaseTable>();
        foreach (var summary in tableSummaries)
        {
            cancellationToken.ThrowIfCancellationRequested();
            tables.Add(await metadataProvider.GetTableDetailAsync(summary.Schema, summary.Name, cancellationToken));
        }

        var allRelationships = BuildRelationships(tables);

        if (command.Scope == ERDiagramScope.Table)
        {
            if (string.IsNullOrWhiteSpace(command.Schema) || string.IsNullOrWhiteSpace(command.Table))
                throw new ArgumentException("El diagrama de tabla requiere esquema y tabla.", nameof(command));

            var selected = Qualify(command.Schema, command.Table);
            var relatedKeys = allRelationships
                .Where(relation => SameTable(relation.FromTable, selected) || SameTable(relation.ToTable, selected))
                .SelectMany(relation => new[] { relation.FromTable, relation.ToTable })
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            relatedKeys.Add(selected);

            tables = tables.Where(table => relatedKeys.Contains(Qualify(table.Schema, table.Name))).ToList();
        }

        var included = tables.Select(table => Qualify(table.Schema, table.Name))
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        var relationships = allRelationships
            .Where(relation => included.Contains(relation.FromTable) && included.Contains(relation.ToTable))
            .ToList();

        return new ERDiagramResult(tables, relationships);
    }

    internal static List<ERRelationship> BuildRelationships(IEnumerable<DatabaseTable> tables)
    {
        var result = new List<ERRelationship>();
        foreach (var table in tables)
        {
            var source = Qualify(table.Schema, table.Name);
            var foreignKeys = table.Constraints.Where(item =>
                    item.Type == ConstraintType.ForeignKey && !string.IsNullOrWhiteSpace(item.ReferencedTable))
                .ToList();
            var foreignKeyColumns = foreignKeys.SelectMany(item => item.Columns)
                .ToHashSet(StringComparer.OrdinalIgnoreCase);
            var isJunctionTable = foreignKeys.Count >= 2 && table.Constraints.Any(candidate =>
                candidate.Type is ConstraintType.PrimaryKey or ConstraintType.Unique &&
                foreignKeyColumns.IsSubsetOf(candidate.Columns.ToHashSet(StringComparer.OrdinalIgnoreCase)));

            foreach (var fk in foreignKeys)
            {
                var target = NormalizeReferencedTable(fk.ReferencedTable!, table.Schema);
                var referencedColumns = fk.ReferencedColumns ?? [];
                if (fk.Columns.Count == 0 || referencedColumns.Count == 0)
                    continue;

                var isUniqueForeignKey = table.Constraints.Any(candidate =>
                    candidate.Type is ConstraintType.PrimaryKey or ConstraintType.Unique &&
                    candidate.Columns.ToHashSet(StringComparer.OrdinalIgnoreCase)
                        .SetEquals(fk.Columns));
                var optional = fk.Columns.Any(columnName =>
                    table.Columns.FirstOrDefault(column =>
                        string.Equals(column.Name, columnName, StringComparison.OrdinalIgnoreCase))?.IsNullable == true);
                result.Add(new ERRelationship(
                    source,
                    string.Join(", ", fk.Columns),
                    target,
                    string.Join(", ", referencedColumns),
                    isJunctionTable ? "N:N" : isUniqueForeignKey ? "1:1" : "1:N",
                    fk.Name,
                    fk.DeleteAction,
                    fk.UpdateAction,
                    optional,
                    isJunctionTable));
            }
        }

        return result;
    }

    private static string NormalizeReferencedTable(string referencedTable, string sourceSchema)
    {
        var value = referencedTable.Trim();
        if (!value.Contains('.'))
            return Qualify(sourceSchema, Unquote(value));

        var separator = value.IndexOf('.');
        return Qualify(Unquote(value[..separator]), Unquote(value[(separator + 1)..]));
    }

    private static string Qualify(string schema, string table) => $"{schema}.{table}";

    private static bool SameTable(string left, string right) =>
        string.Equals(left, right, StringComparison.OrdinalIgnoreCase);

    private static string Unquote(string identifier) => identifier.Trim().Trim('"').Replace("\"\"", "\"");
}
