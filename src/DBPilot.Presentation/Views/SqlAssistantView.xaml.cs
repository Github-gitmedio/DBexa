using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

public partial class SqlAssistantView : UserControl
{
    private SqlAssistantViewModel? _viewModel;

    public SqlAssistantView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        PromptBox.PreviewKeyDown += OnPromptPreviewKeyDown;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.Messages.CollectionChanged -= OnMessagesChanged;

        _viewModel = e.NewValue as SqlAssistantViewModel;
        if (_viewModel is not null)
        {
            _viewModel.Messages.CollectionChanged += OnMessagesChanged;
            ScrollToLatest();
        }
    }

    private void OnMessagesChanged(object? sender, NotifyCollectionChangedEventArgs e) => ScrollToLatest();

    private void ScrollToLatest() => Dispatcher.BeginInvoke(
        new Action(() =>
        {
            if (_viewModel?.Messages.LastOrDefault() is { } latest)
                ChatListBox.ScrollIntoView(latest);
        }),
        System.Windows.Threading.DispatcherPriority.Background);

    private void OnPromptPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Return || Keyboard.Modifiers == ModifierKeys.Shift || _viewModel?.SendCommand.CanExecute(null) != true)
            return;

        _viewModel.SendCommand.Execute(null);
        e.Handled = true;
    }

    private void OnPendingSqlSelectionPreviewClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null || string.IsNullOrEmpty(_viewModel.PendingSqlSelectionContent))
            return;

        var preview = new SqlAttachmentPreviewWindow(_viewModel.PendingSqlSelectionContent)
        {
            Owner = Window.GetWindow(this)
        };
        preview.ShowDialog();
        e.Handled = true;
    }

    public void FocusPrompt() => Dispatcher.BeginInvoke(
        new Action(() =>
        {
            PromptBox.Focus();
            Keyboard.Focus(PromptBox);
        }),
        System.Windows.Threading.DispatcherPriority.Input);
}
