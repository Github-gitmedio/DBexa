using DBPilot.Domain.Enums;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Domain.Entities;

public abstract class DatabaseObject
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public required ObjectName Name { get; set; }
    public required SchemaName Schema { get; set; }
    public abstract ObjectType ObjectType { get; }
    public DateTime? CreatedDate { get; set; }
    public DateTime? ModifiedDate { get; set; }
}
