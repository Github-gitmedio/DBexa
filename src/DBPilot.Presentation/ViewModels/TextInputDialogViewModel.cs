using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DBPilot.Presentation.ViewModels;

public enum TextInputDialogResult { Cancelled, Saved }

/// <summary>
/// Generic "ask for one string" dialog used by every Database/Schema menu item that just needs
/// a name (Nueva base de datos, Modificar/renombrar esquema, Transferir propietario, etc.) - the
/// caller turns the returned <see cref="Value"/> into a DDL script for review, same as every
/// other dialog in the app; this never touches the database itself.
/// </summary>
public partial class TextInputDialogViewModel : ObservableObject
{
    public TextInputDialogViewModel(string title, string label, string initialValue = "")
    {
        Title = title;
        Label = label;
        _value = initialValue;
    }

    public string Title { get; }
    public string Label { get; }

    [ObservableProperty] private string _value;
    [ObservableProperty] private string? _validationError;

    public TextInputDialogResult Result { get; private set; } = TextInputDialogResult.Cancelled;

    public event EventHandler? RequestClose;

    [RelayCommand]
    private void Save()
    {
        if (string.IsNullOrWhiteSpace(Value))
        {
            ValidationError = "Este campo es obligatorio.";
            return;
        }

        Value = Value.Trim();
        Result = TextInputDialogResult.Saved;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel() => RequestClose?.Invoke(this, EventArgs.Empty);
}
