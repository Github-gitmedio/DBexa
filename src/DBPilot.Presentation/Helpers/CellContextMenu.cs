using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using DBPilot.Presentation.Controls;
using MaterialDesignThemes.Wpf;
using MaterialDesignTimePicker = MaterialDesignThemes.Wpf.TimePicker;

namespace DBPilot.Presentation.Helpers;

/// <summary>
/// Datos de una columna relevantes para construir el menú contextual de edición de celda:
/// si admite NULL, si tiene DEFAULT, su tipo PostgreSQL y si es autogenerada.
/// </summary>
public sealed record ColumnCellContext(bool IsNullable, bool HasDefault, string? DataType, bool IsGenerated);

/// <summary>
/// Construye el menú contextual de la celda en edición: comandos de portapapeles (Cortar/Copiar/
/// Pegar/...) temáticos más opciones dinámicas según el tipo de dato y las restricciones de la
/// columna. Los estilos globales de <c>SelectionStyles.xaml</c> (ContextMenu/MenuItem/Separator)
/// tematizan el menú automáticamente (paleta oscura, esquinas suaves, iconos).
/// </summary>
public static class CellContextMenu
{
    /// <summary>Construye y asigna el menú al <paramref name="host"/> (editing element) cuando carga.</summary>
    public static void Attach(FrameworkElement host, string columnName, ColumnCellContext? ctx, bool withClipboard)
    {
        // El editing element se crea/destruye en cada entrada en edición: montamos el menú en Loaded
        // para que cada instancia tenga el suyo (un ContextMenu no es compartible entre elementos).
        host.Loaded += (_, _) => host.ContextMenu = Build(host, columnName, ctx, withClipboard);
        host.ContextMenu ??= Build(host, columnName, ctx, withClipboard);
    }

    private static ContextMenu Build(FrameworkElement host, string columnName, ColumnCellContext? ctx, bool withClipboard)
    {
        var menu = new ContextMenu();

        if (withClipboard)
        {
            AddCommand(menu, ApplicationCommands.Undo, "Deshacer", PackIconKind.UndoVariant, "Ctrl+Z", host);
            menu.Items.Add(new Separator());
            AddCommand(menu, ApplicationCommands.Cut, "Cortar", PackIconKind.ContentCut, "Ctrl+X", host);
            AddCommand(menu, ApplicationCommands.Copy, "Copiar", PackIconKind.ContentCopy, "Ctrl+C", host);
            AddCommand(menu, ApplicationCommands.Paste, "Pegar", PackIconKind.ContentPaste, "Ctrl+V", host);
            AddCommand(menu, ApplicationCommands.Delete, "Eliminar", PackIconKind.DeleteOutline, "Supr", host);
            menu.Items.Add(new Separator());
            AddCommand(menu, ApplicationCommands.SelectAll, "Seleccionar todo", PackIconKind.SelectAll, "Ctrl+A", host);
        }

        // Opciones dinámicas según tipo/restricciones de la columna.
        var fills = AvailableFills(ctx);
        if (fills.Count > 0)
        {
            if (menu.Items.Count > 0)
                menu.Items.Add(new Separator());

            foreach (var fill in fills)
            {
                var captured = fill;
                var item = new MenuItem
                {
                    Header = LabelFor(fill),
                    Icon = new PackIcon { Kind = IconFor(fill), Width = 16, Height = 16 }
                };
                item.Click += (_, _) => ApplyFill(host, columnName, captured);
                menu.Items.Add(item);
            }
        }

        return menu.Items.Count > 0 ? menu : null!;
    }

    private static void AddCommand(ItemsControl menu, RoutedUICommand command, string header,
        PackIconKind icon, string gesture, FrameworkElement host)
    {
        var item = new MenuItem
        {
            Header = header,
            Icon = new PackIcon { Kind = icon, Width = 16, Height = 16 },
            InputGestureText = gesture,
            Command = command,
            CommandTarget = host,
            Tag = header
        };
        menu.Items.Add(item);
    }

    /// <summary>Opciones de autorrelleno válidas para la columna, en el orden de presentación.</summary>
    private static List<CellFillKind> AvailableFills(ColumnCellContext? ctx)
    {
        var result = new List<CellFillKind>();
        if (ctx is null) return result;

        if (ctx.IsNullable)
            result.Add(CellFillKind.Null);
        if (ctx.HasDefault)
            result.Add(CellFillKind.Default);

        var t = (ctx.DataType ?? string.Empty).Trim().ToLowerInvariant();
        if (t == "date")
            result.Add(CellFillKind.TodayDate);
        else if (t.StartsWith("timestamp", StringComparison.Ordinal))
            result.Add(CellFillKind.NowTimestamp);
        else if (t.StartsWith("time", StringComparison.Ordinal))
            result.Add(CellFillKind.NowTime);

        if (t == "boolean")
        {
            result.Add(CellFillKind.True);
            result.Add(CellFillKind.False);
        }

        return result;
    }

