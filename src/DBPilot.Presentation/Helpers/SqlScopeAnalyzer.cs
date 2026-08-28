using System.Collections.ObjectModel;

namespace DBPilot.Presentation.Helpers;

internal sealed record SqlScopeAnalysis(
    IReadOnlyDictionary<string, string> Aliases,
    IReadOnlyDictionary<string, IReadOnlyList<string>> DerivedColumns,
    int Depth,
    bool InsideCte,
    int ScopeStartOffset);

/// <summary>
/// Analizador estructural deliberadamente liviano para autocompletado. No intenta validar
/// PostgreSQL: sólo reconoce ámbitos SELECT, relaciones, CTE y columnas proyectadas, ignorando
/// strings y comentarios. Esto evita que los alias de una subconsulta hermana contaminen el
/// ámbito donde está el caret y permite conservar alias correlacionados de ámbitos exteriores.
/// </summary>
internal static class SqlScopeAnalyzer
{
    private enum TokenKind { Word, OpenParen, CloseParen, Comma, Dot, Star, Other }

    private sealed record Token(TokenKind Kind, string Text, int Start, int End);

    private sealed class Scope(int startToken, int endToken, int startOffset, int endOffset)
    {
        public int StartToken { get; } = startToken;
        public int EndToken { get; } = endToken;
        public int StartOffset { get; } = startOffset;
        public int EndOffset { get; } = endOffset;
        public int Depth { get; set; }
        public Scope? Parent { get; set; }
        public int? OpenToken { get; set; }
    }

    private sealed record Relation(
        string Alias,
        string Reference,
        IReadOnlyList<string> Columns,
        Scope? SourceScope = null);

    private sealed record CteDefinition(string Name, IReadOnlyList<string> Columns, Scope? Body);

