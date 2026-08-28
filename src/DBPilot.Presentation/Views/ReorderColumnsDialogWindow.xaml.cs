using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class ReorderColumnsDialogWindow : MetroWindow
{
    public ReorderColumnsDialogWindow(ReorderColumnsDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, _) => Close();
    }
}
