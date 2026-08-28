using System.Globalization;
using System.Net;
using System.Runtime.CompilerServices;
using System.Text;
using System.Text.Json;
using System.Xml;
using DocumentFormat.OpenXml;
using DocumentFormat.OpenXml.Packaging;
using DocumentFormat.OpenXml.Spreadsheet;

namespace DBPilot.Application.Export;

/// <summary>Formatos disponibles al exportar un conjunto producido por el editor SQL.</summary>
public enum QueryResultExportFormat
{
    SqlInserts,
    SqlUpdates,
    WhereClause,
    Excel,
    Csv,
    Tsv,
    PipeSeparated,
    SemicolonSeparated,
    Json,
    Xml,
    Html,
    HtmlJavaScript
}

/// <summary>
/// Exportador incremental de resultados. Consume un flujo fila por fila para no materializar
/// millones de registros en memoria. Excel se escribe con OpenXmlWriter y divide automáticamente
/// el resultado cuando alcanza el límite de filas de una hoja de cálculo.
/// </summary>
public static class QueryResultExportWriter
{
    public static Task<long> WriteAsync(
        string path,
        QueryResultExportFormat format,
        IReadOnlyList<string> columnNames,
        IAsyncEnumerable<IReadOnlyList<object?>> rows,
        string? targetTable = null,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default) =>
        Task.Run(async () =>
        {
            using var sink = CreateSink(path, format, BuildUniqueNames(columnNames), targetTable);
            long count = 0;
            await foreach (var row in rows.WithCancellation(cancellationToken).ConfigureAwait(false))
            {
                cancellationToken.ThrowIfCancellationRequested();
                sink.Append(row);
                count++;
                if (count % 1000 == 0)
                    progress?.Report(count);
            }

            sink.Complete();
            progress?.Report(count);
            return count;
        }, cancellationToken);

    private static IRowSink CreateSink(
        string path,
        QueryResultExportFormat format,
        IReadOnlyList<string> columns,
        string? targetTable) => format switch
        {
            QueryResultExportFormat.SqlInserts => new SqlSink(path, columns, targetTable, SqlExportMode.Insert),
            QueryResultExportFormat.SqlUpdates => new SqlSink(path, columns, targetTable, SqlExportMode.Update),
            QueryResultExportFormat.WhereClause => new SqlSink(path, columns, targetTable, SqlExportMode.Where),
            QueryResultExportFormat.Excel => new ExcelSink(path, columns),
            QueryResultExportFormat.Csv => new DelimitedSink(path, columns, ','),
            QueryResultExportFormat.Tsv => new DelimitedSink(path, columns, '\t'),
            QueryResultExportFormat.PipeSeparated => new DelimitedSink(path, columns, '|'),
            QueryResultExportFormat.SemicolonSeparated => new DelimitedSink(path, columns, ';'),
            QueryResultExportFormat.Json => new JsonSink(path, columns),
            QueryResultExportFormat.Xml => new XmlSink(path, columns),
            QueryResultExportFormat.Html => new HtmlSink(path, columns),
            QueryResultExportFormat.HtmlJavaScript => new HtmlJavaScriptSink(path, columns),
            _ => throw new ArgumentOutOfRangeException(nameof(format), format, null)
        };

    private static IReadOnlyList<string> BuildUniqueNames(IReadOnlyList<string> names)
    {
        var result = new string[names.Count];
        var used = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        for (var index = 0; index < names.Count; index++)
        {
            var baseName = string.IsNullOrWhiteSpace(names[index]) ? $"Columna {index + 1}" : names[index];
            var candidate = baseName;
            var occurrence = 2;
            while (!used.Add(candidate))
                candidate = $"{baseName} ({occurrence++})";
            result[index] = candidate;
        }
        return result;
    }

    private interface IRowSink : IDisposable
    {
        void Append(IReadOnlyList<object?> row);
        void Complete();
    }

    private sealed class DelimitedSink : IRowSink
    {
        private readonly StreamWriter _writer;
        private readonly char _delimiter;

        public DelimitedSink(string path, IReadOnlyList<string> columns, char delimiter)
        {
            _delimiter = delimiter;
            _writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
            _writer.WriteLine(string.Join(delimiter, columns.Select(value => DelimitedField(value, delimiter))));
        }

        public void Append(IReadOnlyList<object?> row) =>
            _writer.WriteLine(string.Join(_delimiter, row.Select(value => DelimitedField(Plain(value), _delimiter))));

        public void Complete() => _writer.Flush();
        public void Dispose() => _writer.Dispose();
    }

