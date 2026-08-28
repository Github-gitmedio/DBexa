namespace DBPilot.Domain.Entities;

public record RoleInfo(
    string Name,
    bool CanLogin,
    bool IsSuperuser,
    bool CanCreateDatabase = false,
    bool CanCreateRole = false,
    bool CanReplicate = false,
    bool CanBypassRowSecurity = false,
    bool InheritsPrivileges = true,
    int ConnectionLimit = -1,
    DateTime? ValidUntil = null,
    IReadOnlyList<string>? MemberOf = null);
