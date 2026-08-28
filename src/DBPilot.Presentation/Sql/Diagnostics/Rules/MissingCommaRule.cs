using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>
/// SQL0005 — posible coma faltante entre dos elementos consecutivos de la lista de selección
/// (SELECT a b → SELECT a, b). Solo dentro de la cláusula SELECT para evitar confundir con
/// alias de tabla (FROM users u) u otros contextos.
/// </summary>
public sealed class MissingCommaRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        var inSelect = false;

        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];

            if (t.Kind == SqlTokenKind.Keyword)
            {
                // Cualquier cláusula siguiente cierra la lista de selección.
                if (t.IsKeyword("SELECT")) { inSelect = true; continue; }
                if (t.IsKeyword("FROM") || t.IsKeyword("WHERE") || t.IsKeyword("GROUP")
                    || t.IsKeyword("ORDER") || t.IsKeyword("HAVING") || t.IsKeyword("LIMIT")
                    || t.IsKeyword("UNION") || t.IsKeyword("INTERSECT") || t.IsKeyword("EXCEPT")
                    || t.IsKeyword("RETURNING"))
                { inSelect = false; continue; }
            }

            if (!inSelect) continue;
            if (i + 1 >= ctx.Code.Count) continue;

            var a = t;
            var b = ctx.Code[i + 1];
            if (IsValue(a) && IsValue(b))
            {
                // PostgreSQL permite alias sin AS: SELECT id nombre. Dos valores donde el
                // segundo es identificador no son evidencia suficiente de una coma omitida.
                if (b.Kind is SqlTokenKind.Identifier or SqlTokenKind.QuotedIdentifier)
                    continue;

                yield return ctx.Make(a.End, b.Start, DiagnosticSeverity.Warning,
                    SqlDiagnosticCodes.MissingComma, $"Posible coma faltante entre '{a.Text}' y '{b.Text}'.");
            }
        }
    }

    private static bool IsValue(SqlToken t)
        => t.Kind is SqlTokenKind.Identifier
                    or SqlTokenKind.Number
                    or SqlTokenKind.String
                    or SqlTokenKind.QuotedIdentifier;
}
