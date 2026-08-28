using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

public class DatabaseView : DatabaseObject
{
    public override ObjectType ObjectType => ObjectType.View;

    public string Definition { get; set; } = string.Empty;
    public List<DatabaseColumn> Columns { get; set; } = [];
}
