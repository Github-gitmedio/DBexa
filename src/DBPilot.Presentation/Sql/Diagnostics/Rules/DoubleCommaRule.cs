using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>SQL0006 — coma duplicada (,,). Se reporta una vez por secuencia.</summary>
public sealed class DoubleCommaRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];
            if (!t.IsPunctuation(",")) continue;
            if (i + 1 >= ctx.Code.Count || !ctx.Code[i + 1].IsPunctuation(",")) continue;
            // Inicio de una secuencia de comas (evita reportar varias veces la misma)
            if (i > 0 && ctx.Code[i - 1].IsPunctuation(",")) continue;

            yield return ctx.Make(ctx.Code[i + 1].Start, ctx.Code[i + 1].End,
                DiagnosticSeverity.Error, SqlDiagnosticCodes.DoubleComma, "Coma duplicada.");
        }
    }
}
