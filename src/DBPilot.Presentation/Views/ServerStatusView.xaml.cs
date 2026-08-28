using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Data;
using DBPilot.Domain.Entities;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.ViewModels;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Views;

public partial class ServerStatusView : UserControl
{
    public ServerStatusView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ServerStatusViewModel viewModel)
            return;

        ConfigureUserFilter(viewModel);
        if (viewModel is { Sessions.Count: 0, IsLoading: false })
            _ = viewModel.RefreshCommand.ExecuteAsync(null);
    }

    private void ConfigureUserFilter(ServerStatusViewModel viewModel) =>
        SessionUserColumn.Header = DataGridColumnStyling.CreateFilterHeader("Usuario", PackIconKind.AccountOutline,
            SessionsGrid, (_, text) => viewModel.UserFilterText = text ?? string.Empty,
            (_, _) => OpenCustomUserFilter(viewModel));

    private void OpenCustomUserFilter(ServerStatusViewModel viewModel)
    {
        var input = new TextInputDialogViewModel("Filtro personalizado", "Usuario contiene", viewModel.UserFilterText);
        var dialog = new TextInputDialogWindow(input) { Owner = Window.GetWindow(this) };
        if (dialog.ShowDialog() == true)
            viewModel.UserFilterText = input.Value;
    }

    private void OnSessionsGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid ||
            e.OriginalSource is not DependencyObject source ||
            FindVisualAncestor<DataGridCell>(source) is not { Column.SortMemberPath: nameof(DatabaseSessionInfo.Query) } ||
            grid.CurrentItem is not DatabaseSessionInfo session)
            return;

        // El visor es el mismo componente de Resultados: mantiene el theme, permite
        // seleccionar/copiar el SQL y queda en sólo lectura para no editar pg_stat_activity.
        var table = new DataTable();
        var column = table.Columns.Add("Consulta SQL", typeof(string));
        column.ReadOnly = true;
        table.Rows.Add(session.Query ?? string.Empty);
        var viewer = new ResultValueViewerViewModel(table.DefaultView[0], column, "text");
        new ResultValueViewerWindow(viewer) { Owner = Window.GetWindow(this) }.ShowDialog();
        e.Handled = true;
    }

    private static T? FindVisualAncestor<T>(DependencyObject source) where T : DependencyObject
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is T result) return result;
        return null;
    }
}
