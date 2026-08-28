using System.Windows;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DBPilot.Presentation.Behaviors;

/// <summary>
/// Fuerza al popup interno (calendario del DatePicker, reloj del TimePicker de MaterialDesign)
/// a abrirse SIEMPRE debajo del control, en vez de sobre la celda en edición.
///
/// Por defecto MaterialDesign ancla el popup con Placement=Mouse/Centro, de modo que el
/// calendario aparece montado encima de la fila que se está editando y la tapa. Aquí localizamos
/// el Popup interno del ControlTemplate tras aplicar la plantilla y lo reconfiguramos a
/// Placement=Bottom relativo al propio control: el calendario cae bajo la línea de celda.
/// </summary>
public static class PopupPlacement
{
    public static readonly DependencyProperty BelowProperty = DependencyProperty.RegisterAttached(
        "Below", typeof(bool), typeof(PopupPlacement),
        new PropertyMetadata(false, OnBelowChanged));

    public static bool GetBelow(DependencyObject o) => (bool)o.GetValue(BelowProperty);
    public static void SetBelow(DependencyObject o, bool value) => o.SetValue(BelowProperty, value);

    private static void OnBelowChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not FrameworkElement fe) return;
        if (e.NewValue is not bool enabled || !enabled) return;

        // La plantilla (y su PART_Popup) se aplica tras Loaded. Cada vez que la celda entra en
        // edición se crea una nueva instancia del control, así que enganchamos en cada Loaded.
        fe.Loaded -= OnLoaded;
        fe.Loaded += OnLoaded;
        if (fe.IsLoaded) OnLoaded(fe, EventArgs.Empty);
    }

    private static void OnLoaded(object? sender, EventArgs e)
    {
        if (sender is not FrameworkElement fe) return;
        if (FindPopup(fe) is not { } popup) return;

        popup.PlacementTarget ??= fe;
        popup.Placement = PlacementMode.Bottom;
        popup.VerticalOffset = 2; // pequeño respiro bajo la línea de celda
    }

    private static Popup? FindPopup(DependencyObject d)
    {
        // Solo el árbol visual admite GetChildrenCount/GetChild; llamarlo sobre un nodo NO
        // visual (ColumnDefinition, RowDefinition, etc., que sí aparecen en el árbol lógico)
        // lanza "'X' no es un Visual ni un Visual3D". Por eso se protege con el is Visual.
        if (d is Visual)
        {
            var count = VisualTreeHelper.GetChildrenCount(d);
            for (var i = 0; i < count; i++)
            {
                var child = VisualTreeHelper.GetChild(d, i);
                if (child is Popup p) return p;
                var found = FindPopup(child);
                if (found is not null) return found;
            }
        }

        // Respaldo: árbol lógico (algunos popups de plantilla no aparecen en el visual hasta abrir).
        foreach (var child in LogicalTreeHelper.GetChildren(d))
        {
            if (child is Popup lp) return lp;
            if (child is DependencyObject de)
            {
                var found = FindPopup(de);
                if (found is not null) return found;
            }
        }
        return null;
    }
}
