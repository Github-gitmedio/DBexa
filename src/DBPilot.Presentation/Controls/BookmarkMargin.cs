using System;
using System.Collections.Generic;
using System.Linq;
using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Controls;

public class BookmarkMargin : AbstractMargin
{
    private double _gutterWidth = 14;
    private double _contentTopPadding;
    private readonly HashSet<int> _lines = new();

    /// <summary>Ancho compacto del canal de marcadores, configurable globalmente.</summary>
    public double GutterWidth
    {
        get => _gutterWidth;
        set
        {
            var normalized = Math.Clamp(value, 8, 24);
            if (Math.Abs(_gutterWidth - normalized) < 0.01) return;
            _gutterWidth = normalized;
            InvalidateMeasure();
            InvalidateVisual();
        }
    }

    /// <summary>Desplaza el marcador de la línea sin separar el canal del borde superior.</summary>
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

    public void Toggle(int lineNumber)
    {
        if (lineNumber < 1) return;
        if (!_lines.Add(lineNumber)) _lines.Remove(lineNumber);
        InvalidateVisual();
    }

    public bool MoveToBookmark(TextArea? area, bool forward)
    {
        if (area is null || _lines.Count == 0) return false;

        var current = area.Caret.Line;
        int target;
        if (forward)
        {
            var above = _lines.Where(line => line > current).ToList();
            target = above.Count > 0 ? above.Min() : _lines.Min();
        }
        else
        {
            var below = _lines.Where(line => line < current).ToList();
            target = below.Count > 0 ? below.Max() : _lines.Max();
        }

        area.Caret.Line = target;
        area.Caret.BringCaretToView();
        return true;
    }

    protected override Size MeasureOverride(Size availableSize) => new(GutterWidth, 0);

    protected override void OnTextViewChanged(TextView oldTextView, TextView newTextView)
    {
        if (oldTextView is not null)
            oldTextView.VisualLinesChanged -= OnVisualLinesChanged;
        if (newTextView is not null)
            newTextView.VisualLinesChanged += OnVisualLinesChanged;
        base.OnTextViewChanged(oldTextView, newTextView);
    }

    private void OnVisualLinesChanged(object? sender, EventArgs e) => InvalidateVisual();

    protected override void OnRender(DrawingContext drawingContext)
    {
        var textView = TextView;
        drawingContext.DrawRectangle(Brushes.Transparent, null,
            new Rect(0, 0, RenderSize.Width, RenderSize.Height));

        if (textView is null) return;

        var brush = TryFindResource("EditorSelectionBrush") as Brush ?? Brushes.Gold;
        foreach (var line in _lines.OrderBy(l => l))
        {
            var visualLine = textView.GetVisualLine(line);
            if (visualLine is null) continue;

            var centerY = visualLine.VisualTop - textView.ScrollOffset.Y + visualLine.Height / 2 + ContentTopPadding;
            var radius = Math.Min(4, Math.Max(2, GutterWidth / 4));
            drawingContext.DrawEllipse(brush, null, new Point(GutterWidth / 2, centerY), radius, radius);
        }
    }

    protected override void OnMouseDown(MouseButtonEventArgs e)
    {
        var textView = TextView;
        if (textView is not null)
        {
            var point = e.GetPosition(this);
            var visualLine = textView.GetVisualLineFromVisualTop(point.Y + textView.ScrollOffset.Y);
            var lineNumber = visualLine?.FirstDocumentLine.LineNumber ?? 0;
            if (lineNumber > 0)
                Toggle(lineNumber);
        }

        e.Handled = true;
    }
}
