namespace DBPilot.Domain.Entities;

/// <summary>
/// Lightweight summary used for fast Object Explorer enumeration, before the full
/// <see cref="DatabaseTable"/> detail (columns, indexes, constraints) is lazy-loaded.
/// </summary>
public record TableInfo(
    string Schema,
    string Name,
    long? RowCount = null,
    string Kind = "Table",
    bool IsPartition = false,
    string? ParentSchema = null,
    string? ParentName = null,
    string? PartitionDefinition = null,
    string? Owner = null,
    string? Tablespace = null,
    long? SizeBytes = null);
