using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Tag attached to Schema and "Tables" folder tree nodes (same shape - both just need to know their server/database/schema).</summary>
public sealed record SchemaNodeContext(DatabaseServer Server, string Database, string Schema);
