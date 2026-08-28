using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

public interface IConnectionService
{
    Task<DatabaseConnection> CreateAsync(DatabaseConnection connection, string? plainPassword, CancellationToken cancellationToken = default);

    Task<DatabaseConnection> UpdateAsync(DatabaseConnection connection, string? plainPassword, CancellationToken cancellationToken = default);

    Task DeleteAsync(Guid connectionId, CancellationToken cancellationToken = default);

    Task<IEnumerable<DatabaseConnection>> GetAllAsync(CancellationToken cancellationToken = default);

    Task<DatabaseConnection?> GetByIdAsync(Guid connectionId, CancellationToken cancellationToken = default);

    Task<bool> TestConnectionAsync(DatabaseConnection connection, string? plainPassword, CancellationToken cancellationToken = default);

    Task<string> ExportAsync(IEnumerable<Guid> connectionIds, CancellationToken cancellationToken = default);

    Task<IEnumerable<DatabaseConnection>> ImportAsync(string payload, CancellationToken cancellationToken = default);
}
