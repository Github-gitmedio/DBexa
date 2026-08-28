namespace DBPilot.Presentation.Sql.Semantics;

public enum PlPgSqlNodeKind
{
    Root,
    Block,
    If,
    Loop,
    Case,
    Exception
}

public sealed record PlPgSqlVariableSyntax(string Name, string TypeName, SqlSourceSpan Span);

public sealed class PlPgSqlNode
{
    public required PlPgSqlNodeKind Kind { get; init; }
    public required SqlSourceSpan Span { get; set; }
    public List<PlPgSqlNode> Children { get; } = [];
}

public sealed record PlPgSqlDocument(
    IReadOnlyList<PlPgSqlNode> Blocks,
    IReadOnlyList<PlPgSqlVariableSyntax> Variables,
    IReadOnlyList<SqlSemanticDiagnostic> Diagnostics,
    bool ContainsRoutineBody);

/// <summary>
/// Parser tolerante de la gramática estructural PL/pgSQL. El parser SQL principal conserva
/// el texto dollar-quoted como literal; esta segunda pasada abre esos cuerpos y construye sus
/// ámbitos BEGIN/IF/LOOP/CASE/EXCEPTION sin confundir comentarios, cadenas ni identificadores.
/// Está pensado para edición incremental: siempre entrega un árbol, aun si el bloque está incompleto.
/// </summary>
public static class PlPgSqlAstParser
{
    private sealed record Word(string Text, int Start, int End);
    private sealed record OpenNode(PlPgSqlNode Node, string Terminator);

    public static PlPgSqlDocument Parse(string? sql)
    {
        sql ??= string.Empty;
        var bodies = ExtractDollarBodies(sql);
        if (bodies.Count == 0 && LooksLikeAnonymousBlock(sql))
            bodies.Add((0, sql.Length));

        var roots = new List<PlPgSqlNode>();
        var variables = new List<PlPgSqlVariableSyntax>();
        var diagnostics = new List<SqlSemanticDiagnostic>();
        foreach (var (start, end) in bodies)
            ParseBody(sql, start, end, roots, variables, diagnostics);

        return new PlPgSqlDocument(roots, variables, diagnostics, bodies.Count > 0);
    }

    private static void ParseBody(string sql, int bodyStart, int bodyEnd,
        ICollection<PlPgSqlNode> roots, ICollection<PlPgSqlVariableSyntax> variables,
        ICollection<SqlSemanticDiagnostic> diagnostics)
    {
        var words = LexWords(sql, bodyStart, bodyEnd);
        ParseDeclarations(sql, words, variables);
        var stack = new Stack<OpenNode>();

        for (var index = 0; index < words.Count; index++)
        {
            var word = words[index];
            var upper = word.Text.ToUpperInvariant();
            if (upper == "END")
            {
                var requested = index + 1 < words.Count
                    ? words[index + 1].Text.ToUpperInvariant()
                    : string.Empty;
                CloseNode(stack, requested, word.End, diagnostics);
                continue;
            }

            var kind = upper switch
            {
                "BEGIN" => PlPgSqlNodeKind.Block,
                "IF" when !PreviousIs(words, index, "END") => PlPgSqlNodeKind.If,
                "LOOP" when !PreviousIs(words, index, "END") => PlPgSqlNodeKind.Loop,
                "CASE" when !PreviousIs(words, index, "END") => PlPgSqlNodeKind.Case,
                "EXCEPTION" => PlPgSqlNodeKind.Exception,
                _ => (PlPgSqlNodeKind?)null
            };
            if (kind is null || kind == PlPgSqlNodeKind.Exception)
                continue;

            var terminator = kind.Value switch
            {
                PlPgSqlNodeKind.If => "IF",
                PlPgSqlNodeKind.Loop => "LOOP",
                PlPgSqlNodeKind.Case => "CASE",
                _ => "BLOCK"
            };
            var node = new PlPgSqlNode
            {
                Kind = kind.Value,
                Span = new SqlSourceSpan(word.Start, bodyEnd)
            };
            if (stack.Count == 0) roots.Add(node);
            else stack.Peek().Node.Children.Add(node);
            stack.Push(new OpenNode(node, terminator));
        }

        while (stack.Count > 0)
        {
            var open = stack.Pop();
            diagnostics.Add(new SqlSemanticDiagnostic(
                "PLPGSQL_UNCLOSED_BLOCK",
                $"El bloque {open.Terminator} no tiene un END correspondiente.",
                new SqlSourceSpan(open.Node.Span.Start, Math.Min(open.Node.Span.Start + 1, bodyEnd)),
                SqlSemanticDiagnosticSeverity.Error));
        }
    }

    private static void CloseNode(Stack<OpenNode> stack, string requested, int end,
        ICollection<SqlSemanticDiagnostic> diagnostics)
    {
        if (stack.Count == 0)
        {
            diagnostics.Add(new SqlSemanticDiagnostic("PLPGSQL_UNEXPECTED_END",
                "Se encontró END sin un bloque abierto.", new SqlSourceSpan(Math.Max(0, end - 3), end),
                SqlSemanticDiagnosticSeverity.Error));
            return;
        }

        var expected = requested is "IF" or "LOOP" or "CASE" ? requested : "BLOCK";
        var open = stack.Pop();
        open.Node.Span = new SqlSourceSpan(open.Node.Span.Start, end);
        if (!string.Equals(open.Terminator, expected, StringComparison.Ordinal))
        {
            diagnostics.Add(new SqlSemanticDiagnostic("PLPGSQL_MISMATCHED_END",
                $"END {requested} cierra un bloque {open.Terminator}.",
                new SqlSourceSpan(Math.Max(0, end - 3), end), SqlSemanticDiagnosticSeverity.Error));
        }
    }

