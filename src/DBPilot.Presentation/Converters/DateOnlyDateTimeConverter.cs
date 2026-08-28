using System.Globalization;
using System.Windows.Data;

namespace DBPilot.Presentation.Converters;

/// <summary>
/// <c>DatePicker.SelectedDate</c> es <c>DateTime?</c>, pero Npgsql 10 materializa las columnas
/// <c>DATE</c> de PostgreSQL como <see cref="DateOnly"/>. Este converter une ambos extremos del
/// binding bidireccional para que la edición de fechas funcione.
/// </summary>
public sealed class DateOnlyDateTimeConverter : IValueConverter
{
    public static readonly DateOnlyDateTimeConverter Instance = new();

    public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value switch
        {
            DateOnly d => d.ToDateTime(TimeOnly.MinValue),
            DateTime dt => dt.Date,
            _ => null
        };

    public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is DateTime dt ? DateOnly.FromDateTime(dt) : null;
}
