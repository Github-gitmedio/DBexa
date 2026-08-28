using DBPilot.Domain.Entities;

namespace DBPilot.Application.Diagrams;

public enum ERDiagramScope
{
    Database,
    Schema,
    Table
}

/// <summary>
/// Relación de clave foránea normalizada con nombres calificados. FromTable es la tabla
/// dependiente (FK) y ToTable la tabla referenciada (PK/UNIQUE).
/// </summary>
public sealed record ERRelationship(
    string FromTable,
    string FromColumn,
    string ToTable,
    string ToColumn,
    string Cardinality,
    string? Name = null,
    string? DeleteAction = null,
    string? UpdateAction = null,
    bool IsOptional = false,
    bool IsJunctionRelation = false);

public sealed record ERDiagramResult(IReadOnlyList<DatabaseTable> Tables, IReadOnlyList<ERRelationship> Relationships);

public sealed record DependencyNode(string Schema, string Name, string ObjectType);

public sealed record DependencyEdge(string FromNode, string ToNode);

public sealed record DependencyGraphResult(IReadOnlyList<DependencyNode> Nodes, IReadOnlyList<DependencyEdge> Edges);