    private static string LabelFor(CellFillKind kind) => kind switch
    {
        CellFillKind.Null => "Establecer NULL",
        CellFillKind.Default => "Usar valor predeterminado",
        CellFillKind.TodayDate => "Fecha actual",
        CellFillKind.NowTime => "Hora actual",
        CellFillKind.NowTimestamp => "Fecha y hora actual",
        CellFillKind.True => "Establecer TRUE",
        CellFillKind.False => "Establecer FALSE",
        _ => kind.ToString()
    };

    private static PackIconKind IconFor(CellFillKind kind) => kind switch
    {
        CellFillKind.Null => PackIconKind.Null,
        CellFillKind.Default => PackIconKind.Restore,
        CellFillKind.TodayDate => PackIconKind.CalendarToday,
        CellFillKind.NowTime => PackIconKind.ClockOutline,
        CellFillKind.NowTimestamp => PackIconKind.CalendarClock,
        CellFillKind.True => PackIconKind.CheckboxMarkedOutline,
        CellFillKind.False => PackIconKind.CheckboxBlankOutline,
        _ => PackIconKind.DotsHorizontal
    };

    /// <summary>
    /// Aplica el autorrelleno: escribe en la celda (DataRowView) el valor tipado correspondiente y
    /// refresca el editing element desde el origen (sin reescribirlo) para que refleje el cambio.
    /// </summary>
    private static void ApplyFill(FrameworkElement host, string columnName, CellFillKind kind)
    {
        if (host.DataContext is not DataRowView drv || drv.DataView?.Table is not DataTable table) return;

        var colType = (table.Columns[columnName] ?? table.Columns
            .Cast<DataColumn>()
            .FirstOrDefault(c => string.Equals(c.ColumnName, columnName, StringComparison.OrdinalIgnoreCase)))?.DataType
            ?? typeof(string);

        try
        {
            drv[columnName] = Materialize(kind, colType) ?? DBNull.Value;
        }
        catch
        {
            // Si el valor no es asignable a la columna (p. ej. tipos incompatibles), se ignora
            // silenciosamente: el usuario puede editarlo manualmente.
            return;
        }

        RefreshTarget(host);
    }

    private static object? Materialize(CellFillKind kind, Type colType)
    {
        var now = DateTime.Now;
        return kind switch
        {
            CellFillKind.Null or CellFillKind.Default => DBNull.Value,
            CellFillKind.TodayDate => AsType(DateOnly.FromDateTime(now), colType),
            CellFillKind.NowTime => AsType(TimeOnly.FromDateTime(now), colType),
            CellFillKind.NowTimestamp => AsType(now, colType),
            CellFillKind.True => AsType(true, colType),
            CellFillKind.False => AsType(false, colType),
            _ => DBNull.Value
        };
    }

    /// <summary>
    /// Adapta el valor al tipo .NET de la columna. Para columnas almacenadas como texto
    /// (StringBacked: timetz, etc.) produce una cadena; para el resto, el valor nativo o una
    /// conversión compatible (p. ej. DateTime → DateTimeOffset).
    /// </summary>
    private static object AsType(object value, Type colType)
    {
        if (colType == typeof(string))
            return value switch
            {
                DateOnly d => d.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture),
                TimeOnly t => t.ToString("HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
                DateTime dt => dt.ToString("yyyy-MM-dd HH:mm:ss.ffffff", CultureInfo.InvariantCulture),
                _ => value.ToString() ?? string.Empty
            };
        if (value.GetType() == colType) return value;
        try { return System.Convert.ChangeType(value, colType, CultureInfo.InvariantCulture); }
        catch { return value; }
    }

    /// <summary>Relee el origen hacia el editing element para que muestre el valor recién puesto.</summary>
    private static void RefreshTarget(FrameworkElement fe)
    {
        var dp = fe switch
        {
            TextBox => TextBox.TextProperty,
            DatePicker => DatePicker.SelectedDateProperty,
            MaterialDesignTimePicker => MaterialDesignTimePicker.SelectedTimeProperty,
            DateTimePicker => DateTimePicker.ValueProperty,
            CheckBox => CheckBox.IsCheckedProperty,
            ToggleButton => ToggleButton.IsCheckedProperty,
            _ => null
        };
        if (dp is null) return;
        BindingOperations.GetBindingExpression(fe, dp)?.UpdateTarget();
    }

    private enum CellFillKind { Null, Default, TodayDate, NowTime, NowTimestamp, True, False }
}
