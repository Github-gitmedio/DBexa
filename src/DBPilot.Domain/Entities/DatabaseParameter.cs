namespace DBPilot.Domain.Entities;

public class DatabaseParameter
{
    public string Name { get; set; } = string.Empty;
    public string DataType { get; set; } = string.Empty;
    public bool IsOutput { get; set; }
    public bool HasDefaultValue { get; set; }
    public int OrdinalPosition { get; set; }
}
