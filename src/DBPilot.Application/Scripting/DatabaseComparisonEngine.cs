using System.Globalization;
using System.Text;
using DBPilot.Domain.Entities;

namespace DBPilot.Application.Scripting;

public static class DatabaseComparisonEngine
{
    public static IReadOnlyList<SchemaDifference> Compare(DatabaseSchemaSnapshot source,
        DatabaseSchemaSnapshot target)
    {
        var differences = new List<SchemaDifference>();
        var sourceObjects = source.Objects.ToDictionary(Key, StringComparer.OrdinalIgnoreCase);
        var targetObjects = target.Objects.ToDictionary(Key, StringComparer.OrdinalIgnoreCase);
        foreach (var pair in sourceObjects)
        {
            if (!targetObjects.TryGetValue(pair.Key, out var targetObject))
            {
                differences.Add(new SchemaDifference(SchemaDifferenceKind.Added, pair.Value.Kind,
                    pair.Value.Schema, pair.Value.Name, "El objeto solo existe en el origen.", pair.Value.Definition));
                continue;
            }
            if (!Equivalent(pair.Value.Definition, targetObject.Definition))
                differences.Add(new SchemaDifference(SchemaDifferenceKind.Changed, pair.Value.Kind,
                    pair.Value.Schema, pair.Value.Name, "La definición es diferente.",
                    BuildChangeScript(pair.Value, targetObject)));
        }
        foreach (var pair in targetObjects.Where(pair => !sourceObjects.ContainsKey(pair.Key)))
            differences.Add(new SchemaDifference(SchemaDifferenceKind.Removed, pair.Value.Kind,
                pair.Value.Schema, pair.Value.Name, "El objeto solo existe en el destino.",
                $"-- Operación destructiva, revise antes de ejecutar:\n-- DROP {pair.Value.Kind.ToUpperInvariant()} {Q(pair.Value.Schema)}.{Q(pair.Value.Name)};"));
        return differences.OrderBy(item => item.ObjectKind).ThenBy(item => item.Schema)
            .ThenBy(item => item.Name).ToArray();
    }

    public static DataComparisonResult CompareRows(string qualifiedTable,
        IReadOnlyList<string> keyColumns,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> sourceRows,
        IReadOnlyList<IReadOnlyDictionary<string, object?>> targetRows)
    {
        if (keyColumns.Count == 0) throw new ArgumentException("Se requiere una clave para comparar datos.", nameof(keyColumns));
        var source = sourceRows.ToDictionary(row => KeyValue(row, keyColumns), StringComparer.Ordinal);
        var target = targetRows.ToDictionary(row => KeyValue(row, keyColumns), StringComparer.Ordinal);
        var differences = new List<DataRowDifference>();
        var script = new StringBuilder("-- Sincronización origen → destino. Revise dentro de una transacción.\nBEGIN;\n");
        foreach (var pair in source)
        {
            if (!target.TryGetValue(pair.Key, out var targetRow))
            {
                differences.Add(new DataRowDifference("INSERT", pair.Key, pair.Value, null, pair.Value.Keys.ToArray()));
                AppendInsert(script, qualifiedTable, pair.Value);
            }
            else if (!RowsEqual(pair.Value, targetRow))
            {
                var changed = pair.Value.Where(item => !targetRow.TryGetValue(item.Key, out var value) || !Equals(item.Value, value))
                    .Select(item => item.Key).ToArray();
                differences.Add(new DataRowDifference("UPDATE", pair.Key, pair.Value, targetRow, changed));
                AppendUpdate(script, qualifiedTable, pair.Value, keyColumns);
            }
        }
        foreach (var pair in target.Where(pair => !source.ContainsKey(pair.Key)))
        {
            differences.Add(new DataRowDifference("DELETE", pair.Key, null, pair.Value, []));
            script.Append("-- DELETE FROM ").Append(qualifiedTable).Append(" WHERE ")
                .Append(string.Join(" AND ", keyColumns.Select(column => $"{Q(column)} IS NOT DISTINCT FROM {Literal(pair.Value.GetValueOrDefault(column))}")))
                .AppendLine("; -- descomentarlo solo si corresponde");
        }
        script.AppendLine("COMMIT;");
        return new DataComparisonResult(sourceRows.Count, targetRows.Count, false, differences, script.ToString());
    }

