using DBPilot.Presentation.Sql.Lexing;

namespace DBPilot.Presentation.Sql.Semantics;

public enum SqlDocumentSymbolKind
{
    Statement,
    Cte,
    Table,
    Alias,
    Routine,
    Function,
    Subquery
}

public sealed record SqlDocumentSymbol(
    string Name,
    string Detail,
    SqlDocumentSymbolKind Kind,
    SqlSourceSpan Span,
    IReadOnlyList<SqlDocumentSymbol> Children)
{
    public string Glyph => Kind switch
    {
        SqlDocumentSymbolKind.Cte => "⟲",
        SqlDocumentSymbolKind.Table => "▦",
        SqlDocumentSymbolKind.Alias => "→",
        SqlDocumentSymbolKind.Routine => "ƒ",
        SqlDocumentSymbolKind.Function => "ƒ",
        SqlDocumentSymbolKind.Subquery => "▣",
        _ => "{}"
    };
}

/// <summary>Proyecta el AST en un outline navegable, sin expresiones regulares sobre SQL.</summary>
public static class SqlDocumentOutlineBuilder
{
    public static IReadOnlyList<SqlDocumentSymbol> Build(string? sql)
    {
        var syntax = PostgresAstParser.Parse(sql);
        var significant = syntax.Tokens.Where(token => token.Kind is not
            (SqlTokenKind.Whitespace or SqlTokenKind.Comment or SqlTokenKind.EndOfInput)).ToList();
        var result = new List<SqlDocumentSymbol>();

        for (var index = 0; index < syntax.Statements.Count; index++)
        {
            var statement = syntax.Statements[index];
            var tokens = significant.Where(token => token.Start >= statement.Span.Start
                                                      && token.End <= statement.Span.End).ToList();
            if (tokens.Count == 0) continue;

            var routine = TryBuildRoutine(tokens, statement.Span);
            var children = statement.Query is null ? [] : BuildQueryChildren(statement.Query);
            if (routine is not null) children.Insert(0, routine);
            var verb = tokens[0].Text.ToUpperInvariant();
            var detail = routine is null ? $"Sentencia {index + 1}" : routine.Detail;
            result.Add(new SqlDocumentSymbol(
                routine?.Name ?? verb,
                detail,
                SqlDocumentSymbolKind.Statement,
                new SqlSourceSpan(tokens[0].Start, tokens[0].End),
                children));
        }
        return result;
    }

    private static List<SqlDocumentSymbol> BuildQueryChildren(SqlQuerySyntax query)
    {
        var result = new List<SqlDocumentSymbol>();
        foreach (var cte in query.Ctes)
        {
            result.Add(new SqlDocumentSymbol(
                cte.Name.Value,
                "CTE",
                SqlDocumentSymbolKind.Cte,
                cte.Name.Span,
                BuildQueryChildren(cte.Query)));
        }

        foreach (var relation in query.Relations)
        {
            var name = relation.Kind == SqlRelationKind.Derived
                ? relation.Alias?.Value ?? "subconsulta"
                : string.Join('.', relation.NameParts.Select(part => part.Value));
            var kind = relation.Kind == SqlRelationKind.Derived
                ? SqlDocumentSymbolKind.Subquery
                : SqlDocumentSymbolKind.Table;
            var span = relation.Alias?.Span ?? relation.NameParts.LastOrDefault().Span;
            var nested = relation.DerivedQuery is null ? [] : BuildQueryChildren(relation.DerivedQuery);
            if (relation.Alias is { } alias && relation.Kind != SqlRelationKind.Derived)
                nested.Insert(0, new SqlDocumentSymbol(alias.Value, $"Alias de {name}",
                    SqlDocumentSymbolKind.Alias, alias.Span, []));
            result.Add(new SqlDocumentSymbol(name, kind == SqlDocumentSymbolKind.Table ? "Tabla/Vista" : "Subconsulta",
                kind, span, nested));
        }

        foreach (var call in query.FunctionCalls)
        {
            var name = string.Join('.', call.NameParts.Select(part => part.Value));
            var span = call.NameParts.LastOrDefault().Span;
            result.Add(new SqlDocumentSymbol(name, $"Función · {call.Arguments.Count} argumento(s)",
                SqlDocumentSymbolKind.Function, span, []));
        }

        return result
            .GroupBy(item => (item.Kind, item.Name, item.Span.Start))
            .Select(group => group.First())
            .OrderBy(item => item.Span.Start)
            .ToList();
    }

    private static SqlDocumentSymbol? TryBuildRoutine(
        IReadOnlyList<SqlToken> tokens,
        SqlSourceSpan statementSpan)
    {
        if (!tokens[0].IsKeyword("CREATE")) return null;
        var cursor = 1;
        if (cursor + 1 < tokens.Count && tokens[cursor].IsKeyword("OR") && tokens[cursor + 1].IsKeyword("REPLACE"))
            cursor += 2;
        if (cursor >= tokens.Count || !(tokens[cursor].IsKeyword("FUNCTION") || tokens[cursor].IsKeyword("PROCEDURE")))
            return null;
        var type = tokens[cursor++].Text.ToUpperInvariant();
        var identifiers = new List<SqlToken>();
        while (cursor < tokens.Count)
        {
            var token = tokens[cursor++];
            if (token.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword)
            {
                identifiers.Add(token);
                continue;
            }
            if (token.IsPunctuation(".")) continue;
            break;
        }
        if (identifiers.Count == 0) return null;
        var name = string.Join('.', identifiers.Select(token => SqlIdentifier.FromToken(token).Value));
        var last = identifiers[^1];
        return new SqlDocumentSymbol(name, type,
            SqlDocumentSymbolKind.Routine, new SqlSourceSpan(last.Start, last.End), []);
    }
}
