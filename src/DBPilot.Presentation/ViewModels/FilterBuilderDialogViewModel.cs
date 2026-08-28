using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Presentation.Filtering;

namespace DBPilot.Presentation.ViewModels;

/// <summary>
/// Owns the advanced filter builder's condition/group tree for one grid. Kept alive across
/// window opens/closes by its owning DataEditorViewModel/ResultsViewModel (see
/// GetOrCreateAdvancedFilterDialog there) so the tree the user built persists across reopens,
/// the same way the existing quick-filter textboxes never reset on reopen.
/// </summary>
public partial class FilterBuilderDialogViewModel : ObservableObject
{
    public FilterBuilderDialogViewModel(IReadOnlyList<FilterColumnInfo> availableColumns, string? initialColumnName)
    {
        AvailableColumns = availableColumns;
        RootGroup = new FilterGroupViewModel(availableColumns, NotifyPreviewChanged);

        var firstColumn = availableColumns.FirstOrDefault(c => c.Name == initialColumnName) ?? availableColumns.FirstOrDefault();
        if (firstColumn is not null)
            RootGroup.Children.Add(new FilterConditionViewModel(availableColumns, RootGroup, NotifyPreviewChanged) { SelectedColumn = firstColumn });
    }

    public IReadOnlyList<FilterColumnInfo> AvailableColumns { get; }

    public FilterGroupViewModel RootGroup { get; }

    [ObservableProperty]
    private string? _validationError;

    public string PreviewText => BuildPreviewSafely();

    public string SqlPreviewText => BuildSqlPreviewSafely();

    public int ConditionCount => CountConditions(RootGroup);

    public event EventHandler<FilterAppliedEventArgs>? Applied;

    public event EventHandler? RequestClose;

    private void NotifyPreviewChanged()
    {
        OnPropertyChanged(nameof(PreviewText));
        OnPropertyChanged(nameof(SqlPreviewText));
        OnPropertyChanged(nameof(ConditionCount));
    }

    private string BuildPreviewSafely()
    {
        try
        {
            var text = FilterExpressionBuilder.BuildPreview(RootGroup.ToModel());
            return string.IsNullOrWhiteSpace(text) ? "(no conditions)" : text;
        }
        catch (FormatException)
        {
            return "(incomplete condition)";
        }
    }

    private string BuildSqlPreviewSafely()
    {
        try
        {
            var predicate = PostgresFilterExpressionBuilder.Build(RootGroup.ToModel());
            return string.IsNullOrWhiteSpace(predicate)
                ? "Sin filtro personalizado"
                : $"WHERE {predicate}";
        }
        catch (FormatException)
        {
            return "Complete los valores para generar la sentencia SQL.";
        }
    }

    [RelayCommand]
    private void Apply() => ApplyCore(close: false);

    [RelayCommand]
    private void Accept() => ApplyCore(close: true);

    private void ApplyCore(bool close)
    {
        try
        {
            var model = RootGroup.ToModel();
            var expression = FilterExpressionBuilder.BuildRowFilter(model);
            var sql = PostgresFilterExpressionBuilder.Build(model);
            var preview = FilterExpressionBuilder.BuildPreview(model);
            ValidationError = null;
            Applied?.Invoke(this, new FilterAppliedEventArgs(
                string.IsNullOrWhiteSpace(preview) ? null : model,
                string.IsNullOrWhiteSpace(expression) ? null : expression,
                string.IsNullOrWhiteSpace(sql) ? null : sql,
                string.IsNullOrWhiteSpace(preview) ? "Sin filtro" : preview));
            if (close) RequestClose?.Invoke(this, EventArgs.Empty);
        }
        catch (FormatException ex)
        {
            ValidationError = ex.Message;
        }
    }

    [RelayCommand]
    private void Clear() => ResetConditions();

    /// <summary>
    /// Restablece también el estado conservado por el constructor. Lo usan las barras de
    /// resultados/datos al cerrar un filtro para que una reapertura comience realmente limpia.
    /// </summary>
    public void ResetConditions()
    {
        RootGroup.Children.Clear();
        ValidationError = null;
        NotifyPreviewChanged();
    }

    [RelayCommand]
    private void ClearAndApply()
    {
        ResetConditions();
        Applied?.Invoke(this, new FilterAppliedEventArgs(null, null, null, "Sin filtro"));
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);

    private static int CountConditions(FilterGroupViewModel group) => group.Children.Sum(child => child switch
    {
        FilterConditionViewModel => 1,
        FilterGroupViewModel nested => CountConditions(nested),
        _ => 0
    });
}

public sealed record FilterAppliedEventArgs(
    FilterGroupNode? Model,
    string? RowFilter,
    string? SqlPredicate,
    string Preview);
