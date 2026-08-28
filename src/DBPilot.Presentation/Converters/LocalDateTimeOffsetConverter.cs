using System.Globalization;
using System.Windows.Data;

namespace DBPilot.Presentation.Converters;

/// <summary>Presenta marcas de tiempo persistidas en UTC en la hora local del usuario.</summary>
public sealed class LocalDateTimeOffsetConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is not DateTimeOffset timestamp)
            return string.Empty;

        var format = parameter as string;
        return timestamp.ToLocalTime().ToString(
            string.IsNullOrWhiteSpace(format) ? "dd/MM/yyyy HH:mm" : format,
            culture);
    }

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
