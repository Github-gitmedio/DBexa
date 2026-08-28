using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

public class DatabaseProcedure : DatabaseObject
{
    public override ObjectType ObjectType => ObjectType.Procedure;

    public string Definition { get; set; } = string.Empty;
    public List<DatabaseParameter> Parameters { get; set; } = [];
}
