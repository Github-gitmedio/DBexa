namespace DBPilot.Domain.Entities;

/// <summary>
/// Una dependencia de una tabla: un objeto del catálogo que referencia a ésta
/// (Direction = "Dependen de esta tabla") o al que ésta referencia
/// (Direction = "Esta tabla depende de"). Kind identifica el tipo de objeto
/// (Vista, Vista materializada, Secuencia, Clave foránea, Tabla, ...).
/// </summary>
public class TableDependency
{
    public string Schema { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Kind { get; set; } = string.Empty;
    public string Direction { get; set; } = string.Empty;
    /// <summary>Carpeta visual: Tablas, Vistas, Triggers, Funciones, Índices, etc.</summary>
    public string Category { get; set; } = string.Empty;
    /// <summary>Objeto contenedor opcional (p. ej. tabla propietaria de una FK o trigger).</summary>
    public string? ParentName { get; set; }
    /// <summary>DDL o definición PostgreSQL mostrada al seleccionar el nodo.</summary>
    public string? Definition { get; set; }
}
