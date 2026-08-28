using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class RenameColumnDialogWindow : MetroWindow
{
    public RenameColumnDialogWindow(RenameColumnDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, _) => Close();
    }
}
