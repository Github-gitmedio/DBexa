using System.Text;

namespace DBPilot.Presentation.Helpers;

/// <summary>Valor de una celda seleccionada, ya convertido al texto visible en la grilla.</summary>
public sealed record ResultClipboardCell(int RowIndex, int ColumnIndex, string Header, string Value);

/// <summary>
/// Convierte una selección (incluso discontinua) en TSV compatible con Excel y editores de texto.
/// Mantiene el orden visual de filas/columnas y escapa correctamente tabuladores, saltos y comillas.
/// </summary>
public static class ResultGridClipboardFormatter
{
    public static string Format(IEnumerable<ResultClipboardCell> selectedCells, bool includeHeaders)
    {
        var cells = selectedCells
            .GroupBy(cell => (cell.RowIndex, cell.ColumnIndex))
            .Select(group => group.First())
            .OrderBy(cell => cell.RowIndex)
            .ThenBy(cell => cell.ColumnIndex)
            .ToList();
        if (cells.Count == 0)
            return string.Empty;

        // Al copiar una sola celda se conserva exactamente el valor (incluidos saltos de línea),
        // igual que en DBeaver/DataGrip; el entrecomillado solo es necesario para una matriz TSV.
        if (cells.Count == 1 && !includeHeaders)
            return cells[0].Value;

        var columns = cells
            .GroupBy(cell => cell.ColumnIndex)
            .OrderBy(group => group.Key)
            .Select(group => new { Index = group.Key, Header = group.First().Header })
            .ToList();
        var values = cells.ToDictionary(cell => (cell.RowIndex, cell.ColumnIndex), cell => cell.Value);
        var builder = new StringBuilder();

        if (includeHeaders)
            AppendLine(builder, columns.Select(column => Escape(column.Header)));

        foreach (var rowIndex in cells.Select(cell => cell.RowIndex).Distinct().Order())
        {
            AppendLine(builder, columns.Select(column =>
                Escape(values.GetValueOrDefault((rowIndex, column.Index)) ?? string.Empty)));
        }

        // No agrega un salto de línea artificial al final del portapapeles.
        if (builder.Length >= Environment.NewLine.Length)
            builder.Length -= Environment.NewLine.Length;
        return builder.ToString();
    }

    private static void AppendLine(StringBuilder builder, IEnumerable<string> values) =>
        builder.AppendJoin('\t', values).AppendLine();

    private static string Escape(string value)
    {
        if (value.IndexOfAny(['\t', '\r', '\n', '"']) < 0)
            return value;
        return '"' + value.Replace("\"", "\"\"") + '"';
    }
}
