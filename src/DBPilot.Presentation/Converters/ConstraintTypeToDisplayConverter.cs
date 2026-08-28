using System.Globalization;
using System.Windows.Data;
using DBPilot.Domain.Enums;

namespace DBPilot.Presentation.Converters;

public sealed class ConstraintTypeToDisplayConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) => value switch
    {
        ConstraintType.PrimaryKey => "PRIMARY KEY",
        ConstraintType.ForeignKey => "FOREIGN KEY",
        ConstraintType.Unique => "UNIQUE",
        ConstraintType.Check => "CHECK",
        ConstraintType.NotNull => "NOT NULL",
        ConstraintType.Exclusion => "EXCLUDE",
        _ => value?.ToString() ?? string.Empty
    };

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        Binding.DoNothing;
}
