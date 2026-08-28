using System.Collections.Generic;
using DBPilot.Presentation.Sql.Lexing;
using ICSharpCode.AvalonEdit.Diagnostics;

namespace DBPilot.Presentation.Sql.Diagnostics;

/// <summary>
/// Contexto compartido por todas las reglas en un análisis: texto, lista completa de tokens y
/// lista de "tokens de código" (sin whitespace ni comentarios). Se construye una sola vez por
/// análisis (lex único) y expone utilidades de offset→línea/columna y factoría de diagnósticos.
/// </summary>
public sealed class SqlAnalysisContext
{
    public string Text { get; }
    public IReadOnlyList<SqlToken> Tokens { get; }
    /// <summary>Tokens relevantes para la mayoría de reglas (se omite whitespace y comentarios).</summary>
    public IReadOnlyList<SqlToken> Code { get; }

    public SqlAnalysisContext(string text, IReadOnlyList<SqlToken> tokens, IReadOnlyList<SqlToken> code)
    {
        Text = text;
        Tokens = tokens;
        Code = code;
    }

    /// <summary>Convierte un offset absoluto en (línea, columna) base 1.</summary>
    public (int Line, int Column) LineCol(int offset)
    {
        var line = 1;
        var col = 1;
        var limit = offset < Text.Length ? offset : Text.Length;
        for (var i = 0; i < limit; i++)
        {
            if (Text[i] == '\n') { line++; col = 1; }
            else col++;
        }
        return (line, col);
    }

    /// <summary>Factoría que valida/clampa offsets y crea un <see cref="Diagnostic"/> del fork.</summary>
    public Diagnostic Make(int start, int end, DiagnosticSeverity severity, string code, string message)
    {
        var len = Text.Length;
        if (start < 0) start = 0;
        if (start > len) start = len;
        if (end > len) end = len;
        if (end < start) end = start;
        return new Diagnostic(start, end, severity, message, "SQL", code);
    }

    /// <summary>Itera los rangos [startIdx, endIdx) de <see cref="Code"/> por sentencia (';').</summary>
    public IEnumerable<(int Start, int End)> Statements()
    {
        var start = 0;
        for (var i = 0; i < Code.Count; i++)
        {
            if (Code[i].IsPunctuation(";"))
            {
                yield return (start, i);
                start = i + 1;
            }
        }
        if (start < Code.Count)
            yield return (start, Code.Count);
    }
}
