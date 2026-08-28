using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>SQL_W001 — UPDATE … SET sin WHERE (modificaría todas las filas).</summary>
public sealed class UpdateWithoutWhereRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        foreach (var (start, end) in ctx.Statements())
        {
            int? kwIdx = null;
            var hasWhere = false;
            var hasSet = false;

            for (var i = start; i < end; i++)
            {
                var t = ctx.Code[i];
                if (t.IsKeyword("WHERE")) hasWhere = true;
                else if (t.IsKeyword("SET")) hasSet = true;
                else if (kwIdx is null && t.IsKeyword("UPDATE")) kwIdx = i;
            }

            if (kwIdx is { } idx && hasSet && !hasWhere)
            {
                // UPDATE forma parte de una cláusula UPSERT/MERGE y no representa una
                // actualización global independiente.
                var isConflictUpdate = idx > start && ctx.Code[idx - 1].IsKeyword("DO")
                    && Enumerable.Range(start, idx - start).Any(i => ctx.Code[i].IsKeyword("CONFLICT"));
                var isMergeUpdate = idx > start && ctx.Code[idx - 1].IsKeyword("THEN")
                    && Enumerable.Range(start, idx - start).Any(i => ctx.Code[i].IsKeyword("MERGE"));
                if (isConflictUpdate || isMergeUpdate)
                    continue;

                var t = ctx.Code[idx];
                yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Warning,
                    SqlDiagnosticCodes.UpdateWithoutWhere, "UPDATE sin cláusula WHERE: afectará a todas las filas.");
            }
        }
    }
}
