namespace DBPilot.Presentation.Filtering;

public enum FilterLogic
{
    And,
    Or
}

/// <summary>
/// Plain POCO snapshot of a group branch - see FilterConditionNode for why this is kept
/// INotifyPropertyChanged-free. Children mixes FilterConditionNode and nested FilterGroupNode
/// instances, mirroring the mixed-type ObservableCollection the WPF-facing
/// FilterGroupViewModel.Children uses for recursive template resolution.
/// </summary>
public sealed class FilterGroupNode
{
    public required FilterLogic Logic { get; init; }
    public required List<object> Children { get; init; }
}
