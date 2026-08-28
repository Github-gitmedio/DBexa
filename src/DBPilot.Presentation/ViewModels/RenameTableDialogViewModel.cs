using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DBPilot.Presentation.ViewModels;

public enum RenameTableDialogResult { Cancelled, Saved }

/// <summary>
/// Asks for a new table name; the caller (ObjectExplorerViewModel) turns it into an
/// ALTER TABLE ... RENAME TO ...; script for review - this dialog never renames anything itself.
/// </summary>
public partial class RenameTableDialogViewModel : ObservableObject
{
    public RenameTableDialogViewModel(string currentName) => _name = currentName;

    [ObservableProperty] private string _name;
    [ObservableProperty] private string? _validationError;

    public RenameTableDialogResult Result { get; private set; } = RenameTableDialogResult.Cancelled;
    public string NewName => Name.Trim();

    public event EventHandler? RequestClose;

    [RelayCommand]
    private void Save()
    {
        if (string.IsNullOrWhiteSpace(Name))
        {
            ValidationError = "El nombre de la tabla es obligatorio.";
            return;
        }

        Result = RenameTableDialogResult.Saved;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
