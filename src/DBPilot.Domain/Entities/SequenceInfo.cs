namespace DBPilot.Domain.Entities;

public record SequenceInfo(
    string Schema,
    string Name,
    string DataType,
    long? StartValue = null,
    long? IncrementBy = null,
    long? MinimumValue = null,
    long? MaximumValue = null,
    long? CacheSize = null,
    bool IsCycled = false,
    string? OwnedBy = null);
