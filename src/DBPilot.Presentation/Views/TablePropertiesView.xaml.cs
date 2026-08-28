using System.Windows.Controls;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Pestaña "Properties" del editor de tabla unificado: panel de solo lectura con la
/// información general de la tabla (nombre, esquema, filas estimadas, nº de columnas,
/// restricciones e índices). Sin lógica de edición en esta fase.
/// </summary>
public partial class TablePropertiesView : UserControl
{
    public TablePropertiesView()
    {
        InitializeComponent();
    }
}
