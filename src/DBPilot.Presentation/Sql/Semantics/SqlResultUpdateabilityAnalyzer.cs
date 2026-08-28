namespace DBPilot.Presentation.Sql.Semantics;

public sealed record SqlResultColumnMapping(string ResultName, string SourceName);

public sealed record SqlResultUpdateability(
    bool IsUpdatable,
    string? Schema,
    string? Table,
    string? Alias,
    bool SelectsAllColumns,
    IReadOnlyList<SqlResultColumnMapping> Columns,
    string? Reason);

/// <summary>
/// Determina si un resultado puede editarse sin adivinar el origen de las columnas. Solamente
/// acepta una relación física y proyecciones columna-a-columna; rechaza JOIN, agregados,
/// DISTINCT, conjuntos y expresiones. Los alias de salida se conservan como un mapa explícito.
/// </summary>
public static class SqlResultUpdateabilityAnalyzer
{
    private static readonly HashSet<string> Forbidden = new(StringComparer.OrdinalIgnoreCase)
    {
        "JOIN", "GROUP", "HAVING", "UNION", "INTERSECT", "EXCEPT", "DISTINCT", "WINDOW"
    };

    public static SqlResultUpdateability Analyze(string? sql)
    {
        var syntax = PostgresAstParser.Parse(sql);
        if (syntax.Statements.Count != 1 || syntax.Statements[0].Query is null)
            return Not("Solo una consulta SELECT puede ser actualizable.");
        var query = syntax.Statements[0].Query!;
        var tokens = syntax.Tokens.Where(token => token.Kind is not Sql.Lexing.SqlTokenKind.Whitespace
            and not Sql.Lexing.SqlTokenKind.Comment and not Sql.Lexing.SqlTokenKind.EndOfInput).ToList();
        if (tokens.Any(token => Forbidden.Contains(token.Text)))
            return Not("JOIN, DISTINCT, agregados y operaciones de conjuntos son de solo lectura.");
        if (query.Relations.Count != 1 || query.Relations[0].DerivedQuery is not null ||
            query.Relations[0].Kind != SqlRelationKind.Named || query.Relations[0].NameParts.Count == 0)
            return Not("El resultado debe provenir de una sola tabla física.");

        var relation = query.Relations[0];
        var parts = relation.NameParts;
        var schema = parts.Count > 1 ? parts[^2].Value : null;
        var table = parts[^1].Value;
        var alias = relation.Alias?.Value;
        var select = tokens.FindIndex(token => token.Text.Equals("SELECT", StringComparison.OrdinalIgnoreCase));
        var from = tokens.FindIndex(select + 1, token => token.Text.Equals("FROM", StringComparison.OrdinalIgnoreCase));
        if (select < 0 || from < 0) return Not("No se pudo resolver la proyección SELECT.");
        var projection = tokens.GetRange(select + 1, from - select - 1);
        if (projection.Count == 1 && projection[0].Text == "*")
            return new SqlResultUpdateability(true, schema, table, alias, true, [], null);
        if (projection.Count == 3 && projection[1].Text == "." && projection[2].Text == "*")
            return new SqlResultUpdateability(true, schema, table, alias, true, [], null);

        var columns = new List<SqlResultColumnMapping>();
        foreach (var item in SplitByComma(projection))
        {
            var clean = item.ToList();
            var asIndex = clean.FindIndex(token => token.Text.Equals("AS", StringComparison.OrdinalIgnoreCase));
            string? outputAlias = null;
            if (asIndex >= 0)
            {
                if (asIndex != clean.Count - 2) return Not("La proyección contiene una expresión no actualizable.");
                outputAlias = IdentifierValue(clean[^1]);
                clean = clean.Take(asIndex).ToList();
            }
            else if (clean.Count is 2 or 4)
            {
                outputAlias = IdentifierValue(clean[^1]);
                clean.RemoveAt(clean.Count - 1);
            }

            string source;
            if (clean.Count == 1) source = IdentifierValue(clean[0]);
            else if (clean.Count == 3 && clean[1].Text == ".") source = IdentifierValue(clean[2]);
            else return Not("Las expresiones calculadas no pueden editarse directamente.");
            if (string.IsNullOrWhiteSpace(source)) return Not("Hay una columna sin origen resoluble.");
            columns.Add(new SqlResultColumnMapping(outputAlias ?? source, source));
        }

        return new SqlResultUpdateability(true, schema, table, alias, false, columns, null);
    }

    private static IEnumerable<IReadOnlyList<Sql.Lexing.SqlToken>> SplitByComma(IReadOnlyList<Sql.Lexing.SqlToken> tokens)
    {
        var current = new List<Sql.Lexing.SqlToken>();
        var depth = 0;
        foreach (var token in tokens)
        {
            if (token.Text == "(") depth++;
            if (token.Text == ")") depth--;
            if (token.Text == "," && depth == 0) { yield return current; current = []; continue; }
            current.Add(token);
        }
        if (current.Count > 0) yield return current;
    }

    private static string IdentifierValue(Sql.Lexing.SqlToken token)
        => SqlIdentifier.FromToken(token).Value;
    private static SqlResultUpdateability Not(string reason) => new(false, null, null, null, false, [], reason);
}
