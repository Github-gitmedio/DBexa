using System.Collections;
using System.Globalization;
using System.Text.Json;
using System.Windows.Data;

namespace DBPilot.Presentation.Converters;

/// <summary>
/// Convierte cualquier valor .NET devuelto por Npgsql en un texto legible y culture-aware para
/// mostrarlo en la grilla. Resuelve los tipos cuyo <c>ToString()</c> rinde "System.XXX" feo
/// (byte[], arrays, BitArray, JsonDocument, etc.) y aplica la cultura regional a números, fechas
/// y horas. Es el único converter de presentación de las celdas.
/// </summary>
public sealed class PostgresValueConverter : IValueConverter
{
    public static readonly PostgresValueConverter Instance = new();

    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
    {
        if (value is null or DBNull) return string.Empty;

        // El culture que llega por binding puede ser Invariant en algunos hosts; para respetar la
        // cultura regional del usuario usamos CurrentCulture salvo que el llamador pase una explícita.
        var c = ReferenceEquals(culture, CultureInfo.InvariantCulture) ? CultureInfo.CurrentCulture : culture;
        var format = parameter as string;

        switch (value)
        {
            case string s: return s;
            case bool b: return b ? "true" : "false";
            case char ch: return ch.ToString();
            case Guid g: return g.ToString();
            case byte[] bytes: return @"\x" + System.Convert.ToHexString(bytes);
            case System.Collections.BitArray bits: return ToBitString(bits);
            case JsonDocument doc: return doc.RootElement.GetRawText();
            case JsonElement el: return el.GetRawText();

            case DateTime dt: return string.IsNullOrEmpty(format) ? dt.ToString(c) : dt.ToString(format, c);
            case DateTimeOffset dto: return string.IsNullOrEmpty(format) ? dto.ToString(c) : dto.ToString(format, c);
            case DateOnly d: return string.IsNullOrEmpty(format) ? d.ToString("d", c) : d.ToString(format, c);
            case TimeOnly t: return string.IsNullOrEmpty(format) ? t.ToString(c) : t.ToString(format, c);
            case TimeSpan ts: return FormatInterval(ts);

            case decimal dec: return dec.ToString(c);
            case double db: return db.ToString("R", c);
            case float f: return f.ToString("R", c);
            case IFormattable nf when !string.IsNullOrEmpty(format): return nf.ToString(format, c);
            case IFormattable nf2: return nf2.ToString(null, c);
        }

        // Arrays / listas (no string): formato de PostgreSQL {a,b,c}.
        if (value is IEnumerable and not string)
        {
            var sb = new System.Text.StringBuilder("{");
            var first = true;
            foreach (var item in (IEnumerable)value)
            {
                if (!first) sb.Append(',');
                first = false;
                sb.Append(FormatArrayElement(item, c));
            }
            sb.Append('}');
            return sb.ToString();
        }

        return value.ToString() ?? string.Empty;
    }

    private static string FormatArrayElement(object? element, CultureInfo culture)
    {
        if (element is null or DBNull) return string.Empty;
        if (element is string s)
        {
            // PG entrecomilla elementos con coma/comillas/llaves o vacíos.
            var needQuote = s.Length == 0 || s.IndexOfAny(new[] { ',', '"', '{', '}', ' ', '\t', '\n', '\r', '\\', '(' }) >= 0;
            return needQuote ? "\"" + s.Replace("\\", "\\\\").Replace("\"", "\\\"") + "\"" : s;
        }
        return (string)Instance.Convert(element, typeof(string), null, culture);
    }

    /// <summary>
    /// Formatea un <see cref="TimeSpan"/> (interval de PG) como texto que PostgreSQL vuelve a
    /// aceptar al reinsertarlo (p. ej. "1 days 02:03:04" o "02:03:04"), evitando el formato
    /// "d.hh:mm:ss" de .NET que PG no entiende.
    /// </summary>
    private static string FormatInterval(TimeSpan ts)
    {
        var sign = ts < TimeSpan.Zero ? "-" : string.Empty;
        var a = ts.Duration();
        var frac = a.Milliseconds != 0 ? "." + a.Milliseconds.ToString("000", CultureInfo.InvariantCulture) : string.Empty;
        return a.Days != 0
            ? $"{sign}{a.Days} days {a.Hours:00}:{a.Minutes:00}:{a.Seconds:00}{frac}"
            : $"{sign}{a.Hours:00}:{a.Minutes:00}:{a.Seconds:00}{frac}";
    }

    private static string ToBitString(System.Collections.BitArray bits)
    {
        var sb = new System.Text.StringBuilder(bits.Length);
        for (var i = 0; i < bits.Length; i++)
            sb.Append(bits.Get(i) ? '1' : '0');
        return sb.ToString();
    }

    public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
        throw new NotSupportedException();
}
