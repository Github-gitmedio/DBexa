using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

public sealed record LoadIndexesCommand(DatabaseConnection Connection,string Database,string Schema,string Table)
    : ICommand<IEnumerable<DatabaseIndexInfo>>;

public sealed class LoadIndexesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadIndexesCommand,IEnumerable<DatabaseIndexInfo>>
{
    public async Task<IEnumerable<DatabaseIndexInfo>> HandleAsync(LoadIndexesCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetIndexesAsync(command.Schema,command.Table,cancellationToken);
    }
}

public sealed record LoadPartitionsCommand(DatabaseConnection Connection,string Database,string Schema,string Table)
    : ICommand<IEnumerable<TablePartitionInfo>>;

public sealed class LoadPartitionsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadPartitionsCommand,IEnumerable<TablePartitionInfo>>
{
    public async Task<IEnumerable<TablePartitionInfo>> HandleAsync(LoadPartitionsCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetPartitionsAsync(command.Schema,command.Table,cancellationToken);
    }
}

public sealed record LoadPoliciesCommand(DatabaseConnection Connection,string Database,string Schema,string Table)
    : ICommand<IEnumerable<RowSecurityPolicyInfo>>;

public sealed class LoadPoliciesCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadPoliciesCommand,IEnumerable<RowSecurityPolicyInfo>>
{
    public async Task<IEnumerable<RowSecurityPolicyInfo>> HandleAsync(LoadPoliciesCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetPoliciesAsync(command.Schema,command.Table,cancellationToken);
    }
}

public sealed record LoadObjectDefinitionCommand(
    DatabaseConnection Connection,string Database,string ObjectKind,string Schema,string Name,
    string? IdentityArguments=null,string? ParentName=null) : ICommand<DatabaseObjectDefinition?>;

public sealed class LoadObjectDefinitionCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadObjectDefinitionCommand,DatabaseObjectDefinition?>
{
    public async Task<DatabaseObjectDefinition?> HandleAsync(LoadObjectDefinitionCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetObjectDefinitionAsync(command.ObjectKind,command.Schema,command.Name,
            command.IdentityArguments,command.ParentName,cancellationToken);
    }
}

public sealed record LoadSessionsCommand(DatabaseConnection Connection,string Database)
    : ICommand<IEnumerable<DatabaseSessionInfo>>;

public sealed class LoadSessionsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadSessionsCommand,IEnumerable<DatabaseSessionInfo>>
{
    public async Task<IEnumerable<DatabaseSessionInfo>> HandleAsync(LoadSessionsCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetSessionsAsync(cancellationToken);
    }
}

public sealed record LoadDatabaseStatisticsCommand(DatabaseConnection Connection,string Database)
    : ICommand<DatabaseStatisticsInfo?>;

public sealed class LoadDatabaseStatisticsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadDatabaseStatisticsCommand,DatabaseStatisticsInfo?>
{
    public async Task<DatabaseStatisticsInfo?> HandleAsync(LoadDatabaseStatisticsCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetDatabaseStatisticsAsync(cancellationToken);
    }
}

public sealed record ControlSessionCommand(DatabaseConnection Connection,string Database,int ProcessId,bool Terminate)
    : ICommand<bool>;

public sealed class ControlSessionCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<ControlSessionCommand,bool>
{
    public async Task<bool> HandleAsync(ControlSessionCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).CancelSessionAsync(command.ProcessId,command.Terminate,cancellationToken);
    }
}

public sealed record LoadLocksCommand(DatabaseConnection Connection,string Database)
    : ICommand<IEnumerable<DatabaseLockInfo>>;

public sealed class LoadLocksCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadLocksCommand,IEnumerable<DatabaseLockInfo>>
{
    public async Task<IEnumerable<DatabaseLockInfo>> HandleAsync(LoadLocksCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetLocksAsync(cancellationToken);
    }
}

public sealed record LoadSettingsCommand(DatabaseConnection Connection,string Database)
    : ICommand<IEnumerable<DatabaseSettingInfo>>;

public sealed class LoadSettingsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadSettingsCommand,IEnumerable<DatabaseSettingInfo>>
{
    public async Task<IEnumerable<DatabaseSettingInfo>> HandleAsync(LoadSettingsCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetSettingsAsync(cancellationToken);
    }
}

public sealed record LoadServerObjectsCommand(DatabaseConnection Connection,string Database,string ObjectKind)
    : ICommand<IEnumerable<ServerCatalogObjectInfo>>;

public sealed class LoadServerObjectsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadServerObjectsCommand,IEnumerable<ServerCatalogObjectInfo>>
{
    public async Task<IEnumerable<ServerCatalogObjectInfo>> HandleAsync(LoadServerObjectsCommand command,CancellationToken cancellationToken=default)
    {
        var provider=await sessions.GetOrConnectToDatabaseAsync(command.Connection,command.Database,cancellationToken);
        return await ((IMetadataProvider)provider).GetServerObjectsAsync(command.ObjectKind,cancellationToken);
    }
}
