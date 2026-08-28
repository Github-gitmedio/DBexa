using System.Data;
using System.Text;
using System.Text.RegularExpressions;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Bloques visuales tipados que componen una respuesta del asistente. Mantenerlos
/// separados evita representar SQL y resultados tabulares como Markdown crudo.
/// </summary>
public abstract class AssistantContentBlock
{
    public abstract string CopyText { get; }
}

public sealed class AssistantTextContentBlock(string text) : AssistantContentBlock
{
    public string Text { get; } = text;
    public override string CopyText => Text;
}

public sealed class AssistantCodeContentBlock(string code, string language) : AssistantContentBlock
{
    public string Code { get; } = code.Trim();
    public string Language { get; } = NormalizeLanguage(language);
    public bool IsSql => Language == "Sql";
    public string Title => IsSql ? "SQL" : Language == "Json" ? "JSON" : "Código";
    public double PreferredHeight => Math.Clamp(Code.Count(character => character == '\n') * 18d + 58d, 92d, 280d);
    public override string CopyText => Code;

    private static string NormalizeLanguage(string language) => language.Trim().ToLowerInvariant() switch
    {
        "sql" or "pgsql" or "postgres" or "postgresql" or "plpgsql" => "Sql",
        "json" or "jsonb" => "Json",
        _ => "PlainText"
    };
}

public sealed class AssistantTableContentBlock : AssistantContentBlock
{
    private readonly string _copyText;

    private AssistantTableContentBlock(string title, DataView rows, int rowCount, string copyText)
    {
        Title = title;
        Rows = rows;
        RowCount = rowCount;
        _copyText = copyText;
    }

    public string Title { get; }
    public DataView Rows { get; }
    public int RowCount { get; }
    public string RowCountText => RowCount == 1 ? "1 fila" : $"{RowCount} filas";
    public override string CopyText => _copyText;

    public static AssistantTableContentBlock FromMarkdown(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows,
        string title = "Resultado tabular")
    {
        if (TryNormalizeVerticalRecords(headers, rows, out var recordHeaders, out var recordRows))
            return Create(title, recordHeaders, recordRows);

        return Create(title, headers, rows.Select(row => row.Cast<object?>().ToArray()).ToArray());
    }

    public static AssistantTableContentBlock FromQueryResult(QueryResult result, string? title = null) =>
        Create(title ?? result.Title ?? "Resultado de la consulta", result.ColumnNames, result.Rows);

    private static AssistantTableContentBlock Create(
        string title,
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var table = new DataTable();
        var normalizedHeaders = NormalizeHeaders(headers, rows);
        foreach (var header in normalizedHeaders)
            table.Columns.Add(header, typeof(string));

        var tsv = new StringBuilder();
        tsv.AppendLine(string.Join('\t', normalizedHeaders));
        foreach (var source in rows)
        {
            var values = new object[normalizedHeaders.Count];
            for (var index = 0; index < values.Length; index++)
            {
                var value = index < source.Count ? FormatValue(source[index]) : string.Empty;
                values[index] = value;
            }

            table.Rows.Add(values);
            tsv.AppendLine(string.Join('\t', values.Select(value => value?.ToString() ?? string.Empty)));
        }

        return new AssistantTableContentBlock(title, table.DefaultView, table.Rows.Count, tsv.ToString().TrimEnd());
    }

    private static IReadOnlyList<string> NormalizeHeaders(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        var count = Math.Max(headers.Count, rows.Count == 0 ? 0 : rows.Max(row => row.Count));
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        var result = new List<string>(count);
        for (var index = 0; index < count; index++)
        {
            var baseName = index < headers.Count && !string.IsNullOrWhiteSpace(headers[index])
                ? CleanInlineMarkdown(headers[index])
                : $"Columna {index + 1}";
            var name = baseName;
            var suffix = 2;
            while (!used.Add(name))
                name = $"{baseName} ({suffix++})";
            result.Add(name);
        }

        return result;
    }

    /// <summary>
    /// Algunos modelos representan una fila como pares verticales "Columna | Valor".
    /// Una grilla de resultados necesita la orientación de un DataSet: campos arriba y
    /// un registro por fila. También reconoce varios registros cuando vuelve a aparecer
    /// el primer campo, sin modificar tablas Markdown que ya son horizontales.
    /// </summary>
    private static bool TryNormalizeVerticalRecords(
        IReadOnlyList<string> headers,
        IReadOnlyList<IReadOnlyList<string>> rows,
        out IReadOnlyList<string> recordHeaders,
        out IReadOnlyList<IReadOnlyList<object?>> recordRows)
    {
        recordHeaders = [];
        recordRows = [];
        if (headers.Count != 2 || rows.Count < 2 ||
            !IsFieldHeader(headers[0]) || !IsValueHeader(headers[1]) ||
            rows.Any(row => row.Count < 2 || string.IsNullOrWhiteSpace(row[0])))
            return false;

        var columnOrder = new List<string>();
        var records = new List<Dictionary<string, string>>();
        var current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
        foreach (var row in rows)
        {
            var field = CleanInlineMarkdown(row[0]).Trim();
            if (field.Length > 128) return false;
            if (current.ContainsKey(field))
            {
                records.Add(current);
                current = new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase);
            }

            if (!columnOrder.Contains(field, StringComparer.OrdinalIgnoreCase))
                columnOrder.Add(field);
            current[field] = row[1];
        }
        if (current.Count > 0) records.Add(current);
        if (columnOrder.Count < 2 || records.Count == 0) return false;

