using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

public partial class TableEditorView : UserControl
{
    public TableEditorView()
    {
        InitializeComponent();
    }

    // DataGridTemplateColumn (unlike DataGridTextColumn) doesn't auto-forward the keystroke
    // that started editing, so typing directly into a cell would otherwise drop the first
    // character - this puts focus in the new TextBox and replays it manually.
    private void OnPreparingCellForEdit(object? sender, DataGridPreparingCellForEditEventArgs e)
    {
        if (e.EditingElement is not TextBox textBox)
            return;

        textBox.Focus();

        if (e.EditingEventArgs is TextCompositionEventArgs textInput)
        {
            textBox.Text = textInput.Text;
            textBox.CaretIndex = textBox.Text.Length;
        }
        else
        {
            textBox.SelectAll();
        }
    }

    private TableEditorViewModel ViewModel => (TableEditorViewModel)DataContext;

    private void OnColumnsGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not DataGrid grid) return;
        var row = grid.SelectedItem as ColumnRowViewModel;

        switch (e.Key)
        {
            case Key.Insert:
                ViewModel.AddColumnCommand.Execute(null);
                e.Handled = true;
                break;
            case Key.Enter when row is not null:
                ViewModel.EditColumnCommand.Execute(row);
                e.Handled = true;
                break;
            case Key.Delete when row is not null:
                ViewModel.DropColumnDirectCommand.Execute(row);
                e.Handled = true;
                break;
        }
    }

    private void OnColumnsGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: ColumnRowViewModel row })
            ViewModel.EditColumnCommand.Execute(row);
    }

    // Context menu MenuItems use Click handlers (not Command bindings) because ContextMenu is a
    // disconnected popup - RelativeSource AncestorType can't walk from a MenuItem up to the
    // DataGrid/its ViewModel through it. MenuItem.DataContext is still the right-clicked row
    // (ContextMenu inherits DataContext from its PlacementTarget), which the row-specific handlers
    // below rely on - same fix already used in ObjectExplorerView.xaml.cs.
    private void OnNewColumnClick(object sender, RoutedEventArgs e) => ViewModel.AddColumnCommand.Execute(null);

    private void OnEditColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ColumnRowViewModel row })
            ViewModel.EditColumnCommand.Execute(row);
    }

    private void OnRenameColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ColumnRowViewModel row })
            ViewModel.RenameColumnCommand.Execute(row);
    }

    private void OnDropColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ColumnRowViewModel row })
            ViewModel.DropColumnDirectCommand.Execute(row);
    }

    private void OnDuplicateColumnClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ColumnRowViewModel row })
            ViewModel.DuplicateColumnCommand.Execute(row);
    }

    private void OnReorderColumnsClick(object sender, RoutedEventArgs e) => ViewModel.ReorderColumnsCommand.Execute(null);

    private void OnCopyColumnNamesClick(object sender, RoutedEventArgs e) => ViewModel.CopyColumnNamesCommand.Execute(null);

    private void OnExportColumnListClick(object sender, RoutedEventArgs e) => ViewModel.ExportColumnListCommand.Execute(null);

    private void OnNavigateColumnConstraintClick(object sender, RoutedEventArgs e)
    {
        if (sender is MenuItem { DataContext: ColumnRowViewModel row })
            ViewModel.NavigateColumnConstraintCommand.Execute(row);
    }

    private void OnConstraintsGridMouseDoubleClick(object sender, MouseButtonEventArgs e)
    {
        if (sender is DataGrid { SelectedItem: ConstraintRowViewModel })
            _ = ViewModel.EditSelectedConstraintCommand.ExecuteAsync(null);
    }

    private void OnConstraintsGridPreviewKeyDown(object sender, KeyEventArgs e)
    {
        if (sender is not DataGrid) return;
        switch (e.Key)
        {
            case Key.Insert:
                _ = ViewModel.AddConstraintCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
            case Key.Enter when ViewModel.SelectedConstraint is not null:
                _ = ViewModel.EditSelectedConstraintCommand.ExecuteAsync(null);
                e.Handled = true;
                break;
            case Key.Delete when ViewModel.SelectedConstraint is not null:
                ViewModel.DeleteSelectedConstraintCommand.Execute(null);
                e.Handled = true;
                break;
        }
    }

    private void OnConstraintSelectionChanged(object sender, SelectionChangedEventArgs e)
    {
        if (sender is DataGrid grid && grid.SelectedItem is not null)
            grid.ScrollIntoView(grid.SelectedItem);
    }
}
