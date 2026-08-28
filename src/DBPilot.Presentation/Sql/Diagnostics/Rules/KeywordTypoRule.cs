using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>
/// SQL0004 — error tipográfico en palabra clave. Sugiere la palabra clave más cercana por
/// distancia de edición, con umbrales para evitar falsos positivos sobre identificadores válidos.
/// </summary>
public sealed class KeywordTypoRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];
            if (t.Kind != SqlTokenKind.Identifier) continue;
            var w = t.Text;
            if (w.Length < 4) continue;                          // too short → ambiguous
            if (i > 0 && ctx.Code[i - 1].IsPunctuation(".")) continue;  // qualified name (tabla.col)

            string? best = null;
            var bestDist = int.MaxValue;
            foreach (var kw in SqlKeywords.TypoCandidates)
            {
                var d = Levenshtein.Distance(w, kw);
                if (d < bestDist) { bestDist = d; best = kw; }
            }

            if (best is null || bestDist == 0 || bestDist > 2) continue;
            if (bestDist > w.Length / 2.0) continue;             // umbral relativo

            yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Warning,
                SqlDiagnosticCodes.KeywordTypo, $"¿Quisiste decir '{best}'?");
        }
    }
}
