using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Tag attached to Table tree nodes so a context menu action knows which server/database it came from.</summary>
public sealed record TableNodeContext(DatabaseServer Server, string Database, TableInfo Table);
