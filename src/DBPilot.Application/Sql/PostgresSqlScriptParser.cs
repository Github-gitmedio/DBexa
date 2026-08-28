namespace DBPilot.Application.Sql;

/// <summary>
/// Separador léxico de sentencias PostgreSQL. Reconoce strings, identificadores
/// entrecomillados, comentarios anidados y bloques dollar-quoted, por lo que no
/// confunde los punto y coma de PL/pgSQL con límites de comandos.
/// </summary>
public static class PostgresSqlScriptParser
{
    public static IReadOnlyList<string> SplitStatements(string? script)
    {
        if (string.IsNullOrWhiteSpace(script))
            return [];

        var statements = new List<string>();
        var start = 0;
        var text = script;

        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\'':
                    i = SkipSingleQuoted(text, i);
                    break;
                case '"':
                    i = SkipDoubleQuoted(text, i);
                    break;
                case '-' when i + 1 < text.Length && text[i + 1] == '-':
                    i = SkipLineComment(text, i + 2);
                    break;
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                    i = SkipBlockComment(text, i + 2);
                    break;
                case '$':
                    if (TryGetDollarTag(text, i, out var tag))
                    {
                        i = SkipDollarQuoted(text, i + tag.Length, tag);
                    }
                    break;
                case ';':
                    AddStatement(statements, text[start..i]);
                    start = i + 1;
                    break;
            }
        }

        AddStatement(statements, text[start..]);
        return statements;
    }

    /// <summary>Obtiene la sentencia ejecutable que contiene el cursor.</summary>
    public static string GetStatementAt(string? script, int offset)
    {
        if (string.IsNullOrEmpty(script))
            return string.Empty;

        var text = script;
        offset = Math.Clamp(offset, 0, text.Length);
        var start = 0;

        for (var i = 0; i < text.Length; i++)
        {
            switch (text[i])
            {
                case '\'':
                    i = SkipSingleQuoted(text, i);
                    break;
                case '"':
                    i = SkipDoubleQuoted(text, i);
                    break;
                case '-' when i + 1 < text.Length && text[i + 1] == '-':
                    i = SkipLineComment(text, i + 2);
                    break;
                case '/' when i + 1 < text.Length && text[i + 1] == '*':
                    i = SkipBlockComment(text, i + 2);
                    break;
                case '$':
                    if (TryGetDollarTag(text, i, out var tag))
                        i = SkipDollarQuoted(text, i + tag.Length, tag);
                    break;
                case ';':
                    if (offset <= i)
                        return text[start..i].Trim();
                    start = i + 1;
                    break;
            }
        }

        return text[start..].Trim();
    }

    private static void AddStatement(List<string> statements, string candidate)
    {
        var statement = candidate.Trim();
        if (!string.IsNullOrWhiteSpace(statement))
            statements.Add(statement);
    }

    private static int SkipSingleQuoted(string text, int open)
    {
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length)
            {
                i++;
                continue;
            }

            if (text[i] != '\'')
                continue;
            if (i + 1 < text.Length && text[i + 1] == '\'')
            {
                i++;
                continue;
            }
            return i;
        }
        return text.Length - 1;
    }

    private static int SkipDoubleQuoted(string text, int open)
    {
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] != '"')
                continue;
            if (i + 1 < text.Length && text[i + 1] == '"')
            {
                i++;
                continue;
            }
            return i;
        }
        return text.Length - 1;
    }

    private static int SkipLineComment(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length - 1 : end;
    }

    private static int SkipBlockComment(string text, int start)
    {
        var depth = 1;
        for (var i = start; i < text.Length; i++)
        {
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*')
            {
                depth++;
                i++;
            }
            else if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '/')
            {
                depth--;
                i++;
                if (depth == 0)
                    return i;
            }
        }
        return text.Length - 1;
    }

    private static bool TryGetDollarTag(string text, int start, out string tag)
    {
        var end = start + 1;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_'))
            end++;

        if (end >= text.Length || text[end] != '$')
        {
            tag = string.Empty;
            return false;
        }

        tag = text[start..(end + 1)];
        return true;
    }

    private static int SkipDollarQuoted(string text, int contentStart, string tag)
    {
        var close = text.IndexOf(tag, contentStart, StringComparison.Ordinal);
        return close < 0 ? text.Length - 1 : close + tag.Length - 1;
    }
}
