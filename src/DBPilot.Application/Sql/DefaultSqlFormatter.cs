using System.Text;

namespace DBPilot.Application.Sql;

/// <summary>
/// Formateador conservador para PostgreSQL. Nunca reescribe cadenas, comentarios,
/// identificadores entrecomillados ni cuerpos dollar-quoted; únicamente normaliza
/// espacios de código y la capitalización de palabras clave conocidas.
/// </summary>
public sealed class DefaultSqlFormatter : ISqlFormatter
{
    private static readonly HashSet<string> Keywords = new(StringComparer.OrdinalIgnoreCase)
    {
        "SELECT", "FROM", "WHERE", "INSERT", "INTO", "VALUES", "UPDATE", "SET", "DELETE",
        "JOIN", "INNER", "LEFT", "RIGHT", "FULL", "OUTER", "CROSS", "ON", "USING",
        "GROUP", "BY", "ORDER", "HAVING", "WINDOW", "LIMIT", "OFFSET", "FETCH", "ALL",
        "AND", "OR", "NOT", "NULL", "AS", "DISTINCT", "UNION", "INTERSECT", "EXCEPT",
        "WITH", "RECURSIVE", "RETURNING", "FOR", "BEGIN", "COMMIT", "ROLLBACK", "SAVEPOINT",
        "CREATE", "ALTER", "DROP", "TABLE", "VIEW", "MATERIALIZED", "FUNCTION", "PROCEDURE", "RETURNS", "LANGUAGE",
        "TRIGGER", "INDEX", "SCHEMA", "DATABASE", "GRANT", "REVOKE", "EXPLAIN", "ANALYZE"
    };

    public string Format(string sqlText)
    {
        if (string.IsNullOrWhiteSpace(sqlText))
            return sqlText;

        var output = new StringBuilder(sqlText.Length);
        for (var i = 0; i < sqlText.Length; i++)
        {
            var current = sqlText[i];
            if (current == '\'')
            {
                AppendProtected(output, sqlText, ref i, SkipSingleQuoted(sqlText, i));
                continue;
            }
            if (current == '"')
            {
                AppendProtected(output, sqlText, ref i, SkipDoubleQuoted(sqlText, i));
                continue;
            }
            if (current == '-' && i + 1 < sqlText.Length && sqlText[i + 1] == '-')
            {
                AppendProtected(output, sqlText, ref i, SkipLineComment(sqlText, i + 2));
                continue;
            }
            if (current == '/' && i + 1 < sqlText.Length && sqlText[i + 1] == '*')
            {
                AppendProtected(output, sqlText, ref i, SkipBlockComment(sqlText, i + 2));
                continue;
            }
            if (current == '$' && TryGetDollarTag(sqlText, i, out var tag))
            {
                AppendProtected(output, sqlText, ref i, SkipDollarQuoted(sqlText, i + tag.Length, tag));
                continue;
            }
            if (char.IsWhiteSpace(current))
            {
                var start = i;
                while (i + 1 < sqlText.Length && char.IsWhiteSpace(sqlText[i + 1]))
                    i++;
                AppendWhitespace(output, sqlText.AsSpan(start, i - start + 1));
                continue;
            }
            if (char.IsLetter(current) || current == '_')
            {
                var start = i;
                while (i + 1 < sqlText.Length && (char.IsLetterOrDigit(sqlText[i + 1]) || sqlText[i + 1] == '_'))
                    i++;
                var word = sqlText[start..(i + 1)];
                output.Append(Keywords.Contains(word) ? word.ToUpperInvariant() : word);
                continue;
            }

            output.Append(current);
        }

        return output.ToString().Trim();
    }

    private static void AppendProtected(StringBuilder output, string text, ref int start, int end)
    {
        output.Append(text, start, end - start + 1);
        start = end;
    }

    private static void AppendWhitespace(StringBuilder output, ReadOnlySpan<char> whitespace)
    {
        if (whitespace.IndexOfAny('\r', '\n') >= 0)
        {
            while (output.Length > 0 && (output[^1] == ' ' || output[^1] == '\t'))
                output.Length--;
            if (output.Length > 0 && output[^1] != '\n')
                output.Append(Environment.NewLine);
            return;
        }

        if (output.Length > 0 && !char.IsWhiteSpace(output[^1]))
            output.Append(' ');
    }

    private static int SkipSingleQuoted(string text, int open)
    {
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] == '\\' && i + 1 < text.Length) { i++; continue; }
            if (text[i] != '\'') continue;
            if (i + 1 < text.Length && text[i + 1] == '\'') { i++; continue; }
            return i;
        }
        return text.Length - 1;
    }

    private static int SkipDoubleQuoted(string text, int open)
    {
        for (var i = open + 1; i < text.Length; i++)
        {
            if (text[i] != '"') continue;
            if (i + 1 < text.Length && text[i + 1] == '"') { i++; continue; }
            return i;
        }
        return text.Length - 1;
    }

    private static int SkipLineComment(string text, int start)
    {
        var end = text.IndexOf('\n', start);
        return end < 0 ? text.Length - 1 : end - 1;
    }

    private static int SkipBlockComment(string text, int start)
    {
        var depth = 1;
        for (var i = start; i < text.Length; i++)
        {
            if (i + 1 < text.Length && text[i] == '/' && text[i + 1] == '*') { depth++; i++; }
            else if (i + 1 < text.Length && text[i] == '*' && text[i + 1] == '/')
            {
                depth--;
                i++;
                if (depth == 0) return i;
            }
        }
        return text.Length - 1;
    }

    private static bool TryGetDollarTag(string text, int start, out string tag)
    {
        var end = start + 1;
        while (end < text.Length && (char.IsLetterOrDigit(text[end]) || text[end] == '_')) end++;
        if (end >= text.Length || text[end] != '$') { tag = string.Empty; return false; }
        tag = text[start..(end + 1)];
        return true;
    }

    private static int SkipDollarQuoted(string text, int contentStart, string tag)
    {
        var close = text.IndexOf(tag, contentStart, StringComparison.Ordinal);
        return close < 0 ? text.Length - 1 : close + tag.Length - 1;
    }
}