        recordHeaders = columnOrder;
        recordRows = records.Select(record =>
            (IReadOnlyList<object?>)columnOrder
                .Select(column => record.TryGetValue(column, out var value) ? (object?)value : null)
                .ToArray()).ToArray();
        return true;
    }

    private static bool IsFieldHeader(string value) => value.Trim().ToLowerInvariant() is
        "columna" or "column" or "campo" or "field";

    private static bool IsValueHeader(string value) => value.Trim().ToLowerInvariant() is
        "valor" or "value";

    private static string FormatValue(object? value) => value switch
    {
        null or DBNull => "NULL",
        byte[] bytes => $"[binario: {bytes.Length} bytes]",
        Array array => $"[{string.Join(", ", array.Cast<object?>().Select(FormatValue))}]",
        DateTime dateTime => dateTime.ToString("yyyy-MM-dd HH:mm:ss.fff"),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("yyyy-MM-dd HH:mm:ss.fff zzz"),
        _ => value.ToString() ?? string.Empty
    };

    internal static string CleanInlineMarkdown(string value) => AssistantContentParser.CleanInlineMarkdown(value);
}

/// <summary>
/// Parser deliberadamente acotado al Markdown que producen los proveedores de IA:
/// texto, bloques de código cercados y tablas. No interpreta HTML ni ejecuta contenido.
/// </summary>
public static partial class AssistantContentParser
{
    public static IReadOnlyList<AssistantContentBlock> Parse(string? content, string? suggestedSql = null)
    {
        var result = new List<AssistantContentBlock>();
        var lines = (content ?? string.Empty).Replace("\r\n", "\n", StringComparison.Ordinal).Split('\n');
        var text = new List<string>();

        void FlushText()
        {
            var normalized = NormalizeText(text);
            text.Clear();
            if (!string.IsNullOrWhiteSpace(normalized))
                result.Add(new AssistantTextContentBlock(normalized));
        }

        for (var index = 0; index < lines.Length;)
        {
            var fence = FenceRegex().Match(lines[index]);
            if (fence.Success)
            {
                FlushText();
                var language = fence.Groups["language"].Value;
                var code = new StringBuilder();
                index++;
                while (index < lines.Length && !ClosingFenceRegex().IsMatch(lines[index]))
                {
                    if (code.Length > 0) code.AppendLine();
                    code.Append(lines[index++]);
                }
                if (index < lines.Length) index++;
                if (code.Length > 0)
                    result.Add(new AssistantCodeContentBlock(code.ToString(), language));
                continue;
            }

            if (index + 1 < lines.Length && IsTableRow(lines[index]) && IsTableSeparator(lines[index + 1]))
            {
                FlushText();
                var headers = SplitTableRow(lines[index]);
                var rows = new List<IReadOnlyList<string>>();
                index += 2;
                while (index < lines.Length && IsTableRow(lines[index]) && !string.IsNullOrWhiteSpace(lines[index]))
                    rows.Add(SplitTableRow(lines[index++]));
                result.Add(AssistantTableContentBlock.FromMarkdown(headers, rows));
                continue;
            }

            text.Add(lines[index++]);
        }

        FlushText();
        if (!string.IsNullOrWhiteSpace(suggestedSql) &&
            !result.OfType<AssistantCodeContentBlock>().Any(block =>
                block.IsSql && string.Equals(block.Code.Trim(), suggestedSql.Trim(), StringComparison.Ordinal)))
        {
            result.Add(new AssistantCodeContentBlock(suggestedSql, "sql"));
        }

        return result;
    }

    public static IReadOnlyList<AssistantTableContentBlock> FromQueryResult(QueryResult? result)
    {
        if (result is null) return [];
        var sets = result.ResultSets.Count > 0 ? result.ResultSets : [result];
        return sets
            .Where(set => set.ColumnNames.Count > 0)
            .Select((set, index) => AssistantTableContentBlock.FromQueryResult(
                set, sets.Count > 1 ? $"Resultado {index + 1}" : null))
            .ToArray();
    }

    internal static string CleanInlineMarkdown(string value) => LinkRegex().Replace(
        InlineCodeRegex().Replace(
            StrongRegex().Replace(value, match =>
                match.Groups[1].Success ? match.Groups[1].Value : match.Groups[2].Value), "$1"),
        match => $"{match.Groups["text"].Value} ({match.Groups["url"].Value})");

    private static string NormalizeText(IReadOnlyList<string> lines)
    {
        // El visor de explicaciones interpreta títulos, negritas, listas, enlaces y
        // código en línea. Sólo se recortan bordes; no se destruye la semántica Markdown.
        return string.Join(Environment.NewLine, lines).Trim();
    }

    private static bool IsTableRow(string line) => line.Count(character => character == '|') >= 2;

    private static bool IsTableSeparator(string line)
    {
        var cells = SplitTableRow(line);
        return cells.Count > 0 && cells.All(cell => TableSeparatorCellRegex().IsMatch(cell));
    }

    private static IReadOnlyList<string> SplitTableRow(string line)
    {
        var trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];
        return trimmed.Split('|').Select(cell => CleanInlineMarkdown(cell.Trim())).ToArray();
    }

    [GeneratedRegex(@"^\s*```(?<language>[A-Za-z0-9_+\-]*)\s*$")]
    private static partial Regex FenceRegex();

    [GeneratedRegex(@"^\s*```\s*$")]
    private static partial Regex ClosingFenceRegex();

    [GeneratedRegex(@"^:?-{3,}:?$")]
    private static partial Regex TableSeparatorCellRegex();

    [GeneratedRegex(@"\*\*(.+?)\*\*|__(.+?)__")]
    private static partial Regex StrongRegex();

    [GeneratedRegex(@"`([^`]+)`")]
    private static partial Regex InlineCodeRegex();

    [GeneratedRegex(@"\[(?<text>[^\]]+)\]\((?<url>[^)]+)\)")]
    private static partial Regex LinkRegex();
}
