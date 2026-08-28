using System.Text;

namespace DBPilot.Presentation.Sql.Semantics;

internal enum PostgresTypeCategory
{
    Unknown,
    Boolean,
    Numeric,
    Text,
    Temporal,
    Interval,
    Uuid,
    Json,
    Binary,
    Network,
    Array,
    Range,
    Custom
}

/// <summary>Compatibilidad práctica de tipos PostgreSQL para diagnóstico estático.</summary>
internal static class PostgresTypeSystem
{
    private static readonly HashSet<string> Numeric = new(StringComparer.OrdinalIgnoreCase)
    {
        "smallint", "int2", "integer", "int", "int4", "bigint", "int8", "numeric",
        "decimal", "real", "float4", "double precision", "float8", "money", "smallserial",
        "serial", "bigserial"
    };

    private static readonly HashSet<string> Text = new(StringComparer.OrdinalIgnoreCase)
    {
        "text", "character", "char", "bpchar", "character varying", "varchar", "name", "citext", "unknown"
    };

    private static readonly HashSet<string> Temporal = new(StringComparer.OrdinalIgnoreCase)
    {
        "date", "time", "time without time zone", "time with time zone", "timetz",
        "timestamp", "timestamp without time zone", "timestamp with time zone", "timestamptz"
    };

    public static string Normalize(string? type)
    {
        if (string.IsNullOrWhiteSpace(type)) return string.Empty;
        var source = type.Trim().Replace("\"", string.Empty, StringComparison.Ordinal).ToLowerInvariant();
        var builder = new StringBuilder(source.Length);
        var depth = 0;
        foreach (var character in source)
        {
            if (character == '(') { depth++; continue; }
            if (character == ')') { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0) builder.Append(character);
        }
        var normalized = string.Join(' ', builder.ToString().Split((char[]?)null,
            StringSplitOptions.RemoveEmptyEntries));
        var dot = normalized.LastIndexOf('.');
        return dot >= 0 ? normalized[(dot + 1)..] : normalized;
    }

    public static PostgresTypeCategory Category(string? type)
    {
        var normalized = Normalize(type);
        if (normalized.Length == 0 || normalized is "unknown" or "null") return PostgresTypeCategory.Unknown;
        if (normalized.EndsWith("[]", StringComparison.Ordinal)) return PostgresTypeCategory.Array;
        if (Numeric.Contains(normalized)) return PostgresTypeCategory.Numeric;
        if (Text.Contains(normalized)) return PostgresTypeCategory.Text;
        if (normalized is "boolean" or "bool") return PostgresTypeCategory.Boolean;
        if (Temporal.Contains(normalized)) return PostgresTypeCategory.Temporal;
        if (normalized == "interval") return PostgresTypeCategory.Interval;
        if (normalized == "uuid") return PostgresTypeCategory.Uuid;
        if (normalized is "json" or "jsonb" or "xml") return PostgresTypeCategory.Json;
        if (normalized == "bytea") return PostgresTypeCategory.Binary;
        if (normalized is "inet" or "cidr" or "macaddr" or "macaddr8") return PostgresTypeCategory.Network;
        if (normalized.EndsWith("range", StringComparison.Ordinal)) return PostgresTypeCategory.Range;
        return PostgresTypeCategory.Custom;
    }

    public static bool CanPassArgument(string? actual, string? expected)
    {
        var actualType = Normalize(actual);
        var expectedType = Normalize(expected);
        if (actualType.Length == 0 || expectedType.Length == 0 || actualType is "unknown" or "null") return true;
        if (expectedType.StartsWith("any", StringComparison.Ordinal)
            || expectedType is "record" or "cstring" or "internal") return true;
        if (string.Equals(actualType, expectedType, StringComparison.OrdinalIgnoreCase)) return true;

        var actualCategory = Category(actualType);
        var expectedCategory = Category(expectedType);
        if (actualCategory == PostgresTypeCategory.Numeric && expectedCategory == PostgresTypeCategory.Numeric)
            return NumericRank(actualType) <= NumericRank(expectedType);
        if (actualCategory == PostgresTypeCategory.Text && expectedCategory == PostgresTypeCategory.Text) return true;
        if (actualCategory == PostgresTypeCategory.Temporal && expectedCategory == PostgresTypeCategory.Temporal) return true;
        return false;
    }

    public static bool CanCompare(string? left, string? right)
    {
        var leftType = Normalize(left);
        var rightType = Normalize(right);
        if (leftType.Length == 0 || rightType.Length == 0 || leftType is "unknown" or "null" || rightType is "unknown" or "null")
            return true;
        if (string.Equals(leftType, rightType, StringComparison.OrdinalIgnoreCase)) return true;
        var leftCategory = Category(leftType);
        var rightCategory = Category(rightType);
        if (leftCategory == PostgresTypeCategory.Custom || rightCategory == PostgresTypeCategory.Custom)
            return true; // domains/enums: sin catálogo de casts no se emite un falso positivo.
        return leftCategory == rightCategory
               && leftCategory is PostgresTypeCategory.Numeric or PostgresTypeCategory.Text or PostgresTypeCategory.Temporal;
    }

    public static bool CanUnion(string? left, string? right)
        => CanCompare(left, right);

    /// <summary>
    /// Calcula un tipo común conservador para expresiones CASE, arreglos y
    /// operadores. Los valores NULL/unknown no fuerzan un tipo y nunca se inventan
    /// conversiones entre categorías PostgreSQL incompatibles.
    /// </summary>
    public static string? CommonType(IEnumerable<string?> candidates)
    {
        var types = candidates
            .Where(type => !string.IsNullOrWhiteSpace(type))
            .Select(type => (Original: type!, Normalized: Normalize(type)))
            .Where(type => type.Normalized is not "" and not "unknown" and not "null")
            .ToList();
        if (types.Count == 0) return null;
        if (types.All(type => string.Equals(type.Normalized, types[0].Normalized,
                StringComparison.OrdinalIgnoreCase)))
            return types[0].Original;

        var categories = types.Select(type => Category(type.Normalized)).Distinct().ToList();
        if (categories.Count != 1) return null;
        return categories[0] switch
        {
            PostgresTypeCategory.Numeric => types
                .OrderByDescending(type => NumericRank(type.Normalized)).First().Original,
            PostgresTypeCategory.Text => "text",
            PostgresTypeCategory.Temporal when types.All(type => CanCompare(type.Normalized, types[0].Normalized))
                => types[0].Original,
            _ => null
        };
    }

    public static bool IsBoolean(string? type) => Category(type) is PostgresTypeCategory.Boolean or PostgresTypeCategory.Unknown;
    public static bool IsText(string? type) => Category(type) is PostgresTypeCategory.Text or PostgresTypeCategory.Unknown;
    public static bool IsNumeric(string? type) => Category(type) is PostgresTypeCategory.Numeric or PostgresTypeCategory.Unknown;

    private static int NumericRank(string type) => Normalize(type) switch
    {
        "smallint" or "int2" => 1,
        "integer" or "int" or "int4" or "smallserial" or "serial" => 2,
        "bigint" or "int8" or "bigserial" => 3,
        "numeric" or "decimal" or "money" => 4,
        "real" or "float4" => 5,
        "double precision" or "float8" => 6,
        _ => 10
    };
}
