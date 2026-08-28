using System.Globalization;
using System.Windows.Data;
using DBPilot.Domain.Enums;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Converters;

public sealed class ConstraintTypeToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ConstraintType.PrimaryKey => PackIconKind.Key,
        ConstraintType.ForeignKey => PackIconKind.KeyChain,
        ConstraintType.Unique => PackIconKind.DiamondOutline,
        ConstraintType.Check => PackIconKind.CheckDecagramOutline,
        ConstraintType.NotNull => PackIconKind.NullOff,
        ConstraintType.Exclusion => PackIconKind.SetLeft,
        _ => PackIconKind.LinkVariant
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
