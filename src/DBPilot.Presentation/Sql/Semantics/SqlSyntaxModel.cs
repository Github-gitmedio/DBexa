using DBPilot.Presentation.Sql.Lexing;

namespace DBPilot.Presentation.Sql.Semantics;

/// <summary>Rango [Start, End) dentro del documento SQL original.</summary>
public readonly record struct SqlSourceSpan(int Start, int End)
{
    public int Length => Math.Max(0, End - Start);
    public bool Contains(int offset) => offset >= Start && offset <= End;
}

/// <summary>
/// Identificador PostgreSQL conservando la diferencia semántica entre nombres
/// normales (plegados a minúsculas) y nombres delimitados (sensibles a mayúsculas).
/// </summary>
public readonly record struct SqlIdentifier(string Value, bool IsQuoted, SqlSourceSpan Span)
{
    public string LookupName => IsQuoted ? Value : Value.ToLowerInvariant();

    public bool Matches(string catalogName)
        => IsQuoted
            ? string.Equals(Value, catalogName, StringComparison.Ordinal)
            : string.Equals(Value, catalogName, StringComparison.OrdinalIgnoreCase);

    public static SqlIdentifier FromToken(SqlToken token)
    {
        if (token.Kind != SqlTokenKind.QuotedIdentifier)
            return new SqlIdentifier(token.Text, false, new SqlSourceSpan(token.Start, token.End));

        var text = token.Text;
        var firstQuote = text.IndexOf('"');
        var lastQuote = text.LastIndexOf('"');
        var value = firstQuote >= 0 && lastQuote > firstQuote
            ? text[(firstQuote + 1)..lastQuote].Replace("\"\"", "\"", StringComparison.Ordinal)
            : text.Trim('"');
        return new SqlIdentifier(value, true, new SqlSourceSpan(token.Start, token.End));
    }
}

public sealed class SqlSyntaxTree
{
    public SqlSyntaxTree(string text, IReadOnlyList<SqlToken> tokens, IReadOnlyList<SqlStatementSyntax> statements)
    {
        Text = text;
        Tokens = tokens;
        Statements = statements;
    }

    public string Text { get; }
    public IReadOnlyList<SqlToken> Tokens { get; }
    public IReadOnlyList<SqlStatementSyntax> Statements { get; }

    public SqlQuerySyntax? FindInnermostQuery(int offset)
        => Statements.SelectMany(statement => statement.Query is null
                ? []
                : statement.Query.DescendantsAndSelf())
            .Where(query => query.Span.Contains(offset))
            .OrderBy(query => query.Span.Length)
            .FirstOrDefault();
}

public sealed class SqlStatementSyntax
{
    public required SqlSourceSpan Span { get; init; }
    public SqlQuerySyntax? Query { get; init; }
}

public sealed class SqlQuerySyntax
{
    public required SqlSourceSpan Span { get; init; }
    public SqlQuerySyntax? Parent { get; internal set; }
    public bool IsCteBody { get; internal set; }
    public bool CanReferenceParentRelations { get; internal set; } = true;
    public bool IsSetOperationContainer { get; internal set; }
    public bool IsRecursiveWith { get; internal set; }
    public List<SqlCteSyntax> Ctes { get; } = [];
    public List<SqlRelationSyntax> Relations { get; } = [];
    public List<SqlSelectItemSyntax> SelectItems { get; } = [];
    public List<SqlColumnReferenceSyntax> ColumnReferences { get; } = [];
    public List<SqlFunctionCallSyntax> FunctionCalls { get; } = [];
    public List<SqlQuerySyntax> Children { get; } = [];

    public IEnumerable<SqlQuerySyntax> DescendantsAndSelf()
    {
        yield return this;
        foreach (var child in Children)
            foreach (var nested in child.DescendantsAndSelf())
                yield return nested;
    }
}

public sealed class SqlCteSyntax
{
    public required SqlIdentifier Name { get; init; }
    public required SqlQuerySyntax Query { get; init; }
    public IReadOnlyList<SqlIdentifier> DeclaredColumns { get; init; } = [];
    public required SqlSourceSpan Span { get; init; }
}

public enum SqlRelationKind
{
    Named,
    Derived,
    Function
}

