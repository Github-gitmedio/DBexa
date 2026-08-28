using System.ComponentModel;
using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using DBPilot.Presentation.Helpers;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

public partial class DataEditorView : UserControl
{
    private DataEditorViewModel? _viewModel;
    private readonly Dictionary<ValidationError, CellValidationNotice> _validationErrors = [];

    private sealed record CellValidationNotice(string? ColumnName, string Message);

    public DataEditorView()
    {
        InitializeComponent();
        Loaded += OnLoaded;
        DataContextChanged += OnDataContextChanged;
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (_viewModel is not null)
            _viewModel.PropertyChanged -= OnViewModelPropertyChanged;

        _viewModel = DataContext as DataEditorViewModel;
        if (_viewModel is not null)
            _viewModel.PropertyChanged += OnViewModelPropertyChanged;
    }

    private void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (_viewModel is null)
        {
            _viewModel = DataContext as DataEditorViewModel;
            if (_viewModel is not null)
                _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    // Foco + edición de la fila recién creada (NewRow expone PendingNewRowIndex).
    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DataEditorViewModel.PendingNewRowIndex):
                FocusPendingNewRow();
                break;
            // La página se recargó (o cambió el orden): el DataView es nuevo y pierde la flecha
            // de la cabecera, así que la repintamos desde el estado del ViewModel.
            case nameof(DataEditorViewModel.RowsView):
            case nameof(DataEditorViewModel.SortColumn):
                RefreshSortArrows();
                break;
        }
    }

    private void FocusPendingNewRow()
    {
        if (_viewModel is null || _viewModel.PendingNewRowIndex < 0) return;

        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() =>
            {
                try
                {
                    var index = _viewModel.PendingNewRowIndex;
                    if (index < 0 || index >= RowsGrid.Items.Count) return;

                    var item = RowsGrid.Items[index];
                    RowsGrid.ScrollIntoView(item);
                    RowsGrid.SelectedIndex = index;

                    // Lleva el foco a la PRIMERA columna editable (salta identity/serial y
                    // columnas de solo lectura) para que el usuario pueda teclear de inmediato.
                    var firstEditable = FirstEditableColumn();
                    if (firstEditable is not null)
                        RowsGrid.CurrentCell = new DataGridCellInfo(item, firstEditable);

                    RowsGrid.Focus();
                    RowsGrid.BeginEdit();
                }
                finally
                {
                    _viewModel.PendingNewRowIndex = -1;
                }
            }));
    }

    private DataGridColumn? FirstEditableColumn()
    {
        if (_viewModel is null)
            return RowsGrid.Columns.FirstOrDefault(c => c.Visibility == Visibility.Visible && !c.IsReadOnly);

        // Preferencia: la primera columna editable que NO sea autogenerada (SERIAL/IDENTITY), pues
        // esas se suelen dejar en blanco para que la BD las genere. Si todas las editables lo son,
        // se cae a la primera editable (siguen siendo editables si el usuario quiere teclearlas).
        var editable = RowsGrid.Columns.Where(c => c.Visibility == Visibility.Visible && !c.IsReadOnly).ToList();
        return editable.FirstOrDefault(c => !_viewModel.IsColumnGenerated(c.SortMemberPath))
               ?? editable.FirstOrDefault();
    }

    private void OnAutoGeneratingColumn(object? sender, DataGridAutoGeneratingColumnEventArgs e)
    {
        var grid = (DataGrid)sender!;
        var viewModel = DataContext as DataEditorViewModel;
        var isGenerated = viewModel is not null && viewModel.IsColumnGenerated(e.PropertyName);
        DataGridColumnStyling.Apply(e, grid,
            onFilterChanged: (column, text) => viewModel?.SetColumnFilter(column, text),
            onCustomizeRequested: (g, column) =>
            {
                if (viewModel is null) return;
                OpenAdvancedFilter(g, viewModel, column);
            },
            isEditable: true,
            dateFormatFor: columnName => viewModel?.DateFormatForColumn(columnName),
            columnTypeFor: columnName => viewModel?.ColumnDataType(columnName),
            isGenerated: isGenerated,
            columnMetaFor: columnName => viewModel?.CellContextFor(columnName));

        // Las columnas autogeneradas (IDENTITY / SERIAL*) SÍ son editables: el usuario puede teclear
        // un valor explícito al crear un registro; si las deja vacías, la BD las autogenera
        // (DEFAULT nextval / identity). El marcador "(auto)" en celda vacía lo recuerda.
        // (No se pone IsReadOnly.)

        // Ordenación por doble clic en la cabecera: dejamos el SortMemberPath (= nombre de la
        // columna en el DataView) y desactivamos el orden nativo de simple clic para que SOLO
        // nuestro doble clic dispare la ordenación (y no entre en conflicto con el embudo de
        // filtro ni con la selección). La flecha se pinta vía DataGridColumn.SortDirection.
        e.Column.SortMemberPath = e.PropertyName;
        e.Column.CanUserSort = false;

        if (e.Column is DataGridTextColumn textColumn)
            textColumn.EditingElementStyle = (Style)grid.FindResource("GridCellEditTextBoxStyle");
    }

    private void OnCustomizeFilterRequested(object sender, RoutedEventArgs e)
    {
        if (DataContext is DataEditorViewModel viewModel)
            OpenAdvancedFilter(RowsGrid, viewModel, RowsGrid.CurrentColumn?.SortMemberPath ?? string.Empty);
    }

    private static void OpenAdvancedFilter(DataGrid grid, DataEditorViewModel viewModel, string initialColumn)
    {
        var columns = DataGridColumnStyling.ClassifyColumns(grid);
        if (columns.Count == 0) return;
        var dialogVm = viewModel.GetOrCreateAdvancedFilterDialog(columns, initialColumn);
        new FilterBuilderWindow(dialogVm) { Owner = Window.GetWindow(grid) }.ShowDialog();
    }

    private void OnLoadingRow(object? sender, DataGridRowEventArgs e) => StampRowHeader(e.Row);

    // Marcador visual de filas pendientes: "*" nueva, "•" modificada. Refresca al confirmar celda.
    private void OnCellEditEnding(object? sender, DataGridCellEditEndingEventArgs e)
    {
        Dispatcher.BeginInvoke(System.Windows.Threading.DispatcherPriority.Input,
            new Action(() => StampRowHeader(e.Row)));
    }

    /// <summary>
    /// Los errores de Binding ocurren antes de que un valor inválido llegue al DataRow (por
    /// ejemplo texto en una columna integer). Se capturan en la grilla y se envían a la misma
    /// Card que usa el ViewModel para los errores PostgreSQL y las validaciones obligatorias.
    /// </summary>
    private void OnGridValidationError(object sender, ValidationErrorEventArgs e)
    {
        if (_viewModel is null) return;

        if (e.Action == ValidationErrorEventAction.Added)
        {
            var cell = FindAncestor<DataGridCell>(e.OriginalSource as DependencyObject);
            var columnName = cell?.Column?.SortMemberPath;
            var notice = new CellValidationNotice(columnName, ValidationMessage(e.Error));
            _validationErrors[e.Error] = notice;
            _viewModel.ReportCellValidationError(notice.ColumnName, notice.Message);
            return;
        }

        _validationErrors.Remove(e.Error);
        if (_validationErrors.Values.FirstOrDefault() is { } remaining)
        {
            _viewModel.ReportCellValidationError(remaining.ColumnName, remaining.Message);
        }
        else if (_viewModel.IsStatusError &&
                 _viewModel.StatusMessage?.StartsWith("Error de validación", StringComparison.OrdinalIgnoreCase) == true)
        {
            _viewModel.StatusMessage = "Validación corregida. Ya puede confirmar los cambios.";
        }
    }

    private static string ValidationMessage(ValidationError error)
    {
        if (error.Exception is { } exception)
            return FriendlyValidationMessage(exception);
        if (error.ErrorContent is Exception contentException)
            return FriendlyValidationMessage(contentException);

        var text = error.ErrorContent?.ToString();
        return string.IsNullOrWhiteSpace(text)
            ? "El valor ingresado no es válido para el tipo de la columna."
            : text;
    }

    private static string FriendlyValidationMessage(Exception exception)
    {
        var current = exception;
        while (current.InnerException is not null)
            current = current.InnerException;

        if (current is FormatException or InvalidCastException)
            return "El valor ingresado no tiene el formato requerido por la columna.";
        if (current is OverflowException)
            return "El valor ingresado está fuera del rango permitido por la columna.";

        return string.IsNullOrWhiteSpace(current.Message)
            ? "El valor ingresado no es válido para el tipo de la columna."
            : current.Message;
    }

    private async void OnConfirmEditClick(object sender, RoutedEventArgs e) => await ConfirmCurrentRowAsync();

    private async Task ConfirmCurrentRowAsync()
    {
        if (_viewModel is null) return;

        // Fuerza el traspaso del valor activo al DataRow. Si WPF detecta un tipo inválido,
        // OnGridValidationError llena la Card y se evita ejecutar SQL con un valor anterior.
        var cellCommitted = RowsGrid.CommitEdit(DataGridEditingUnit.Cell, true);
        var rowCommitted = cellCommitted && RowsGrid.CommitEdit(DataGridEditingUnit.Row, true);

        if (!cellCommitted || !rowCommitted || _validationErrors.Count > 0)
        {
            if (_validationErrors.Values.FirstOrDefault() is { } validation)
                _viewModel.ReportCellValidationError(validation.ColumnName, validation.Message);
            else
                _viewModel.ReportCellValidationError(null,
                    "Revise los valores marcados en la fila antes de confirmar.");
            return;
        }

        await _viewModel.ConfirmEditCommand.ExecuteAsync(null);
    }

    private void StampRowHeader(DataGridRow row)
    {
        var rowView = row.Item as DataRowView;
        var state = rowView?.Row.RowState;
        var marker = state switch
        {
            DataRowState.Added => "* ",
            DataRowState.Modified => "• ",
            _ => string.Empty
        };
        // Conserva la posición recibida del servidor aunque el DataView tenga filtros locales.
        var dataTable = rowView?.DataView.Table;
        var localIndex = dataTable is not null && rowView is not null
            ? dataTable.Rows.IndexOf(rowView.Row)
            : row.GetIndex();
        var absolute = _viewModel?.GetAbsoluteRowNumber(localIndex) ?? localIndex + 1L;
        row.Header = marker + absolute.ToString(CultureInfo.InvariantCulture);
    }

    // Atajos de teclado: Enter=confirmar fila, Esc=cancelar, Insert=nuevo, Supr=eliminar.
    private void OnPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (_viewModel is null) return;

        var isEditingText = e.OriginalSource is TextBox;

        switch (e.Key)
        {
            case Key.Enter when !isEditingText:
                _ = ConfirmCurrentRowAsync();
                e.Handled = true;
                break;

            case Key.Escape:
                RowsGrid.CancelEdit(DataGridEditingUnit.Cell);
                _viewModel.CancelEditCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Insert when !isEditingText:
                _viewModel.NewRowCommand.Execute(null);
                e.Handled = true;
                break;

            case Key.Delete when !isEditingText:
                _ = _viewModel.DeleteRowCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
        }
    }

    private void OnPreparingCellForEdit(object? sender, DataGridPreparingCellForEditEventArgs e)
    {
        if (e.EditingElement is not TextBox textBox)
            return;

        textBox.Focus();

        if (e.EditingEventArgs is TextCompositionEventArgs textInput)
        {
            textBox.Text = textInput.Text;
            textBox.CaretIndex = textBox.Text.Length;
            textBox.VerticalContentAlignment = VerticalAlignment.Center;
            textBox.HorizontalContentAlignment = HorizontalAlignment.Left;
        }
        else
        {
            textBox.SelectAll();
        }
    }

    /// <summary>
    /// El doble clic conserva la edición normal para valores escalares y abre el editor dedicado
    /// solamente para JSON/XML/bytea/arrays/geometría y otros tipos PostgreSQL complejos.
    /// </summary>
    private void OnRowsGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridCell>(e.OriginalSource as DependencyObject) is null)
            return;

        if (OpenCurrentSpecializedValue())
            e.Handled = true;
    }

    private void OnRowsGridPreviewMouseRightButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (FindAncestor<DataGridCell>(e.OriginalSource as DependencyObject) is not { } cell)
            return;
        if (FindAncestor<DataGridRow>(cell) is not { } row)
            return;

        RowsGrid.SelectedItem = row.Item;
        RowsGrid.CurrentCell = new DataGridCellInfo(row.Item, cell.Column);
        cell.Focus();
    }

    private void OnRowsContextMenuOpened(object sender, RoutedEventArgs e)
    {
        OpenSpecializedValueViewerMenuItem.IsEnabled =
            TryCreateCurrentValueViewer(out var viewer) && viewer.IsSpecialized;
    }

    private void OnOpenSpecializedValueViewerClick(object sender, RoutedEventArgs e) =>
        OpenCurrentSpecializedValue();

    private bool OpenCurrentSpecializedValue()
    {
        if (!TryCreateCurrentValueViewer(out var viewer) || !viewer.IsSpecialized)
            return false;

        // Finaliza cualquier edición inline previa antes de que el diálogo modifique el DataRow.
        // Si WPF rechaza el valor actual, se conserva el flujo de validación y no se abre encima.
        if (!RowsGrid.CommitEdit(DataGridEditingUnit.Cell, true))
        {
            _viewModel?.ReportCellValidationError(RowsGrid.CurrentColumn?.SortMemberPath,
                "Corrija el valor actual antes de abrir el visor especializado.");
            return true;
        }

        var window = new ResultValueViewerWindow(viewer) { Owner = Window.GetWindow(this) };
        window.ShowDialog();
        if (!viewer.WasApplied)
            return true;

        var item = RowsGrid.CurrentItem;
        if (item is not null && RowsGrid.ItemContainerGenerator.ContainerFromItem(item) is DataGridRow row)
            StampRowHeader(row);
        _viewModel?.ReportSpecializedValueEdited(
            RowsGrid.CurrentColumn?.SortMemberPath ?? string.Empty, viewer.KindLabel);
        return true;
    }

    private bool TryCreateCurrentValueViewer(out ResultValueViewerViewModel viewer)
    {
        viewer = null!;
        if (_viewModel is null || RowsGrid.CurrentItem is not DataRowView row || RowsGrid.CurrentColumn is null)
            return false;

        var columnName = RowsGrid.CurrentColumn.SortMemberPath;
        var table = row.DataView.Table;
        if (string.IsNullOrWhiteSpace(columnName) || table is null || !table.Columns.Contains(columnName))
            return false;

        var column = table.Columns[columnName];
        if (column is null)
            return false;

        viewer = new ResultValueViewerViewModel(row, column, _viewModel.ColumnDataType(columnName));
        return true;
    }

    // Doble clic en la cabecera de una columna → ordena ASC/DESC (alterna). Usamos doble clic
    // (no simple) para no interferir con el embudo de filtro ni con la selección de celda. La
    // flecha ascendente/descendente la pinta el propio header vía DataGridColumn.SortDirection.
    private void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 2) return;
        if (_viewModel is null) return;

        if (FindAncestor<DataGridColumnHeader>(e.OriginalSource as DependencyObject) is not { } header)
            return;
        if (header.Column is not { } column)
            return;

        var columnName = column.SortMemberPath;
        if (string.IsNullOrEmpty(columnName))
            return;

        _viewModel.ApplyColumnSort(columnName);
        RefreshSortArrows();
        e.Handled = true;
    }

    // Sincroniza la flecha de orden de todas las cabeceras con el estado del ViewModel. Se llama
    // al ordenar y también tras recargar la página (el DataView es nuevo y no recuerda la flecha).
    private void RefreshSortArrows()
    {
        if (_viewModel is null) return;
        var sortColumn = _viewModel.SortColumn;
        var ascending = _viewModel.SortAscending;

        foreach (var col in RowsGrid.Columns)
        {
            col.SortDirection = string.Equals(col.SortMemberPath, sortColumn, StringComparison.Ordinal)
                ? (ascending ? ListSortDirection.Ascending : ListSortDirection.Descending)
                : null;
        }
    }

    private static T? FindAncestor<T>(DependencyObject? d) where T : DependencyObject
    {
        while (d is not null and not T)
            d = VisualTreeHelper.GetParent(d);
        return d as T;
    }
}