    private static void ParseDeclarations(string sql, IReadOnlyList<Word> words,
        ICollection<PlPgSqlVariableSyntax> variables)
    {
        var declare = words.ToList().FindIndex(word => word.Text.Equals("DECLARE", StringComparison.OrdinalIgnoreCase));
        if (declare < 0) return;
        var begin = words.ToList().FindIndex(declare + 1,
            word => word.Text.Equals("BEGIN", StringComparison.OrdinalIgnoreCase));
        if (begin < 0) begin = words.Count;

        for (var index = declare + 1; index + 1 < begin;)
        {
            var name = words[index];
            if (!IsIdentifier(name.Text)) { index++; continue; }
            var typeStart = index + 1;
            var cursor = typeStart;
            while (cursor < begin && !BetweenContains(sql, words[cursor].End,
                       cursor + 1 < words.Count ? words[cursor + 1].Start : words[cursor].End, ';'))
                cursor++;
            var typeEnd = Math.Max(words[typeStart].End, words[Math.Min(cursor, begin - 1)].End);
            var type = sql[words[typeStart].Start..typeEnd].Trim();
            var assignment = type.IndexOf(":=", StringComparison.Ordinal);
            if (assignment >= 0) type = type[..assignment].Trim();
            var defaultIndex = type.IndexOf(" DEFAULT ", StringComparison.OrdinalIgnoreCase);
            if (defaultIndex >= 0) type = type[..defaultIndex].Trim();
            if (!string.IsNullOrWhiteSpace(type))
                variables.Add(new PlPgSqlVariableSyntax(name.Text, type,
                    new SqlSourceSpan(name.Start, typeEnd)));
            index = Math.Max(index + 1, cursor + 1);
        }
    }

    private static List<(int Start, int End)> ExtractDollarBodies(string sql)
    {
        var result = new List<(int Start, int End)>();
        for (var index = 0; index < sql.Length; index++)
        {
            if (sql[index] != '$') continue;
            var delimiterEnd = index + 1;
            while (delimiterEnd < sql.Length && (char.IsLetterOrDigit(sql[delimiterEnd]) || sql[delimiterEnd] == '_'))
                delimiterEnd++;
            if (delimiterEnd >= sql.Length || sql[delimiterEnd] != '$') continue;
            var delimiter = sql[index..(delimiterEnd + 1)];
            var close = sql.IndexOf(delimiter, delimiterEnd + 1, StringComparison.Ordinal);
            if (close < 0) continue;
            result.Add((delimiterEnd + 1, close));
            index = close + delimiter.Length - 1;
        }
        return result;
    }

    private static List<Word> LexWords(string sql, int start, int end)
    {
        var result = new List<Word>();
        var index = start;
        while (index < end)
        {
            if (index + 1 < end && sql[index] == '-' && sql[index + 1] == '-')
            {
                index += 2;
                while (index < end && sql[index] != '\n') index++;
                continue;
            }
            if (char.IsWhiteSpace(sql[index]) || !IsWordStart(sql[index])) { index++; continue; }
            if (index + 1 < end && sql[index] == '/' && sql[index + 1] == '*')
            {
                var close = sql.IndexOf("*/", index + 2, StringComparison.Ordinal);
                index = close < 0 ? end : close + 2;
                continue;
            }
            if (sql[index] is '\'' or '"')
            {
                var quote = sql[index++];
                while (index < end)
                {
                    if (sql[index++] != quote) continue;
                    if (index < end && sql[index] == quote) { index++; continue; }
                    break;
                }
                continue;
            }
            var wordStart = index++;
            while (index < end && IsWordPart(sql[index])) index++;
            result.Add(new Word(sql[wordStart..index], wordStart, index));
        }
        return result;
    }

    private static bool IsWordStart(char value) => char.IsLetter(value) || value == '_';
    private static bool IsWordPart(char value) => char.IsLetterOrDigit(value) || value is '_' or '$';
    private static bool IsIdentifier(string value) => value.Length > 0 && IsWordStart(value[0]);
    private static bool PreviousIs(IReadOnlyList<Word> words, int index, string value)
        => index > 0 && words[index - 1].Text.Equals(value, StringComparison.OrdinalIgnoreCase);
    private static bool BetweenContains(string sql, int start, int end, char value)
        => end > start && sql.AsSpan(start, end - start).IndexOf(value) >= 0;
    private static bool LooksLikeAnonymousBlock(string sql)
        => sql.TrimStart().StartsWith("DO ", StringComparison.OrdinalIgnoreCase) ||
           sql.TrimStart().StartsWith("DECLARE", StringComparison.OrdinalIgnoreCase) ||
           sql.TrimStart().StartsWith("BEGIN", StringComparison.OrdinalIgnoreCase);
}
