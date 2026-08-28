using DBPilot.Domain.Enums;
using DBPilot.Domain.ValueObjects;

namespace DBPilot.Domain.Entities;

/// <summary>
/// Persisted connection profile. The password is never stored in plain text:
/// <see cref="EncryptedPassword"/> holds ciphertext produced by an Infrastructure-level
/// protection service (e.g. DPAPI), decrypted only in memory when building a
/// <see cref="ConnectionStringInfo"/> for an active session.
/// </summary>
public class DatabaseConnection
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public DatabaseProviderType ProviderType { get; set; }
    public string Host { get; set; } = string.Empty;
    public int Port { get; set; }
    public string? Database { get; set; }
    public string? Username { get; set; }
    public byte[]? EncryptedPassword { get; set; }
    public bool SavePassword { get; set; }
    public Dictionary<string, string> AdditionalParameters { get; set; } = [];
    public DateTime CreatedDate { get; set; } = DateTime.UtcNow;
    public DateTime? LastConnectedDate { get; set; }

    public ConnectionStringInfo ToConnectionStringInfo(string? decryptedPassword, string? database = null) =>
        new(ProviderType, Host, Port, database ?? Database, Username, decryptedPassword, AdditionalParameters);
}
