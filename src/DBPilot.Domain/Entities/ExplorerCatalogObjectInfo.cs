namespace DBPilot.Domain.Entities;

/// <summary>
/// Entrada liviana del índice del Explorador. No carga DDL ni datos y permite buscar
/// en un único viaje objetos que normalmente permanecen detrás de nodos lazy.
/// </summary>
public sealed record ExplorerCatalogObjectInfo(
    string Schema,
    string Name,
    string Kind,
    string? ParentName = null,
    string? IdentityArguments = null,
    string? Detail = null);
