using MahApps.Metro.Controls;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

public partial class ConstraintEditDialogWindow : MetroWindow
{
    public ConstraintEditDialogWindow(ConstraintEditDialogViewModel viewModel)
    {
        DataContext = viewModel;
        // The searchable table selector needs its source while XAML establishes the
        // ItemsSource binding; assigning the context first also avoids an empty first frame.
        InitializeComponent();
        viewModel.RequestClose += (_, _) => Close();
    }
}
