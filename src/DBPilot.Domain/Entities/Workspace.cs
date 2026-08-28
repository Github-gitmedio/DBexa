namespace DBPilot.Domain.Entities;

/// <summary>
/// Captures everything needed to restore the IDE session on next launch
/// (Visual Studio-style workspace persistence).
/// </summary>
public class Workspace
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = "Default";
    public string? LayoutXml { get; set; }
    public List<Guid> OpenDocumentIds { get; set; } = [];
    public List<Guid> ActiveConnectionIds { get; set; } = [];
    public string Theme { get; set; } = "Dark";
    public DateTime LastModified { get; set; } = DateTime.UtcNow;
}
