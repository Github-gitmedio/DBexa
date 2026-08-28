using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class ConnectionDialogWindow : MetroWindow
{
    public ConnectionDialogWindow(ConnectionDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, _) => Close();
    }
}
