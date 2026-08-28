namespace DBPilot.Presentation.Filtering;

/// <param name="Name">Nombre visible y único de la columna en la grilla.</param>
/// <param name="Kind">Familia de tipo usada para ofrecer operadores coherentes.</param>
/// <param name="SourceName">Nombre real devuelto por PostgreSQL; se usa al filtrar en servidor.</param>
public record FilterColumnInfo(string Name, ColumnDataKind Kind, string? SourceName = null);
