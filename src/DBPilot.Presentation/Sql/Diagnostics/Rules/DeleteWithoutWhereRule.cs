using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>SQL_W002 — DELETE FROM … sin WHERE (eliminaría todas las filas).</summary>
public sealed class DeleteWithoutWhereRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        foreach (var (start, end) in ctx.Statements())
        {
            int? kwIdx = null;
            var hasWhere = false;
            var hasFrom = false;

            for (var i = start; i < end; i++)
            {
                var t = ctx.Code[i];
                if (t.IsKeyword("WHERE")) hasWhere = true;
                else if (t.IsKeyword("FROM")) hasFrom = true;
                else if (kwIdx is null && t.IsKeyword("DELETE")) kwIdx = i;
            }

            if (kwIdx is { } idx && hasFrom && !hasWhere)
            {
                var t = ctx.Code[idx];
                yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Warning,
                    SqlDiagnosticCodes.DeleteWithoutWhere, "DELETE sin cláusula WHERE: eliminará todas las filas.");
            }
        }
    }
}
