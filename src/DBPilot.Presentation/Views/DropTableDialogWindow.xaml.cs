using System.Windows;
using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Diálogo moderno de eliminación de tabla: muestra las dependencias detectadas antes
/// de confirmar. El VM hace la consulta; esta ventana solo cierra al dispararse
/// <see cref="TextInputDialogViewModel.RequestClose"/> (patrón del resto de diálogos).
/// </summary>
public partial class DropTableDialogWindow : MetroWindow
{
    public DropTableDialogWindow(DropTableDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, _) => Close();
    }
}
