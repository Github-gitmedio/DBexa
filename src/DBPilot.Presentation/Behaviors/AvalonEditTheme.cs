using System.Windows;
using System.Windows.Media;
using DBPilot.Presentation.Controls;
using DBPilot.Presentation.Highlighting;
using DBPilot.Presentation.Services;
using ICSharpCode.AvalonEdit;
using ICSharpCode.AvalonEdit.Editing;
using ICSharpCode.AvalonEdit.Folding;

namespace DBPilot.Presentation.Behaviors;

public static class AvalonEditTheme
{
    private static readonly List<WeakReference<TextEditor>> Editors = [];
    private static EditorSettingsService? _settingsService;

    public static readonly DependencyProperty ApplyProperty = DependencyProperty.RegisterAttached(
        "Apply", typeof(bool), typeof(AvalonEditTheme),
        new PropertyMetadata(false, OnApplyChanged));

    public static bool GetApply(DependencyObject o) => (bool)o.GetValue(ApplyProperty);
    public static void SetApply(DependencyObject o, bool value) => o.SetValue(ApplyProperty, value);

    public static readonly DependencyProperty LanguageProperty = DependencyProperty.RegisterAttached(
        "Language", typeof(string), typeof(AvalonEditTheme),
        new PropertyMetadata("Sql", OnLanguageChanged));

    public static string GetLanguage(DependencyObject o) => (string)o.GetValue(LanguageProperty);
    public static void SetLanguage(DependencyObject o, string value) => o.SetValue(LanguageProperty, value);

    /// <summary>Conecta el servicio global antes de crear la ventana principal.</summary>
    public static void Initialize(EditorSettingsService settingsService)
    {
        if (_settingsService is not null)
            _settingsService.SettingsChanged -= OnSettingsChanged;
        _settingsService = settingsService;
        _settingsService.SettingsChanged += OnSettingsChanged;
        ApplyToTrackedEditors(settingsService.Current);
    }

    /// <summary>Reaplica inmediatamente la configuración al terminar de preparar un editor.</summary>
    public static void ApplyCurrent(TextEditor editor) =>
        ApplyPreferences(editor, _settingsService?.Current ?? new EditorPreferences());

