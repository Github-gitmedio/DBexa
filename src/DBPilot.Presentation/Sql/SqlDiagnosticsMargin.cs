using System;
using System.Collections.Generic;
using System.Globalization;
using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Diagnostics;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Sql;

/// <summary>
/// Margen de diagnósticos con iconos amigables: dibuja, por línea visible, un
/// <b>badge circular</b> coloreado por la severidad más alta presente en esa línea,
/// con un glifo blanco encima (✕ error, ! advertencia, i info, • sugerencia).
/// Reemplaza el margen por defecto del fork (puntos pequeños) y consume solo el
/// contrato de solo lectura <see cref="IDiagnosticSource"/>.
/// </summary>
internal sealed class SqlDiagnosticsMargin : AbstractMargin
{
    private const double MarginWidth = 18.0;
    private const double BadgeRadius = 7.5;


    private readonly IDiagnosticSource _source;

    public SqlDiagnosticsMargin(IDiagnosticSource source)
    {
        _source = source ?? throw new ArgumentNullException(nameof(source));
        _source.Changed += OnDiagnosticsChanged;
    }

    protected override Size MeasureOverride(Size availableSize) => new(MarginWidth, 0);

    protected override void OnTextViewChanged(TextView? oldTextView, TextView? newTextView)
    {
        if (oldTextView is not null)
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        base.OnTextViewChanged(oldTextView, newTextView);
        if (newTextView is not null)
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
        InvalidateVisual();
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();
    private void OnDiagnosticsChanged(object? sender, DiagnosticsChangedEventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext drawingContext)
    {
        var textView = TextView;
        if (textView is null || !textView.VisualLinesValid)
            return;
        if (!textView.Options.ShowDiagnostics)
            return;

        var diagnostics = _source.GetDiagnostics();
        if (diagnostics is null || diagnostics.Count == 0)
            return;

        var pixelsPerDip = (PresentationSource.FromVisual(this)?.CompositionTarget?.TransformToDevice.M11) ?? 1.0;
        var verticalOffset = textView.VerticalOffset;
        var centerX = MarginWidth / 2.0;
        var typeface = new Typeface(new FontFamily("Segoe UI"), FontStyles.Normal, FontWeights.Bold, FontStretches.Normal);

        foreach (var line in textView.VisualLines)
        {
            var docLine = line.FirstDocumentLine;
            if (docLine is null) continue;

            var worst = WorstSeverity(diagnostics, docLine.Offset, docLine.EndOffset);
            if (worst is null) continue;

            var centerY = (line.VisualTop - verticalOffset) + line.Height / 2.0;

            var color = SqlDiagnosticsVisuals.SeverityColor(worst.Value);
            var badgeBrush = new SolidColorBrush(color);
            badgeBrush.Freeze();

            // Círculo relleno (badge)
            drawingContext.DrawEllipse(badgeBrush, null, new Point(centerX, centerY), BadgeRadius, BadgeRadius);

            // Glifo blanco centrado
            var glyph = new FormattedText(
                SqlDiagnosticsVisuals.Glyph(worst.Value),
                CultureInfo.CurrentCulture,
                FlowDirection.LeftToRight,
                typeface,
                9,
                Brushes.White,
                pixelsPerDip);

            drawingContext.DrawText(glyph, new Point(centerX - glyph.Width / 2.0, centerY - glyph.Height / 2.0));
        }
    }

    private static DiagnosticSeverity? WorstSeverity(IReadOnlyList<Diagnostic> diagnostics, int rangeStart, int rangeEnd)
    {
        DiagnosticSeverity? worst = null;
        foreach (var d in diagnostics)
        {
            if (d.EndOffset <= rangeStart || d.StartOffset >= rangeEnd) continue;
            if (worst is null || d.Severity < worst.Value) worst = d.Severity;
        }
        return worst;
    }
}
