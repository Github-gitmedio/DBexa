using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Threading;

namespace DBPilot.Presentation.Behaviors;

/// <summary>
/// Habilita la edición con un SOLO clic en las celdas editables de un <see cref="DataGrid"/>
/// (por defecto WPF requiere un clic para seleccionar la celda y otro para entrar en edición).
/// Se aplica como propiedad adjunta:
/// <code>behaviors:DataGridSingleClickEdit.Enabled="True"</code>
/// Omite <see cref="ButtonBase"/> (checkboxes/botones) para no alterar su click nativo.
/// </summary>
public static class DataGridSingleClickEdit
{
    public static readonly DependencyProperty EnabledProperty =
        DependencyProperty.RegisterAttached(
            "Enabled", typeof(bool), typeof(DataGridSingleClickEdit),
            new PropertyMetadata(false, OnEnabledChanged));

    public static bool GetEnabled(DependencyObject o) => (bool)o.GetValue(EnabledProperty);
    public static void SetEnabled(DependencyObject o, bool value) => o.SetValue(EnabledProperty, value);

    private static void OnEnabledChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not DataGrid grid) return;
        if ((bool)e.NewValue)
            grid.PreviewMouseLeftButtonDown += OnPreviewMouseLeftButtonDown;
        else
            grid.PreviewMouseLeftButtonDown -= OnPreviewMouseLeftButtonDown;
    }

    private static void OnPreviewMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (e.ClickCount != 1) return;
        var grid = (DataGrid)sender;

        var source = e.OriginalSource as DependencyObject;
        var cell = FindAncestor<DataGridCell>(source);

        if (cell is null || cell.IsEditing || cell.IsReadOnly)
            return;

        // No interferir con checkboxes/botones: conservan su comportamiento de un clic.
        if (FindAncestor<ButtonBase>(source) is not null)
            return;

        grid.CommitEdit();
        if (cell.Column is not null)
            grid.CurrentCell = new DataGridCellInfo(cell);
        cell.Focus();
        grid.BeginEdit();

        if (!cell.IsEditing)
        {
            grid.Dispatcher.BeginInvoke(DispatcherPriority.Background,
                new Action(() =>
                {
                    if (!cell.IsEditing)
                        grid.BeginEdit();
                }));
        }
    }

    private static T? FindAncestor<T>(DependencyObject? element) where T : DependencyObject
    {
        while (element is not null && element is not T)
            element = VisualTreeHelper.GetParent(element);
        return element as T;
    }
}
