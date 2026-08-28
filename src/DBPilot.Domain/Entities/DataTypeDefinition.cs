namespace DBPilot.Domain.Entities;

/// <summary>
/// One entry from a provider's Configuration/{Engine}/DataTypes.json catalog (or a
/// user-defined domain/enum/composite type merged in at runtime from the live schema).
/// </summary>
public class DataTypeDefinition
{
    public required string Name { get; set; }
    public string Category { get; set; } = "Other";
    public List<string> Aliases { get; set; } = [];
    public bool SupportsLength { get; set; }
    public bool SupportsPrecision { get; set; }
    public bool SupportsScale { get; set; }
    public bool SupportsArray { get; set; }
    public string? Description { get; set; }
    public string? Example { get; set; }
    public string? MinVersion { get; set; }

    /// <summary>True for domains/enums/composite types discovered in the connected database, as opposed to the static catalog.</summary>
    public bool IsUserDefined { get; set; }
}
