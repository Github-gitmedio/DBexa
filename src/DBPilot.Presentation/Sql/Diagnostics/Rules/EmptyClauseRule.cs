using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>
/// SQL0011 — cláusula vacía: WHERE/HAVING/ON sin expresión, o IN () con lista vacía.
/// </summary>
public sealed class EmptyClauseRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];
            if (t.Kind != SqlTokenKind.Keyword) continue;
            if (i + 1 >= ctx.Code.Count) continue;
            var next = ctx.Code[i + 1];

            // IN () → lista vacía
            if (t.IsKeyword("IN"))
            {
                if (next.IsPunctuation("(") && i + 2 < ctx.Code.Count && ctx.Code[i + 2].IsPunctuation(")"))
                    yield return ctx.Make(t.Start, ctx.Code[i + 2].End, DiagnosticSeverity.Error,
                        SqlDiagnosticCodes.EmptyClause, "Cláusula IN vacía: falta la lista de valores.");
                continue;
            }

            // WHERE / HAVING / ON seguidos de un límite de cláusula
            if (t.IsKeyword("WHERE") || t.IsKeyword("HAVING") || t.IsKeyword("ON"))
            {
                if (IsEmptyContinuation(next))
                    yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Error,
                        SqlDiagnosticCodes.EmptyClause, $"Cláusula {t.Text.ToUpperInvariant()} vacía: falta la expresión.");
            }
        }
    }

    private static bool IsEmptyContinuation(SqlToken t)
    {
        if (t.Kind is SqlTokenKind.EndOfInput) return true;
        if (t.IsPunctuation(")") || t.IsPunctuation(";")) return true;
        return t.Kind == SqlTokenKind.Keyword
               && (t.IsKeyword("FROM") || t.IsKeyword("GROUP") || t.IsKeyword("ORDER")
                   || t.IsKeyword("HAVING") || t.IsKeyword("LIMIT") || t.IsKeyword("WHERE")
                   || t.IsKeyword("UNION") || t.IsKeyword("INTERSECT") || t.IsKeyword("EXCEPT")
                   || t.IsKeyword("RETURNING") || t.IsKeyword("JOIN"));
    }
}
