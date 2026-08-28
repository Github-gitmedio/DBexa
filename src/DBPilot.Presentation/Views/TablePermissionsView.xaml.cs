using System.Windows.Controls;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Pestaña "Permissions" del editor de tabla unificado: lista los GRANT vigentes sobre
/// la tabla (por rol) y muestra el DDL del permiso seleccionado. Solo lectura en esta fase
/// (Mejora.txt §5). GRANT/REVOKE ejecutables (review-then-execute) se deferirán a una
/// fase posterior sobre el mismo modelo.
/// </summary>
public partial class TablePermissionsView : UserControl
{
    public TablePermissionsView()
    {
        InitializeComponent();
    }
}