    private enum SqlExportMode { Insert, Update, Where }

    private sealed class SqlSink : IRowSink
    {
        private readonly StreamWriter _writer;
        private readonly IReadOnlyList<string> _columns;
        private readonly string _target;
        private readonly SqlExportMode _mode;

        public SqlSink(string path, IReadOnlyList<string> columns, string? targetTable, SqlExportMode mode)
        {
            _columns = columns;
            _target = string.IsNullOrWhiteSpace(targetTable) ? QuoteIdentifier("resultados") : targetTable;
            _mode = mode;
            _writer = new StreamWriter(path, append: false, new UTF8Encoding(encoderShouldEmitUTF8Identifier: true));
        }

        public void Append(IReadOnlyList<object?> row)
        {
            var values = Enumerable.Range(0, _columns.Count)
                .Select(index => index < row.Count ? row[index] : null)
                .ToArray();
            var predicates = string.Join(" AND ", _columns.Select((column, index) =>
                $"{QuoteIdentifier(column)} IS NOT DISTINCT FROM {TableDataExportWriter.FormatSqlLiteral(values[index])}"));

            switch (_mode)
            {
                case SqlExportMode.Insert:
                    _writer.WriteLine($"INSERT INTO {_target} ({string.Join(", ", _columns.Select(QuoteIdentifier))}) VALUES ({string.Join(", ", values.Select(TableDataExportWriter.FormatSqlLiteral))});");
                    break;
                case SqlExportMode.Update:
                    var setColumns = _columns.Count > 1
                        ? _columns.Skip(1).Select((column, index) =>
                            $"{QuoteIdentifier(column)} = {TableDataExportWriter.FormatSqlLiteral(values[index + 1])}")
                        : _columns.Select((column, index) =>
                            $"{QuoteIdentifier(column)} = {TableDataExportWriter.FormatSqlLiteral(values[index])}");
                    var keyPredicate = _columns.Count == 0
                        ? "TRUE"
                        : $"{QuoteIdentifier(_columns[0])} IS NOT DISTINCT FROM {TableDataExportWriter.FormatSqlLiteral(values[0])}";
                    _writer.WriteLine($"UPDATE {_target} SET {string.Join(", ", setColumns)} WHERE {keyPredicate};");
                    break;
                case SqlExportMode.Where:
                    _writer.WriteLine($"WHERE {predicates};");
                    break;
            }
        }

        public void Complete() => _writer.Flush();
        public void Dispose() => _writer.Dispose();
    }

    private sealed class JsonSink : IRowSink
    {
        private readonly FileStream _stream;
        private readonly Utf8JsonWriter _writer;
        private readonly IReadOnlyList<string> _columns;

        public JsonSink(string path, IReadOnlyList<string> columns)
        {
            _columns = columns;
            _stream = File.Create(path);
            _writer = new Utf8JsonWriter(_stream, new JsonWriterOptions { Indented = true });
            _writer.WriteStartArray();
        }

        public void Append(IReadOnlyList<object?> row)
        {
            _writer.WriteStartObject();
            for (var index = 0; index < _columns.Count; index++)
                WriteJsonValue(_writer, _columns[index], index < row.Count ? row[index] : null);
            _writer.WriteEndObject();
        }

        public void Complete()
        {
            _writer.WriteEndArray();
            _writer.Flush();
        }

        public void Dispose()
        {
            _writer.Dispose();
            _stream.Dispose();
        }
    }

    private sealed class XmlSink : IRowSink
    {
        private readonly XmlWriter _writer;
        private readonly IReadOnlyList<string> _columns;

        public XmlSink(string path, IReadOnlyList<string> columns)
        {
            _columns = columns;
            _writer = XmlWriter.Create(path, new XmlWriterSettings { Indent = true, Encoding = new UTF8Encoding(true) });
            _writer.WriteStartDocument();
            _writer.WriteStartElement("Rows");
        }

        public void Append(IReadOnlyList<object?> row)
        {
            _writer.WriteStartElement("Row");
            for (var index = 0; index < _columns.Count; index++)
            {
                _writer.WriteStartElement(XmlConvert.EncodeLocalName(_columns[index]));
                var value = index < row.Count ? row[index] : null;
                if (value is not null and not DBNull)
                    _writer.WriteString(Plain(value));
                _writer.WriteEndElement();
            }
            _writer.WriteEndElement();
        }

        public void Complete()
        {
            _writer.WriteEndElement();
            _writer.WriteEndDocument();
            _writer.Flush();
        }

