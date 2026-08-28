using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

/// <summary>
/// Root node of the Object Explorer hierarchy for a connected server.
/// </summary>
public class DatabaseServer
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public DatabaseProviderType ProviderType { get; set; }
    public DatabaseConnection Connection { get; set; } = null!;
    public List<string> DatabaseNames { get; set; } = [];
    public bool IsConnected { get; set; }
}