    private static readonly HashSet<string> RelationTerminators = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "WHERE", "GROUP", "ORDER", "HAVING", "LIMIT", "OFFSET", "FETCH", "UNION",
        "INTERSECT", "EXCEPT", "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS",
        "NATURAL", "ON", "USING", "WINDOW", "RETURNING", "FOR", "SET", "VALUES"
    };

    private static readonly HashSet<string> ProjectionKeywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "DISTINCT", "ALL", "AS", "CASE", "WHEN", "THEN", "ELSE", "END", "NULL",
        "TRUE", "FALSE", "FROM", "FILTER", "OVER", "PARTITION", "ORDER", "BY", "ASC", "DESC"
    };

    public static SqlScopeAnalysis Analyze(string statement, int caretOffset)
    {
        caretOffset = Math.Clamp(caretOffset, 0, statement.Length);
        var tokens = Tokenize(statement);
        if (tokens.Count == 0)
            return Empty(caretOffset);

        var pairs = MatchParentheses(tokens);
        var scopes = BuildScopes(tokens, pairs, statement.Length);
        var current = scopes
            .Where(scope => caretOffset >= scope.StartOffset && caretOffset <= scope.EndOffset)
            .OrderByDescending(scope => scope.Depth)
            .ThenBy(scope => scope.EndOffset - scope.StartOffset)
            .FirstOrDefault() ?? scopes[0];

        var chain = new List<Scope>();
        for (var scope = current; scope is not null; scope = scope.Parent)
            chain.Add(scope);

        var ctes = new Dictionary<string, CteDefinition>(StringComparer.OrdinalIgnoreCase);
        var cteBodies = new List<Scope>();
        foreach (var scope in chain.AsEnumerable().Reverse())
        {
            foreach (var definition in ExtractCtes(scope, tokens, pairs, scopes))
            {
                ctes[definition.Name] = definition;
                if (definition.Body is not null)
                    cteBodies.Add(definition.Body);
            }
        }

        var aliases = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        var columns = new Dictionary<string, IReadOnlyList<string>>(StringComparer.OrdinalIgnoreCase);
        var containingCteBody = cteBodies
            .Where(body => caretOffset >= body.StartOffset && caretOffset <= body.EndOffset)
            .OrderBy(body => body.EndOffset - body.StartOffset)
            .FirstOrDefault();

        // El ámbito más cercano gana. Los exteriores se agregan después sólo cuando no existe
        // sombreado; así se soportan subconsultas correlacionadas sin mezclar alias hermanos.
        foreach (var scope in chain)
        {
            foreach (var relation in ExtractRelations(scope, tokens, pairs, scopes, ctes))
            {
                // El alias que envuelve a la subconsulta actual pertenece al ámbito exterior y
                // no es visible desde el interior de esa misma subconsulta.
                if (relation.SourceScope is not null && chain.Contains(relation.SourceScope))
                    continue;
                if (!aliases.TryAdd(relation.Alias, relation.Reference))
                    continue;
                if (relation.Columns.Count > 0)
                    columns[relation.Alias] = relation.Columns;
            }
            // El SELECT principal que consume un CTE no es un ámbito correlacionado de la
            // definición del CTE. Sus alias no deben filtrarse hacia el cuerpo del WITH.
            if (ReferenceEquals(scope, containingCteBody))
                break;
        }

        // Los CTE se ofrecen como relaciones virtuales, aunque todavía no aparezcan en FROM.
        foreach (var definition in ctes.Values)
        {
            if (aliases.TryAdd(definition.Name, $"$cte:{definition.Name}") && definition.Columns.Count > 0)
                columns[definition.Name] = definition.Columns;
        }

        var insideCte = containingCteBody is not null;

        return new SqlScopeAnalysis(
            new ReadOnlyDictionary<string, string>(aliases),
            new ReadOnlyDictionary<string, IReadOnlyList<string>>(columns),
            current.Depth,
            insideCte,
            current.StartOffset);
    }

    private static SqlScopeAnalysis Empty(int caretOffset) => new(
        new ReadOnlyDictionary<string, string>(new Dictionary<string, string>()),
        new ReadOnlyDictionary<string, IReadOnlyList<string>>(new Dictionary<string, IReadOnlyList<string>>()),
        0, false, Math.Max(0, caretOffset));

    private static List<Token> Tokenize(string text)
    {
        var result = new List<Token>();
        for (var i = 0; i < text.Length;)
        {
            var c = text[i];
            if (char.IsWhiteSpace(c)) { i++; continue; }
            if (c == '-' && i + 1 < text.Length && text[i + 1] == '-')
            {
                i += 2;
                while (i < text.Length && text[i] != '\n') i++;
                continue;
            }
            if (c == '/' && i + 1 < text.Length && text[i + 1] == '*')
            {
                i += 2;
                while (i + 1 < text.Length && !(text[i] == '*' && text[i + 1] == '/')) i++;
                i = Math.Min(text.Length, i + 2);
                continue;
            }
            if (c == '\'')
            {
                i++;
                while (i < text.Length)
                {
                    if (text[i++] != '\'') continue;
                    if (i < text.Length && text[i] == '\'') { i++; continue; }
                    break;
                }
                continue;
            }
            if (c == '"')
            {
                var start = i++;
                var value = new System.Text.StringBuilder();
                while (i < text.Length)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < text.Length && text[i + 1] == '"')
                        { value.Append('"'); i += 2; continue; }
                        i++; break;
                    }
                    value.Append(text[i++]);
                }
                result.Add(new Token(TokenKind.Word, value.ToString(), start, i));
                continue;
            }
            if (char.IsLetter(c) || c is '_' or '$')
            {
                var start = i++;
                while (i < text.Length && (char.IsLetterOrDigit(text[i]) || text[i] is '_' or '$')) i++;
                result.Add(new Token(TokenKind.Word, text[start..i], start, i));
                continue;
            }

            var kind = c switch
            {
                '(' => TokenKind.OpenParen,
                ')' => TokenKind.CloseParen,
                ',' => TokenKind.Comma,
                '.' => TokenKind.Dot,
                '*' => TokenKind.Star,
                _ => TokenKind.Other
            };
            result.Add(new Token(kind, c.ToString(), i, i + 1));
            i++;
        }
        return result;
    }

    private static Dictionary<int, int> MatchParentheses(IReadOnlyList<Token> tokens)
    {
        var result = new Dictionary<int, int>();
        var stack = new Stack<int>();
        for (var i = 0; i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.OpenParen) stack.Push(i);
            else if (tokens[i].Kind == TokenKind.CloseParen && stack.Count > 0)
            {
                var open = stack.Pop();
                result[open] = i;
            }
        }
        foreach (var open in stack)
            result[open] = tokens.Count;
        return result;
    }

    private static List<Scope> BuildScopes(
        IReadOnlyList<Token> tokens, IReadOnlyDictionary<int, int> pairs, int textLength)
    {
        var scopes = new List<Scope> { new(0, tokens.Count, 0, textLength) };
        foreach (var (open, close) in pairs.OrderBy(pair => pair.Key))
        {
            if (!ContainsTopLevelQuery(tokens, open + 1, close)) continue;
            var endOffset = close < tokens.Count ? tokens[close].Start : textLength;
            scopes.Add(new Scope(open + 1, close, tokens[open].End, endOffset) { OpenToken = open });
        }

        foreach (var scope in scopes.Skip(1))
        {
            scope.Parent = scopes
                .Where(candidate => !ReferenceEquals(candidate, scope)
                                    && candidate.StartToken <= scope.StartToken
                                    && candidate.EndToken >= scope.EndToken)
                .OrderBy(candidate => candidate.EndToken - candidate.StartToken)
                .FirstOrDefault();
            scope.Depth = (scope.Parent?.Depth ?? -1) + 1;
        }
        return scopes;
    }

    private static bool ContainsTopLevelQuery(IReadOnlyList<Token> tokens, int start, int end)
    {
        var depth = 0;
        for (var i = start; i < Math.Min(end, tokens.Count); i++)
        {
            if (tokens[i].Kind == TokenKind.OpenParen) { depth++; continue; }
            if (tokens[i].Kind == TokenKind.CloseParen) { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0 && tokens[i].Kind == TokenKind.Word &&
                (Is(tokens[i], "SELECT") || Is(tokens[i], "WITH"))) return true;
        }
        return false;
    }

    private static IReadOnlyList<CteDefinition> ExtractCtes(
        Scope scope,
        IReadOnlyList<Token> tokens,
        IReadOnlyDictionary<int, int> pairs,
        IReadOnlyList<Scope> scopes)
    {
        var result = new List<CteDefinition>();
        var i = FindTopLevelWord(scope, tokens, "WITH");
        if (i < 0) return result;
        i++;
        if (i < scope.EndToken && Is(tokens[i], "RECURSIVE")) i++;

        while (i < scope.EndToken && tokens[i].Kind == TokenKind.Word)
        {
            var name = tokens[i++].Text;
            var explicitColumns = new List<string>();
            if (i < scope.EndToken && tokens[i].Kind == TokenKind.OpenParen && pairs.TryGetValue(i, out var columnClose))
            {
                for (var c = i + 1; c < Math.Min(columnClose, tokens.Count); c++)
                    if (tokens[c].Kind == TokenKind.Word) explicitColumns.Add(tokens[c].Text);
                i = Math.Min(columnClose + 1, tokens.Count);
            }
            if (i >= scope.EndToken || !Is(tokens[i], "AS")) break;
            i++;
            if (i < scope.EndToken && Is(tokens[i], "NOT")) i++;
            if (i < scope.EndToken && Is(tokens[i], "MATERIALIZED")) i++;
            if (i >= scope.EndToken || tokens[i].Kind != TokenKind.OpenParen || !pairs.TryGetValue(i, out var close)) break;

            var body = scopes.FirstOrDefault(candidate => candidate.OpenToken == i);
            var projected = explicitColumns.Count > 0
                ? explicitColumns
                : body is null ? [] : ExtractProjectedColumns(body, tokens);
            result.Add(new CteDefinition(name, projected, body));
            i = Math.Min(close + 1, tokens.Count);
            if (i >= scope.EndToken || tokens[i].Kind != TokenKind.Comma) break;
            i++;
        }
        return result;
    }

    private static IReadOnlyList<Relation> ExtractRelations(
        Scope scope,
        IReadOnlyList<Token> tokens,
        IReadOnlyDictionary<int, int> pairs,
        IReadOnlyList<Scope> scopes,
        IReadOnlyDictionary<string, CteDefinition> ctes)
    {
        var result = new List<Relation>();
        var depth = 0;
        for (var i = scope.StartToken; i < scope.EndToken && i < tokens.Count; i++)
        {
            var token = tokens[i];
            if (token.Kind == TokenKind.OpenParen) { depth++; continue; }
            if (token.Kind == TokenKind.CloseParen) { depth = Math.Max(0, depth - 1); continue; }
            if (depth != 0 || token.Kind != TokenKind.Word) continue;

            var relationKeyword = Is(token, "FROM") || Is(token, "JOIN") || Is(token, "UPDATE") ||
                                  (Is(token, "INTO") && i > scope.StartToken && Is(tokens[i - 1], "INSERT"));
            if (!relationKeyword) continue;

            var next = i + 1;
            while (next < scope.EndToken)
            {
                var relation = ParseRelation(next, scope, tokens, pairs, scopes, ctes, out var after);
                if (relation is not null) result.Add(relation);
                if (after <= next) break;
                next = after;
                if (!Is(token, "FROM") || next >= scope.EndToken || tokens[next].Kind != TokenKind.Comma) break;
                next++;
            }
            i = Math.Max(i, next - 1);
        }
        return result;
    }

    private static Relation? ParseRelation(
        int start,
        Scope owner,
        IReadOnlyList<Token> tokens,
        IReadOnlyDictionary<int, int> pairs,
        IReadOnlyList<Scope> scopes,
        IReadOnlyDictionary<string, CteDefinition> ctes,
        out int after)
    {
        var i = start;
        while (i < owner.EndToken && tokens[i].Kind == TokenKind.Word &&
               (Is(tokens[i], "LATERAL") || Is(tokens[i], "ONLY"))) i++;
        after = i;
        if (i >= owner.EndToken) return null;

        string reference;
        IReadOnlyList<string> columns = [];
        Scope? sourceScope = null;
        string defaultAlias;

        if (tokens[i].Kind == TokenKind.OpenParen && pairs.TryGetValue(i, out var close))
        {
            sourceScope = scopes.FirstOrDefault(candidate => candidate.OpenToken == i);
            columns = sourceScope is null ? [] : ExtractProjectedColumns(sourceScope, tokens);
            reference = "$derived";
            defaultAlias = string.Empty;
            i = Math.Min(close + 1, tokens.Count);
        }
        else if (tokens[i].Kind == TokenKind.Word)
        {
            var parts = new List<string> { tokens[i++].Text };
            while (i + 1 < owner.EndToken && tokens[i].Kind == TokenKind.Dot && tokens[i + 1].Kind == TokenKind.Word)
            {
                parts.Add(tokens[i + 1].Text);
                i += 2;
            }
            reference = string.Join('.', parts);
            defaultAlias = parts[^1];
            if (ctes.TryGetValue(defaultAlias, out var cte))
            {
                reference = $"$cte:{cte.Name}";
                columns = cte.Columns;
            }
        }
        else
        {
            after = i + 1;
            return null;
        }

        if (i < owner.EndToken && Is(tokens[i], "AS")) i++;
        var alias = defaultAlias;
        if (i < owner.EndToken && tokens[i].Kind == TokenKind.Word && !RelationTerminators.Contains(tokens[i].Text))
            alias = tokens[i++].Text;
        after = i;
        if (string.IsNullOrWhiteSpace(alias)) return null;
        return new Relation(alias, reference, columns, sourceScope);
    }

    private static IReadOnlyList<string> ExtractProjectedColumns(Scope scope, IReadOnlyList<Token> tokens)
    {
        var select = FindTopLevelWord(scope, tokens, "SELECT");
        if (select < 0) return [];
        var from = FindTopLevelWord(scope, tokens, "FROM", select + 1);
        var end = from < 0 ? scope.EndToken : from;
        var result = new List<string>();
        var segmentStart = select + 1;
        var depth = 0;
        for (var i = segmentStart; i <= end; i++)
        {
            if (i < end && tokens[i].Kind == TokenKind.OpenParen) { depth++; continue; }
            if (i < end && tokens[i].Kind == TokenKind.CloseParen) { depth = Math.Max(0, depth - 1); continue; }
            if (i < end && (tokens[i].Kind != TokenKind.Comma || depth != 0)) continue;

            var name = ProjectionName(tokens, segmentStart, i);
            if (!string.IsNullOrWhiteSpace(name) && !result.Contains(name, StringComparer.OrdinalIgnoreCase))
                result.Add(name);
            segmentStart = i + 1;
        }
        return result;
    }

    private static string? ProjectionName(IReadOnlyList<Token> tokens, int start, int end)
    {
        while (start < end && tokens[start].Kind == TokenKind.Word &&
               (Is(tokens[start], "DISTINCT") || Is(tokens[start], "ALL"))) start++;
        if (start >= end || tokens.Skip(start).Take(end - start).Any(token => token.Kind == TokenKind.Star))
            return null;

        var depth = 0;
        for (var i = end - 1; i >= start; i--)
        {
            if (tokens[i].Kind == TokenKind.CloseParen) { depth++; continue; }
            if (tokens[i].Kind == TokenKind.OpenParen) { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0 && Is(tokens[i], "AS") && i + 1 < end && tokens[i + 1].Kind == TokenKind.Word)
                return tokens[i + 1].Text;
        }

        var words = tokens.Skip(start).Take(end - start)
            .Where(token => token.Kind == TokenKind.Word && !ProjectionKeywords.Contains(token.Text))
            .ToList();
        if (words.Count == 0) return null;
        var last = words[^1];

        // Identificador simple o cualificado: p.nombre -> nombre. El punto debe
        // pertenecer a esta proyección; uno de otra columna no es evidencia válida.
        var hasQualifiedIdentifier = tokens.Skip(start).Take(end - start)
            .Any(token => token.Kind == TokenKind.Dot && token.End <= last.Start);
        if (words.Count == 1 || hasQualifiedIdentifier)
            return last.Text;

        // Expresión seguida de alias implícito: SUM(x) total.
        var previousToken = tokens.Take(end).LastOrDefault(token => token.End <= last.Start);
        return previousToken?.Kind == TokenKind.CloseParen ? last.Text : null;
    }

    private static int FindTopLevelWord(
        Scope scope, IReadOnlyList<Token> tokens, string word, int? from = null)
    {
        var depth = 0;
        for (var i = from ?? scope.StartToken; i < scope.EndToken && i < tokens.Count; i++)
        {
            if (tokens[i].Kind == TokenKind.OpenParen) { depth++; continue; }
            if (tokens[i].Kind == TokenKind.CloseParen) { depth = Math.Max(0, depth - 1); continue; }
            if (depth == 0 && Is(tokens[i], word)) return i;
        }
        return -1;
    }

    private static bool Is(Token token, string value) =>
        token.Kind == TokenKind.Word && token.Text.Equals(value, StringComparison.OrdinalIgnoreCase);
}
