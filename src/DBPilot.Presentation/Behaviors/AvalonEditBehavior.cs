using System.Windows;
using ICSharpCode.AvalonEdit;

namespace DBPilot.Presentation.Behaviors;

/// <summary>
/// AvalonEdit's <see cref="TextEditor.Text"/> is a plain CLR property, not a
/// DependencyProperty, so it cannot be bound directly from XAML. This attached
/// property bridges it to the SQL editor ViewModel without any logic in code-behind.
/// </summary>
public static class AvalonEditBehavior
{
    private static readonly DependencyPropertyKey IsApplyingBoundTextPropertyKey =
        DependencyProperty.RegisterAttachedReadOnly(
            "IsApplyingBoundText",
            typeof(bool),
            typeof(AvalonEditBehavior),
            new PropertyMetadata(false));

    public static readonly DependencyProperty IsApplyingBoundTextProperty =
        IsApplyingBoundTextPropertyKey.DependencyProperty;

    public static readonly DependencyProperty BindableTextProperty = DependencyProperty.RegisterAttached(
        "BindableText",
        typeof(string),
        typeof(AvalonEditBehavior),
        // Default a null (NO string.Empty) a propósito: la suscripción a TextChanged
        // vive dentro de OnBindableTextChanged, que es la callback de cambio de valor.
        // Si el default fuera "", al enlazar un editor con SqlText vacío (p. ej. una
        // consulta nueva) el binding empujaría "" → "" y el valor no cambiaría, así que
        // la callback NUNCA se ejecutaría y escribir en el editor no actualizaría SqlText
        // (Execute leería texto vacío y no devolvería datos). Con default null, el
        // empuje inicial "" sí cambia el valor (null → "") y la callback siempre corre.
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBindableTextChanged));

    public static string GetBindableText(DependencyObject obj) => (string?)obj.GetValue(BindableTextProperty) ?? string.Empty;

    /// <summary>
    /// Permite que el editor distinga escritura interactiva de una carga masiva procedente
    /// del ViewModel y difiera análisis visuales costosos hasta el siguiente frame.
    /// </summary>
    public static bool GetIsApplyingBoundText(DependencyObject obj) =>
        (bool)obj.GetValue(IsApplyingBoundTextProperty);

    // SetCurrentValue conserva la BindingExpression. SetValue la reemplazaba al primer
    // TextChanged y los visores de solo lectura dejaban de reaccionar a selecciones posteriores.
    public static void SetBindableText(DependencyObject obj, string value) =>
        obj.SetCurrentValue(BindableTextProperty, value);

    private static void OnBindableTextChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextEditor editor) return;

        var newValue = (string?)e.NewValue ?? string.Empty;

        // Un cambio procedente del ViewModel también provoca TextChanged en AvalonEdit. Se
        // desconecta temporalmente para no devolver ese mismo valor al origen ni degradar un
        // enlace OneWay de un visor a un valor local.
        editor.TextChanged -= EditorOnTextChanged;
        editor.SetValue(IsApplyingBoundTextPropertyKey, true);
        try
        {
            if (!string.Equals(editor.Text, newValue, StringComparison.Ordinal))
                editor.Text = newValue;
        }
        finally
        {
            editor.SetValue(IsApplyingBoundTextPropertyKey, false);
            editor.TextChanged += EditorOnTextChanged;
        }
    }

    private static void EditorOnTextChanged(object? sender, EventArgs e)
    {
        if (sender is TextEditor editor)
            SetBindableText(editor, editor.Text);
    }
}