    private static string Key(SchemaObjectSnapshot item) => $"{item.Kind}:{item.Schema}.{item.Name}";
    private static bool Equivalent(string left, string right) => Normalize(left) == Normalize(right);
    private static string Normalize(string value) => string.Join(' ', value.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries)).Trim().ToLowerInvariant();
    private static string BuildChangeScript(SchemaObjectSnapshot source, SchemaObjectSnapshot target)
        => source.Kind.Equals("table", StringComparison.OrdinalIgnoreCase)
            ? BuildTableChangeScript(source, target)
            : source.Definition;

    private static string BuildTableChangeScript(SchemaObjectSnapshot source, SchemaObjectSnapshot target)
    {
        var result = new StringBuilder($"-- Diferencias de {Q(source.Schema)}.{Q(source.Name)}\n");
        var targetColumns = target.Columns.ToDictionary(column => column.Name, StringComparer.OrdinalIgnoreCase);
        foreach (var column in source.Columns)
        {
            if (!targetColumns.TryGetValue(column.Name, out var current))
                result.Append("ALTER TABLE ").Append(Q(source.Schema)).Append('.').Append(Q(source.Name))
                    .Append(" ADD COLUMN ").Append(Q(column.Name)).Append(' ').Append(column.DataType)
                    .Append(column.IsNullable ? string.Empty : " NOT NULL").AppendLine(";");
            else if (!string.Equals(Normalize(column.DataType), Normalize(current.DataType), StringComparison.Ordinal))
                result.Append("ALTER TABLE ").Append(Q(source.Schema)).Append('.').Append(Q(source.Name))
                    .Append(" ALTER COLUMN ").Append(Q(column.Name)).Append(" TYPE ").Append(column.DataType).AppendLine(";");
        }
        foreach (var column in target.Columns.Where(column => source.Columns.All(item => !item.Name.Equals(column.Name, StringComparison.OrdinalIgnoreCase))))
            result.Append("-- ALTER TABLE ").Append(Q(source.Schema)).Append('.').Append(Q(source.Name))
                .Append(" DROP COLUMN ").Append(Q(column.Name)).AppendLine("; -- destructivo");
        return result.ToString();
    }

    private static string KeyValue(IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> keys)
        => string.Join("\u001f", keys.Select(key => Convert.ToString(row.GetValueOrDefault(key), CultureInfo.InvariantCulture) ?? "<NULL>"));
    private static bool RowsEqual(IReadOnlyDictionary<string, object?> left, IReadOnlyDictionary<string, object?> right)
        => left.Count == right.Count && left.All(pair => right.TryGetValue(pair.Key, out var value) && Equals(pair.Value, value));
    private static void AppendInsert(StringBuilder script, string table, IReadOnlyDictionary<string, object?> row)
        => script.Append("INSERT INTO ").Append(table).Append(" (").Append(string.Join(", ", row.Keys.Select(Q)))
            .Append(") VALUES (").Append(string.Join(", ", row.Values.Select(Literal))).AppendLine(");");
    private static void AppendUpdate(StringBuilder script, string table, IReadOnlyDictionary<string, object?> row, IReadOnlyList<string> keys)
        => script.Append("UPDATE ").Append(table).Append(" SET ")
            .Append(string.Join(", ", row.Where(pair => !keys.Contains(pair.Key, StringComparer.OrdinalIgnoreCase)).Select(pair => $"{Q(pair.Key)} = {Literal(pair.Value)}")))
            .Append(" WHERE ").Append(string.Join(" AND ", keys.Select(key => $"{Q(key)} IS NOT DISTINCT FROM {Literal(row.GetValueOrDefault(key))}"))).AppendLine(";");
    private static string Literal(object? value) => value switch
    {
        null or DBNull => "NULL",
        bool boolean => boolean ? "TRUE" : "FALSE",
        byte[] bytes => $"'\\x{Convert.ToHexString(bytes)}'::bytea",
        DateTime date => $"'{date:O}'::timestamptz",
        IFormattable formattable when value is not string => formattable.ToString(null, CultureInfo.InvariantCulture) ?? "NULL",
        _ => $"'{Convert.ToString(value, CultureInfo.InvariantCulture)?.Replace("'", "''", StringComparison.Ordinal)}'"
    };
    private static string Q(string value) => $"\"{value.Replace("\"", "\"\"", StringComparison.Ordinal)}\"";
}
