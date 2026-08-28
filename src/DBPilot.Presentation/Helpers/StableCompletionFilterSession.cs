using ICSharpCode.AvalonEdit.CodeCompletion;
using ICSharpCode.AvalonEdit.Editing;
using System.ComponentModel;
using System.Windows.Data;

namespace DBPilot.Presentation.Helpers;

/// <summary>
/// Filtrado estable para la lista de AvalonEdit. El filtrado nativo reemplaza ItemsSource en cada
/// movimiento del cursor; si al mismo tiempo llegan columnas o relaciones en segundo plano, WPF
/// puede reconstruir dos veces su tabla de selección y lanzar una clave ItemInfo duplicada.
/// Esta sesión conserva un único ItemsSource y filtra su ItemCollection, que sí admite altas
/// incrementales sin perder selección, navegación con teclado ni coincidencias parciales.
/// </summary>
public sealed class StableCompletionFilterSession : IDisposable
{
    private readonly CompletionWindow _window;
    private readonly CompletionList _completionList;
    private readonly CompletionListBox _listBox;
    private readonly TextArea _textArea;
    private readonly ICollectionView _itemsView;
    private string _query = string.Empty;
    private bool _isRefreshing;
    private bool _disposed;

    public StableCompletionFilterSession(CompletionWindow window)
    {
        ArgumentNullException.ThrowIfNull(window);
        _window = window;
        _completionList = window.CompletionList;
        _listBox = _completionList.ListBox;
        _textArea = window.TextArea;

        // Evita CompletionList.SelectItemFiltering(), que sustituye ItemsSource en cada tecla.
        // SelectItemWithStart() sigue atendiendo el teclado; después corregimos selección y filtro.
        _completionList.IsFiltering = false;
        _itemsView = CollectionViewSource.GetDefaultView(_completionList.CompletionData);
        _itemsView.Filter = AcceptItem;
        // Se asigna una sola vez, antes de agregar sugerencias o establecer selección. Después,
        // tanto las pulsaciones como la carga asíncrona reutilizan esta misma vista.
        _listBox.ItemsSource = _itemsView;
        _textArea.Caret.PositionChanged += OnCaretPositionChanged;
        _window.Closed += OnWindowClosed;
    }

    public CompletionWindow Window => _window;
    public string CurrentQuery => _query;

    /// <summary>Reaplica el filtro tras escribir o incorporar metadatos asíncronos.</summary>
    public void Refresh()
    {
        if (_disposed || _isRefreshing)
            return;

        _isRefreshing = true;
        try
        {
            _query = ReadCurrentQuery();
            _itemsView.Refresh();

            var best = _listBox.Items
                .OfType<ICompletionData>()
                .OrderByDescending(item => MatchScore(item.Text, _query))
                .ThenByDescending(item => item.Priority)
                .ThenBy(item => item.Text, StringComparer.OrdinalIgnoreCase)
                .FirstOrDefault();

            if (best is null)
            {
                _listBox.SelectedIndex = -1;
                return;
            }

            _completionList.SelectedItem = best;
            _completionList.ScrollIntoView(best);
        }
        finally
        {
            _isRefreshing = false;
        }
    }

    private void OnCaretPositionChanged(object? sender, EventArgs e) => Refresh();

    private bool AcceptItem(object item)
    {
        if (item is not ICompletionData completion)
            return false;
        return string.IsNullOrEmpty(_query) || MatchScore(completion.Text, _query) > 0;
    }

    private string ReadCurrentQuery()
    {
        var document = _textArea.Document;
        if (document is null)
            return string.Empty;

        var start = Math.Clamp(_window.StartOffset, 0, document.TextLength);
        var caret = Math.Clamp(_textArea.Caret.Offset, 0, document.TextLength);
        return caret < start ? string.Empty : document.GetText(start, caret - start);
    }

    /// <summary>
    /// Coincidencia profesional ligera: prefijo exacto primero y subsecuencia después
    /// (por ejemplo, "jsb" encuentra "jsonb_set").
    /// </summary>
    private static int MatchScore(string candidate, string query)
    {
        if (string.IsNullOrEmpty(query))
            return 1;
        if (candidate.Equals(query, StringComparison.OrdinalIgnoreCase))
            return 1000 + query.Length;
        if (candidate.StartsWith(query, StringComparison.OrdinalIgnoreCase))
            return 800 + query.Length;
        if (candidate.Contains(query, StringComparison.OrdinalIgnoreCase))
            return 500 + query.Length;

        var queryIndex = 0;
        var consecutive = 0;
        var score = 0;
        for (var candidateIndex = 0;
             candidateIndex < candidate.Length && queryIndex < query.Length;
             candidateIndex++)
        {
            if (char.ToUpperInvariant(candidate[candidateIndex]) != char.ToUpperInvariant(query[queryIndex]))
            {
                consecutive = 0;
                continue;
            }

            consecutive += 2;
            score += consecutive;
            queryIndex++;
        }

        return queryIndex == query.Length ? score : 0;
    }

    private void OnWindowClosed(object? sender, EventArgs e) => Dispose();

    public void Dispose()
    {
        if (_disposed)
            return;
        _disposed = true;
        _textArea.Caret.PositionChanged -= OnCaretPositionChanged;
        _window.Closed -= OnWindowClosed;
    }
}
