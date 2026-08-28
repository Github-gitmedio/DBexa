using System.Globalization;

namespace DBPilot.Presentation.Helpers;

/// <summary>Medidas compartidas para la cabecera numérica de las grillas virtualizadas.</summary>
public static class RowNumberLayout
{
    private const double DigitWidth = 7.25;
    private const double HorizontalChrome = 10;

    /// <summary>
    /// Reserva solamente el ancho de los dígitos visibles y un relleno mínimo. El resultado no
    /// usa abreviaciones y evita el espacio sobrante que generaba la antigua fórmula fija.
    /// </summary>
    public static double CompactWidth(long largestRowNumber)
    {
        var digits = Math.Max(1, Math.Max(1, largestRowNumber)
            .ToString(CultureInfo.InvariantCulture).Length);
        return Math.Clamp(Math.Ceiling(HorizontalChrome + digits * DigitWidth), 34, 96);
    }
}
