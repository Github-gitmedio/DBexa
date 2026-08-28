using System;
using System.Text.RegularExpressions;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Media;
using ICSharpCode.AvalonEdit.Document;
using ICSharpCode.AvalonEdit.Editing;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Helpers;

// NOTA: el modelo de datos (SqlCompletionKind / SqlCompletionData) vive ahora en
// SqlCompletionProvider.cs. Este archivo aporta únicamente la capa de
// presentación (iconos, colores e inserción) compartida por los ítems de
// autocompletado, para mantener las dependencias WPF/MaterialDesign/AvalonEdit
// separadas del análisis SQL.

/// <summary>
/// Helpers de presentación (WPF + MaterialDesign + AvalonEdit) para los ítems de
/// autocompletado: icono/color según el tipo y la lógica de inserción reutilizable.
/// </summary>
internal static class SqlCompletionVisuals
{
    // Placeholders de snippet estilo VS Code:  ${1:valor}  o  ${1}.
    // Al insertar, los reemplazamos por su valor por defecto (o vacío) ya que la
    // UI todavía no implementa navegación de tabuladores entre placeholders.
    private static readonly Regex SnippetPlaceholder =
        new(@"\$\{(\d+)(?::([^}]*))?\}", RegexOptions.Compiled);

    public static PackIconKind IconFor(SqlCompletionKind kind) => kind switch
    {
        SqlCompletionKind.Table     => PackIconKind.Table,
        SqlCompletionKind.View      => PackIconKind.Eye,
        SqlCompletionKind.Function  => PackIconKind.FunctionVariant,
        SqlCompletionKind.Procedure => PackIconKind.CodeBraces,
        SqlCompletionKind.Column    => PackIconKind.TableColumn,
        SqlCompletionKind.Schema    => PackIconKind.DatabaseOutline,
        SqlCompletionKind.DataType  => PackIconKind.AlphaACircleOutline,
        SqlCompletionKind.Snippet   => PackIconKind.ClipboardTextOutline,
        SqlCompletionKind.Alias     => PackIconKind.LabelVariant,
        _                           => PackIconKind.CodeTags           // Keyword
    };

    // Paleta inspirada en VS Code: legible sobre fondo oscuro (#1E1E1E) y claro.
    public static Color ColorFor(SqlCompletionKind kind) => kind switch
    {
        SqlCompletionKind.Table     => Color.FromRgb(0x4E, 0xC9, 0xB0), // teal
        SqlCompletionKind.View      => Color.FromRgb(0xC5, 0x86, 0xC0), // purple
        SqlCompletionKind.Function  => Color.FromRgb(0xDC, 0xDC, 0xAA), // yellow
        SqlCompletionKind.Procedure => Color.FromRgb(0xFF, 0xA0, 0x00), // orange
        SqlCompletionKind.Column    => Color.FromRgb(0x9C, 0xDC, 0xFE), // light blue
        SqlCompletionKind.Schema    => Color.FromRgb(0x7E, 0xC8, 0xE3), // cyan
        SqlCompletionKind.DataType  => Color.FromRgb(0x4F, 0xC1, 0xFF), // bright blue
        SqlCompletionKind.Snippet   => Color.FromRgb(0xC5, 0x86, 0xC0), // purple
        SqlCompletionKind.Alias     => Color.FromRgb(0xD1, 0x9A, 0x66), // brown/orange
        _                           => Color.FromRgb(0x56, 0x9C, 0xD6)  // Keyword (blue)
    };

    private static string BrushKeyFor(SqlCompletionKind kind) => kind switch
    {
        SqlCompletionKind.Table => "CompletionTableBrush",
        SqlCompletionKind.View => "CompletionViewBrush",
        SqlCompletionKind.Function => "CompletionFunctionBrush",
        SqlCompletionKind.Procedure => "CompletionProcedureBrush",
        SqlCompletionKind.Column => "CompletionColumnBrush",
        SqlCompletionKind.Schema => "CompletionSchemaBrush",
        SqlCompletionKind.DataType => "CompletionDataTypeBrush",
        SqlCompletionKind.Snippet => "CompletionSnippetBrush",
        SqlCompletionKind.Alias => "CompletionAliasBrush",
        _ => "CompletionKeywordBrush"
    };

    /// <summary>
    /// Construye el contenido visual (icono + texto) de una fila del popup.
    /// </summary>
    public static FrameworkElement BuildContent(string text, SqlCompletionKind kind)
    {
        var panel = new StackPanel
        {
            Orientation = Orientation.Horizontal,
            VerticalAlignment = VerticalAlignment.Center
        };

        var icon = new PackIcon
        {
            Kind = IconFor(kind),
            Width = 14,
            Height = 14,
            VerticalAlignment = VerticalAlignment.Center,
            Margin = new Thickness(0, 0, 7, 0)
        };
        icon.SetResourceReference(Control.ForegroundProperty, BrushKeyFor(kind));
        panel.Children.Add(icon);

        panel.Children.Add(new TextBlock
        {
            Text = text,
            VerticalAlignment = VerticalAlignment.Center
        });

        return panel;
    }

    /// <summary>
    /// Sustitución al aceptar una sugerencia: reemplaza el segmento por el texto
    /// de inserción (que puede ser un snippet) y sitúa el caret al final.
    /// </summary>
    public static void Complete(TextArea area, ISegment completionSegment, string insertText)
    {
        // Leer el offset ANTES del Replace: los TextAnchor internos del segmento
        // pueden desplazarse como consecuencia del cambio en el documento, por lo
        // que leerlos después daría una posición incorrecta o fuera de rango.
        var insertOffset = completionSegment.Offset;
        var insertLength = completionSegment.Length;

        if (insertOffset < 0 || insertOffset + insertLength > area.Document.TextLength)
            return;

        var normalized = NormalizeInsert(insertText);
        area.Document.Replace(insertOffset, insertLength, normalized);

        var endOffset = insertOffset + normalized.Length;
        if (endOffset >= 0 && endOffset <= area.Document.TextLength)
            area.Caret.Offset = endOffset;
    }

    /// <summary>
    /// Convierte un snippet con placeholders VS Code en texto plano insertable.
    /// </summary>
    public static string NormalizeInsert(string text) =>
        SnippetPlaceholder.Replace(text, m => m.Groups[2].Success ? m.Groups[2].Value : string.Empty);
}
