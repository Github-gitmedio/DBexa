using System.Windows;
using DBPilot.Presentation.Services;
using MahApps.Metro.Controls;

namespace DBPilot.Presentation.Views;

public partial class SqlAttachmentPreviewWindow : MetroWindow
{
    private readonly string _sql;

    public SqlAttachmentPreviewWindow(string sql)
    {
        InitializeComponent();
        _sql = sql ?? string.Empty;
        SqlPreviewEditor.Text = _sql;
        CharacterCountText.Text = $"{_sql.Length} caracteres";
        Loaded += (_, _) => SqlPreviewEditor.Focus();
    }

    private void OnCopyClick(object sender, RoutedEventArgs e)
    {
        try
        {
            Clipboard.SetText(_sql);
        }
        catch (Exception exception)
        {
            AppDialog.Show(this, $"No se pudo copiar el SQL: {exception.Message}",
                "Copiar SQL", AppDialogButtons.Ok, AppDialogKind.Warning);
        }
    }

    private void OnCloseClick(object sender, RoutedEventArgs e) => Close();
}
