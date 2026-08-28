using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

/// <summary>Tag attached to Database tree nodes so a context menu action knows which server it came from.</summary>
public sealed record DatabaseNodeContext(DatabaseServer Server, string Database);
