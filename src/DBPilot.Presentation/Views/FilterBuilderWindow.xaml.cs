using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class FilterBuilderWindow : MetroWindow
{
    public FilterBuilderWindow(FilterBuilderDialogViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        viewModel.RequestClose += (_, _) => Close();
    }
}
