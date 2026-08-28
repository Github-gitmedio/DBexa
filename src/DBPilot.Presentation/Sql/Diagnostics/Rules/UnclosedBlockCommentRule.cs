using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>SQL0002 — comentario de bloque /* ... */ sin cerrar.</summary>
public sealed class UnclosedBlockCommentRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        foreach (var t in ctx.Tokens)
        {
            if (t.Kind != SqlTokenKind.Comment) continue;
            if (!t.Text.StartsWith("/*")) continue;        // ignorar comentarios de línea
            if (t.Text.EndsWith("*/")) continue;            // cerrado (caso no anidado)
            yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Error,
                SqlDiagnosticCodes.UnclosedBlockComment, "Comentario de bloque sin cerrar.");
        }
    }
}
