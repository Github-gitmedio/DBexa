using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

public class DatabaseTrigger : DatabaseObject
{
    public override ObjectType ObjectType => ObjectType.Trigger;

    public string Definition { get; set; } = string.Empty;
    public string TableName { get; set; } = string.Empty;
    public string TriggerEvent { get; set; } = string.Empty;
    public bool IsEnabled { get; set; } = true;
    public string? Comment { get; set; }
}
