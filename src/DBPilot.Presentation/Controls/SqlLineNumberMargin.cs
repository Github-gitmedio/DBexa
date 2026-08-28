using System;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Margen de números de línea con:
///  - relleno derecho configurable entre el dígito y el separador (para que el
///    número no quede pegado a la línea ni al código).
///  - separador vertical continuo de 1 px en el borde derecho del margen
///    (no punteado).
/// Hereda de <see cref="LineNumberMargin"/> para conservar la interacción nativa
/// de selección de línea al hacer clic en el margen.
/// </summary>
public sealed class SqlLineNumberMargin : LineNumberMargin
{
    private const double SeparatorWidth = 1;
    private double _rightPadding = 4;
    private double _contentTopPadding;

    public double RightPadding
    {
        get => _rightPadding;
        set
        {
            var normalized = Math.Clamp(value, 1, 12);
            if (Math.Abs(_rightPadding - normalized) < 0.01) return;
            _rightPadding = normalized;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    /// <summary>
    /// Desplaza únicamente los dígitos para alinearlos con el texto. El canal y su
    /// separador permanecen anclados al borde superior del editor.
    /// </summary>
    public double ContentTopPadding
    {
        get => _contentTopPadding;
        set
        {
            var normalized = Math.Clamp(value, 0, 24);
            if (Math.Abs(_contentTopPadding - normalized) < 0.01) return;
            _contentTopPadding = normalized;
            InvalidateVisual();
        }
    }

    static SqlLineNumberMargin()
    {
        // Mantiene la apariencia/estilo del margen base.
        DefaultStyleKeyProperty.OverrideMetadata(typeof(SqlLineNumberMargin),
            new FrameworkPropertyMetadata(typeof(LineNumberMargin)));
    }

    protected override Size MeasureOverride(Size availableSize)
    {
        // base.MeasureOverride inicializa typeface/emSize y devuelve el ancho del
        // número de línea más largo. Sumamos el relleno derecho + el separador.
        var baseSize = base.MeasureOverride(availableSize);
        return new Size(baseSize.Width + RightPadding + SeparatorWidth, 0);
    }

    protected override void OnRender(DrawingContext drawingContext)
    {
        var textView = TextView;
        var renderSize = RenderSize;
        if (textView is null || !textView.VisualLinesValid)
            return;

        // ── Separador vertical continuo (4 px) en el borde derecho del margen ──
        var separator = (TryFindResource("MaterialDesignDivider") as Brush)
                        ?? new SolidColorBrush(Color.FromRgb(0x33, 0x33, 0x33));
        var pen = new Pen(separator, SeparatorWidth);
        if (pen.CanFreeze) pen.Freeze();
        var sepX = renderSize.Width - SeparatorWidth / 2.0;
        drawingContext.DrawLine(pen, new Point(sepX, 0), new Point(sepX, renderSize.Height));

        // ── Números de línea: alineados a la derecha dejando RightPadding antes
        //    del separador, de modo que no queden pegados a la línea vertical.
        var foreground = (Brush)GetValue(Control.ForegroundProperty);
        var numbersRight = renderSize.Width - SeparatorWidth - RightPadding;
        var pixelsPerDip = (PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11) ?? 1.0;

        foreach (var line in textView.VisualLines)
        {
            var lineNumber = line.FirstDocumentLine.LineNumber;
            var text = new FormattedText(
                lineNumber.ToString(CultureInfo.CurrentCulture),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                emSize,
                foreground,
                pixelsPerDip);

            // Centrado vertical sobre la CAJA DEL GLIFO (sin el hueco extra que
            // añade LineSpacing, que va debajo de cada línea). Usar line.Height
            // desplazaría el número hacia abajo respecto del texto/cursor. Equivale
            // al TextHeight interno del fork: la suma de las alturas de las TextLines.
            var textTop = line.VisualTop - textView.VerticalOffset;
            var glyphHeight = 0.0;
            foreach (var tl in line.TextLines)
                glyphHeight += tl.Height;
            var centerY = textTop + glyphHeight / 2;
            var y = centerY - text.Height / 2 + ContentTopPadding;
            drawingContext.DrawText(text, new Point(numbersRight - text.Width, y));
        }
    }
}