    private static void OnApplyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextEditor editor || (bool)e.NewValue is false) return;

        ApplySyntaxHighlighting(editor);
        Track(editor);
        editor.Loaded -= OnLoaded;
        editor.Loaded += OnLoaded;
        if (editor.IsLoaded) Configure(editor);
    }

    private static void OnLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is TextEditor editor)
            Configure(editor);
    }

    private static void Configure(TextEditor editor)
    {
        var area = editor.TextArea;
        if (area is null) return;

        ApplySyntaxHighlighting(editor);
        // AvalonEdit 6.3 ya calcula correctamente la geometría de una selección por
        // carácter. El renderer personalizado anterior recortaba y reconstruía sus
        // segmentos, lo que podía producir bandas de línea completas o cortes al
        // seleccionar SQL multilínea. Se retira para delegar en la capa nativa.
        foreach (var renderer in area.TextView.BackgroundRenderers
                     .OfType<ContentAwareSelectionRenderer>()
                     .ToList())
        {
            area.TextView.BackgroundRenderers.Remove(renderer);
            renderer.Dispose();
        }

        // La selección nativa conserva exactamente los offsets elegidos. El brush
        // queda enlazado dinámicamente al tema claro/oscuro actual y no altera los
        // colores de sintaxis del texto seleccionado.
        area.SetResourceReference(TextArea.SelectionBrushProperty, "EditorSelectionBrush");
        area.SelectionBorder = null;
        area.SelectionForeground = null;
        area.SelectionCornerRadius = 0;
        editor.Options.EnableVirtualSpace = false;
        ApplyCurrent(editor);
    }

    private static void OnLanguageChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is TextEditor editor && GetApply(editor))
            ApplySyntaxHighlighting(editor);
    }

    private static void ApplySyntaxHighlighting(TextEditor editor) =>
        editor.SyntaxHighlighting = GetLanguage(editor) switch
        {
            var language when string.Equals(language, "Json", StringComparison.OrdinalIgnoreCase) =>
                VsCodeJsonHighlighting.Definition,
            var language when string.Equals(language, "PlainText", StringComparison.OrdinalIgnoreCase) => null,
            _ => VsCodeSqlHighlighting.Definition
        };

    private static void Track(TextEditor editor)
    {
        Editors.RemoveAll(reference => !reference.TryGetTarget(out _));
        if (!Editors.Any(reference => reference.TryGetTarget(out var target) && ReferenceEquals(target, editor)))
            Editors.Add(new WeakReference<TextEditor>(editor));
    }

    private static void OnSettingsChanged(object? sender, EditorPreferences preferences) =>
        ApplyToTrackedEditors(preferences);

    private static void ApplyToTrackedEditors(EditorPreferences preferences)
    {
        Editors.RemoveAll(reference => !reference.TryGetTarget(out _));
        foreach (var reference in Editors)
        {
            if (!reference.TryGetTarget(out var editor))
                continue;

            if (editor.Dispatcher.CheckAccess())
                ApplyPreferences(editor, preferences);
            else
                _ = editor.Dispatcher.BeginInvoke(() => ApplyPreferences(editor, preferences));
        }
    }

    private static void ApplyPreferences(TextEditor editor, EditorPreferences preferences)
    {
        var settings = EditorSettingsService.Normalize(preferences);
        try
        {
            editor.FontFamily = new FontFamily(settings.FontFamily);
        }
        catch (ArgumentException)
        {
            editor.FontFamily = new FontFamily("JetBrains Mono, Cascadia Mono, Consolas");
        }

        editor.FontSize = settings.FontSize;
        editor.ShowLineNumbers = settings.ShowLineNumbers;
        editor.WordWrap = settings.WordWrap;
        editor.Padding = new Thickness(0);
        editor.Options.IndentationSize = settings.TabSize;
        editor.Options.ConvertTabsToSpaces = settings.ConvertTabsToSpaces;
        editor.Options.HighlightCurrentLine = settings.HighlightCurrentLine;
        editor.Options.LineSpacing = settings.LineSpacing;
        editor.Options.IndentGuides = settings.ShowIndentationGuides;
        editor.Options.ShowSpaces = settings.ShowWhitespace;
        editor.Options.ShowTabs = settings.ShowWhitespace;
        editor.Options.ShowEndOfLine = settings.ShowEndOfLine;
        editor.Options.AllowScrollBelowDocument = settings.AllowScrollBelowDocument;

        var textArea = editor.TextArea;
        var textView = textArea?.TextView;
        if (textArea is null || textView is null)
            return;

        // Todos los editores usan el mismo margen compacto. Es necesario para poder
        // desplazar solamente los dígitos, sin mover el divisor vertical completo.
        var nativeLineNumber = textArea.LeftMargins
            .OfType<LineNumberMargin>()
            .FirstOrDefault(margin => margin is not SqlLineNumberMargin);
        if (nativeLineNumber is not null)
        {
            var index = textArea.LeftMargins.IndexOf(nativeLineNumber);
            textArea.LeftMargins[index] = new SqlLineNumberMargin();
        }

        textView.Margin = new Thickness(
            settings.CodeLeftPadding,
            settings.VerticalPadding,
            settings.RightPadding,
            settings.BottomPadding);

        foreach (var bookmarkMargin in textArea.LeftMargins.OfType<BookmarkMargin>())
        {
            bookmarkMargin.GutterWidth = settings.BookmarkGutterWidth;
            bookmarkMargin.ContentTopPadding = settings.VerticalPadding;
        }
        foreach (var lineNumberMargin in textArea.LeftMargins.OfType<SqlLineNumberMargin>())
        {
            lineNumberMargin.RightPadding = settings.LineNumberRightPadding;
            lineNumberMargin.ContentTopPadding = settings.VerticalPadding;
        }

        // Limpiar el desplazamiento aplicado por versiones anteriores. La barra de
        // numeración debe comenzar siempre en el borde superior.
        foreach (var margin in textArea.LeftMargins.OfType<FrameworkElement>())
            margin.Margin = new Thickness(0);

        // El canal de plegado no tiene divisor vertical; sus iconos sí deben acompañar
        // las líneas del texto cuando existe relleno superior.
        foreach (var foldingMargin in textArea.LeftMargins.OfType<FoldingMargin>())
            foldingMargin.Margin = new Thickness(0, settings.VerticalPadding, 0, settings.BottomPadding);

        textArea.InvalidateMeasure();
        textView.InvalidateMeasure();
        textView.Redraw();
    }

    private static Brush Resolve(FrameworkElement fe, string key, string fallbackHex)
    {
        if (fe.TryFindResource(key) is Brush b) return b;
        var color = (Color)ColorConverter.ConvertFromString(fallbackHex);
        var brush = new SolidColorBrush(color);
        brush.Freeze();
        return brush;
    }
}
