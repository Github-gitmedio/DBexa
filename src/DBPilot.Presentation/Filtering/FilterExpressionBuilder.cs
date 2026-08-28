using System.Globalization;

namespace DBPilot.Presentation.Filtering;

/// <summary>
/// Walks a FilterGroupNode tree to produce either a human-readable SQL-like preview string or a
/// System.Data.DataView.RowFilter-compatible expression. RowFilter's own DataColumn expression
/// grammar doesn't natively support BETWEEN, STARTS WITH/ENDS WITH, or date functions like
/// TODAY/LAST N DAYS - those are translated here into equivalent native syntax. BuildRowFilter
/// validates every literal and throws FormatException on anything unparsable so the dialog can
/// show that as a validation message, instead of letting a malformed string reach
/// DataView.RowFilter directly, which throws an ungraceful EvaluateException.
/// BuildPreview is deliberately lenient (never throws) so it can update live on every keystroke,
/// including mid-edit/incomplete values.
/// </summary>
public static class FilterExpressionBuilder
{
    public static string BuildPreview(FilterGroupNode root) => RenderGroup(root, isRoot: true, forRowFilter: false);

    public static string BuildRowFilter(FilterGroupNode root) => RenderGroup(root, isRoot: true, forRowFilter: true);

    private static string RenderGroup(FilterGroupNode group, bool isRoot, bool forRowFilter)
    {
        var parts = group.Children
            .Select(child => new RenderedPart(
                RenderNode(child, forRowFilter),
                child is FilterGroupNode nested
                    ? nested.Logic
                    : group.Logic))
            .Where(part => part.Text.Length > 0)
            .ToList();

        if (parts.Count == 0)
            return string.Empty;

        var joined = JoinParts(parts);

        // Root is never wrapped (nothing outside it to disambiguate against); every nested
        // group always is, regardless of its own child count, so precedence against the
        // parent's own AND/OR is never ambiguous.
        return isRoot || parts.Count == 1 ? joined : $"({joined})";
    }

    private static string JoinParts(IReadOnlyList<RenderedPart> parts)
    {
        if (parts.Count == 1)
            return parts[0].Text;

        var connectors = parts.Skip(1).Select(part => part.Connector).Distinct().ToList();
        if (connectors.Count == 1)
        {
            var keyword = connectors[0] == FilterLogic.And ? "AND" : "OR";
            return string.Join($" {keyword} ", parts.Select(part => part.Text));
        }

        // Con conectores mixtos se pliega de izquierda a derecha y se conserva cada paso
        // entre paréntesis. Así la vista previa no depende de la precedencia implícita de SQL.
        var expression = parts[0].Text;
        for (var index = 1; index < parts.Count; index++)
        {
            var part = parts[index];
            var keyword = part.Connector == FilterLogic.And ? "AND" : "OR";
            var combined = $"{expression} {keyword} {part.Text}";
            expression = index == parts.Count - 1 ? combined : $"({combined})";
        }

        return expression;
    }

    private sealed record RenderedPart(string Text, FilterLogic Connector);

    private static string RenderNode(object node, bool forRowFilter) => node switch
    {
        FilterGroupNode group => RenderGroup(group, isRoot: false, forRowFilter: forRowFilter),
        FilterConditionNode condition => forRowFilter ? RenderConditionRowFilter(condition) : RenderConditionPreview(condition),
        _ => string.Empty
    };

    private static string RenderConditionPreview(FilterConditionNode c)
    {
        var col = c.ColumnName;
        string V(string? v) => FormatPreviewLiteral(v, c.ColumnKind);

        return c.Operator switch
        {
            FilterOperator.Equals => $"{col} = {V(c.Value)}",
            FilterOperator.NotEquals => $"{col} <> {V(c.Value)}",
            FilterOperator.GreaterThan => $"{col} > {V(c.Value)}",
            FilterOperator.LessThan => $"{col} < {V(c.Value)}",
            FilterOperator.GreaterOrEqual => $"{col} >= {V(c.Value)}",
            FilterOperator.LessOrEqual => $"{col} <= {V(c.Value)}",
            FilterOperator.Like => $"{col} LIKE {FormatPreviewLiteral($"%{c.Value}%", ColumnDataKind.Text)}",
            FilterOperator.NotLike => $"{col} NOT LIKE {FormatPreviewLiteral($"%{c.Value}%", ColumnDataKind.Text)}",
            FilterOperator.StartsWith => $"{col} LIKE {FormatPreviewLiteral($"{c.Value}%", ColumnDataKind.Text)}",
            FilterOperator.EndsWith => $"{col} LIKE {FormatPreviewLiteral($"%{c.Value}", ColumnDataKind.Text)}",
            FilterOperator.In => $"{col} IN ({FormatInListPreview(c.Value, c.ColumnKind)})",
            FilterOperator.NotIn => $"{col} NOT IN ({FormatInListPreview(c.Value, c.ColumnKind)})",
            FilterOperator.Between => $"{col} BETWEEN {V(c.Value)} AND {V(c.Value2)}",
            FilterOperator.IsNull => $"{col} IS NULL",
            FilterOperator.IsNotNull => $"{col} IS NOT NULL",
            FilterOperator.IsEmpty => $"{col} = ''",
            FilterOperator.IsNotEmpty => $"{col} <> ''",
            FilterOperator.Today => $"{col} = TODAY()",
            FilterOperator.LastNDays => $"{col} >= LAST {c.Value} DAYS",
            _ => $"{col} {OperatorCatalog.DisplayText(c.Operator)} {V(c.Value)}"
        };
    }

