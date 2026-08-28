using System.Globalization;
using System.Text;
using System.Text.Json;
using ClosedXML.Excel;

namespace DBPilot.Application.Export;

/// <summary>
/// Writes a table's already-fetched rows (column names + row values, same shape
/// ExecuteQueryCommand returns) to a file in one of the formats the Table node's "Exportar"
/// submenu offers. Streams CSV/JSON/XML/SQL row-by-row; ClosedXML itself buffers the whole
/// workbook in memory for WriteExcel - an accepted Phase-1 limit for very large tables.
/// </summary>
public static class TableDataExportWriter
{
    public static void WriteCsv(string path, IReadOnlyList<string> columnNames, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        using var writer = new StreamWriter(path, append: false, Encoding.UTF8);
        writer.WriteLine(string.Join(",", columnNames.Select(CsvField)));
        foreach (var row in rows)
            writer.WriteLine(string.Join(",", row.Select(v => CsvField(FormatPlain(v)))));
    }

    public static void WriteJson(string path, IReadOnlyList<string> columnNames, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        using var stream = File.Create(path);
        using var writer = new Utf8JsonWriter(stream, new JsonWriterOptions { Indented = true });

        writer.WriteStartArray();
        foreach (var row in rows)
        {
            writer.WriteStartObject();
            for (var i = 0; i < columnNames.Count; i++)
                WriteJsonValue(writer, columnNames[i], row[i]);
            writer.WriteEndObject();
        }
        writer.WriteEndArray();
    }

    public static void WriteXml(string path, string rowElementName, IReadOnlyList<string> columnNames, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        using var writer = System.Xml.XmlWriter.Create(path, new System.Xml.XmlWriterSettings { Indent = true });
        writer.WriteStartDocument();
        writer.WriteStartElement("Rows");
        foreach (var row in rows)
        {
            writer.WriteStartElement(System.Xml.XmlConvert.EncodeLocalName(rowElementName));
            for (var i = 0; i < columnNames.Count; i++)
            {
                writer.WriteStartElement(System.Xml.XmlConvert.EncodeLocalName(columnNames[i]));
                var value = row[i];
                if (value is not null)
                    writer.WriteValue(FormatPlain(value));
                writer.WriteEndElement();
            }
            writer.WriteEndElement();
        }
        writer.WriteEndElement();
        writer.WriteEndDocument();
    }

    /// <summary>A real data dump: CREATE TABLE (the table's actual DDL) followed by one INSERT per row - distinct from the column-template "Generate script: INSERT" menu item.</summary>
    public static void WriteSql(string path, string createScript, string schema, string table, IReadOnlyList<string> columnNames, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        using var writer = new StreamWriter(path, append: false, Encoding.UTF8);
        AppendSql(writer, createScript, schema, table, columnNames, rows);
    }

    /// <summary>Same per-table dump as <see cref="WriteSql"/>, but onto an already-open writer - lets a whole-database backup loop over every table without reopening a file each time.</summary>
    public static void AppendSql(TextWriter writer, string createScript, string schema, string table, IReadOnlyList<string> columnNames, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        writer.WriteLine(createScript);
        writer.WriteLine();

        var qualifiedName = $"{QuoteIdentifier(schema)}.{QuoteIdentifier(table)}";
        var columnList = string.Join(", ", columnNames.Select(QuoteIdentifier));
        foreach (var row in rows)
        {
            var values = string.Join(", ", row.Select(FormatSqlLiteral));
            writer.WriteLine($"INSERT INTO {qualifiedName} ({columnList}) VALUES ({values});");
        }
    }

    public static void WriteExcel(string path, string sheetName, IReadOnlyList<string> columnNames, IReadOnlyList<IReadOnlyList<object?>> rows)
    {
        using var workbook = new XLWorkbook();
        var sheet = workbook.Worksheets.Add(NormalizeWorksheetName(sheetName));

        for (var i = 0; i < columnNames.Count; i++)
            sheet.Cell(1, i + 1).Value = columnNames[i];

        for (var r = 0; r < rows.Count; r++)
        {
            var row = rows[r];
            for (var c = 0; c < row.Count; c++)
            {
                var value = row[c];
                if (value is not null && value is not DBNull)
                    sheet.Cell(r + 2, c + 1).Value = ToCellValue(value);
            }
        }

        sheet.Columns().AdjustToContents();
        workbook.SaveAs(path);
    }

