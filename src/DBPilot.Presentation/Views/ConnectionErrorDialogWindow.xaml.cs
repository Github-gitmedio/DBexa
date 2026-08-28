using System.Windows;
using DBPilot.Domain.Exceptions;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class ConnectionErrorDialogWindow : MetroWindow
{
    public ConnectionErrorDialogWindow(DatabaseConnectionException exception)
    {
        InitializeComponent();
        MessageText.Text = exception.Message;
        DetailText.Text = exception.InnerException?.Message?.Trim() is { Length: > 0 } detail
            ? $"{exception.Host}:{exception.Port}  →  {detail}"
            : $"{exception.Host}:{exception.Port}";
    }

    private void OnClose(object sender, RoutedEventArgs e) => Close();
}
