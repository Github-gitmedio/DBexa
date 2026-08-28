using System.Globalization;
using System.Windows.Data;
using DBPilot.Presentation.ViewModels;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Converters;

public sealed class NodeKindToIconConverter : IValueConverter
{
    public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        value is NodeKind kind ? IconFor(kind) : PackIconKind.HelpCircleOutline;

    public object ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
        throw new NotSupportedException();

    private static PackIconKind IconFor(NodeKind kind) => kind switch
    {
        NodeKind.Server => PackIconKind.Server,
        NodeKind.Database => PackIconKind.Database,
        NodeKind.SchemaFolder => PackIconKind.FolderTable,
        NodeKind.Schema => PackIconKind.ViewGridOutline,
        NodeKind.ObjectFolder => PackIconKind.FolderOutline,
        NodeKind.TablesFolder => PackIconKind.TableLarge,
        NodeKind.Table => PackIconKind.Table,
        NodeKind.View => PackIconKind.TableEye,
        NodeKind.Function => PackIconKind.FunctionVariant,
        NodeKind.Procedure => PackIconKind.CogOutline,
        NodeKind.Trigger => PackIconKind.FlashOutline,
        NodeKind.Sequence => PackIconKind.OrderNumericAscending,
        NodeKind.MaterializedView => PackIconKind.TableRefresh,
        NodeKind.UserType => PackIconKind.CubeOutline,
        NodeKind.Domain => PackIconKind.TagOutline,
        NodeKind.Extension => PackIconKind.PowerPlugOutline,
        NodeKind.Language => PackIconKind.Translate,
        NodeKind.Role => PackIconKind.AccountGroupOutline,
        NodeKind.User => PackIconKind.AccountOutline,
        NodeKind.ColumnsFolder => PackIconKind.TableColumn,
        NodeKind.Column => PackIconKind.TableColumn,
        NodeKind.ConstraintsFolder => PackIconKind.LinkVariant,
        NodeKind.Constraint => PackIconKind.LinkVariant,
        NodeKind.IndexesFolder => PackIconKind.FormatListNumbered,
        NodeKind.Index => PackIconKind.FormatListNumbered,
        NodeKind.PoliciesFolder => PackIconKind.ShieldAccountOutline,
        NodeKind.Policy => PackIconKind.ShieldCheckOutline,
        NodeKind.PartitionsFolder => PackIconKind.TableSplitCell,
        NodeKind.Partition => PackIconKind.TableMultiple,
        NodeKind.SessionsFolder => PackIconKind.AccountClockOutline,
        NodeKind.Session => PackIconKind.ConsoleNetworkOutline,
        NodeKind.LocksFolder => PackIconKind.LockClock,
        NodeKind.Lock => PackIconKind.LockOutline,
        NodeKind.SettingsFolder => PackIconKind.TuneVariant,
        NodeKind.Setting => PackIconKind.Tune,
        NodeKind.Tablespace => PackIconKind.Database,
        NodeKind.ForeignDataWrapper => PackIconKind.PowerPlugOutline,
        NodeKind.ForeignServer => PackIconKind.Server,
        NodeKind.EventTrigger => PackIconKind.FlashOutline,
        NodeKind.Publication => PackIconKind.ShareVariant,
        NodeKind.Subscription => PackIconKind.Sync,
        NodeKind.Statistics => PackIconKind.ChartBoxOutline,
        NodeKind.Maintenance => PackIconKind.Tools,
        NodeKind.Error => PackIconKind.AlertCircleOutline,
        _ => PackIconKind.HelpCircleOutline
    };
}
