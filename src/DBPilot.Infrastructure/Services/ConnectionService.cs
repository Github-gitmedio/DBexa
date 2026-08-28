using System.Text.Json;
using System.Runtime.Versioning;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Repositories;
using DBPilot.Infrastructure.Security;

namespace DBPilot.Infrastructure.Services;

[SupportedOSPlatform("windows")]
[SupportedOSPlatform("windows")]
public class ConnectionService(
    IRepository<DatabaseConnection> repository,
    DataProtectionService dataProtection,
    IDatabaseProviderFactory providerFactory)
    : IConnectionService
{
    public async Task<DatabaseConnection> CreateAsync(DatabaseConnection connection, string? plainPassword, CancellationToken cancellationToken = default)
    {
        ApplyPassword(connection, plainPassword);
        await repository.AddAsync(connection, cancellationToken);
        await repository.SaveChangesAsync(cancellationToken);
        return connection;
    }

    public async Task<DatabaseConnection> UpdateAsync(DatabaseConnection connection, string? plainPassword, CancellationToken cancellationToken = default)
    {
        ApplyPassword(connection, plainPassword);
        repository.Update(connection);
        await repository.SaveChangesAsync(cancellationToken);
        return connection;
    }

    public async Task DeleteAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var connection = await repository.GetByIdAsync(connectionId, cancellationToken);
        if (connection is null) return;

        repository.Remove(connection);
        await repository.SaveChangesAsync(cancellationToken);
    }

    public async Task<IEnumerable<DatabaseConnection>> GetAllAsync(CancellationToken cancellationToken = default) =>
        await repository.GetAllAsync(cancellationToken);

    public Task<DatabaseConnection?> GetByIdAsync(Guid connectionId, CancellationToken cancellationToken = default) =>
        repository.GetByIdAsync(connectionId, cancellationToken);

    public async Task<bool> TestConnectionAsync(DatabaseConnection connection, string? plainPassword, CancellationToken cancellationToken = default)
    {
        var provider = providerFactory.Create(connection.ProviderType);

        // No tragamos la excepción: el proveedor lanza DatabaseConnectionException con el mensaje
        // real de Npgsql (p. ej. auth, SSL, GSS) como InnerException. Propagarlo permite que el
        // diálogo muestre la causa exacta en lugar de un "falló" sin detalle.
        await provider.ConnectAsync(connection.ToConnectionStringInfo(plainPassword), cancellationToken);
        await provider.DisconnectAsync(cancellationToken);
        return true;
    }

    public async Task<string> ExportAsync(IEnumerable<Guid> connectionIds, CancellationToken cancellationToken = default)
    {
        var all = await repository.GetAllAsync(cancellationToken);
        var selected = all.Where(c => connectionIds.Contains(c.Id))
            .Select(c => new { c.Id, c.Name, c.ProviderType, c.Host, c.Port, c.Database, c.Username });

        return JsonSerializer.Serialize(selected);
    }

    public Task<IEnumerable<DatabaseConnection>> ImportAsync(string payload, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("Importing connections requires a defined exchange format and is not yet implemented.");

    private void ApplyPassword(DatabaseConnection connection, string? plainPassword)
    {
        if (connection.SavePassword && !string.IsNullOrEmpty(plainPassword))
        {
            connection.EncryptedPassword = dataProtection.Protect(plainPassword);
        }
    }
}
