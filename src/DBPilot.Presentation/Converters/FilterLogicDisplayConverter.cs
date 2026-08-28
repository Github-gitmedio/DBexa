using System.Globalization;
using System.Windows.Data;
using DBPilot.Presentation.Filtering;

namespace DBPilot.Presentation.Converters;

public sealed class FilterLogicDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is FilterLogic logic ? logic.ToString().ToUpperInvariant() : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
