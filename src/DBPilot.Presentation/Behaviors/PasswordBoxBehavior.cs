using System.Windows;
using System.Windows.Controls;

namespace DBPilot.Presentation.Behaviors;

/// <summary>
/// PasswordBox.Password is intentionally not a DependencyProperty (to discourage
/// data binding leaving secrets in memory dumps/bindings). This attached property
/// is the standard, narrow workaround so the ViewModel can still own the value.
/// </summary>
public static class PasswordBoxBehavior
{
    // Default explícito a null (no string.Empty): si el valor inicial del binding es "" y el
    // default también es "", WPF considera que no hay cambio y NO dispara OnBindablePasswordChanged,
    // por lo que el handler PasswordChanged nunca se enganchaba y la contraseña tecleada no llegaba
    // al ViewModel (síntoma: "No password has been provided ... SASL/SCRAM-SHA-256"). Con default
    // null, la primera escritura de "" siempre difiere y dispara el callback.
    public static readonly DependencyProperty BindablePasswordProperty = DependencyProperty.RegisterAttached(
        "BindablePassword",
        typeof(string),
        typeof(PasswordBoxBehavior),
        new FrameworkPropertyMetadata(default(string), FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnBindablePasswordChanged));

    // Marcador para enganchar el handler exactamente una vez, con independencia de cuántas veces
    // se dispare el callback (o de si el valor inicial era vacío).
    private static readonly DependencyPropertyKey IsHookedPropertyKey =
        DependencyProperty.RegisterAttachedReadOnly(
            "IsHooked", typeof(bool), typeof(PasswordBoxBehavior),
            new PropertyMetadata(false));
    public static readonly DependencyProperty IsHookedProperty = IsHookedPropertyKey.DependencyProperty;

    public static string GetBindablePassword(DependencyObject obj) => (string)obj.GetValue(BindablePasswordProperty);
    public static void SetBindablePassword(DependencyObject obj, string value) => obj.SetValue(BindablePasswordProperty, value);

    private static void OnBindablePasswordChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not PasswordBox box) return;

        EnsureHooked(box);

        var value = (string?)e.NewValue;
        if (!string.Equals(box.Password, value, StringComparison.Ordinal))
            box.Password = value ?? string.Empty;
    }

    private static void EnsureHooked(PasswordBox box)
    {
        if ((bool)box.GetValue(IsHookedProperty)) return;
        box.SetValue(IsHookedPropertyKey, true);
        box.PasswordChanged += BoxOnPasswordChanged;
    }

    private static void BoxOnPasswordChanged(object? sender, RoutedEventArgs e)
    {
        if (sender is PasswordBox box)
            SetBindablePassword(box, box.Password);
    }
}
