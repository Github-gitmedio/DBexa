using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class SqlParameterDialogWindow : MetroWindow
{
    public SqlParameterDialogWindow(SqlParameterDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, _) => Close();
    }
}
