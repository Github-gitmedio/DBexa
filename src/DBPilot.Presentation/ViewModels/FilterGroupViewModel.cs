using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Presentation.Filtering;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// One AND/OR group in the advanced filter builder tree. Children is deliberately
/// ObservableCollection&lt;object&gt; (mixing FilterConditionViewModel and nested
/// FilterGroupViewModel instances) - that's what lets the View resolve each item's DataTemplate
/// by its runtime type and recurse for free, with no HierarchicalDataTemplate/TreeView machinery.
/// onChanged is the same single delegate passed all the way down from the dialog VM that owns
/// the root group - every node in the tree (this group, every child condition, every nested
/// group) shares that one reference rather than each level wrapping its own, which is what makes
/// a change anywhere in the tree reach the dialog's live preview.
/// </summary>
public partial class FilterGroupViewModel : ObservableObject
{
    private readonly IReadOnlyList<FilterColumnInfo> _availableColumns;
    private readonly Action _onChanged;

    public FilterGroupViewModel(IReadOnlyList<FilterColumnInfo> availableColumns, Action onChanged, FilterGroupViewModel? parent = null)
    {
        _availableColumns = availableColumns;
        _onChanged = onChanged;
        Parent = parent;
        _logic = parent?.Logic ?? FilterLogic.And;
        Children.CollectionChanged += (_, _) => _onChanged();
    }

    public FilterGroupViewModel? Parent { get; }

    public ObservableCollection<object> Children { get; } = new();

    public bool CanRemoveSelf => Parent is not null;

    public string LogicLabel => Parent is null ? "Combinar elementos con" : "Unir este grupo con";

    public string LogicToolTip => Parent is null
        ? "Operador utilizado entre las condiciones y grupos de este nivel."
        : "Une el grupo con el elemento anterior y combina sus condiciones internas.";

    public IReadOnlyList<FilterLogic> LogicOptions { get; } = Enum.GetValues<FilterLogic>();

    [ObservableProperty]
    private FilterLogic _logic = FilterLogic.And;

    partial void OnLogicChanged(FilterLogic value) => _onChanged();

    [RelayCommand]
    private void AddCondition() => Children.Add(new FilterConditionViewModel(_availableColumns, this, _onChanged));

    [RelayCommand]
    private void AddGroup() => Children.Add(new FilterGroupViewModel(_availableColumns, _onChanged, this));

    [RelayCommand(CanExecute = nameof(CanRemoveSelf))]
    private void RemoveSelf() => Parent?.RemoveChild(this);

    public void RemoveChild(object child) => Children.Remove(child);

    public FilterGroupNode ToModel() => new()
    {
        Logic = Logic,
        Children = Children.Select(ToModelNode).ToList()
    };

    private static object ToModelNode(object child) => child switch
    {
        FilterConditionViewModel condition => condition.ToModel(),
        FilterGroupViewModel group => group.ToModel(),
        _ => throw new InvalidOperationException($"Unknown filter node type '{child.GetType()}'.")
    };
}
