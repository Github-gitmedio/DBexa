using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;

namespace DBPilot.Application.Explorer;

/// <summary>
/// Caches and reuses live <see cref="IDatabaseProvider"/> sessions per connection,
/// so the Object Explorer does not reconnect on every lazy-loaded node.
/// </summary>
public interface IConnectionSessionManager
{
    Task<IDatabaseProvider> GetOrConnectAsync(DatabaseConnection connection, CancellationToken cancellationToken = default);

    /// <summary>
    /// Connects to a specific database on the server (Postgres has no "USE database";
    /// browsing a database other than the one in the connection string needs its own session).
    /// </summary>
    Task<IDatabaseProvider> GetOrConnectToDatabaseAsync(DatabaseConnection connection, string database, CancellationToken cancellationToken = default);

    /// <summary>
    /// Obtiene una conexión física exclusiva para una consola. <paramref name="purpose"/>
    /// permite que el canal de monitorización consulte pg_stat_* sin competir con la consulta.
    /// </summary>
    Task<IDatabaseProvider> GetOrConnectDedicatedAsync(DatabaseConnection connection, string? database,
        Guid sessionId, string purpose = "editor", CancellationToken cancellationToken = default);

    Task CloseDedicatedAsync(Guid connectionId, Guid sessionId, CancellationToken cancellationToken = default);

    Task CloseAsync(Guid connectionId, CancellationToken cancellationToken = default);
}
