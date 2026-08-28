namespace DBPilot.Presentation.ViewModels;

/// <summary>Shared by the Add/Edit and Rename column dialogs so the duplicate-name rule can't drift between them.</summary>
public static class ColumnNameValidator
{
    public static string? Validate(string name, IReadOnlyList<ColumnRowViewModel> siblings, ColumnRowViewModel? excluding)
    {
        var trimmed = name.Trim();
        if (string.IsNullOrWhiteSpace(trimmed))
            return "El nombre de la columna es obligatorio.";

        var isDuplicate = siblings.Any(c =>
            !ReferenceEquals(c, excluding) &&
            string.Equals(c.Name, trimmed, StringComparison.OrdinalIgnoreCase));

        return isDuplicate ? $"Ya existe una columna llamada \"{trimmed}\"." : null;
    }
}