        public void Dispose() => _writer.Dispose();
    }

    private sealed class HtmlSink : IRowSink
    {
        private readonly StreamWriter _writer;

        public HtmlSink(string path, IReadOnlyList<string> columns)
        {
            _writer = new StreamWriter(path, false, new UTF8Encoding(true));
            _writer.WriteLine("<!doctype html><html lang=\"es\"><head><meta charset=\"utf-8\"><title>Resultados DBPilot</title>");
            _writer.WriteLine("<style>body{font-family:Segoe UI,sans-serif;margin:20px}table{border-collapse:collapse;width:100%}th,td{border:1px solid #bbb;padding:6px 8px;text-align:left}th{background:#214283;color:#fff}tr:nth-child(even){background:#f3f5f8}</style></head><body><table><thead><tr>");
            foreach (var column in columns) _writer.Write($"<th>{WebUtility.HtmlEncode(column)}</th>");
            _writer.WriteLine("</tr></thead><tbody>");
        }

        public void Append(IReadOnlyList<object?> row)
        {
            _writer.Write("<tr>");
            foreach (var value in row) _writer.Write($"<td>{WebUtility.HtmlEncode(Plain(value))}</td>");
            _writer.WriteLine("</tr>");
        }

        public void Complete()
        {
            _writer.WriteLine("</tbody></table></body></html>");
            _writer.Flush();
        }

        public void Dispose() => _writer.Dispose();
    }

    private sealed class HtmlJavaScriptSink : IRowSink
    {
        private readonly StreamWriter _writer;
        private bool _first = true;

        public HtmlJavaScriptSink(string path, IReadOnlyList<string> columns)
        {
            _writer = new StreamWriter(path, false, new UTF8Encoding(true));
            _writer.WriteLine("<!doctype html><html lang=\"es\"><head><meta charset=\"utf-8\"><title>Resultados DBPilot</title></head><body><div id=\"resultado\"></div><script>");
            _writer.Write("const columns=");
            _writer.Write(JsonSerializer.Serialize(columns));
            _writer.Write(";const rows=[");
        }

        public void Append(IReadOnlyList<object?> row)
        {
            if (!_first) _writer.Write(',');
            _first = false;
            var values = row.Select(Plain).ToArray();
            _writer.Write(JsonSerializer.Serialize(values).Replace("</", "<\\/", StringComparison.Ordinal));
        }

        public void Complete()
        {
            _writer.WriteLine("];const e=s=>String(s).replace(/[&<>\"]/g,c=>({'&':'&amp;','<':'&lt;','>':'&gt;','\"':'&quot;'}[c]));document.getElementById('resultado').innerHTML='<table border=\"1\" cellspacing=\"0\" cellpadding=\"6\"><thead><tr>'+columns.map(c=>'<th>'+e(c)+'</th>').join('')+'</tr></thead><tbody>'+rows.map(r=>'<tr>'+r.map(v=>'<td>'+e(v)+'</td>').join('')+'</tr>').join('')+'</tbody></table>';</script></body></html>");
            _writer.Flush();
        }

        public void Dispose() => _writer.Dispose();
    }

    private sealed class ExcelSink : IRowSink
    {
        private const int MaximumWorksheetRows = 1_048_576;
        private readonly SpreadsheetDocument _document;
        private readonly WorkbookPart _workbookPart;
        private readonly Sheets _sheets;
        private readonly IReadOnlyList<string> _columns;
        private OpenXmlWriter? _writer;
        private uint _sheetId;
        private int _currentSheetRow;

        public ExcelSink(string path, IReadOnlyList<string> columns)
        {
            if (columns.Count > 16_384)
                throw new InvalidOperationException("Excel admite como máximo 16384 columnas por hoja.");
            _columns = columns;
            _document = SpreadsheetDocument.Create(path, SpreadsheetDocumentType.Workbook);
            _workbookPart = _document.AddWorkbookPart();
            _workbookPart.Workbook = new Workbook();
            _sheets = _workbookPart.Workbook.AppendChild(new Sheets());
            StartSheet();
        }

        public void Append(IReadOnlyList<object?> row)
        {
            if (_currentSheetRow >= MaximumWorksheetRows)
                StartSheet();
            WriteRow(row);
        }

