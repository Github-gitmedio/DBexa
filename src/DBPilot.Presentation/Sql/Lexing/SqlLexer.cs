using System;
using System.Collections.Generic;

namespace DBPilot.Presentation.Sql.Lexing;

/// <summary>
/// Lexer SQL: produce una lista de <see cref="SqlToken"/> con offsets exactos.
/// Reconoce comentarios (-- y /* */ anidados), cadenas ('...', "...", $tag$...$tag$),
/// números, operadores multi-carácter, puntuación, identificadores y palabras clave.
/// Es puro y no depende del editor; reutilizable en escenarios headless.
/// </summary>
public static class SqlLexer
{
    public static IReadOnlyList<SqlToken> Tokenize(string? text)
    {
        var tokens = new List<SqlToken>();
        if (string.IsNullOrEmpty(text))
        {
            tokens.Add(new SqlToken(SqlTokenKind.EndOfInput, "", 0, 0));
            return tokens;
        }

        var n = text!.Length;
        var i = 0;
        while (i < n)
        {
            var c = text[i];

            // Espacios en blanco
            if (char.IsWhiteSpace(c))
            {
                var start = i;
                while (i < n && char.IsWhiteSpace(text[i])) i++;
                tokens.Add(new SqlToken(SqlTokenKind.Whitespace, text[start..i], start, i));
                continue;
            }

            // Comentario de línea  --...
            if (c == '-' && i + 1 < n && text[i + 1] == '-')
            {
                var start = i; i += 2;
                while (i < n && text[i] != '\n') i++;
                tokens.Add(new SqlToken(SqlTokenKind.Comment, text[start..i], start, i));
                continue;
            }

            // Comentario de bloque  /* ... */  (con anidamiento)
            if (c == '/' && i + 1 < n && text[i + 1] == '*')
            {
                var start = i; i += 2; var depth = 1;
                while (i < n && depth > 0)
                {
                    if (i + 1 < n && text[i] == '/' && text[i + 1] == '*') { depth++; i += 2; }
                    else if (i + 1 < n && text[i] == '*' && text[i + 1] == '/') { depth--; i += 2; }
                    else i++;
                }
                tokens.Add(new SqlToken(SqlTokenKind.Comment, text[start..i], start, i));
                continue;
            }

            // Cadenas PostgreSQL: estándar y prefijadas E'', B'', X'' y U&''.
            // Se detectan antes de los identificadores para no tokenizar el prefijo por separado.
            if (c == '\'' || IsPrefixedStringStart(text, i))
            {
                var start = i;
                var escapeBackslash = c is 'e' or 'E';
                i += c is 'u' or 'U' ? 3 : c == '\'' ? 1 : 2;
                while (i < n)
                {
                    if (escapeBackslash && text[i] == '\\' && i + 1 < n)
                    {
                        i += 2;
                        continue;
                    }
                    if (text[i] == '\'')
                    {
                        if (i + 1 < n && text[i + 1] == '\'') { i += 2; continue; }
                        i++; break;
                    }
                    i++;
                }
                tokens.Add(new SqlToken(SqlTokenKind.String, text[start..i], start, i));
                continue;
            }

            // Identificador delimitado estándar o Unicode U&"...".
            if (c == '"' || IsUnicodeQuotedIdentifierStart(text, i))
            {
                var start = i;
                i += c == '"' ? 1 : 3;
                while (i < n)
                {
                    if (text[i] == '"')
                    {
                        if (i + 1 < n && text[i + 1] == '"') { i += 2; continue; }
                        i++; break;
                    }
                    i++;
                }
                tokens.Add(new SqlToken(SqlTokenKind.QuotedIdentifier, text[start..i], start, i));
                continue;
            }

            // Cadena dollar-quoted  $tag$ ... $tag$
            if (c == '$')
            {
                var tagStart = i;
                var j = i + 1;
                while (j < n && (char.IsLetterOrDigit(text[j]) || text[j] == '_')) j++;
                if (j < n && text[j] == '$')
                {
                    var tag = text.AsSpan(tagStart, j + 1 - tagStart).ToString();
                    var close = IndexOf(text, tag, j + 1);
                    i = close < 0 ? n : close + tag.Length;
                    tokens.Add(new SqlToken(SqlTokenKind.String, text[tagStart..i], tagStart, i));
                    continue;
                }
                // $ aislado: cae al operador
            }

            // Número PostgreSQL: decimal, exponente, separadores y bases 0x/0o/0b.
            if (char.IsDigit(c) || (c == '.' && i + 1 < n && char.IsDigit(text[i + 1])))
            {
                var start = i;
                if (c == '0' && i + 1 < n && text[i + 1] is 'x' or 'X' or 'o' or 'O' or 'b' or 'B')
                {
                    i += 2;
                    while (i < n && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                }
                else
                {
                    while (i < n && (char.IsDigit(text[i]) || text[i] == '_')) i++;
                    if (i < n && text[i] == '.')
                    {
                        i++;
                        while (i < n && (char.IsDigit(text[i]) || text[i] == '_')) i++;
                    }
                    if (i < n && text[i] is 'e' or 'E')
                    {
                        var exponent = i++;
                        if (i < n && text[i] is '+' or '-') i++;
                        var digits = i;
                        while (i < n && (char.IsDigit(text[i]) || text[i] == '_')) i++;
                        if (digits == i) i = exponent;
                    }
                }
                tokens.Add(new SqlToken(SqlTokenKind.Number, text[start..i], start, i));
                continue;
            }

            // Identificador / palabra clave
            if (char.IsLetter(c) || c == '_')
            {
                var start = i;
                while (i < n && (char.IsLetterOrDigit(text[i]) || text[i] == '_')) i++;
                var word = text[start..i];
                var kind = SqlKeywords.Is(word) ? SqlTokenKind.Keyword : SqlTokenKind.Identifier;
                tokens.Add(new SqlToken(kind, word, start, i));
                continue;
            }

            // PostgreSQL permite operadores de varios caracteres (->>, #>>, @>, ::, ...).
            if (IsOperatorChar(c))
            {
                var start = i; i++;
                while (i < n && IsOperatorChar(text[i])) i++;
                tokens.Add(new SqlToken(SqlTokenKind.Operator, text[start..i], start, i));
                continue;
            }

            // Puntuación
            tokens.Add(new SqlToken(SqlTokenKind.Punctuation, c.ToString(), i, i + 1));
            i++;
        }

        tokens.Add(new SqlToken(SqlTokenKind.EndOfInput, "", n, n));
        return tokens;
    }

    private static bool IsOperatorChar(char c)
        => c is '+' or '-' or '*' or '/' or '%' or '=' or '<' or '>' or '!' or '|'
            or '&' or '~' or '^' or '@' or '?' or '#' or ':';

    private static bool IsPrefixedStringStart(string text, int offset)
    {
        if (offset + 1 < text.Length
            && text[offset] is 'e' or 'E' or 'b' or 'B' or 'x' or 'X'
            && text[offset + 1] == '\'')
            return true;

        return offset + 2 < text.Length
               && text[offset] is 'u' or 'U'
               && text[offset + 1] == '&'
               && text[offset + 2] == '\'';
    }

    private static bool IsUnicodeQuotedIdentifierStart(string text, int offset)
        => offset + 2 < text.Length
           && text[offset] is 'u' or 'U'
           && text[offset + 1] == '&'
           && text[offset + 2] == '"';

    private static int IndexOf(string text, string tag, int from)
    {
        for (var i = from; i + tag.Length <= text.Length; i++)
            if (text.AsSpan(i, tag.Length).SequenceEqual(tag))
                return i;
        return -1;
    }
}