    private static string FormatPreviewLiteral(string? value, ColumnDataKind kind)
    {
        value ??= string.Empty;
        return kind switch
        {
            ColumnDataKind.Text => $"'{value.Replace("'", "''")}'",
            ColumnDataKind.Date => value.Length == 0 ? "?" : $"#{value}#",
            _ => value.Length == 0 ? "?" : value
        };
    }

    private static string FormatInListPreview(string? value, ColumnDataKind kind)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;
        var items = value.Split(',').Select(v => FormatPreviewLiteral(v.Trim(), kind));
        return string.Join(", ", items);
    }

    private static string RenderConditionRowFilter(FilterConditionNode c)
    {
        var col = $"[{c.ColumnName}]";
        var textCol = $"Convert([{c.ColumnName}], 'System.String')";

        switch (c.Operator)
        {
            case FilterOperator.Equals:
                return $"{col} = {FormatLiteral(c.Value, c.ColumnKind)}";
            case FilterOperator.NotEquals:
                return $"{col} <> {FormatLiteral(c.Value, c.ColumnKind)}";
            case FilterOperator.GreaterThan:
                return $"{col} > {FormatLiteral(c.Value, c.ColumnKind)}";
            case FilterOperator.LessThan:
                return $"{col} < {FormatLiteral(c.Value, c.ColumnKind)}";
            case FilterOperator.GreaterOrEqual:
                return $"{col} >= {FormatLiteral(c.Value, c.ColumnKind)}";
            case FilterOperator.LessOrEqual:
                return $"{col} <= {FormatLiteral(c.Value, c.ColumnKind)}";
            case FilterOperator.Like:
                return $"{textCol} LIKE {FormatTextLiteral($"%{RequireValue(c.Value)}%")}";
            case FilterOperator.NotLike:
                return $"{textCol} NOT LIKE {FormatTextLiteral($"%{RequireValue(c.Value)}%")}";
            case FilterOperator.StartsWith:
                return $"{textCol} LIKE {FormatTextLiteral($"{RequireValue(c.Value)}%")}";
            case FilterOperator.EndsWith:
                return $"{textCol} LIKE {FormatTextLiteral($"%{RequireValue(c.Value)}")}";
            case FilterOperator.In:
                return $"{col} IN ({FormatInListRowFilter(c.Value, c.ColumnKind)})";
            case FilterOperator.NotIn:
                return $"{col} NOT IN ({FormatInListRowFilter(c.Value, c.ColumnKind)})";
            case FilterOperator.Between:
                return $"({col} >= {FormatLiteral(c.Value, c.ColumnKind)} AND {col} <= {FormatLiteral(c.Value2, c.ColumnKind)})";
            case FilterOperator.Today:
            {
                var today = DateTime.Today;
                var tomorrow = today.AddDays(1);
                return $"({col} >= {FormatDateLiteral(today)} AND {col} < {FormatDateLiteral(tomorrow)})";
            }
            case FilterOperator.LastNDays:
            {
                var days = RequireInt(c.Value);
                var since = DateTime.Today.AddDays(-days);
                return $"{col} >= {FormatDateLiteral(since)}";
            }
            case FilterOperator.IsNull:
                return $"{col} IS NULL";
            case FilterOperator.IsNotNull:
                return $"{col} IS NOT NULL";
            case FilterOperator.IsEmpty:
                return $"{textCol} = ''";
            case FilterOperator.IsNotEmpty:
                return $"{textCol} <> ''";
            default:
                throw new FormatException($"Unsupported operator '{c.Operator}'.");
        }
    }

    private static string FormatLiteral(string? value, ColumnDataKind kind) => kind switch
    {
        ColumnDataKind.Text => FormatTextLiteral(RequireValue(value)),
        ColumnDataKind.Numeric => FormatNumericLiteral(value),
        ColumnDataKind.Date => FormatDateLiteral(ParseDate(value)),
        ColumnDataKind.Boolean => FormatBooleanLiteral(value),
        _ => FormatTextLiteral(RequireValue(value))
    };

    private static string RequireValue(string? value)
    {
        if (string.IsNullOrEmpty(value))
            throw new FormatException("A value is required.");
        return value;
    }

    private static string FormatTextLiteral(string value) => $"'{value.Replace("'", "''")}'";

    private static string FormatNumericLiteral(string? value)
    {
        var text = RequireValue(value);
        if (!double.TryParse(text, NumberStyles.Float | NumberStyles.AllowThousands, CultureInfo.InvariantCulture, out _))
            throw new FormatException($"'{text}' is not a valid number.");
        return text;
    }

    private static DateTime ParseDate(string? value)
    {
        var text = RequireValue(value);
        if (!DateTime.TryParse(text, CultureInfo.InvariantCulture, DateTimeStyles.None, out var date))
            throw new FormatException($"'{text}' is not a valid date.");
        return date;
    }

    private static string FormatDateLiteral(DateTime date) => $"#{date:yyyy-MM-dd}#";

    private static string FormatBooleanLiteral(string? value)
    {
        var text = RequireValue(value);
        if (!bool.TryParse(text, out var b))
            throw new FormatException($"'{text}' is not a valid boolean.");
        return b ? "True" : "False";
    }

    private static int RequireInt(string? value)
    {
        var text = RequireValue(value);
        if (!int.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var n))
            throw new FormatException($"'{text}' is not a valid number of days.");
        return n;
    }

    private static string FormatInListRowFilter(string? value, ColumnDataKind kind)
    {
        var text = RequireValue(value);
        var items = text.Split(',').Select(v => v.Trim()).Where(v => v.Length > 0).ToList();
        if (items.Count == 0)
            throw new FormatException("IN requires at least one value.");
        return string.Join(", ", items.Select(v => FormatLiteral(v, kind)));
    }
}
