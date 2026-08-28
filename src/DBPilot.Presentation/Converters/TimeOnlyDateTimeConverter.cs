using System.Globalization;
using System.Windows.Data;

namespace DBPilot.Presentation.Converters;

/// <summary>
/// <c>MaterialDesign TimePicker.SelectedTime</c> es <c>DateTime?</c>, pero Npgsql 10 materializa
/// las columnas <c>TIME</c>/<c>TIMETZ</c> como <see cref="TimeOnly"/>. Acepta también
/// <see cref="TimeSpan"/> (interval/legacy) para no romper otros flujos.
/// </summary>
public sealed class TimeOnlyDateTimeConverter : IValueConverter
{
    public static readonly TimeOnlyDateTimeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            TimeOnly t => DateTime.Today.Add(t.ToTimeSpan()),
            TimeSpan ts => DateTime.Today.Add(ts),
            DateTime dt => dt,
            _ => null
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTime dt ? TimeOnly.FromDateTime(dt) : null;
}
