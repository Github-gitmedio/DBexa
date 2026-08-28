using DBPilot.Domain.Enums;

namespace DBPilot.Domain.ValueObjects;

/// <summary>
/// In-memory representation of the parameters needed to connect to a database.
/// The password is never persisted as part of this value object; encryption at rest
/// is handled by the Infrastructure layer.
/// </summary>
public sealed record ConnectionStringInfo
{
    public DatabaseProviderType ProviderType { get; }
    public string Host { get; }
    public int Port { get; }
    public string? Database { get; }
    public string? Username { get; }
    public string? Password { get; }
    public IReadOnlyDictionary<string, string> AdditionalParameters { get; }

    public ConnectionStringInfo(
        DatabaseProviderType providerType,
        string host,
        int port,
        string? database = null,
        string? username = null,
        string? password = null,
        IReadOnlyDictionary<string, string>? additionalParameters = null)
    {
        if (string.IsNullOrWhiteSpace(host))
            throw new ArgumentException("Host cannot be null or whitespace.", nameof(host));

        ProviderType = providerType;
        Host = host;
        Port = port;
        Database = database;
        Username = username;
        Password = password;
        AdditionalParameters = additionalParameters ?? new Dictionary<string, string>();
    }
}
