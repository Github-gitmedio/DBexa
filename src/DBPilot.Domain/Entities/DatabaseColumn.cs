namespace DBPilot.Domain.Entities;

public class DatabaseColumn
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public string DataType { get; set; } = string.Empty;
    public bool IsNullable { get; set; }
    public bool IsPrimaryKey { get; set; }
    public bool IsIdentity { get; set; }
    public int OrdinalPosition { get; set; }
    public string? DefaultValue { get; set; }
    public int? MaxLength { get; set; }
    public int? NumericPrecision { get; set; }
    public int? NumericScale { get; set; }
    public string? Comment { get; set; }
    public string? GeneratedExpression { get; set; }
    public string? GeneratedKind { get; set; }
    public string? IdentityGeneration { get; set; }
    public string? Collation { get; set; }
    public string? ForeignOptionsDefinition { get; set; }
    /// <summary>Estrategia TOAST nativa de PostgreSQL: PLAIN, EXTERNAL, MAIN o EXTENDED.</summary>
    public string? Storage { get; set; }
}
