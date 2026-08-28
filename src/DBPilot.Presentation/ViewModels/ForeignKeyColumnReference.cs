using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Relación FK correspondiente a una columna local concreta.</summary>
public sealed record ForeignKeyColumnReference(
    string ConstraintName,
    string ReferencedTable,
    string? ReferencedColumn,
    string? UpdateAction,
    string? DeleteAction)
{
    public string DisplayText
    {
        get
        {
            var target = string.IsNullOrWhiteSpace(ReferencedColumn)
                ? ReferencedTable
                : $"{ReferencedTable}({ReferencedColumn})";
            return $"{ConstraintName} → {target}";
        }
    }
}

/// <summary>Resuelve correctamente la posición de columnas en FK simples y compuestas.</summary>
public static class ForeignKeyColumnResolver
{
    public static IReadOnlyList<ForeignKeyColumnReference> Resolve(DatabaseTable? table, string columnName)
    {
        if (table is null || string.IsNullOrWhiteSpace(columnName))
            return [];

        var references = new List<ForeignKeyColumnReference>();
        foreach (var constraint in table.Constraints.Where(item => item.Type == ConstraintType.ForeignKey))
        {
            for (var index = 0; index < constraint.Columns.Count; index++)
            {
                if (!string.Equals(constraint.Columns[index], columnName, StringComparison.OrdinalIgnoreCase))
                    continue;

                references.Add(new ForeignKeyColumnReference(
                    constraint.Name,
                    constraint.ReferencedTable ?? "tabla no disponible",
                    constraint.ReferencedColumns is { Count: > 0 } && index < constraint.ReferencedColumns.Count
                        ? constraint.ReferencedColumns[index]
                        : null,
                    constraint.UpdateAction,
                    constraint.DeleteAction));
            }
        }

        return references;
    }
}
