using DBPilot.Domain.Entities;

namespace DBPilot.Domain.Interfaces;

/// <summary>Operaciones de respaldo físico/lógico propias del motor.</summary>
public interface IDatabaseBackupProvider
{
    Task<DatabaseToolResult> BackupDatabaseAsync(
        DatabaseBackupOptions options,
        CancellationToken cancellationToken = default);

    Task<DatabaseToolResult> RestoreDatabaseAsync(
        DatabaseRestoreOptions options,
        CancellationToken cancellationToken = default);
}
