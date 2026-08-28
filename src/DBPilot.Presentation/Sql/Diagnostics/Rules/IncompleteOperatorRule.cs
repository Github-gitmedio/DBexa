using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>
/// SQL0008 — operador binario sin operando derecho antes de un límite de expresión
/// (=, &gt;, &lt;, &gt;=, &lt;=, &lt;&gt;, !=, +, -, /, %, ||). Se excluye '*' (SELECT * / producto).
/// </summary>
public sealed class IncompleteOperatorRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];
            if (t.Kind != SqlTokenKind.Operator) continue;
            if (t.Text == "*" || t.Text == "@" || t.Text == "?") continue;
            if (i + 1 >= ctx.Code.Count) continue;

            if (IsBoundary(ctx.Code[i + 1]))
                yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Error,
                    SqlDiagnosticCodes.IncompleteOperator, $"Operador '{t.Text}' incompleto: falta el operando derecho.");
        }
    }

    private static bool IsBoundary(SqlToken t)
    {
        if (t.Kind is SqlTokenKind.EndOfInput) return true;
        if (t.IsPunctuation(")") || t.IsPunctuation(";") || t.IsPunctuation(",")) return true;
        return t.Kind == SqlTokenKind.Keyword
               && (t.IsKeyword("FROM") || t.IsKeyword("WHERE") || t.IsKeyword("GROUP")
                   || t.IsKeyword("ORDER") || t.IsKeyword("HAVING") || t.IsKeyword("LIMIT")
                   || t.IsKeyword("UNION") || t.IsKeyword("INTERSECT") || t.IsKeyword("EXCEPT")
                   || t.IsKeyword("RETURNING") || t.IsKeyword("AND") || t.IsKeyword("OR")
                   || t.IsKeyword("ON") || t.IsKeyword("JOIN") || t.IsKeyword("THEN")
                   || t.IsKeyword("ELSE") || t.IsKeyword("WHEN"));
    }
}
