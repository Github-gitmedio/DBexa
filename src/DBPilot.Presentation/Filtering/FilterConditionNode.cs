namespace DBPilot.Presentation.Filtering;

/// <summary>
/// Plain POCO snapshot of a single condition row, deliberately free of INotifyPropertyChanged -
/// this is what FilterExpressionBuilder walks, kept separate from the WPF-facing
/// FilterConditionViewModel so the expression-building logic has no UI/dispatcher dependency.
/// </summary>
public sealed class FilterConditionNode
{
    public required string ColumnName { get; init; }
    public string? SourceColumnName { get; init; }
    public required ColumnDataKind ColumnKind { get; init; }
    public required FilterOperator Operator { get; init; }
    public string? Value { get; init; }
    public string? Value2 { get; init; }
}
