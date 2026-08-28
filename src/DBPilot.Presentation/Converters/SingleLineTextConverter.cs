using System.Globalization;
using System.Text;
using System.Windows.Data;

namespace DBPilot.Presentation.Converters;

/// <summary>
/// Creates a compact, single-line preview without changing the underlying value.
/// Intended for grids that display SQL statements or multiline error messages.
/// </summary>
public sealed class SingleLineTextConverter : IValueConverter
{
    public static readonly SingleLineTextConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        CollapseWhitespace(value?.ToString());

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    public static string CollapseWhitespace(string? value)
    {
        if (string.IsNullOrWhiteSpace(value))
            return string.Empty;

        var result = new StringBuilder(value.Length);
        var pendingSpace = false;

        foreach (var character in value)
        {
            if (char.IsWhiteSpace(character))
            {
                pendingSpace = result.Length > 0;
                continue;
            }

            if (pendingSpace)
                result.Append(' ');

            result.Append(character);
            pendingSpace = false;
        }

        return result.ToString();
    }
}
