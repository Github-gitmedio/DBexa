using DBPilot.Presentation.ViewModels;
using MahApps.Metro.Controls;
using System.Windows;
using System.Windows.Controls;

namespace DBPilot.Presentation.Views;

public partial class ExecutionOptionsWindow : MetroWindow
{
    public ExecutionOptionsWindow(ExecutionOptionsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        AiApiKeyBox.Password = viewModel.AiApiKey;
        viewModel.RequestClose += (_, _) => Close();
    }

    private void OnAiApiKeyChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is ExecutionOptionsViewModel viewModel && sender is PasswordBox passwordBox)
            viewModel.AiApiKey = passwordBox.Password;
    }
}
