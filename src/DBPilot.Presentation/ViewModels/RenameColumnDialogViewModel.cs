using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DBPilot.Presentation.ViewModels;

public enum RenameColumnDialogResult { Cancelled, Saved }

/// <summary>Quick single-field rename, lighter than opening the full Add/Edit dialog just to change a name.</summary>
public partial class RenameColumnDialogViewModel : ObservableObject
{
    private readonly ColumnRowViewModel _row;
    private readonly IReadOnlyList<ColumnRowViewModel> _siblings;

    public RenameColumnDialogViewModel(ColumnRowViewModel row, IReadOnlyList<ColumnRowViewModel> siblings)
    {
        _row = row;
        _siblings = siblings;
        _name = row.Name;
    }

    [ObservableProperty] private string _name;
    [ObservableProperty] private string? _validationError;

    public RenameColumnDialogResult Result { get; private set; } = RenameColumnDialogResult.Cancelled;

    public event EventHandler? RequestClose;

    [RelayCommand]
    private void Save()
    {
        var error = ColumnNameValidator.Validate(Name, _siblings, _row);
        if (error is not null)
        {
            ValidationError = error;
            return;
        }

        _row.Name = Name.Trim();
        Result = RenameColumnDialogResult.Saved;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
