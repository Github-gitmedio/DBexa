using DBPilot.Presentation.Sql.Lexing;

namespace DBPilot.Presentation.Sql.Semantics;

/// <summary>Reglas semánticas que requieren el AST ya enlazado con PostgreSQL.</summary>
internal static class PostgresSemanticValidator
{
    private static readonly HashSet<string> ComparisonOperators = new(StringComparer.OrdinalIgnoreCase)
        { "=", "<>", "!=", "<", ">", "<=", ">=" };
    private static readonly HashSet<string> ArithmeticOperators = new(StringComparer.OrdinalIgnoreCase)
        { "+", "-", "*", "/", "%", "^" };
    private static readonly HashSet<string> CursorDirections = new(StringComparer.OrdinalIgnoreCase)
        { "NEXT", "PRIOR", "FIRST", "LAST", "ABSOLUTE", "RELATIVE", "FORWARD", "BACKWARD", "ALL", "FROM", "IN" };

    public static IReadOnlyList<SqlSemanticDiagnostic> Validate(SqlSemanticModel model)
    {
        var diagnostics = new List<SqlSemanticDiagnostic>();
        ValidateSetOperations(model, diagnostics);
        ValidateBinaryOperators(model, diagnostics);
        ValidateCursorFlow(model, diagnostics);
        return diagnostics;
    }

    private static void ValidateSetOperations(
        SqlSemanticModel model,
        ICollection<SqlSemanticDiagnostic> diagnostics)
    {
        foreach (var container in model.Scopes.Values.Where(scope => scope.Syntax.IsSetOperationContainer))
        {
            var branches = container.Syntax.Children
                .Where(query => !query.IsCteBody && model.Scopes.ContainsKey(query))
                .Select(query => model.Scopes[query])
                .ToList();
            if (branches.Count < 2 || branches.Any(branch => !branch.OutputColumnsComplete)) continue;

            var expected = branches[0].OutputColumns.Count;
            foreach (var branch in branches.Skip(1))
            {
                if (branch.OutputColumns.Count != expected)
                {
                    diagnostics.Add(new SqlSemanticDiagnostic(
                        "SQL_S007",
                        $"Las consultas de UNION/INTERSECT/EXCEPT deben devolver la misma cantidad de columnas: se esperaban {expected} y esta rama devuelve {branch.OutputColumns.Count}.",
                        branch.Syntax.Span,
                        SqlSemanticDiagnosticSeverity.Error));
                    continue;
                }

                for (var index = 0; index < expected; index++)
                {
                    var left = branches[0].OutputColumns[index];
                    var right = branch.OutputColumns[index];
                    if (PostgresTypeSystem.CanUnion(left.TypeName, right.TypeName)) continue;
                    diagnostics.Add(new SqlSemanticDiagnostic(
                        "SQL_S006",
                        $"Tipos incompatibles en la columna {index + 1} del conjunto: «{left.TypeName}» y «{right.TypeName}».",
                        right.DeclarationSpan,
                        SqlSemanticDiagnosticSeverity.Error));
                }
            }
        }
    }

    private static void ValidateBinaryOperators(
        SqlSemanticModel model,
        ICollection<SqlSemanticDiagnostic> diagnostics)
    {
        var code = model.Syntax.Tokens.Where(token => token.Kind is not SqlTokenKind.Whitespace
            and not SqlTokenKind.Comment
            and not SqlTokenKind.EndOfInput).ToList();
        for (var index = 1; index + 1 < code.Count; index++)
        {
            var token = code[index];
            var op = token.Text.ToUpperInvariant();
            var comparison = token.Kind == SqlTokenKind.Operator && ComparisonOperators.Contains(op);
            var arithmetic = token.Kind == SqlTokenKind.Operator && ArithmeticOperators.Contains(op);
            var textOperator = token.Kind == SqlTokenKind.Keyword && op is "LIKE" or "ILIKE";
            if (!comparison && !arithmetic && !textOperator) continue;
            if (op == "=" && index > 0 && code[index - 1].IsKeyword("SET")) continue;

            var scope = model.FindScope(token.Start);
            if (scope is null) continue;
            var left = ResolveOperandType(model, scope, code, index - 1, beforeOperator: true);
            var right = ResolveOperandType(model, scope, code, index + 1, beforeOperator: false);
            if (string.IsNullOrWhiteSpace(left) || string.IsNullOrWhiteSpace(right)) continue;

            var compatible = comparison
                ? PostgresTypeSystem.CanCompare(left, right)
                : textOperator
                    ? PostgresTypeSystem.IsText(left) && PostgresTypeSystem.IsText(right)
                    : ArithmeticCompatible(left, right, op);
            if (compatible) continue;

            diagnostics.Add(new SqlSemanticDiagnostic(
                "SQL_S006",
                $"El operador «{token.Text}» no es compatible con los tipos «{left}» y «{right}».",
                new SqlSourceSpan(token.Start, token.End),
                SqlSemanticDiagnosticSeverity.Error));
        }
    }

