using System.Windows.Controls;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Pestaña "Triggers" del editor de tabla unificado: lista los triggers de la tabla
/// y muestra el DDL del seleccionado. Solo lectura en esta fase (Mejora.txt §4).
/// </summary>
public partial class TableTriggersView : UserControl
{
    public TableTriggersView()
    {
        InitializeComponent();
    }
}