    public static string FormatSqlLiteral(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool b => b ? "TRUE" : "FALSE",
        sbyte or byte or short or ushort or int or uint or long or ulong or decimal =>
            Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",
        float f when float.IsNaN(f) || float.IsInfinity(f) => QuoteLiteral(f.ToString(CultureInfo.InvariantCulture)),
        double d when double.IsNaN(d) || double.IsInfinity(d) => QuoteLiteral(d.ToString(CultureInfo.InvariantCulture)),
        float or double => Convert.ToString(value, CultureInfo.InvariantCulture) ?? "NULL",
        DateOnly date => QuoteLiteral(date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture)),
        TimeOnly time => QuoteLiteral(time.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture)),
        DateTime dt => QuoteLiteral(dt.ToString("yyyy-MM-dd HH:mm:ss.ffffffK", CultureInfo.InvariantCulture)),
        DateTimeOffset dto => QuoteLiteral(dto.ToString("yyyy-MM-dd HH:mm:ss.ffffffzzz", CultureInfo.InvariantCulture)),
        TimeSpan interval => QuoteLiteral(interval.ToString("c", CultureInfo.InvariantCulture)),
        Guid guid => QuoteLiteral(guid.ToString()),
        byte[] bytes => $"decode('{Convert.ToHexString(bytes).ToLowerInvariant()}', 'hex')",
        JsonDocument document => QuoteLiteral(document.RootElement.GetRawText()),
        JsonElement element => QuoteLiteral(element.GetRawText()),
        Array array => $"ARRAY[{string.Join(", ", array.Cast<object?>().Select(FormatSqlLiteral))}]",
        char character => QuoteLiteral(character.ToString()),
        string text => QuoteLiteral(text),
        _ => QuoteLiteral(Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty)
    };

    private static string QuoteIdentifier(string identifier) =>
        $"\"{identifier.Replace("\"", "\"\"")}\"";

    private static string QuoteLiteral(string value) =>
        $"'{value.Replace("'", "''")}'";

    private static string NormalizeWorksheetName(string sheetName)
    {
        var invalid = new HashSet<char>([':', '\\', '/', '?', '*', '[', ']']);
        var normalized = new string(sheetName.Select(c => invalid.Contains(c) ? '_' : c).ToArray()).Trim('\'');
        if (string.IsNullOrWhiteSpace(normalized))
            normalized = "Datos";
        return normalized.Length <= 31 ? normalized : normalized[..31];
    }

    private static void WriteJsonValue(Utf8JsonWriter writer, string propertyName, object? value)
    {
        switch (value)
        {
            case null or DBNull:
                writer.WriteNull(propertyName);
                break;
            case bool b:
                writer.WriteBoolean(propertyName, b);
                break;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                writer.WriteNumber(propertyName, Convert.ToInt64(value, CultureInfo.InvariantCulture));
                break;
            case float or double or decimal:
                writer.WriteNumber(propertyName, Convert.ToDouble(value, CultureInfo.InvariantCulture));
                break;
            case DateTime dt:
                writer.WriteString(propertyName, dt.ToString("o", CultureInfo.InvariantCulture));
                break;
            default:
                writer.WriteString(propertyName, FormatPlain(value));
                break;
        }
    }

    private static XLCellValue ToCellValue(object value) => value switch
    {
        bool b => b,
        sbyte or byte or short or ushort or int or uint or long or ulong => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        float or double or decimal => Convert.ToDouble(value, CultureInfo.InvariantCulture),
        DateTime dt => dt,
        _ => FormatPlain(value)
    };

    private static string FormatPlain(object? value) => value switch
    {
        null or DBNull => string.Empty,
        DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.fff", CultureInfo.InvariantCulture),
        bool b => b ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static string CsvField(string value) =>
        value.Contains(',') || value.Contains('"') || value.Contains('\n') || value.Contains('\r')
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;
}
