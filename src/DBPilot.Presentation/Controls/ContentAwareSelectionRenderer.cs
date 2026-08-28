using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Dibuja la selección multilínea ajustada al contenido visible de cada línea.
/// La selección real de AvalonEdit no se modifica: copiar, cortar, arrastrar y
/// reemplazar continúan usando exactamente el rango elegido por el usuario.
/// </summary>
public sealed class ContentAwareSelectionRenderer : IBackgroundRenderer, IDisposable
{
    private readonly TextEditor _editor;
    private readonly TextArea _textArea;

    public ContentAwareSelectionRenderer(TextEditor editor)
    {
        _editor = editor;
        _textArea = editor.TextArea;
        _textArea.SelectionChanged += OnSelectionChanged;
    }

    public KnownLayer Layer => KnownLayer.Selection;

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid || _textArea.Selection.IsEmpty)
            return;

        var builder = new BackgroundGeometryBuilder
        {
            AlignToWholePixels = true,
            CornerRadius = 3,
            ExtendToFullWidthAtLineEnd = false
        };

        var hasVisibleSegment = false;
        if (_textArea.Selection is RectangleSelection)
        {
            // La selección rectangular representa columnas visuales explícitas y no
            // debe recortarse, incluso cuando contiene espacios intencionales.
            foreach (var segment in _textArea.Selection.Segments)
            {
                builder.AddSegment(textView, segment);
                hasVisibleSegment = true;
            }
        }
        else
        {
            foreach (var segment in _textArea.Selection.Segments)
                hasVisibleSegment |= AddContentSegments(builder, textView, segment);
        }

        // Una selección formada sólo por espacios también debe seguir siendo visible.
        if (!hasVisibleSegment)
        {
            foreach (var segment in _textArea.Selection.Segments)
                builder.AddSegment(textView, segment);
        }

        var geometry = builder.CreateGeometry();
        if (geometry is not null)
            drawingContext.DrawGeometry(ResolveSelectionBrush(), null, geometry);
    }

    private bool AddContentSegments(
        BackgroundGeometryBuilder builder,
        TextView textView,
        SelectionSegment selection)
    {
        var document = _editor.Document;
        var startOffset = Math.Clamp(selection.StartOffset, 0, document.TextLength);
        var endOffset = Math.Clamp(selection.EndOffset, startOffset, document.TextLength);
        if (startOffset == endOffset)
            return false;

        var firstLine = document.GetLineByOffset(startOffset);
        var lastLookupOffset = Math.Max(startOffset, endOffset - 1);
        var lastLine = document.GetLineByOffset(lastLookupOffset);
        var added = false;

        for (var line = firstLine; line is not null && line.LineNumber <= lastLine.LineNumber; line = line.NextLine)
        {
            var visibleStart = Math.Max(startOffset, line.Offset);
            var visibleEnd = Math.Min(endOffset, line.EndOffset);

            // En las líneas atravesadas completamente por una selección se excluyen
            // la sangría y los espacios finales. Así el bloque sigue el contorno del
            // SQL, en vez de producir franjas que ocupan espacios que no se ven.
            if (startOffset <= line.Offset)
            {
                while (visibleStart < visibleEnd && IsHorizontalWhitespace(document.GetCharAt(visibleStart)))
                    visibleStart++;
            }

            if (endOffset >= line.EndOffset)
            {
                while (visibleEnd > visibleStart && IsHorizontalWhitespace(document.GetCharAt(visibleEnd - 1)))
                    visibleEnd--;
            }

            if (visibleEnd <= visibleStart)
                continue;

            builder.AddSegment(textView, new SelectionSegment(visibleStart, visibleEnd));
            added = true;
        }

        return added;
    }

    private void OnSelectionChanged(object? sender, EventArgs e) =>
        _textArea.TextView.InvalidateLayer(Layer);

    private Brush ResolveSelectionBrush()
    {
        if (_editor.TryFindResource("EditorSelectionBrush") is Brush brush)
            return brush;

        var fallback = new SolidColorBrush(Color.FromRgb(0x26, 0x4F, 0x78));
        fallback.Freeze();
        return fallback;
    }

    private static bool IsHorizontalWhitespace(char value) => value is ' ' or '\t';

    /// <summary>
    /// Libera la suscripción cuando un editor creado por una versión anterior deja
    /// de usar este renderer. Los editores nuevos utilizan la selección nativa de
    /// AvalonEdit, que es más precisa y no necesita esta reconstrucción visual.
    /// </summary>
    public void Dispose() => _textArea.SelectionChanged -= OnSelectionChanged;
}
