using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>
/// SQL0007 — coma final: una ',' inmediatamente antes de un cierre de lista
/// (FROM, ')', ';' o fin del documento).
/// </summary>
public sealed class TrailingCommaRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];
            if (!t.IsPunctuation(",")) continue;
            if (i + 1 >= ctx.Code.Count) continue;

            var next = ctx.Code[i + 1];
            if (IsListClose(next))
                yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Error,
                    SqlDiagnosticCodes.TrailingComma, "Coma final: sobra antes del cierre.");
        }
    }

    private static bool IsListClose(SqlToken t)
    {
        if (t.Kind == SqlTokenKind.EndOfInput) return true;
        if (t.IsPunctuation(")") || t.IsPunctuation(";")) return true;
        return t.Kind == SqlTokenKind.Keyword
               && (t.IsKeyword("FROM") || t.IsKeyword("VALUES") || t.IsKeyword("GROUP")
                   || t.IsKeyword("ORDER") || t.IsKeyword("HAVING") || t.IsKeyword("LIMIT")
                   || t.IsKeyword("WHERE") || t.IsKeyword("UNION") || t.IsKeyword("INTERSECT")
                   || t.IsKeyword("EXCEPT") || t.IsKeyword("RETURNING"));
    }
}
