namespace DBPilot.Domain.Entities;

public class DatabaseIndex
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public bool IsUnique { get; set; }
    public bool IsClustered { get; set; }
    public List<string> Columns { get; set; } = [];
    public string ColumnList => string.Join(", ", Columns);
    public string AccessMethod { get; set; } = "btree";
    public string? Definition { get; set; }
    public string? Predicate { get; set; }
    public bool IsPrimary { get; set; }
    public bool IsValid { get; set; } = true;
    public string? Tablespace { get; set; }
    public long? SizeBytes { get; set; }
    public string? Comment { get; set; }
}
