using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Presentation.Filtering;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// One condition row in the advanced filter builder tree. AvailableOperators is recomputed from
/// OperatorCatalog whenever SelectedColumn changes. The View binds Visibility on six precomputed
/// flags below rather than a single "editor kind" enum, because the right editor depends on both
/// the column's data type AND the chosen operator independently - e.g. LAST X DAYS needs a plain
/// numeric box even on a Date column (it's a day count, not a date), so "is this a date column"
/// can't by itself decide which editor shows.
/// onChanged is the same single callback instance threaded through every node in the tree (see
/// FilterGroupViewModel) so a keystroke here reaches the dialog's live preview no matter how
/// deeply nested this condition is - nested ObservableCollections don't bubble change
/// notifications to ancestors in WPF, so without this the preview would silently go stale.
/// </summary>
public partial class FilterConditionViewModel : ObservableObject
{
    private readonly Action _onChanged;

    public FilterConditionViewModel(IReadOnlyList<FilterColumnInfo> availableColumns, FilterGroupViewModel parent, Action onChanged)
    {
        AvailableColumns = availableColumns;
        Parent = parent;
        _onChanged = onChanged;

        _selectedColumn = availableColumns.FirstOrDefault();
        AvailableOperators = OperatorCatalog.For(_selectedColumn?.Kind ?? ColumnDataKind.Text);
        _selectedOperator = AvailableOperators.Count > 0 ? AvailableOperators[0] : default;
    }

    public IReadOnlyList<FilterColumnInfo> AvailableColumns { get; }

    public FilterGroupViewModel Parent { get; }

    public IReadOnlyList<FilterOperator> AvailableOperators { get; private set; }

    public IReadOnlyList<string> BooleanValues { get; } = ["True", "False"];

    [ObservableProperty]
    private FilterColumnInfo? _selectedColumn;

    [ObservableProperty]
    private FilterOperator _selectedOperator;

    [ObservableProperty]
    private string? _value;

    [ObservableProperty]
    private string? _value2;

    [ObservableProperty]
    private DateTime? _dateValue;

    [ObservableProperty]
    private DateTime? _dateValue2;

    public bool IsDateColumn => SelectedColumn?.Kind == ColumnDataKind.Date;

    public bool ShowNoValueEditor => SelectedOperator is FilterOperator.Today
        or FilterOperator.IsNull or FilterOperator.IsNotNull
        or FilterOperator.IsEmpty or FilterOperator.IsNotEmpty;

    public bool ShowNumericOnlyEditor => SelectedOperator == FilterOperator.LastNDays;

    private bool ShowDualValueEditor => SelectedOperator == FilterOperator.Between;

    private bool ShowSingleValueEditor => !ShowDualValueEditor && !ShowNoValueEditor && !ShowNumericOnlyEditor;

    public bool ShowSingleTextEditor => ShowSingleValueEditor && !IsDateColumn && SelectedColumn?.Kind != ColumnDataKind.Boolean;

    public bool ShowSingleBooleanEditor => ShowSingleValueEditor && SelectedColumn?.Kind == ColumnDataKind.Boolean;

    public bool ShowSingleDateEditor => ShowSingleValueEditor && IsDateColumn;

    public bool ShowDualTextEditor => ShowDualValueEditor && !IsDateColumn;

    public bool ShowDualDateEditor => ShowDualValueEditor && IsDateColumn;

    partial void OnSelectedColumnChanged(FilterColumnInfo? value)
    {
        AvailableOperators = OperatorCatalog.For(value?.Kind ?? ColumnDataKind.Text);
        if (!AvailableOperators.Contains(SelectedOperator))
            SelectedOperator = AvailableOperators.Count > 0 ? AvailableOperators[0] : default;
        OnPropertyChanged(nameof(AvailableOperators));
        RaiseEditorVisibilityChanged();
    }

    partial void OnSelectedOperatorChanged(FilterOperator value) => RaiseEditorVisibilityChanged();

    partial void OnValueChanged(string? value) => _onChanged();

    partial void OnValue2Changed(string? value) => _onChanged();

    partial void OnDateValueChanged(DateTime? value)
    {
        Value = value?.ToString("yyyy-MM-dd");
    }

    partial void OnDateValue2Changed(DateTime? value)
    {
        Value2 = value?.ToString("yyyy-MM-dd");
    }

    private void RaiseEditorVisibilityChanged()
    {
        OnPropertyChanged(nameof(IsDateColumn));
        OnPropertyChanged(nameof(ShowNoValueEditor));
        OnPropertyChanged(nameof(ShowNumericOnlyEditor));
        OnPropertyChanged(nameof(ShowSingleTextEditor));
        OnPropertyChanged(nameof(ShowSingleBooleanEditor));
        OnPropertyChanged(nameof(ShowSingleDateEditor));
        OnPropertyChanged(nameof(ShowDualTextEditor));
        OnPropertyChanged(nameof(ShowDualDateEditor));
        _onChanged();
    }

    [RelayCommand]
    private void RemoveSelf() => Parent.RemoveChild(this);

    public FilterConditionNode ToModel()
    {
        if (SelectedColumn is null)
            throw new FormatException("Select a column for every condition.");

        return new FilterConditionNode
        {
            ColumnName = SelectedColumn.Name,
            SourceColumnName = SelectedColumn.SourceName ?? SelectedColumn.Name,
            ColumnKind = SelectedColumn.Kind,
            Operator = SelectedOperator,
            Value = Value,
            Value2 = Value2
        };
    }
}