public sealed class SqlRelationSyntax
{
    public required SqlRelationKind Kind { get; init; }
    public IReadOnlyList<SqlIdentifier> NameParts { get; init; } = [];
    public SqlIdentifier? Alias { get; init; }
    public SqlQuerySyntax? DerivedQuery { get; init; }
    public required SqlSourceSpan Span { get; init; }

    public SqlIdentifier EffectiveName => Alias ?? NameParts.LastOrDefault();
}

public sealed class SqlSelectItemSyntax
{
    public required SqlSourceSpan Span { get; init; }
    public SqlIdentifier? Alias { get; init; }
    public SqlIdentifier? NaturalName { get; init; }
    public bool IsWildcard { get; init; }
    public SqlIdentifier? WildcardQualifier { get; init; }
    public SqlExpressionSyntax? Expression { get; init; }
    public SqlExpressionHint ExpressionHint { get; init; }
}

public sealed class SqlColumnReferenceSyntax
{
    public SqlIdentifier? Qualifier { get; init; }
    public required SqlIdentifier Name { get; init; }
    public required SqlSourceSpan Span { get; init; }
    public SqlReferenceContext Context { get; init; }
}

/// <summary>
/// Cláusula de la consulta a la que pertenece una referencia. PostgreSQL no
/// aplica las mismas reglas de visibilidad a todas las cláusulas: por ejemplo,
/// un alias de salida de SELECT es visible en ORDER BY y GROUP BY, pero no en
/// WHERE ni HAVING.
/// </summary>
public enum SqlReferenceContext
{
    Unknown,
    Select,
    From,
    Where,
    GroupBy,
    Having,
    Window,
    OrderBy,
    Limit,
    Returning
}

public sealed class SqlFunctionCallSyntax
{
    public required IReadOnlyList<SqlIdentifier> NameParts { get; init; }
    public required IReadOnlyList<SqlExpressionHint> Arguments { get; init; }
    public required SqlSourceSpan Span { get; init; }
}

public enum SqlExpressionHintKind
{
    Unknown,
    Null,
    Boolean,
    Integer,
    Numeric,
    Text,
    Column,
    Function,
    Array,
    Case,
    Unary,
    Binary,
    Cast,
    QuantifiedComparison
}

public readonly record struct SqlExpressionHint(
    SqlExpressionHintKind Kind,
    string? TypeName,
    SqlSourceSpan Span,
    SqlExpressionSyntax? Expression = null);

/// <summary>
/// Expresión PostgreSQL estructurada. Estos nodos permiten inferir el tipo del
/// resultado completo sin confundir una columna interna con el valor de la expresión.
/// </summary>
public abstract record SqlExpressionSyntax(SqlSourceSpan Span);

public sealed record SqlUnknownExpressionSyntax(SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlLiteralExpressionSyntax(
    SqlExpressionHintKind LiteralKind,
    string? TypeName,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlColumnExpressionSyntax(
    SqlColumnReferenceSyntax Reference,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlFunctionExpressionSyntax(
    IReadOnlyList<SqlIdentifier> NameParts,
    IReadOnlyList<SqlExpressionSyntax> Arguments,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlParenthesizedExpressionSyntax(
    SqlExpressionSyntax Expression,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlCastExpressionSyntax(
    SqlExpressionSyntax Expression,
    string TypeName,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlUnaryExpressionSyntax(
    string Operator,
    SqlExpressionSyntax Operand,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlBinaryExpressionSyntax(
    SqlExpressionSyntax Left,
    string Operator,
    SqlExpressionSyntax Right,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlArrayExpressionSyntax(
    IReadOnlyList<SqlExpressionSyntax> Elements,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public sealed record SqlCaseWhenSyntax(
    SqlExpressionSyntax Condition,
    SqlExpressionSyntax Result,
    SqlSourceSpan Span);

public sealed record SqlCaseExpressionSyntax(
    SqlExpressionSyntax? InputExpression,
    IReadOnlyList<SqlCaseWhenSyntax> Whens,
    SqlExpressionSyntax? ElseExpression,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);

public enum SqlQuantifierKind
{
    Any,
    Some,
    All
}

public sealed record SqlQuantifiedComparisonExpressionSyntax(
    SqlExpressionSyntax Left,
    string Operator,
    SqlQuantifierKind Quantifier,
    SqlExpressionSyntax Right,
    SqlSourceSpan Span)
    : SqlExpressionSyntax(Span);
