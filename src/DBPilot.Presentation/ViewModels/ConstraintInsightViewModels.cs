namespace DBPilot.Presentation.ViewModels;

public sealed record ConstraintIssueViewModel(
    string Severity,
    string Title,
    string Detail,
    string? ConstraintName = null);

public sealed record ConstraintDependencyItemViewModel(
    string Kind,
    string Name,
    string Detail,
    string? RelatedTable = null);

public sealed record ConstraintRelationshipViewModel(
    string Direction,
    string SourceTable,
    string SourceColumns,
    string ConstraintName,
    string TargetTable,
    string TargetColumns,
    string Actions,
    string RelatedTable,
    bool IsIncoming);
