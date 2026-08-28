using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics.Rules;

/// <summary>SQL0001 — cadena o identificador entre comillas sin cerrar.', ", $tag$).</summary>
public sealed class UnclosedStringRule : ISqlDiagnosticRule
{
    public IEnumerable<Diagnostic> Analyze(SqlAnalysisContext ctx)
    {
        foreach (var t in ctx.Code)
        {
            if (t.Kind is not (SqlTokenKind.String or SqlTokenKind.QuotedIdentifier)) continue;
            if (IsClosed(t.Text)) continue;
            yield return ctx.Make(t.Start, t.End, DiagnosticSeverity.Error,
                SqlDiagnosticCodes.UnclosedString, "Cadena de texto sin cerrar.");
        }
    }

    private static bool IsClosed(string text)
    {
        if (text.Length == 0) return true;
        return text[0] switch
        {
            '\'' => text.Length >= 2 && text[^1] == '\'',
            '"'  => text.Length >= 2 && text[^1] == '"',
            '$'  => DollarClosed(text),
            _    => true
        };
    }

    private static bool DollarClosed(string text)
    {
        var second = text.IndexOf('$', 1);
        if (second < 0) return false;
        var tag = text[..(second + 1)];
        return text.Length > tag.Length && text.EndsWith(tag, System.StringComparison.Ordinal);
    }
}
