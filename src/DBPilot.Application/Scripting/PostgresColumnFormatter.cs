using DBPilot.Domain.Entities;

namespace DBPilot.Application.Scripting;

/// <summary>Shared column-to-DDL formatting used by both the CREATE TABLE script and the ALTER TABLE builder.</summary>
internal static class PostgresColumnFormatter
{
    private static readonly HashSet<string> ReservedWords = new(StringComparer.OrdinalIgnoreCase)
    {
        "all", "analyse", "analyze", "and", "any", "array", "as", "asc", "asymmetric",
        "authorization", "binary", "both", "case", "cast", "check", "collate", "column",
        "constraint", "create", "current_catalog", "current_date", "current_role", "current_time",
        "current_timestamp", "current_user", "default", "deferrable", "desc", "distinct", "do",
        "else", "end", "except", "false", "fetch", "for", "foreign", "from", "grant", "group",
        "having", "in", "initially", "intersect", "into", "lateral", "leading", "limit", "localtime",
        "localtimestamp", "new", "not", "null", "off", "offset", "old", "on", "only", "or", "order",
        "placing", "primary", "references", "returning", "select", "session_user", "some", "symmetric",
        "table", "then", "to", "trailing", "true", "union", "unique", "user", "using", "variadic",
        "when", "where", "window", "with"
    };

    public static string FormatInlineDefinition(DatabaseColumn column, bool minimalIdentifierQuoting = false)
    {
        var parts = new List<string>
        {
            minimalIdentifierQuoting ? FormatDdlIdentifier(column.Name) : Quote(column.Name),
            FormatDataType(column)
        };

        if (!string.IsNullOrWhiteSpace(column.ForeignOptionsDefinition))
            parts.Add($"OPTIONS ({column.ForeignOptionsDefinition})");

        if (!string.IsNullOrWhiteSpace(column.Collation))
            parts.Add($"COLLATE {column.Collation}");

        if (!string.IsNullOrWhiteSpace(column.Storage))
            parts.Add($"STORAGE {column.Storage.ToUpperInvariant()}");

        if (!string.IsNullOrWhiteSpace(column.GeneratedExpression))
            parts.Add($"GENERATED ALWAYS AS ({column.GeneratedExpression}) {column.GeneratedKind ?? "STORED"}");
        else if (column.IsIdentity)
            parts.Add($"GENERATED {column.IdentityGeneration ?? "BY DEFAULT"} AS IDENTITY");
        else if (!string.IsNullOrWhiteSpace(column.DefaultValue))
            parts.Add($"DEFAULT {column.DefaultValue}");

        parts.Add(column.IsNullable ? "NULL" : "NOT NULL");

        return string.Join(" ", parts);
    }

    public static string FormatDataType(DatabaseColumn column)
    {
        var type = column.DataType;
        if (string.IsNullOrWhiteSpace(type))
            return type;

        // Tipos con longitud: char/varchar/bit (y sus formas de information_schema).
        // Antes esto sólo matcheaba si el tipo contenía "character", pero el catálogo
        // guarda "varchar"/"char"/"bit" → varchar(255), char(10) y bit(8) perdían el (n).
        if (column.MaxLength is > 0 && IsLengthType(type))
            return $"{type}({column.MaxLength})";

        // Numéricos con precisión y escala opcional: numeric/decimal.
        if (column.NumericPrecision is > 0 && IsNumericType(type))
            return column.NumericScale is > 0
                ? $"{type}({column.NumericPrecision},{column.NumericScale})"
                : $"{type}({column.NumericPrecision})";

        // Tipos temporales con precisión (sin escala): time/timetz/timestamp/timestamptz/interval.
        // Antes la precisión se aplicaba solo a numeric/decimal, así que timestamp(3) la perdía.
        if (column.NumericPrecision is > 0 && IsTimePrecisionType(type))
            return $"{type}({column.NumericPrecision})";

        return type;
    }

    private static bool IsLengthType(string dataType)
    {
        var t = dataType.Trim().ToLowerInvariant();
        return t is "char" or "character" or "varchar" or "character varying"
            or "bit" or "bit varying" or "varbit";
    }

    private static bool IsNumericType(string dataType)
    {
        var t = dataType.Trim().ToLowerInvariant();
        return t is "numeric" or "decimal";
    }

    private static bool IsTimePrecisionType(string dataType)
    {
        var t = dataType.Trim().ToLowerInvariant();
        return t is "time" or "time without time zone" or "timetz" or "time with time zone"
            or "timestamp" or "timestamp without time zone" or "timestamptz" or "timestamp with time zone"
            or "interval";
    }

    public static string Quote(string identifier) => $"\"{identifier.Replace("\"", "\"\"")}\"";

    /// <summary>
    /// Matches PostgreSQL's readable DDL style: ordinary lowercase identifiers remain
    /// unquoted, while reserved words, mixed case and special characters stay safely quoted.
    /// </summary>
    public static string FormatDdlIdentifier(string identifier)
    {
        if (string.IsNullOrWhiteSpace(identifier)) return Quote(identifier);
        var isSimple = (identifier[0] == '_' || identifier[0] is >= 'a' and <= 'z') &&
            identifier.Skip(1).All(character => character == '_' || character == '$' ||
                character is >= 'a' and <= 'z' || char.IsDigit(character));
        return isSimple && !ReservedWords.Contains(identifier) ? identifier : Quote(identifier);
    }

    public static string QuoteLiteral(string value) => $"'{value.Replace("'", "''")}'";
}
