using System;

namespace DBPilot.Presentation.Sql.Lexing;

/// <summary>
/// Clases de token producidas por <see cref="SqlLexer"/>.
/// </summary>
public enum SqlTokenKind
{
    Identifier,
    QuotedIdentifier, // "identificador"
    Keyword,
    Number,
    String,           // '...' | $tag$ ... $tag$
    Operator,         // =, <>, >=, ||, ...
    Punctuation,      // ( ) , . ; *
    Comment,          // -- ... | /* ... */
    Whitespace,
    EndOfInput
}

/// <summary>
/// Token inmutable con offset exacto [Start, End) sobre el documento original.
/// </summary>
public readonly record struct SqlToken(SqlTokenKind Kind, string Text, int Start, int End)
{
    public int Length => End - Start;

    public bool IsKeyword(string keyword)
        => Kind == SqlTokenKind.Keyword
           && Text.Equals(keyword, StringComparison.OrdinalIgnoreCase);

    public bool IsPunctuation(string punct)
        => Kind == SqlTokenKind.Punctuation && Text == punct;

    public bool IsOperator(string op)
        => Kind == SqlTokenKind.Operator && Text == op;
}
