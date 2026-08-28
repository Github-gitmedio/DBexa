using System.Globalization;
using System.Windows.Data;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Converters;

/// <summary>Iconografía semántica para las opciones textuales del editor de constraints.</summary>
public sealed class ConstraintChoiceToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value?.ToString()?.ToUpperInvariant() switch
        {
            "NO ACTION" => PackIconKind.MinusCircleOutline,
            "RESTRICT" => PackIconKind.ShieldLockOutline,
            "CASCADE" => PackIconKind.CallMerge,
            "SET NULL" => PackIconKind.Null,
            "SET DEFAULT" => PackIconKind.BackupRestore,
            "SIMPLE" => PackIconKind.LinkVariant,
            "FULL" => PackIconKind.LinkBoxVariant,
            _ => PackIconKind.TuneVariant
        };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}

