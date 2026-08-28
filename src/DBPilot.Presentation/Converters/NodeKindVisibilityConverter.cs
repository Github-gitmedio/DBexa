using System.Globalization;
using System.Linq;
using System.Windows;
using System.Windows.Data;
using DBPilot.Presentation.ViewModels;

namespace DBPilot.Presentation.Converters;

/// <summary>
/// Shows a MenuItem/Separator only for the NodeKind(s) named in ConverterParameter (a "|"-delimited
/// list, e.g. "Database|Schema") - lets one shared ContextMenu hold every node kind's items while
/// only the right-clicked row's own group renders, without splitting into several ContextMenu
/// instances (which would break the existing Click-handler-via-DataContext pattern - see the
/// Object Explorer Phase 2 plan for why).
/// </summary>
public sealed class NodeKindVisibilityConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not NodeKind kind || parameter is not string allowed)
            return Visibility.Collapsed;

        return allowed.Split('|').Contains(kind.ToString())
            ? Visibility.Visible
            : Visibility.Collapsed;
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
