using DBPilot.Domain.Enums;

namespace DBPilot.Domain.Entities;

public class DatabaseConstraint
{
    public Guid Id { get; set; } = Guid.NewGuid();
    public string Name { get; set; } = string.Empty;
    public ConstraintType Type { get; set; }
    public List<string> Columns { get; set; } = [];
    public string? ReferencedTable { get; set; }
    public List<string>? ReferencedColumns { get; set; }
    public string? CheckExpression { get; set; }

    /// <summary>Full engine-native definition, e.g. from pg_get_constraintdef.</summary>
    public string? Definition { get; set; }
    public string? UpdateAction { get; set; }
    public string? DeleteAction { get; set; }
    public bool IsValidated { get; set; } = true;
    public bool IsDeferrable { get; set; }
    public bool IsInitiallyDeferred { get; set; }
    public string? MatchType { get; set; }
    public bool IsInherited { get; set; }
    public string? Comment { get; set; }
}
