using DBPilot.Presentation.ViewModels;
using ICSharpCode.AvalonEdit.Highlighting;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class ResultValueViewerWindow : MetroWindow
{
    public ResultValueViewerWindow(ResultValueViewerViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        SaveButton.Visibility = viewModel.IsEditable ? System.Windows.Visibility.Visible : System.Windows.Visibility.Collapsed;
        ValueEditor.SyntaxHighlighting = viewModel.Kind switch
        {
            ResultValueKind.Json or ResultValueKind.Array => HighlightingManager.Instance.GetDefinition("JavaScript"),
            ResultValueKind.Xml => HighlightingManager.Instance.GetDefinition("XML"),
            _ => null
        };
        viewModel.RequestClose += (_, _) => Close();
    }
}
