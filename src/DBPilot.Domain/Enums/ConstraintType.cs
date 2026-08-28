namespace DBPilot.Domain.Enums;

public enum ConstraintType
{
    PrimaryKey,
    ForeignKey,
    Unique,
    Check,
    /// <summary>Restricción de columna almacenada por PostgreSQL en pg_attribute.attnotnull.</summary>
    NotNull,
    Exclusion,
    Default
}
