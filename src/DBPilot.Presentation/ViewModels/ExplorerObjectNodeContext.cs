using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

public sealed record ExplorerObjectNodeContext(
    DatabaseServer Server,
    string Database,
    string Schema,
    string Name,
    NodeKind Kind,
    object? Metadata = null,
    string? IdentityArguments = null,
    string? ParentName = null);

public sealed record SessionNodeContext(DatabaseServer Server,string Database,DatabaseSessionInfo Session);
