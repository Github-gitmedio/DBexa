using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

public class DatabaseTable : DatabaseObject
{
    public override ObjectType ObjectType => ObjectType.Table;

    public List<DatabaseColumn> Columns { get; set; } = [];
    public List<DatabaseIndex> Indexes { get; set; } = [];
    public List<DatabaseConstraint> Constraints { get; set; } = [];
    public List<DatabaseTrigger> Triggers { get; set; } = [];
    public List<RowSecurityPolicyInfo> Policies { get; set; } = [];
    public long? RowCount { get; set; }
    public string? Comment { get; set; }
    public string? Owner { get; set; }
    public string Kind { get; set; } = "Table";
    public string Persistence { get; set; } = "Permanent";
    public string? Tablespace { get; set; }
    public long? SizeBytes { get; set; }
    public bool RowSecurityEnabled { get; set; }
    public bool RowSecurityForced { get; set; }
    public string? PartitionKeyDefinition { get; set; }
    public string? PartitionBoundDefinition { get; set; }
    public string? ParentSchema { get; set; }
    public string? ParentTable { get; set; }
    public string? ForeignServer { get; set; }
    public string? ForeignOptionsDefinition { get; set; }
}
