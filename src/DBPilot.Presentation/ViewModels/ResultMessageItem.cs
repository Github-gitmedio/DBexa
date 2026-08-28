using System.Text.RegularExpressions;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Severidad visual de un mensaje emitido durante una consulta.</summary>
public enum ResultMessageSeverity { Information, Warning, Error }

/// <summary>
/// Adaptador visual de un mensaje de resultado. Conserva el texto original para copiarlo
/// íntegramente y extrae, cuando existe, la posición que PostgreSQL o el validador reportó.
/// </summary>
public sealed class ResultMessageItem
{
    private static readonly Regex LineColumnPattern = new(
        @"L[ií]nea\s+(?<line>\d+)(?:\s*,\s*columna\s+(?<column>\d+))?",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex PositionPattern = new(
        @"Posici[oó]n\s+(?<position>\d+)",
        RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);
    private static readonly Regex SemanticCodePattern = new(
        @"\[SQL_S(?<code>\d{3})\]", RegexOptions.IgnoreCase | RegexOptions.CultureInvariant | RegexOptions.Compiled);

    private ResultMessageItem(
        string text,
        ResultMessageSeverity severity,
        Guid? editorSessionId,
        int? line,
        int? column,
        int? offset)
    {
        Text = text;
        Severity = severity;
        EditorSessionId = editorSessionId;
        Line = line;
        Column = column;
        Offset = offset;
    }

    public string Text { get; }
    public ResultMessageSeverity Severity { get; }
    public Guid? EditorSessionId { get; }
    public int? Line { get; }
    public int? Column { get; }
    public int? Offset { get; }
    public bool CanNavigate => EditorSessionId is not null && Line is > 0;
    public string LocationText => !CanNavigate
        ? string.Empty
        : Column is > 0 ? $"Línea {Line}, columna {Column}" : $"Línea {Line}";

    public static ResultMessageItem Create(
        string? text,
        Guid? editorSessionId,
        string? sourceSql,
        ResultMessageSeverity? severity = null)
    {
        var message = text?.Trim() ?? string.Empty;
        var (line, column, offset) = Locate(message, sourceSql);
        return new ResultMessageItem(message, severity ?? InferSeverity(message), editorSessionId, line, column, offset);
    }

    private static (int? Line, int? Column, int? Offset) Locate(string message, string? sourceSql)
    {
        var lineMatch = LineColumnPattern.Match(message);
        if (lineMatch.Success && int.TryParse(lineMatch.Groups["line"].Value, out var line) && line > 0)
        {
            var column = int.TryParse(lineMatch.Groups["column"].Value, out var parsedColumn) && parsedColumn > 0
                ? parsedColumn : 1;
            return (line, column, OffsetFor(sourceSql, line, column));
        }

        var positionMatch = PositionPattern.Match(message);
        if (positionMatch.Success && int.TryParse(positionMatch.Groups["position"].Value, out var position) && position > 0)
        {
            int? offset = sourceSql is null ? null : Math.Clamp(position - 1, 0, sourceSql.Length);
            if (offset is not null)
            {
                var (positionLine, column) = LineColumnFor(sourceSql!, offset.Value);
                return (positionLine, column, offset);
            }
        }

        return (null, null, null);
    }

    private static int? OffsetFor(string? sql, int line, int column)
    {
        if (string.IsNullOrEmpty(sql)) return null;
        var currentLine = 1;
        var lineStart = 0;
        for (var index = 0; index < sql.Length && currentLine < line; index++)
        {
            if (sql[index] != '\n') continue;
            currentLine++;
            lineStart = index + 1;
        }
        if (currentLine != line) return null;
        return Math.Clamp(lineStart + Math.Max(0, column - 1), lineStart, sql.Length);
    }

    private static (int Line, int Column) LineColumnFor(string sql, int offset)
    {
        var line = 1;
        var column = 1;
        for (var index = 0; index < Math.Min(offset, sql.Length); index++)
        {
            if (sql[index] == '\n') { line++; column = 1; }
            else if (sql[index] != '\r') column++;
        }
        return (line, column);
    }

    private static ResultMessageSeverity InferSeverity(string message)
    {
        var upper = message.ToUpperInvariant();
        if (upper.StartsWith("[WARNING]", StringComparison.Ordinal) ||
            upper.Contains("ADVERTENCIA", StringComparison.Ordinal) ||
            upper.Contains(" ATENCIÓN", StringComparison.Ordinal) ||
            upper.Contains("CANCELAD", StringComparison.Ordinal) ||
            SemanticCodePattern.Match(message) is { Success: true } semantic && semantic.Groups["code"].Value == "008")
            return ResultMessageSeverity.Warning;

        if (upper.StartsWith("[ERROR]", StringComparison.Ordinal) ||
            upper.StartsWith("[FATAL]", StringComparison.Ordinal) ||
            upper.StartsWith("[PANIC]", StringComparison.Ordinal) ||
            upper.Contains("ERROR", StringComparison.Ordinal) ||
            upper.Contains("EXCEPTION", StringComparison.Ordinal) ||
            upper.Contains("NO SE PUDO", StringComparison.Ordinal) ||
            upper.Contains("NO SE EJECUTÓ", StringComparison.Ordinal) ||
            upper.Contains(" FALLÓ", StringComparison.Ordinal) ||
            SemanticCodePattern.IsMatch(message))
            return ResultMessageSeverity.Error;

        return ResultMessageSeverity.Information;
    }
}
