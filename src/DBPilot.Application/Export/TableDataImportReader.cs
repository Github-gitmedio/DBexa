using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace DBPilot.Application.Export;

/// <summary>
/// Parses a CSV/JSON/Excel file into a column list + rows for the Table node's "Importar
/// datos" menu. The caller turns the result into batched INSERT statements opened in a SQL
/// tab for review - this never writes to the database itself.
/// </summary>
public static class TableDataImportReader
{
    public static (List<string> Columns, List<List<string?>> Rows) ReadCsv(string path)
    {
        var lines = File.ReadAllLines(path, Encoding.UTF8);
        if (lines.Length == 0)
            return ([], []);

        var columns = ParseCsvLine(lines[0]);
        var rows = lines.Skip(1)
            .Where(line => line.Length > 0)
            .Select(ParseCsvLine)
            .ToList();

        return (columns, rows.Select(r => r.Cast<string?>().ToList()).ToList());
    }

    public static (List<string> Columns, List<List<string?>> Rows) ReadJson(string path)
    {
        using var stream = File.OpenRead(path);
        using var document = JsonDocument.Parse(stream);

        var columns = new List<string>();
        var rows = new List<List<string?>>();

        foreach (var element in document.RootElement.EnumerateArray())
        {
            foreach (var property in element.EnumerateObject())
                if (!columns.Contains(property.Name))
                    columns.Add(property.Name);
        }

        foreach (var element in document.RootElement.EnumerateArray())
        {
            var row = new List<string?>(columns.Count);
            foreach (var column in columns)
                row.Add(element.TryGetProperty(column, out var value) && value.ValueKind != JsonValueKind.Null
                    ? value.ToString()
                    : null);
            rows.Add(row);
        }

        return (columns, rows);
    }

    public static (List<string> Columns, List<List<string?>> Rows) ReadExcel(string path)
    {
        using var workbook = new XLWorkbook(path);
        var sheet = workbook.Worksheets.First();
        var usedRows = sheet.RangeUsed()?.RowsUsed().ToList() ?? [];
        if (usedRows.Count == 0)
            return ([], []);

        var headerRow = usedRows[0];
        var columns = headerRow.Cells().Select(c => c.GetString()).ToList();

        var rows = new List<List<string?>>();
        foreach (var dataRow in usedRows.Skip(1))
        {
            var row = new List<string?>(columns.Count);
            for (var i = 1; i <= columns.Count; i++)
            {
                var cell = dataRow.Worksheet.Cell(dataRow.RowNumber(), i);
                row.Add(cell.IsEmpty() ? null : cell.GetString());
            }
            rows.Add(row);
        }

        return (columns, rows);
    }

    private static List<string> ParseCsvLine(string line)
    {
        var fields = new List<string>();
        var current = new StringBuilder();
        var inQuotes = false;

        for (var i = 0; i < line.Length; i++)
        {
            var ch = line[i];
            if (inQuotes)
            {
                if (ch == '"' && i + 1 < line.Length && line[i + 1] == '"') { current.Append('"'); i++; }
                else if (ch == '"') inQuotes = false;
                else current.Append(ch);
            }
            else
            {
                if (ch == '"') inQuotes = true;
                else if (ch == ',') { fields.Add(current.ToString()); current.Clear(); }
                else current.Append(ch);
            }
        }

        fields.Add(current.ToString());
        return fields;
    }
}
