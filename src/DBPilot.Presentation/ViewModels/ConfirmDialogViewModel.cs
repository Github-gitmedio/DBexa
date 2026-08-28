using System.Windows.Media;
using System.Windows;
using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace DBPilot.Presentation.ViewModels;

public enum ConfirmDialogResult
{
    None = 0,
    Confirmed = 1,
    Secondary = 2,
    Cancelled = 3
}

/// <summary>
/// Diálogo de confirmación genérico y reutilizable, con el mismo lenguaje visual que
/// DropTableDialog (cabecera con icono, mensaje, Cancelar/Confirmar). Sirve para acciones
/// destructivas o que requieren confirmación explícita (p. ej. eliminar un registro).
/// </summary>
public partial class ConfirmDialogViewModel : ObservableObject
{
    public ConfirmDialogViewModel(string title, string message, string confirmText = "Confirmar",
        string kind = "AlertCircleOutline", string accentHex = "#C53030",
        string? secondaryText = null, string cancelText = "Cancelar", bool showCancel = true)
    {
        Title = title;
        Message = message;
        ConfirmText = confirmText;
        SecondaryText = secondaryText ?? string.Empty;
        CancelText = cancelText;
        SecondaryVisibility = string.IsNullOrWhiteSpace(secondaryText) ? Visibility.Collapsed : Visibility.Visible;
        CancelVisibility = showCancel ? Visibility.Visible : Visibility.Collapsed;
        IconKind = kind;
        AccentBrush = new SolidColorBrush((Color)ColorConverter.ConvertFromString(accentHex));
        AccentBrush.Freeze();
        Result = ConfirmDialogResult.None;
    }

    public string Title { get; }
    public string Message { get; }
    public string ConfirmText { get; }
    public string SecondaryText { get; }
    public string CancelText { get; }
    public Visibility SecondaryVisibility { get; }
    public Visibility CancelVisibility { get; }
    public string IconKind { get; }
    public Brush AccentBrush { get; }

    public ConfirmDialogResult Result { get; private set; } = ConfirmDialogResult.None;

    public event EventHandler? RequestClose;

    [RelayCommand]
    private void Confirm()
    {
        Result = ConfirmDialogResult.Confirmed;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void SelectSecondary()
    {
        Result = ConfirmDialogResult.Secondary;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }

    [RelayCommand]
    private void Cancel()
    {
        Result = ConfirmDialogResult.Cancelled;
        RequestClose?.Invoke(this, EventArgs.Empty);
    }
}