    private static string? ResolveOperandType(
        SqlSemanticModel model,
        SqlQueryScope scope,
        IReadOnlyList<SqlToken> code,
        int tokenIndex,
        bool beforeOperator)
    {
        if (tokenIndex < 0 || tokenIndex >= code.Count) return null;
        if (!beforeOperator && tokenIndex + 2 < code.Count
            && code[tokenIndex + 1].IsPunctuation(".") && IsName(code[tokenIndex + 2]))
            tokenIndex += 2;
        var token = code[tokenIndex];

        if (beforeOperator && tokenIndex >= 2 && code[tokenIndex - 1].IsOperator("::") && IsName(code[tokenIndex]))
            return token.Text;

        var binding = scope.ColumnBindings.FirstOrDefault(item => item.Syntax.Name.Span.Contains(token.Start))
            ?? model.Scopes.Values.SelectMany(item => item.ColumnBindings)
                .FirstOrDefault(item => item.Syntax.Name.Span.Contains(token.Start));
        if (binding?.Column?.TypeName is { Length: > 0 } columnType) return columnType;

        var function = scope.FunctionBindings.FirstOrDefault(item =>
            item.Syntax.Span.Contains(token.Start)
            && (item.Syntax.Span.Start == token.Start || item.Syntax.Span.End == token.End));
        if (function?.InferredType is { Length: > 0 } returnType) return returnType;

        if (token.Kind == SqlTokenKind.Number)
            return token.Text.Contains('.') || token.Text.Contains('e', StringComparison.OrdinalIgnoreCase)
                ? "numeric" : "integer";
        if (token.Kind == SqlTokenKind.String) return "unknown";
        if (token.IsKeyword("TRUE") || token.IsKeyword("FALSE")) return "boolean";
        if (token.IsKeyword("NULL")) return "null";

        if (!beforeOperator && tokenIndex + 2 < code.Count && code[tokenIndex + 1].IsOperator("::") && IsName(code[tokenIndex + 2]))
            return code[tokenIndex + 2].Text;
        return null;
    }

    private static bool ArithmeticCompatible(string left, string right, string op)
    {
        if (PostgresTypeSystem.IsNumeric(left) && PostgresTypeSystem.IsNumeric(right)) return true;
        var leftCategory = PostgresTypeSystem.Category(left);
        var rightCategory = PostgresTypeSystem.Category(right);
        if (op is "+" or "-")
        {
            if (leftCategory == PostgresTypeCategory.Temporal && rightCategory == PostgresTypeCategory.Interval) return true;
            if (leftCategory == PostgresTypeCategory.Interval && rightCategory == PostgresTypeCategory.Interval) return true;
        }
        if (op == "*" && ((leftCategory == PostgresTypeCategory.Interval && rightCategory == PostgresTypeCategory.Numeric)
                          || (rightCategory == PostgresTypeCategory.Interval && leftCategory == PostgresTypeCategory.Numeric)))
            return true;
        return false;
    }

