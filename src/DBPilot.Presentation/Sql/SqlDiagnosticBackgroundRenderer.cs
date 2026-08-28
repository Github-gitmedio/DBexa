using System.Windows;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Diagnostics;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Sql;

/// <summary>
/// Añade una marca de fondo tenue al rango exacto del diagnóstico. Complementa el subrayado
/// ondulado nativo sin ocultar texto, selección ni resaltado sintáctico y funciona en ambos temas.
/// </summary>
public sealed class SqlDiagnosticBackgroundRenderer : IBackgroundRenderer, ITextViewConnect
{
    private readonly IDiagnosticSource _source;
    private TextView? _textView;

    public SqlDiagnosticBackgroundRenderer(IDiagnosticSource source) =>
        _source = source ?? throw new ArgumentNullException(nameof(source));

    public KnownLayer Layer => KnownLayer.Background;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.Options.ShowDiagnostics || !textView.VisualLinesValid || textView.VisualLines.Count == 0)
            return;

        var start = textView.VisualLines.First().FirstDocumentLine.Offset;
        var end = textView.VisualLines.Last().LastDocumentLine.EndOffset;
        foreach (var diagnostic in _source.GetDiagnostics())
        {
            if (diagnostic.EndOffset <= start || diagnostic.StartOffset >= end || diagnostic.Length <= 0)
                continue;

            var brush = BackgroundBrush(diagnostic.Severity);
            var segment = new TextSegment
            {
                StartOffset = diagnostic.StartOffset,
                Length = diagnostic.Length
            };
            foreach (var rect in BackgroundGeometryBuilder.GetRectsForSegment(textView, segment))
            {
                var highlight = new Rect(rect.X, rect.Y + 1, rect.Width, Math.Max(1, rect.Height - 2));
                drawingContext.DrawRoundedRectangle(brush, null, highlight, 2, 2);
            }
        }
    }

    public void AddToTextView(TextView textView)
    {
        _textView = textView;
        _source.Changed += OnDiagnosticsChanged;
    }

    public void RemoveFromTextView(TextView textView)
    {
        _source.Changed -= OnDiagnosticsChanged;
        if (ReferenceEquals(_textView, textView))
            _textView = null;
    }

    private void OnDiagnosticsChanged(object? sender, DiagnosticsChangedEventArgs e) =>
        _textView?.InvalidateLayer(Layer);

    private static Brush BackgroundBrush(DiagnosticSeverity severity)
    {
        var color = SqlDiagnosticsVisuals.SeverityColor(severity);
        color.A = severity == DiagnosticSeverity.Error ? (byte)32 : (byte)24;
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