        private void StartSheet()
        {
            CloseCurrentSheet();
            _sheetId++;
            var worksheetPart = _workbookPart.AddNewPart<WorksheetPart>();
            _writer = OpenXmlWriter.Create(worksheetPart);
            _writer.WriteStartElement(new Worksheet());
            _writer.WriteStartElement(new SheetData());
            _sheets.Append(new Sheet
            {
                Id = _workbookPart.GetIdOfPart(worksheetPart),
                SheetId = _sheetId,
                Name = _sheetId == 1 ? "Resultados" : $"Resultados {_sheetId}"
            });
            _currentSheetRow = 0;
            WriteRow(_columns.Cast<object?>().ToArray());
        }

        private void WriteRow(IReadOnlyList<object?> values)
        {
            _writer!.WriteStartElement(new Row());
            for (var index = 0; index < _columns.Count; index++)
                _writer.WriteElement(ToCell(index < values.Count ? values[index] : null));
            _writer.WriteEndElement();
            _currentSheetRow++;
        }

        private static Cell ToCell(object? value) => value switch
        {
            null or DBNull => new Cell(),
            bool boolean => new Cell { DataType = CellValues.Boolean, CellValue = new CellValue(boolean ? "1" : "0") },
            sbyte or byte or short or ushort or int or uint or long or ulong or decimal =>
                new Cell { DataType = CellValues.Number, CellValue = new CellValue(Convert.ToString(value, CultureInfo.InvariantCulture) ?? "0") },
            float number when float.IsFinite(number) =>
                new Cell { DataType = CellValues.Number, CellValue = new CellValue(number.ToString(CultureInfo.InvariantCulture)) },
            double number when double.IsFinite(number) =>
                new Cell { DataType = CellValues.Number, CellValue = new CellValue(number.ToString(CultureInfo.InvariantCulture)) },
            _ => InlineStringCell(Plain(value))
        };

        private static Cell InlineStringCell(string value) => new()
        {
            DataType = CellValues.InlineString,
            InlineString = new InlineString(new Text(value) { Space = SpaceProcessingModeValues.Preserve })
        };

        private void CloseCurrentSheet()
        {
            if (_writer is null) return;
            _writer.WriteEndElement();
            _writer.WriteEndElement();
            _writer.Close();
            _writer = null;
        }

        public void Complete()
        {
            CloseCurrentSheet();
            _workbookPart.Workbook.Save();
        }

        public void Dispose()
        {
            CloseCurrentSheet();
            _document.Dispose();
        }
    }

    private static string QuoteIdentifier(string value) => $"\"{value.Replace("\"", "\"\"")}\"";

    private static string DelimitedField(string value, char delimiter) =>
        value.IndexOfAny([delimiter, '"', '\r', '\n']) >= 0
            ? $"\"{value.Replace("\"", "\"\"")}\""
            : value;

    private static string Plain(object? value) => value switch
    {
        null or DBNull => string.Empty,
        DateOnly date => date.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
        TimeOnly time => time.ToString("HH:mm:ss.fffffff", CultureInfo.InvariantCulture),
        DateTime dateTime => dateTime.ToString("yyyy-MM-dd HH:mm:ss.fffffffK", CultureInfo.InvariantCulture),
        DateTimeOffset dateTimeOffset => dateTimeOffset.ToString("yyyy-MM-dd HH:mm:ss.fffffffzzz", CultureInfo.InvariantCulture),
        byte[] bytes => Convert.ToHexString(bytes).ToLowerInvariant(),
        JsonDocument document => document.RootElement.GetRawText(),
        JsonElement element => element.GetRawText(),
        bool boolean => boolean ? "true" : "false",
        _ => Convert.ToString(value, CultureInfo.InvariantCulture) ?? string.Empty
    };

    private static void WriteJsonValue(Utf8JsonWriter writer, string propertyName, object? value)
    {
        switch (value)
        {
            case null or DBNull: writer.WriteNull(propertyName); break;
            case bool boolean: writer.WriteBoolean(propertyName, boolean); break;
            case sbyte or byte or short or ushort or int or uint or long or ulong:
                writer.WriteNumber(propertyName, Convert.ToInt64(value, CultureInfo.InvariantCulture)); break;
            case decimal number: writer.WriteNumber(propertyName, number); break;
            case float number when float.IsFinite(number): writer.WriteNumber(propertyName, number); break;
            case double number when double.IsFinite(number): writer.WriteNumber(propertyName, number); break;
            case JsonDocument document: writer.WritePropertyName(propertyName); document.RootElement.WriteTo(writer); break;
            case JsonElement element: writer.WritePropertyName(propertyName); element.WriteTo(writer); break;
            default: writer.WriteString(propertyName, Plain(value)); break;
        }
    }
}
