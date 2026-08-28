using System.Collections.Concurrent;
using System.Runtime.Versioning;
using DBPilot.Application.Explorer;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Infrastructure.Security;

namespace DBPilot.Infrastructure.Services;

[SupportedOSPlatform("windows")]
[SupportedOSPlatform("windows")]
public class ConnectionSessionManager(IDatabaseProviderFactory providerFactory, DataProtectionService dataProtection)
    : IConnectionSessionManager, IAsyncDisposable
{
    private readonly ConcurrentDictionary<string, Lazy<Task<IDatabaseProvider>>> _sessions = new();

    public Task<IDatabaseProvider> GetOrConnectAsync(DatabaseConnection connection, CancellationToken cancellationToken = default) =>
        GetOrConnectCoreAsync(connection, connection.Database, cancellationToken);

    public Task<IDatabaseProvider> GetOrConnectToDatabaseAsync(DatabaseConnection connection, string database, CancellationToken cancellationToken = default) =>
        GetOrConnectCoreAsync(connection, database, cancellationToken);

    private async Task<IDatabaseProvider> GetOrConnectCoreAsync(DatabaseConnection connection, string? database, CancellationToken cancellationToken)
    {
        var key = SharedSessionKey(connection.Id, database);
        return await GetOrCreateAsync(key, connection, database, applicationName: null, cancellationToken);
    }

    public Task<IDatabaseProvider> GetOrConnectDedicatedAsync(DatabaseConnection connection, string? database,
        Guid sessionId, string purpose = "editor", CancellationToken cancellationToken = default)
    {
        var safePurpose = purpose.ToLowerInvariant() switch
        {
            "monitor" => "Monitor",
            "engineering" => "Engineering",
            "debugger" => "Debugger",
            "debug-target" => "DebugTarget",
            _ => "Editor"
        };
        var key = DedicatedSessionKey(connection.Id, database, sessionId, safePurpose);
        var applicationName = $"DBexa/{safePurpose}/{sessionId:N}";
        return GetOrCreateAsync(key, connection, database, applicationName, cancellationToken);
    }

    private async Task<IDatabaseProvider> GetOrCreateAsync(string key, DatabaseConnection connection,
        string? database, string? applicationName, CancellationToken cancellationToken)
    {
        var lazy = _sessions.GetOrAdd(key, _ => new Lazy<Task<IDatabaseProvider>>(
            () => ConnectAsync(connection, database, applicationName, cancellationToken),
            LazyThreadSafetyMode.ExecutionAndPublication));
        try
        {
            return await lazy.Value;
        }
        catch
        {
            _sessions.TryRemove(new KeyValuePair<string, Lazy<Task<IDatabaseProvider>>>(key, lazy));
            throw;
        }
    }

    private async Task<IDatabaseProvider> ConnectAsync(DatabaseConnection connection, string? database,
        string? applicationName, CancellationToken cancellationToken)
    {
        var provider = providerFactory.Create(connection.ProviderType);
        var password = connection.EncryptedPassword is null ? null : dataProtection.Unprotect(connection.EncryptedPassword);
        var info = connection.ToConnectionStringInfo(password, database);
        if (!string.IsNullOrWhiteSpace(applicationName))
        {
            var parameters = new Dictionary<string, string>(info.AdditionalParameters,
                StringComparer.OrdinalIgnoreCase)
            {
                ["Application Name"] = applicationName
            };
            info = new DBPilot.Domain.ValueObjects.ConnectionStringInfo(info.ProviderType, info.Host, info.Port,
                info.Database, info.Username, info.Password, parameters);
        }

        try
        {
            await provider.ConnectAsync(info, cancellationToken);
            return provider;
        }
        catch
        {
            await DisposeProviderAsync(provider, CancellationToken.None);
            throw;
        }
    }

    public async Task CloseDedicatedAsync(Guid connectionId, Guid sessionId,
        CancellationToken cancellationToken = default)
    {
        var marker = $":dedicated:{sessionId:N}:";
        var keys = _sessions.Keys.Where(key => key.StartsWith($"{connectionId}:", StringComparison.Ordinal) &&
                                                key.Contains(marker, StringComparison.Ordinal)).ToList();
        foreach (var key in keys)
            await RemoveAndDisposeAsync(key, cancellationToken);
    }

    public async Task CloseAsync(Guid connectionId, CancellationToken cancellationToken = default)
    {
        var prefix = $"{connectionId}:";
        foreach (var key in _sessions.Keys.Where(k => k.StartsWith(prefix, StringComparison.Ordinal)).ToList())
            await RemoveAndDisposeAsync(key, cancellationToken);
    }

    private async Task RemoveAndDisposeAsync(string key, CancellationToken cancellationToken)
    {
        if (!_sessions.TryRemove(key, out var lazy) || !lazy.IsValueCreated)
            return;
        try
        {
            var provider = await lazy.Value;
            await DisposeProviderAsync(provider, cancellationToken);
        }
        catch
        {
            // Una conexión que falló durante OpenAsync ya se limpió en ConnectAsync.
        }
    }

    private static async Task DisposeProviderAsync(IDatabaseProvider provider, CancellationToken cancellationToken)
    {
        try { await provider.DisconnectAsync(cancellationToken); }
        finally
        {
            if (provider is IAsyncDisposable asyncDisposable)
                await asyncDisposable.DisposeAsync();
            else if (provider is IDisposable disposable)
                disposable.Dispose();
        }
    }

    public async ValueTask DisposeAsync()
    {
        foreach (var key in _sessions.Keys.ToList())
            await RemoveAndDisposeAsync(key, CancellationToken.None);
    }

    private static string SharedSessionKey(Guid connectionId, string? database) =>
        $"{connectionId}:{database}:shared";

    private static string DedicatedSessionKey(Guid connectionId, string? database, Guid sessionId, string purpose) =>
        $"{connectionId}:{database}:dedicated:{sessionId:N}:{purpose.ToLowerInvariant()}";
}
