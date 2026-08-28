using DBPilot.Domain.Entities;
using DBPilot.Domain.Interfaces;
using DBPilot.Shared.Messaging;

namespace DBPilot.Application.Explorer;

/// <summary>Carga únicamente columnas/tipos de una tabla o vista para el binder SQL.</summary>
public sealed record LoadRelationColumnsCommand(
    DatabaseConnection Connection,
    string Database,
    string Schema,
    string RelationName) : ICommand<DatabaseTable>;

public sealed class LoadRelationColumnsCommandHandler(IConnectionSessionManager sessions)
    : ICommandHandler<LoadRelationColumnsCommand, DatabaseTable>
{
    public async Task<DatabaseTable> HandleAsync(
        LoadRelationColumnsCommand command,
        CancellationToken cancellationToken = default)
    {
        var provider = await sessions.GetOrConnectToDatabaseAsync(
            command.Connection,
            command.Database,
            cancellationToken);
        return await ((IMetadataProvider)provider).GetRelationColumnsAsync(
            command.Schema,
            command.RelationName,
            cancellationToken);
    }
}
