using System.Globalization;
using System.Windows.Data;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Converters;

/// <summary>Asigna un icono reconocible al tipo de objeto mostrado en el mapa de dependencias.</summary>
public sealed class DependencyKindToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var kind = (value as string ?? string.Empty).Trim().ToLowerInvariant();
        if (kind.Contains("esquema", StringComparison.Ordinal)) return PackIconKind.ViewGridOutline;
        if (kind.Contains("columna", StringComparison.Ordinal)) return PackIconKind.TableColumn;
        if (kind.Contains("vista materializada", StringComparison.Ordinal)) return PackIconKind.TableRefresh;
        if (kind.Contains("vista", StringComparison.Ordinal)) return PackIconKind.TableEye;
        if (kind.Contains("secuencia", StringComparison.Ordinal)) return PackIconKind.OrderNumericAscending;
        if (kind.Contains("foranea", StringComparison.Ordinal) || kind.Contains("foránea", StringComparison.Ordinal))
            return PackIconKind.LinkVariant;
        if (kind.Contains("particion", StringComparison.Ordinal)) return PackIconKind.TableMultiple;
        if (kind.Contains("tabla", StringComparison.Ordinal)) return PackIconKind.Table;
        if (kind.Contains("indice", StringComparison.Ordinal) || kind.Contains("índice", StringComparison.Ordinal))
            return PackIconKind.FormatListNumbered;
        if (kind.Contains("funcion", StringComparison.Ordinal) || kind.Contains("función", StringComparison.Ordinal))
            return PackIconKind.FunctionVariant;
        if (kind.Contains("trigger", StringComparison.Ordinal)) return PackIconKind.FlashOutline;
        return PackIconKind.CubeOutline;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
