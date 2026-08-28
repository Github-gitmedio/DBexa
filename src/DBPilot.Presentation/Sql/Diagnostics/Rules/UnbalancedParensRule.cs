using System.Collections.Generic;
using DBPilot.Presentation.Sql;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>
/// SQL0003 / SQL0010 — paréntesis desbalanceados. Cuando un '(' sin cerrar pertenece a una
/// llamada a función conocida, se emite el código específico SQL0010 (llamada a función sin cerrar).
/// </summary>
public sealed class UnbalancedParensRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        var openStack = new Stack<int>();

        for (var i = 0; i < ctx.Code.Count; i++)
        {
            var t = ctx.Code[i];
            if (t.IsPunctuation("(")) openStack.Push(i);
            else if (t.IsPunctuation(")"))
            {
                if (openStack.Count == 0)
                    yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Error,
                        SqlDiagnosticCodes.UnbalancedParen, "')' sin su '(' correspondiente.");
                else
                    openStack.Pop();
            }
        }

        // '(' abiertos sin cerrar
        foreach (var idx in openStack)
        {
            var open = ctx.Code[idx];
            var isFunction = idx > 0
                             && ctx.Code[idx - 1].Kind is SqlTokenKind.Identifier or SqlTokenKind.Keyword
                             && PostgresSyntaxCatalog.IsFunction(ctx.Code[idx - 1].Text);

            if (isFunction)
                yield return ctx.Make(open.Start, open.End, DiagnosticSeverity.Error,
                    SqlDiagnosticCodes.UnclosedFunctionCall, "Llamada a función sin cerrar ')'.");
            else
                yield return ctx.Make(open.Start, open.End, DiagnosticSeverity.Error,
                    SqlDiagnosticCodes.UnbalancedParen, "'(' sin su ')' correspondiente.");
        }
    }
}
