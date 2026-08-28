using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

public class DatabaseFunction : DatabaseObject
{
    public override ObjectType ObjectType => ObjectType.Function;

    public string Definition { get; set; } = string.Empty;
    public string ReturnType { get; set; } = string.Empty;
    public List<DatabaseParameter> Parameters { get; set; } = [];
}
