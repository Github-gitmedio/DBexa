using System.Globalization;
using System.Windows.Data;
using DBPilot.Presentation.Helpers;

namespace DBPilot.Presentation.Converters;

public sealed class PostgresCellPreviewTextConverter : IValueConverter
{
    public static readonly PostgresCellPreviewTextConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var options = parameter as PostgresCellPreviewOptions;
        return PostgresCellPreview.Create(value, options?.PostgreSqlType, options?.Kind).Text;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}

public sealed class PostgresCellPreviewDetailsConverter : IValueConverter
{
    public static readonly PostgresCellPreviewDetailsConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        var options = parameter as PostgresCellPreviewOptions;
        return PostgresCellPreview.Create(value, options?.PostgreSqlType, options?.Kind).Details;
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
