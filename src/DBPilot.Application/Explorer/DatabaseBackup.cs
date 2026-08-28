using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record BackupDatabaseCommand(
    DatabaseConnection Connection,
    string Database,
    DatabaseBackupOptions Options) : ICommand<DatabaseToolResult>;

public sealed class BackupDatabaseCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<BackupDatabaseCommand, DatabaseToolResult>
{
    public async Task<DatabaseToolResult> HandleAsync(
        BackupDatabaseCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection, command.Database, cancellationToken);

        if (provider is not IDatabaseBackupProvider backupProvider)
            return new(false, string.Empty, "El proveedor seleccionado no admite respaldos nativos.");

        return await backupProvider.BackupDatabaseAsync(command.Options, cancellationToken);
    }
}

public sealed record RestoreDatabaseCommand(
    DatabaseConnection Connection,
    string Database,
    DatabaseRestoreOptions Options) : ICommand<DatabaseToolResult>;

public sealed class RestoreDatabaseCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<RestoreDatabaseCommand, DatabaseToolResult>
{
    public async Task<DatabaseToolResult> HandleAsync(
        RestoreDatabaseCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection, command.Database, cancellationToken);

        if (provider is not IDatabaseBackupProvider backupProvider)
            return new(false, string.Empty, "El proveedor seleccionado no admite restauraciones nativas.");

        return await backupProvider.RestoreDatabaseAsync(command.Options, cancellationToken);
    }
}
