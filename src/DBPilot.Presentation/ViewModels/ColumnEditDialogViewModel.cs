using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;
using DBPilot.Domain.Entities;

namespace DBPilot.Presentation.ViewModels;

public enum ColumnEditDialogResult { Cancelled, Saved, Deleted }

/// <summary>
/// Backs the Add/Edit Column modal opened from the table editor's Columns tab. Always edits a
/// scratch <see cref="ColumnRowViewModel"/> (see <see cref="ColumnRowViewModel.CloneForEditing"/>)
/// so Cancel never has to roll anything back - the caller only copies fields onto the real row
/// (or adds this one to the grid) once <see cref="Result"/> comes back Saved.
/// </summary>
public partial class ColumnEditDialogViewModel : ObservableObject
{
    private readonly IReadOnlyList<ColumnRowViewModel> _siblingColumns;
    private readonly ColumnRowViewModel? _editingRow;

    public ColumnEditDialogViewModel(ColumnRowViewModel row, ObservableCollection<DataTypeDefinition> availableDataTypes,
        IReadOnlyList<ColumnRowViewModel> siblingColumns, ColumnRowViewModel? editing = null)
    {
        Row = row;
        AvailableDataTypes = availableDataTypes;
        _siblingColumns = siblingColumns;
        _editingRow = editing;
    }

    public ColumnRowViewModel Row { get; }
    public ObservableCollection<DataTypeDefinition> AvailableDataTypes { get; }

    public bool IsNew => Row.IsNew;
    public string Title => IsNew ? "Add Column" : $"Edit Column: {Row.Name}";
    public bool ShowDeleteButton => !IsNew;

    [ObservableProperty] private string? _validationError;

    public ColumnEditDialogResult Result { get; private set; } = ColumnEditDialogResult.Cancelled;

    public event EventHandler? RequestClose;

    [RelayCommand]
    private void Save()
    {
        var error = ColumnNameValidator.Validate(Row.Name, _siblingColumns, _editingRow);
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        Row.Name = Row.Name.Trim();
        ValidationError = null;
        Result = ColumnEditDialogResult.Saved;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Delete()
    {
        Result = ColumnEditDialogResult.Deleted;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel()
    {
        Result = ColumnEditDialogResult.Cancelled;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }
}
