using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Diálogo de confirmación genérico (mismo estilo que DropTableDialog). El VM decide textos,
/// icono y color de acento; esta ventana solo cierra al dispararse RequestClose.
/// </summary>
public partial class ConfirmDialogWindow : MetroWindow
{
    public ConfirmDialogWindow(ConfirmDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;

        // Estos valores son esenciales para que el diálogo siga siendo informativo incluso si
        // WPF retrasa o invalida una expresión Binding durante el manejo de otra excepción UI.
        Title = viewModel.Title;
        DialogTitleText.Text = viewModel.Title;
        DialogMessageText.Text = viewModel.Message;
        ConfirmButton.Content = viewModel.ConfirmText;
        SecondaryButton.Content = viewModel.SecondaryText;
        SecondaryButton.Visibility = viewModel.SecondaryVisibility;
        CancelButton.Content = viewModel.CancelText;
        CancelButton.Visibility = viewModel.CancelVisibility;
        DialogIcon.Kind = Enum.TryParse<PackIconKind>(viewModel.IconKind, true, out var icon)
            ? icon
            : PackIconKind.AlertCircleOutline;

        viewModel.RequestClose += (_, _) => Close();
    }
}
