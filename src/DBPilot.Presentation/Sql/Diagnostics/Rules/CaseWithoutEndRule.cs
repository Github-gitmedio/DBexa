using System.Collections.Generic;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>SQL0009 — expresión CASE sin su END. Balancea CASE/END con una pila.</summary>
public sealed class CaseWithoutEndRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        var openCases = new Stack<int>();

        foreach (var t in ctx.Code)
        {
            if (t.IsKeyword("CASE")) openCases.Push(t.Start);
            else if (t.IsKeyword("END"))
            {
                if (openCases.Count > 0) openCases.Pop();
            }
        }

        foreach (var start in openCases)
        {
            yield return ctx.Make(start, start + 4, DiagnosticSeverity.Error,
                SqlDiagnosticCodes.CaseWithoutEnd, "CASE sin su END correspondiente.");
        }
    }
}
