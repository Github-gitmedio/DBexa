using System.Globalization;
using System.Windows.Data;
using DBPilot.Presentation.Filtering;

namespace DBPilot.Presentation.Converters;

public sealed class FilterOperatorDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is FilterOperator op ? OperatorCatalog.DisplayText(op) : string.Empty;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
