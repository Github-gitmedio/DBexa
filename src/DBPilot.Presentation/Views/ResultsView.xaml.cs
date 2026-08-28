using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using DBPilot.Presentation.Converters;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.Services;
using DBPilot.Presentation.ViewModels;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Views;

public partial class ResultsView : UserControl
{
    public ResultsView()
    {
        InitializeComponent();
        DataContextChanged += OnResultsDataContextChanged;
    }

    private void OnResultsDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (e.NewValue is not ResultsViewModel)
        {
            ExportFormatCombo.ItemsSource = null;
            return;
        }

        var formats = new ListCollectionView(ResultsViewModel.ExportFormats.ToList());
        formats.GroupDescriptions.Add(new PropertyGroupDescription(nameof(ResultExportFormatOption.Group)));
        ExportFormatCombo.ItemsSource = formats;
    }

    private void OnAutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        var grid = (DataGrid)sender!;
        var viewModel = DataContext as ResultsViewModel;
        var table = viewModel?.ResultsView?.Table;
        var dataColumn = table?.Columns.Contains(e.PropertyName) == true ? table.Columns[e.PropertyName] : null;
        var isEditable = viewModel?.IsResultEditable == true &&
                         dataColumn?.ExtendedProperties["IsResultEditable"] is true;

        DataGridColumnStyling.Apply(
            e,
            grid,
            onFilterChanged: (column, text) => viewModel?.SetColumnFilter(column, text),
            onCustomizeRequested: (filterGrid, column) =>
            {
                if (viewModel is not null)
                    OpenAdvancedFilter(filterGrid, viewModel, column);
            },
            isEditable: isEditable);

        e.Column.SortMemberPath = e.PropertyName;
        e.Column.IsReadOnly = !isEditable;
    }

    private void OnCustomizeFilterRequested(object sender, RoutedEventArgs e)
    {
        if (DataContext is ResultsViewModel viewModel)
            OpenAdvancedFilter(ResultsGrid, viewModel, ResultsGrid.CurrentColumn?.SortMemberPath ?? string.Empty);
    }

    private static void OpenAdvancedFilter(DataGrid grid, ResultsViewModel viewModel, string initialColumn)
    {
        var columns = DataGridColumnStyling.ClassifyColumns(grid);
        if (columns.Count == 0)
            return;

        var dialogViewModel = viewModel.GetOrCreateAdvancedFilterDialog(columns, initialColumn);
        new FilterBuilderWindow(dialogViewModel) { Owner = Window.GetWindow(grid) }.ShowDialog();
    }

    private void OnLoadingRow(object? sender, DataGridRowEventArgs e)
    {
        var rowView = e.Row.Item as DataRowView;
        var table = rowView?.DataView.Table;
        var localIndex = table is not null && rowView is not null
            ? table.Rows.IndexOf(rowView.Row)
            : e.Row.GetIndex();
        var absolute = DataContext is ResultsViewModel viewModel
            ? viewModel.GetAbsoluteRowNumber(localIndex)
            : e.Row.GetIndex() + 1L;
        e.Row.Header = absolute.ToString(CultureInfo.InvariantCulture);
    }

    private void OnResultsGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not DataGrid grid || e.OriginalSource is not DependencyObject source)
            return;

        var cell = FindVisualAncestor<DataGridCell>(source);
        if (cell is null)
            return;

        if (!cell.IsSelected)
        {
            grid.UnselectAllCells();
            cell.IsSelected = true;
        }

        grid.CurrentCell = new DataGridCellInfo(cell);
        cell.Focus();
    }

    private void OnResultsContextMenuOpened(object sender, RoutedEventArgs e)
    {
        var hasCurrentCell = ResultsGrid.CurrentCell.IsValid;
        CopySelectionMenuItem.IsEnabled = hasCurrentCell;
        CopyWithHeadersMenuItem.IsEnabled = hasCurrentCell;
        OpenValueViewerMenuItem.IsEnabled = hasCurrentCell;
        DeleteSelectedResultRowsMenuItem.IsEnabled =
            DataContext is ResultsViewModel { IsResultEditable: true } && SelectedDataRows().Count > 0;
        SelectAllResultsMenuItem.IsEnabled = ResultsGrid.Items.Count > 0 && ResultsGrid.Columns.Count > 0;
    }

    private void OnCopySelectionClick(object sender, RoutedEventArgs e) => CopySelection(false);
    private void OnCopyWithHeadersClick(object sender, RoutedEventArgs e) => CopySelection(true);

    private void OnSelectAllResultsClick(object sender, RoutedEventArgs e)
    {
        ResultsGrid.Focus();
        ResultsGrid.SelectAllCells();
    }

    private void OnResultsGridCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e) =>
        Dispatcher.BeginInvoke(new Action(() => (DataContext as ResultsViewModel)?.NotifyResultEditCommitted()));

    private void OnResultsGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is DependencyObject source && FindVisualAncestor<DataGridCell>(source) is not null)
            OpenCurrentValueViewer(true);
    }

    private void OnOpenValueViewerClick(object sender, RoutedEventArgs e) => OpenCurrentValueViewer(false);

    private void OpenCurrentValueViewer(bool complexOnly)
    {
        var current = ResultsGrid.CurrentCell;
        if (!current.IsValid || current.Item is not DataRowView row ||
            string.IsNullOrWhiteSpace(current.Column.SortMemberPath))
            return;

        var column = row.DataView.Table?.Columns[current.Column.SortMemberPath];
        if (column is null)
            return;

        var viewer = new ResultValueViewerViewModel(row, column);
        if (complexOnly && !viewer.IsSpecialized)
            return;

        new ResultValueViewerWindow(viewer) { Owner = Window.GetWindow(this) }.ShowDialog();
        if (viewer.WasApplied)
            (DataContext as ResultsViewModel)?.NotifyResultEditCommitted();
    }

    private void OnDeleteResultRowsClick(object sender, RoutedEventArgs e)
    {
        if (DataContext is not ResultsViewModel { IsResultEditable: true } viewModel)
            return;

        var rows = SelectedDataRows();
        if (rows.Count == 0)
            return;

        var confirmation = AppDialog.Show(
            $"¿Marcar {rows.Count} fila(s) para eliminarlas de {viewModel.ResultEditTarget}?\n\n" +
            "La operación se ejecutará al pulsar Aplicar.",
            "Eliminar resultados",
            AppDialogButtons.YesNo,
            AppDialogKind.Question,
            Window.GetWindow(this));

        if (confirmation == AppDialogResult.Yes)
            viewModel.DeleteResultRows(rows);
    }

    private List<DataRowView> SelectedDataRows()
    {
        var rows = ResultsGrid.SelectedCells
            .Where(cell => cell.IsValid && cell.Item is DataRowView)
            .Select(cell => (DataRowView)cell.Item)
            .Concat(ResultsGrid.SelectedItems.OfType<DataRowView>())
            .Distinct()
            .ToList();

        if (rows.Count == 0 && ResultsGrid.CurrentCell.Item is DataRowView current)
            rows.Add(current);

        return rows;
    }

    private void OnResultsGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.C && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            CopySelection(false);
            e.Handled = true;
            return;
        }

        if (e.Key == Key.A && Keyboard.Modifiers.HasFlag(ModifierKeys.Control))
        {
            ResultsGrid.SelectAllCells();
            e.Handled = true;
        }
    }

    private void CopySelection(bool includeHeaders)
    {
        IEnumerable<DataGridCellInfo> selection = ResultsGrid.SelectedCells.Count > 0
            ? ResultsGrid.SelectedCells
            : ResultsGrid.CurrentCell.IsValid ? [ResultsGrid.CurrentCell] : [];

        var cells = selection
            .Where(cell => cell.IsValid)
            .Select(cell => ToClipboardCell(ResultsGrid, cell))
            .Where(cell => cell is not null)
            .Cast<ResultClipboardCell>()
            .ToList();
        if (cells.Count == 0)
            return;

        try
        {
            Clipboard.SetText(ResultGridClipboardFormatter.Format(cells, includeHeaders));
        }
        catch (Exception ex)
        {
            AppDialog.Show(
                $"No se pudo copiar la selección al portapapeles.\n\n{ex.Message}",
                "Copiar resultados",
                AppDialogButtons.Ok,
                AppDialogKind.Error,
                Window.GetWindow(this));
        }
    }

    private static ResultClipboardCell? ToClipboardCell(DataGrid grid, DataGridCellInfo cell)
    {
        if (cell.Item is not DataRowView row || string.IsNullOrWhiteSpace(cell.Column.SortMemberPath))
            return null;

        var columnName = cell.Column.SortMemberPath;
        var table = row.DataView.Table;
        if (table is null || !table.Columns.Contains(columnName))
            return null;

        var raw = row[columnName];
        var value = raw is null or DBNull
            ? "NULL"
            : (string)PostgresValueConverter.Instance.Convert(
                raw, typeof(string), null, CultureInfo.CurrentCulture);

        return new ResultClipboardCell(
            grid.Items.IndexOf(cell.Item),
            cell.Column.DisplayIndex,
            columnName,
            value);
    }

    private void OnMessagesListPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            FindVisualAncestor<ListBoxItem>(source) is not { } item ||
            item.DataContext is not ResultMessageItem message)
            return;

        MessagesList.SelectedItem = message;
        item.Focus();

        var copyItem = new MenuItem
        {
            Header = "Copiar",
            Icon = new PackIcon { Kind = PackIconKind.ContentCopy, Width = 16, Height = 16 }
        };
        copyItem.Click += (_, _) => (DataContext as ResultsViewModel)?.CopyMessageCommand.Execute(message);

        var menu = new ContextMenu
        {
            PlacementTarget = item,
            Items = { copyItem }
        };
        item.ContextMenu = menu;
        menu.IsOpen = true;
        e.Handled = true;
    }

    private void OnMessagesListMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (e.OriginalSource is not DependencyObject source ||
            FindVisualAncestor<ListBoxItem>(source)?.DataContext is not ResultMessageItem message ||
            !message.CanNavigate)
            return;

        (DataContext as ResultsViewModel)?.NavigateMessageCommand.Execute(message);
        e.Handled = true;
    }

    private void OnFitExecutionPlanClick(object sender, RoutedEventArgs e)
    {
        PlanZoomSlider.Value = ExecutionPlanGraph.CalculateFitZoom();
        ExecutionPlanGraph.ScrollToOrigin();
    }

    private static T? FindVisualAncestor<T>(DependencyObject? source) where T : DependencyObject
    {
        while (source is not null)
        {
            if (source is T result)
                return result;
            source = VisualTreeHelper.GetParent(source);
        }

        return null;
    }
}
