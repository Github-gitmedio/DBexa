namespace DBPilot.Presentation.Services;

public sealed record VisualQueryTable(string Schema, string Name, string Alias);
public sealed record VisualQueryColumn(string TableAlias, string Name, string? OutputAlias = null, string? Aggregate = null);
public sealed record VisualQueryJoin(string LeftAlias, string LeftColumn, string RightAlias, string RightColumn, string Kind = "INNER");
public sealed record VisualQueryFilter(string TableAlias, string Column, string Operator, string ParameterName, string Connector = "AND");
public sealed record VisualQueryOrder(string TableAlias, string Column, bool Descending = false);
public sealed record VisualQueryDefinition(
    IReadOnlyList<VisualQueryTable> Tables,
    IReadOnlyList<VisualQueryColumn> Columns,
    IReadOnlyList<VisualQueryJoin> Joins,
    IReadOnlyList<VisualQueryFilter> Filters,
    IReadOnlyList<VisualQueryOrder> OrderBy,
    int? Limit = null);

/// <summary>Genera SQL PostgreSQL estructural y parametrizado desde el constructor visual.</summary>
public static class VisualQueryBuilderService
{
    private static readonly HashSet<string> JoinKinds = new(StringComparer.OrdinalIgnoreCase)
        { "INNER", "LEFT", "RIGHT", "FULL", "CROSS" };
    private static readonly HashSet<string> Operators = new(StringComparer.OrdinalIgnoreCase)
        { "=", "<>", ">", ">=", "<", "<=", "LIKE", "ILIKE", "IS NULL", "IS NOT NULL", "IN" };
    private static readonly HashSet<string> Aggregates = new(StringComparer.OrdinalIgnoreCase)
        { "COUNT", "SUM", "AVG", "MIN", "MAX", "JSONB_AGG", "ARRAY_AGG" };

    public static string Build(VisualQueryDefinition definition)
    {
        if (definition.Tables.Count == 0) throw new InvalidOperationException("Agregue al menos una tabla.");
        var aliases = definition.Tables.Select(table => table.Alias).ToHashSet(StringComparer.OrdinalIgnoreCase);
        if (aliases.Count != definition.Tables.Count) throw new InvalidOperationException("Los alias de tabla deben ser únicos.");
        var select = definition.Columns.Count == 0 ? "*" : string.Join(",\n       ", definition.Columns.Select(column =>
        {
            RequireAlias(column.TableAlias, aliases);
            var expression = $"{Q(column.TableAlias)}.{Q(column.Name)}";
            if (!string.IsNullOrWhiteSpace(column.Aggregate))
            {
                if (!Aggregates.Contains(column.Aggregate)) throw new InvalidOperationException($"Agregado no admitido: {column.Aggregate}");
                expression = $"{column.Aggregate.ToUpperInvariant()}({expression})";
            }
            return string.IsNullOrWhiteSpace(column.OutputAlias) ? expression : $"{expression} AS {Q(column.OutputAlias)}";
        }));

        var first = definition.Tables[0];
        var sql = $"SELECT {select}\nFROM {Q(first.Schema)}.{Q(first.Name)} AS {Q(first.Alias)}";
        foreach (var join in definition.Joins)
        {
            RequireAlias(join.LeftAlias, aliases); RequireAlias(join.RightAlias, aliases);
            var table = definition.Tables.FirstOrDefault(item => item.Alias.Equals(join.RightAlias, StringComparison.OrdinalIgnoreCase))
                        ?? throw new InvalidOperationException($"No existe el alias {join.RightAlias}.");
            var kind = JoinKinds.Contains(join.Kind) ? join.Kind.ToUpperInvariant() : "INNER";
            sql += $"\n{kind} JOIN {Q(table.Schema)}.{Q(table.Name)} AS {Q(table.Alias)}";
            if (kind != "CROSS") sql += $" ON {Q(join.LeftAlias)}.{Q(join.LeftColumn)} = {Q(join.RightAlias)}.{Q(join.RightColumn)}";
        }
        if (definition.Tables.Count > definition.Joins.Count + 1)
            throw new InvalidOperationException("Todas las tablas deben estar conectadas mediante JOIN.");
        if (definition.Filters.Count > 0)
        {
            sql += "\nWHERE ";
            for (var index = 0; index < definition.Filters.Count; index++)
            {
                var filter = definition.Filters[index];
                RequireAlias(filter.TableAlias, aliases);
                if (!Operators.Contains(filter.Operator)) throw new InvalidOperationException($"Operador no admitido: {filter.Operator}");
                if (index > 0) sql += filter.Connector.Equals("OR", StringComparison.OrdinalIgnoreCase) ? "\n   OR " : "\n  AND ";
                sql += $"{Q(filter.TableAlias)}.{Q(filter.Column)} {filter.Operator.ToUpperInvariant()}";
                if (!filter.Operator.Contains("NULL", StringComparison.OrdinalIgnoreCase))
                    sql += $" :{NormalizeParameter(filter.ParameterName)}";
            }
        }
        if (definition.Columns.Any(column => !string.IsNullOrWhiteSpace(column.Aggregate)))
        {
            var groupColumns = definition.Columns.Where(column => string.IsNullOrWhiteSpace(column.Aggregate))
                .Select(column => $"{Q(column.TableAlias)}.{Q(column.Name)}").ToArray();
            if (groupColumns.Length > 0) sql += $"\nGROUP BY {string.Join(", ", groupColumns)}";
        }
        if (definition.OrderBy.Count > 0)
            sql += "\nORDER BY " + string.Join(", ", definition.OrderBy.Select(order =>
                $"{Q(order.TableAlias)}.{Q(order.Column)}{(order.Descending ? " DESC" : string.Empty)}"));
        if (definition.Limit is > 0) sql += $"\nLIMIT {definition.Limit.Value}";
        return sql + ";";
    }

    private static void RequireAlias(string alias, IReadOnlySet<string> aliases)
    {
        if (!aliases.Contains(alias)) throw new InvalidOperationException($"No existe el alias {alias}.");
    }
    private static string Q(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
    private static string NormalizeParameter(string value)
    {
        value = value.Trim().TrimStart(':');
        if (string.IsNullOrWhiteSpace(value) || value.Any(character => !char.IsLetterOrDigit(character) && character != '_'))
            throw new InvalidOperationException("El nombre del parámetro no es válido.");
        return value;
    }
}