    private static void ValidateCursorFlow(
        SqlSemanticModel model,
        ICollection<SqlSemanticDiagnostic> diagnostics)
    {
        var code = model.Syntax.Tokens.Where(token => token.Kind is not SqlTokenKind.Whitespace
            and not SqlTokenKind.Comment
            and not SqlTokenKind.EndOfInput).ToList();
        var opened = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var cursorFunctions = model.Scopes.Values.SelectMany(scope => scope.FunctionBindings)
            .Where(binding => binding.Selected?.ReturnType.Contains("refcursor", StringComparison.OrdinalIgnoreCase) == true)
            .OrderBy(binding => binding.Syntax.Span.Start)
            .ToList();
        var functionIndex = 0;

        for (var index = 0; index < code.Count; index++)
        {
            var token = code[index];
            while (functionIndex < cursorFunctions.Count
                   && cursorFunctions[functionIndex].Syntax.Span.Start <= token.Start)
            {
                foreach (var name in CursorNamesFromFunction(model, cursorFunctions[functionIndex]))
                    opened.Add(name);
                functionIndex++;
            }

            if (token.IsKeyword("COMMIT") || token.IsKeyword("ROLLBACK"))
            {
                opened.Clear();
                continue;
            }
            if (token.IsKeyword("DECLARE") && index + 1 < code.Count
                && IsName(code[index + 1]) && HasCursorKeywordBeforeStatementEnd(code, index + 2))
            {
                opened.Add(IdentifierValue(code[index + 1]));
                continue;
            }
            if (token.IsKeyword("OPEN") && index + 1 < code.Count && IsName(code[index + 1]))
            {
                opened.Add(IdentifierValue(code[index + 1]));
                continue;
            }
            if (!(token.IsKeyword("FETCH") || token.IsKeyword("MOVE") || token.IsKeyword("CLOSE"))) continue;

            var cursorToken = FindCursorToken(code, index + 1);
            if (cursorToken is null) continue;
            var cursorName = IdentifierValue(cursorToken.Value);
            if (!opened.Contains(cursorName))
            {
                diagnostics.Add(new SqlSemanticDiagnostic(
                    "SQL_S008",
                    $"El cursor «{cursorName}» puede no estar abierto en este flujo antes de {token.Text.ToUpperInvariant()}.",
                    new SqlSourceSpan(cursorToken.Value.Start, cursorToken.Value.End),
                    SqlSemanticDiagnosticSeverity.Warning));
            }
            if (token.IsKeyword("CLOSE")) opened.Remove(cursorName);
        }
    }

    private static IEnumerable<string> CursorNamesFromFunction(SqlSemanticModel model, SqlFunctionBinding binding)
    {
        // En el patrón PostgreSQL habitual f(parametros..., 'nombre_cursor') el nombre
        // del refcursor es el último literal. No consideramos otros literales (por
        // ejemplo un código de persona) como cursores abiertos.
        var token = model.Syntax.Tokens.LastOrDefault(candidate =>
            candidate.Kind == SqlTokenKind.String
            && candidate.Start >= binding.Syntax.Span.Start
            && candidate.End <= binding.Syntax.Span.End);
        if (token.Kind != SqlTokenKind.String) yield break;
        var value = StringLiteralValue(token.Text);
        if (!string.IsNullOrWhiteSpace(value)) yield return value;
    }

    private static bool HasCursorKeywordBeforeStatementEnd(IReadOnlyList<SqlToken> code, int start)
    {
        for (var index = start; index < code.Count && !code[index].IsPunctuation(";"); index++)
            if (code[index].IsKeyword("CURSOR")) return true;
        return false;
    }

    private static SqlToken? FindCursorToken(IReadOnlyList<SqlToken> code, int start)
    {
        SqlToken? fallback = null;
        for (var index = start; index < code.Count && !code[index].IsPunctuation(";"); index++)
        {
            var token = code[index];
            if (!IsName(token) || CursorDirections.Contains(token.Text)) continue;
            if (index > start && (code[index - 1].IsKeyword("FROM") || code[index - 1].IsKeyword("IN")))
                return token;
            fallback = token;
        }
        return fallback;
    }

    private static bool IsName(SqlToken token)
        => token.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier or SqlTokenKind.Keyword;

    private static string IdentifierValue(SqlToken token)
        => token.Kind == SqlTokenKind.QuotedIdentifier ? SqlIdentifier.FromToken(token).Value : token.Text;

    private static string StringLiteralValue(string text)
    {
        var firstQuote = text.IndexOf('\'');
        var lastQuote = text.LastIndexOf('\'');
        return firstQuote >= 0 && lastQuote > firstQuote
            ? text[(firstQuote + 1)..lastQuote].Replace("''", "'", StringComparison.Ordinal)
            : string.Empty;
    }
}
