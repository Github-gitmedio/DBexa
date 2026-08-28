namespace DBPilot.Domain.Entities;

public record DomainInfo(
    string Schema,
    string Name,
    string BaseType,
    bool IsNullable = true,
    string? DefaultValue = null,
    string? Constraints = null,
    string? Owner = null);
