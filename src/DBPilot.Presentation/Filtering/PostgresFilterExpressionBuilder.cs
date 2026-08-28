using System.Globalization;

namespace DBPilot.Presentation.Filtering;

/// <summary>
/// Convierte el árbol común del filtro en un predicado PostgreSQL. Los identificadores y
/// literales se escapan y los valores se validan según la familia del tipo antes de ejecutar.
/// </summary>
public static class PostgresFilterExpressionBuilder
{
    public static string Build(FilterGroupNode root) => RenderGroup(root, isRoot: true);

    private static string RenderGroup(FilterGroupNode group, bool isRoot)
    {
        var parts = group.Children
            .Select(child => new RenderedPart(
                RenderNode(child),
                child is FilterGroupNode nested
                    ? nested.Logic
                    : group.Logic))
            .Where(part => part.Text.Length > 0)
            .ToList();
        if (parts.Count == 0) return string.Empty;
        var joined = JoinParts(parts);
        // Un grupo con una sola condición no necesita paréntesis. Eliminarlos hace que la
        // sentencia mostrada sea idéntica a la intención del usuario (A OR B), sin ruido.
        return isRoot || parts.Count == 1 ? joined : $"({joined})";
    }

    private static string JoinParts(IReadOnlyList<RenderedPart> parts)
    {
        if (parts.Count == 1)
            return parts[0].Text;

        var connectors = parts.Skip(1).Select(part => part.Connector).Distinct().ToList();
        if (connectors.Count == 1)
        {
            var separator = connectors[0] == FilterLogic.And ? " AND " : " OR ";
            return string.Join(separator, parts.Select(part => part.Text));
        }

        var expression = parts[0].Text;
        for (var index = 1; index < parts.Count; index++)
        {
            var part = parts[index];
            var separator = part.Connector == FilterLogic.And ? "AND" : "OR";
            var combined = $"{expression} {separator} {part.Text}";
            expression = index == parts.Count - 1 ? combined : $"({combined})";
        }

        return expression;
    }

    private sealed record RenderedPart(string Text, FilterLogic Connector);

    private static string RenderNode(object node) => node switch
    {
        FilterGroupNode group => RenderGroup(group, isRoot: false),
        FilterConditionNode condition => RenderCondition(condition),
        _ => string.Empty
    };

    private static string RenderCondition(FilterConditionNode condition)
    {
        var column = QuoteIdentifier(condition.SourceColumnName ?? condition.ColumnName);
        string Literal(string? value) => FormatLiteral(value, condition.ColumnKind);
        return condition.Operator switch
        {
            FilterOperator.Equals => $"{column} = {Literal(condition.Value)}",
            FilterOperator.NotEquals => $"{column} <> {Literal(condition.Value)}",
            FilterOperator.GreaterThan => $"{column} > {Literal(condition.Value)}",
            FilterOperator.LessThan => $"{column} < {Literal(condition.Value)}",
            FilterOperator.GreaterOrEqual => $"{column} >= {Literal(condition.Value)}",
            FilterOperator.LessOrEqual => $"{column} <= {Literal(condition.Value)}",
            FilterOperator.Like => $"{column}::text ILIKE {QuoteLiteral($"%{RequireValue(condition.Value)}%")}",
            FilterOperator.NotLike => $"{column}::text NOT ILIKE {QuoteLiteral($"%{RequireValue(condition.Value)}%")}",
            FilterOperator.StartsWith => $"{column}::text ILIKE {QuoteLiteral($"{RequireValue(condition.Value)}%")}",
            FilterOperator.EndsWith => $"{column}::text ILIKE {QuoteLiteral($"%{RequireValue(condition.Value)}")}",
            FilterOperator.In => $"{column} IN ({FormatList(condition.Value, condition.ColumnKind)})",
            FilterOperator.NotIn => $"{column} NOT IN ({FormatList(condition.Value, condition.ColumnKind)})",
            FilterOperator.Between => $"{column} BETWEEN {Literal(condition.Value)} AND {Literal(condition.Value2)}",
            FilterOperator.Today => $"({column} >= CURRENT_DATE AND {column} < CURRENT_DATE + INTERVAL '1 day')",
            FilterOperator.LastNDays => $"{column} >= CURRENT_DATE - {RequireNonNegativeInteger(condition.Value)}",
            FilterOperator.IsNull => $"{column} IS NULL",
            FilterOperator.IsNotNull => $"{column} IS NOT NULL",
            FilterOperator.IsEmpty => $"{column}::text = ''",
            FilterOperator.IsNotEmpty => $"{column}::text <> ''",
            _ => throw new FormatException($"El operador {condition.Operator} no es compatible con PostgreSQL.")
        };
    }

    private static string FormatLiteral(string? value, ColumnDataKind kind) => kind switch
    {
        ColumnDataKind.Text => QuoteLiteral(RequireValue(value)),
        ColumnDataKind.Numeric => NumericLiteral(value),
        ColumnDataKind.Date => $"{QuoteLiteral(DateValue(value).ToString("yyyy-MM-dd", CultureInfo.InvariantCulture))}::date",
        ColumnDataKind.Boolean => BooleanLiteral(value),
        _ => QuoteLiteral(RequireValue(value))
    };

    private static string FormatList(string? value, ColumnDataKind kind)
    {
        var items = RequireValue(value).Split(
            [',', ';', '\r', '\n'],
            StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (items.Length == 0) throw new FormatException("Ingrese al menos un valor.");
        return string.Join(", ", items.Select(item => FormatLiteral(item, kind)));
    }

    private static string NumericLiteral(string? value)
    {
        var text = RequireValue(value);
        if (!decimal.TryParse(text, NumberStyles.Number | NumberStyles.AllowExponent,
                CultureInfo.InvariantCulture, out _))
            throw new FormatException($"'{text}' no es un número válido. Use punto para los decimales.");
        return text;
    }

    private static DateTime DateValue(string? value)
    {
        var text = RequireValue(value);
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new FormatException($"'{text}' no es una fecha válida.");
        return date;
    }

    private static string BooleanLiteral(string? value)
    {
        var text = RequireValue(value);
        if (!bool.TryParse(text, out var boolean))
            throw new FormatException("Seleccione True o False.");
        return boolean ? "TRUE" : "FALSE";
    }

    private static int RequireNonNegativeInteger(string? value)
    {
        var text = RequireValue(value);
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number) || number < 0)
            throw new FormatException("La cantidad de días debe ser un entero mayor o igual que cero.");
        return number;
    }

    private static string RequireValue(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) throw new FormatException("Ingrese un valor.");
        return value.Trim();
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";
    private static string QuoteLiteral(string value) => $"'{value.Replace("'", "''")}'";
}
