using System.Windows;
using System.Windows.Input;
using System.Windows.Media;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Rendering;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Cursores secundarios ligeros para AvalonEdit. Ctrl+Alt+arriba/abajo o
/// Ctrl+Alt+clic agrega un cursor; Escape vuelve al cursor principal.
/// </summary>
public sealed class SqlMultiCaretController : IBackgroundRenderer
{
    private readonly TextEditor _editor;
    private readonly List<TextAnchor> _anchors = [];
    private readonly Pen _pen;

    public SqlMultiCaretController(TextEditor editor)
    {
        _editor = editor;
        _pen = new Pen(new SolidColorBrush(Color.FromRgb(0x4C, 0x8D, 0xFF)), 1.4);
        _pen.Freeze();
    }

    public KnownLayer Layer => KnownLayer.Caret;
    public int Count => ActiveAnchors().Count + 1;

    public bool AddAdjacent(bool below)
    {
        var location = _editor.Document.GetLocation(_editor.CaretOffset);
        var line = location.Line + (below ? 1 : -1);
        if (line < 1 || line > _editor.Document.LineCount) return false;
        var targetLine = _editor.Document.GetLineByNumber(line);
        var column = Math.Min(location.Column - 1, targetLine.Length);
        return AddAt(targetLine.Offset + column);
    }

    public bool AddAt(int offset)
    {
        offset = Math.Clamp(offset, 0, _editor.Document.TextLength);
        if (offset == _editor.CaretOffset || ActiveAnchors().Any(anchor => anchor.Offset == offset)) return false;
        var anchor = _editor.Document.CreateAnchor(offset);
        anchor.MovementType = AnchorMovementType.AfterInsertion;
        anchor.SurviveDeletion = true;
        _anchors.Add(anchor);
        Redraw();
        return true;
    }

    public void Clear()
    {
        _anchors.Clear();
        Redraw();
    }

    public bool Insert(string text)
    {
        if (ActiveAnchors().Count == 0) return false;
        ApplyAtCarets((document, offset) => document.Insert(offset, text));
        return true;
    }

    public bool Delete(bool backwards)
    {
        if (ActiveAnchors().Count == 0) return false;
        ApplyAtCarets((document, offset) =>
        {
            if (backwards && offset > 0) document.Remove(offset - 1, 1);
            else if (!backwards && offset < document.TextLength) document.Remove(offset, 1);
        });
        return true;
    }

    private void ApplyAtCarets(Action<TextDocument, int> action)
    {
        var primary = _editor.Document.CreateAnchor(_editor.CaretOffset);
        primary.MovementType = AnchorMovementType.AfterInsertion;
        primary.SurviveDeletion = true;
        var offsets = ActiveAnchors().Select(anchor => anchor.Offset).Append(primary.Offset)
            .Distinct().OrderByDescending(offset => offset).ToList();
        _editor.Document.BeginUpdate();
        try { foreach (var offset in offsets) action(_editor.Document, offset); }
        finally { _editor.Document.EndUpdate(); }
        _editor.CaretOffset = Math.Clamp(primary.Offset, 0, _editor.Document.TextLength);
        Redraw();
    }

    public void Draw(TextView textView, DrawingContext drawingContext)
    {
        if (!textView.VisualLinesValid) return;
        foreach (var anchor in ActiveAnchors())
        {
            var location = _editor.Document.GetLocation(anchor.Offset);
            var point = textView.GetVisualPosition(new TextViewPosition(location), VisualYPosition.TextTop);
            if (double.IsInfinity(point.X) || double.IsNaN(point.X)) continue;
            drawingContext.DrawLine(_pen, point, new Point(point.X, point.Y + textView.DefaultLineHeight));
        }
    }

    private List<TextAnchor> ActiveAnchors()
    {
        _anchors.RemoveAll(anchor => anchor.IsDeleted);
        return _anchors;
    }

    private void Redraw() => _editor.TextArea.TextView.InvalidateLayer(Layer);
}
