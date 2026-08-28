namespace DBPilot.Domain.Entities;

/// <summary>
/// Objeto liviano del catálogo mostrado al elegir el alcance de un respaldo.
/// CanFilterAsRelation indica los objetos que pg_dump admite mediante --table.
/// Los demás se respaldan con el esquema o con su relación propietaria.
/// </summary>
public sealed record BackupCatalogObjectInfo(
    string Schema,
    string Name,
    string Kind,
    string? ParentName = null,
    string? IdentityArguments = null,
    bool CanFilterAsRelation = false);
