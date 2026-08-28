using System.Windows.Controls;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Pestaña "Dependencies" del editor de tabla unificado: lista los objetos que
/// dependen de la tabla y aquellos de los que depende, agrupados por dirección.
/// Solo lectura (Mejora.txt §6).
/// </summary>
public partial class TableDependenciesView : UserControl
{
    public TableDependenciesView()
    {
        InitializeComponent();
    }

    private void OnDependencyTreeSelectedItemChanged(object sender, System.Windows.RoutedPropertyChangedEventArgs<object> e)
    {
        if (DataContext is TableEditorViewModel viewModel && e.NewValue is DependencyTreeNodeViewModel node)
            viewModel.SelectedDependencyNode = node;
    }
}
