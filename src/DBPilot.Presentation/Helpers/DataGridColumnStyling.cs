using System.Data;
using System.Globalization;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Data;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Shapes;
using DBPilot.Presentation.Behaviors;
using DBPilot.Presentation.Controls;
using DBPilot.Presentation.Converters;
using DBPilot.Presentation.Filtering;
using DBPilot.Presentation.ViewModels;
using MaterialDesignThemes.Wpf;
using MaterialDesignTimePicker = MaterialDesignThemes.Wpf.TimePicker;

namespace DBPilot.Presentation.Helpers;

/// <summary>
/// Shared AutoGeneratingColumn/LoadingRow logic for every "elegant" data grid in the app
/// (Results, Data Editor): per-type header icon + filter funnel, per-type cell coloring,
/// and a row-number header column. Both ResultsView and DataEditorView are bound to a
/// DataView with AutoGenerateColumns="True", so this only needs to run once per column.
/// </summary>
public static class DataGridColumnStyling
{
    public static void Apply(DataGridAutoGeneratingColumnEventArgs e, DataGrid grid,
        Action<string, string?>? onFilterChanged, Action<DataGrid, string>? onCustomizeRequested, bool isEditable,
        Func<string, string?>? dateFormatFor = null, Func<string, string?>? columnTypeFor = null,
        bool isGenerated = false, Func<string, ColumnCellContext?>? columnMetaFor = null)
    {
        var columnName = e.PropertyName;
        var type = e.PropertyType;
        var typeLabel = columnTypeFor?.Invoke(columnName);
        var dbType = (typeLabel ?? string.Empty).ToLowerInvariant();
        var ctx = columnMetaFor?.Invoke(columnName);
        var temporal = TemporalOf(type, dbType);
        var previewKind = DetectPreviewKind(grid, columnName, type, typeLabel);
        var usesCompactPreview = previewKind != ResultValueKind.Text;

        if (type == typeof(bool))
        {
            if (isEditable)
            {
                // TemplateColumn con CheckBox para poder colgarle el menú contextual temático
                // (TRUE/FALSE/NULL + autorrelleno). El CheckBox alterna con un clic y, al entrar en
                // edición, ofrece el menú contextual con las opciones válidas para la columna.
                var editCellStyle = new Style(typeof(DataGridCell));
                editCellStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Center));
                editCellStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
                e.Column = new DataGridTemplateColumn
                {
                    Header = BuildHeader(columnName, PackIconKind.ToggleSwitchOutline, grid, onFilterChanged, onCustomizeRequested, typeLabel),
                    CellTemplate = BuildBooleanEditTemplate(columnName, ctx),
                    CellEditingTemplate = BuildBooleanEditTemplate(columnName, ctx),
                    CellStyle = editCellStyle
                };
            }
            else
            {
                e.Column = new DataGridTemplateColumn
                {
                    Header = BuildHeader(columnName, PackIconKind.ToggleSwitchOutline, grid, onFilterChanged, onCustomizeRequested, typeLabel),
                    CellTemplate = BuildBooleanCellTemplate(columnName)
                };
            }
            return;
        }

        PackIconKind iconKind;
        string? brushKey;
        bool alignRight;
        switch (temporal)
        {
            case TemporalKind.TimeOnly:
                iconKind = PackIconKind.ClockOutline;
                brushKey = "ResultsDateBrush";
                alignRight = false;
                break;
            case TemporalKind.DateOnly:
            case TemporalKind.DateTimeFull:
                iconKind = PackIconKind.CalendarClockOutline;
                brushKey = "ResultsDateBrush";
                alignRight = false;
                break;
            default:
                (iconKind, brushKey, alignRight) = ClassifyKind(type) switch
                {
                    ColumnDataKind.Date => (PackIconKind.CalendarClockOutline, "ResultsDateBrush", false),
                    ColumnDataKind.Numeric => (PackIconKind.Pound, (string?)null, true),
                    ColumnDataKind.Text => (PackIconKind.FormatText, "ResultsStringBrush", false),
                    _ => (PackIconKind.TextBox, (string?)null, false)
                };
                break;
        }

        if (usesCompactPreview)
        {
            iconKind = PreviewIcon(previewKind);
            brushKey = "ResultsStringBrush";
            alignRight = false;
        }

        var header = BuildHeader(columnName, iconKind, grid, onFilterChanged, onCustomizeRequested, typeLabel);

        // Editores temporales (solo grids editables = Data tab). Reconoce el tipo PostgreSQL:
        // DATE → DatePicker; TIMESTAMP/TIMESTAMPTZ → DateTimePicker (fecha + hora); TIME → TimePicker.
        if (isEditable && temporal != TemporalKind.None)
        {
            var dateCellStyle = new Style(typeof(DataGridCell));
            dateCellStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            dateCellStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));

            e.Column = new DataGridTemplateColumn
            {
                Header = header,
                CellTemplate = BuildDisplayTemplate(columnName, brushKey, alignRight, dateFormatFor?.Invoke(columnName), isGenerated),
                CellEditingTemplate = temporal switch
                {
                    TemporalKind.DateOnly => BuildDateEditTemplate(columnName, dateFormatFor?.Invoke(columnName), ctx),
                    TemporalKind.TimeOnly => BuildTimeEditTemplate(columnName, ctx),
                    _ => BuildDateTimeEditTemplate(columnName, ctx)
                },
                CellStyle = dateCellStyle
            };
            return;
        }

        // DataGridTextColumn.EditingElementStyle doesn't reliably reach the editing TextBox
        // it generates for an auto-generated column (observed: falls back to the unstyled
        // OS-default TextBox). DataGridTemplateColumn sidesteps that entirely - the editing
        // TextBox's Background/Foreground/BorderBrush are set directly, not through a Style
        // that something else could be overriding/ignoring.
        if (isEditable)
        {
            var cellStyle = new Style(typeof(DataGridCell));
            cellStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            cellStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Stretch));

            e.Column = new DataGridTemplateColumn
            {
                Header = header,
                CellTemplate = usesCompactPreview
                    ? BuildCompactDisplayTemplate(columnName, typeLabel, previewKind, isGenerated)
                    : BuildDisplayTemplate(columnName, brushKey, alignRight, dateFormatFor?.Invoke(columnName), isGenerated),
                CellEditingTemplate = BuildTextEditTemplate(columnName, ctx),
                CellStyle = cellStyle
            };
            if (usesCompactPreview)
                ConstrainCompactColumn(e.Column);
            return;
        }

        if (usesCompactPreview)
        {
            var cellStyle = new Style(typeof(DataGridCell));
            cellStyle.Setters.Add(new Setter(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Stretch));
            cellStyle.Setters.Add(new Setter(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center));
            e.Column = new DataGridTemplateColumn
            {
                Header = header,
                CellTemplate = BuildCompactDisplayTemplate(columnName, typeLabel, previewKind),
                CellStyle = cellStyle
            };
            ConstrainCompactColumn(e.Column);
            return;
        }

        e.Column.Header = header;

        if (e.Column is System.Windows.Controls.DataGridTextColumn textColumn)
        {
            var style = new Style(typeof(TextBlock));
            if (brushKey is not null)
                style.Setters.Add(new Setter(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey)));
            if (alignRight)
                style.Setters.Add(new Setter(TextBlock.TextAlignmentProperty, TextAlignment.Right));
            style.Setters.Add(new Setter(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis));
            style.Setters.Add(new Setter(TextBlock.TextWrappingProperty, TextWrapping.NoWrap));
            style.Setters.Add(new Setter(FrameworkElement.MaxWidthProperty, 320d));
            textColumn.ElementStyle = style;
            if (ClassifyKind(type) == ColumnDataKind.Text)
                textColumn.MaxWidth = 340d;
        }
    }

    private static DataTemplate BuildDisplayTemplate(string columnName, string? brushKey, bool alignRight, string? format, bool isGenerated = false)
    {
        var gridFactory = new FrameworkElementFactory(typeof(Grid));

        // Valor (formateado para fechas/horas). Oculto cuando es NULL (entra el marcador).
        var valueFactory = new FrameworkElementFactory(typeof(TextBlock));
        valueFactory.SetBinding(TextBlock.TextProperty,
            new Binding($"[{columnName}]") { Converter = PostgresValueConverter.Instance, ConverterParameter = format });
        valueFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        valueFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 6, 4, 6));
        valueFactory.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        valueFactory.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
        valueFactory.SetValue(FrameworkElement.MaxWidthProperty, 320d);
        if (brushKey is not null)
            valueFactory.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension(brushKey));
        if (alignRight)
            valueFactory.SetValue(TextBlock.TextAlignmentProperty, TextAlignment.Right);
        valueFactory.SetBinding(UIElement.VisibilityProperty,
            new Binding($"[{columnName}]") { Converter = DBNullToVisibilityConverter.Instance, ConverterParameter = "invert" });
        gridFactory.AppendChild(valueFactory);

        // Marcador para celda vacía: "(auto)" en columnas autogeneradas (SERIAL/IDENTITY) para
        // indicar que la BD asignará el valor; "NULL" en el resto, para identificar los nulos.
        var nullFactory = new FrameworkElementFactory(typeof(TextBlock));
        nullFactory.SetValue(TextBlock.TextProperty, isGenerated ? "(auto)" : "NULL");
        nullFactory.SetValue(TextBlock.FontStyleProperty, FontStyles.Italic);
        nullFactory.SetValue(TextBlock.OpacityProperty, 0.45);
        nullFactory.SetValue(TextBlock.FontFamilyProperty, new FontFamily("JetBrains Mono, Consolas"));
        nullFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        nullFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(4, 6, 4, 6));
        nullFactory.SetBinding(UIElement.VisibilityProperty,
            new Binding($"[{columnName}]") { Converter = DBNullToVisibilityConverter.Instance });
        gridFactory.AppendChild(nullFactory);

        return new DataTemplate { VisualTree = gridFactory };
    }

    private static DataTemplate BuildCompactDisplayTemplate(
        string columnName,
        string? postgresSqlType,
        ResultValueKind kind,
        bool isGenerated = false)
    {
        var root = new FrameworkElementFactory(typeof(Grid));
        var options = new PostgresCellPreviewOptions(postgresSqlType, kind);

        var panel = new FrameworkElementFactory(typeof(StackPanel));
        panel.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);
        panel.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        panel.SetValue(FrameworkElement.MarginProperty, new Thickness(5, 2, 5, 2));
        panel.SetValue(FrameworkElement.MaxWidthProperty, 310d);
        panel.SetBinding(FrameworkElement.ToolTipProperty, new Binding($"[{columnName}]")
        {
            Converter = PostgresCellPreviewDetailsConverter.Instance,
            ConverterParameter = options
        });
        panel.SetBinding(UIElement.VisibilityProperty, new Binding($"[{columnName}]")
        {
            Converter = DBNullToVisibilityConverter.Instance,
            ConverterParameter = "invert"
        });

        var icon = new FrameworkElementFactory(typeof(PackIcon));
        icon.SetValue(PackIcon.KindProperty, PreviewIcon(kind));
        icon.SetValue(FrameworkElement.WidthProperty, 15d);
        icon.SetValue(FrameworkElement.HeightProperty, 15d);
        icon.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        icon.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        icon.SetValue(Control.ForegroundProperty, new DynamicResourceExtension("GridAccentBrush"));
        panel.AppendChild(icon);

        var text = new FrameworkElementFactory(typeof(TextBlock));
        text.SetBinding(TextBlock.TextProperty, new Binding($"[{columnName}]")
        {
            Converter = PostgresCellPreviewTextConverter.Instance,
            ConverterParameter = options
        });
        text.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        text.SetValue(TextBlock.TextTrimmingProperty, TextTrimming.CharacterEllipsis);
        text.SetValue(TextBlock.TextWrappingProperty, TextWrapping.NoWrap);
        text.SetValue(FrameworkElement.MaxWidthProperty, 275d);
        text.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension("ResultsStringBrush"));
        panel.AppendChild(text);
        root.AppendChild(panel);

        var nullMarker = new FrameworkElementFactory(typeof(TextBlock));
        nullMarker.SetValue(TextBlock.TextProperty, isGenerated ? "(auto)" : "NULL");
        nullMarker.SetValue(TextBlock.FontStyleProperty, FontStyles.Italic);
        nullMarker.SetValue(UIElement.OpacityProperty, 0.45);
        nullMarker.SetValue(TextBlock.FontFamilyProperty, new FontFamily("JetBrains Mono, Consolas"));
        nullMarker.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        nullMarker.SetValue(FrameworkElement.MarginProperty, new Thickness(5, 2, 5, 2));
        nullMarker.SetBinding(UIElement.VisibilityProperty,
            new Binding($"[{columnName}]") { Converter = DBNullToVisibilityConverter.Instance });
        root.AppendChild(nullMarker);

        return new DataTemplate { VisualTree = root };
    }

    private static void ConstrainCompactColumn(DataGridColumn column)
    {
        column.MinWidth = 88d;
        column.MaxWidth = 340d;
        column.Width = DataGridLength.Auto;
    }

    private static ResultValueKind DetectPreviewKind(
        DataGrid grid,
        string columnName,
        Type columnType,
        string? postgresSqlType)
    {
        var representative = RepresentativeValue(grid, columnName);
        if (representative is null)
        {
            if (columnType == typeof(byte[])) return ResultValueKind.Binary;
            if (columnType.IsArray && columnType != typeof(char[])) return ResultValueKind.Array;
            if (columnType == typeof(System.Text.Json.JsonDocument) ||
                columnType == typeof(System.Text.Json.JsonElement))
                return ResultValueKind.Json;
        }
        return PostgresCellPreview.DetectKind(representative, postgresSqlType);
    }

    private static object? RepresentativeValue(DataGrid grid, string columnName)
    {
        if (grid.ItemsSource is not DataView view || view.Table is not { } table ||
            !table.Columns.Contains(columnName))
            return null;

        // Sólo se examinan unas pocas filas ya cargadas. Nunca se enumera el resultado completo
        // ni se fuerza otra consulta, por lo que se conserva la virtualización/paginación.
        var limit = Math.Min(view.Count, 16);
        for (var index = 0; index < limit; index++)
        {
            var value = view[index][columnName];
            if (value is not null and not DBNull)
                return value;
        }
        return null;
    }

    private static PackIconKind PreviewIcon(ResultValueKind kind) => kind switch
    {
        ResultValueKind.Json => PackIconKind.CodeJson,
        ResultValueKind.Xml => PackIconKind.CodeBlockXml,
        ResultValueKind.Binary => PackIconKind.FileCodeOutline,
        ResultValueKind.Image => PackIconKind.FileImageOutline,
        ResultValueKind.Array => PackIconKind.CodeArray,
        ResultValueKind.Geometry => PackIconKind.ShapeOutline,
        ResultValueKind.PostgreSql => PackIconKind.DatabaseEyeOutline,
        _ => PackIconKind.FormatText
    };

    /// <summary>
    /// Editing TextBox for an auto-generated column: styled via direct property values (a Style
    /// assigned through FrameworkElementFactory.SetValue doesn't reliably resolve here - see git
    /// history). Plain Stretch alignment alone does not make a FrameworkElementFactory-built
    /// editing element actually fill its DataGridCell in practice, so Width/Height are bound
    /// directly to the cell's ActualWidth/ActualHeight; ClipToBounds (here and on
    /// DataGridCellStyle's own Border, SelectionStyles.xaml) is the backstop in case that
    /// binding ever briefly overshoots during a layout pass, so this fills without bleeding.
    /// </summary>
    private static DataTemplate BuildTextEditTemplate(string columnName, ColumnCellContext? ctx)
    {
        var factory = new FrameworkElementFactory(typeof(TextBox));
        factory.SetBinding(TextBox.TextProperty, EditableBinding(columnName));
        // Menú contextual temático: Cortar/Copiar/Pegar/... + autorrelleno según tipo/restricciones.
        factory.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is TextBox tb)
                CellContextMenu.Attach(tb, columnName, ctx, withClipboard: true);
        }));
        // Width/Height bindings ELIMINADOS — Stretch ya llena la celda correctamente
        factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Stretch);
        factory.SetValue(Control.HorizontalContentAlignmentProperty, HorizontalAlignment.Left);
        factory.SetValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);
        factory.SetValue(FrameworkElement.MarginProperty, new Thickness(0));
        factory.SetValue(Control.PaddingProperty, new Thickness(4, 2, 4, 2));
        factory.SetValue(Control.BorderThicknessProperty, new Thickness(1));
        factory.SetValue(Control.BorderBrushProperty, new DynamicResourceExtension("GridAccentBrush"));
        factory.SetValue(Control.BackgroundProperty, new DynamicResourceExtension("MaterialDesignChipBackground"));
        factory.SetValue(Control.ForegroundProperty, new DynamicResourceExtension("MaterialDesignBody"));
        factory.SetValue(TextBox.CaretBrushProperty, new DynamicResourceExtension("MaterialDesignBody"));
        factory.SetValue(TextBox.SelectionBrushProperty, new DynamicResourceExtension("GridAccentBrush"));
        factory.SetValue(UIElement.ClipToBoundsProperty, true);
        return new DataTemplate { VisualTree = factory };
    }

    public static void SetRowNumber(DataGridRowEventArgs e) =>
        e.Row.Header = (e.Row.GetIndex() + 1).ToString();

    /// <summary>Editor con DatePicker (estilo MaterialDesign) para columnas DATE en el Data tab.</summary>
    private static DataTemplate BuildDateEditTemplate(string columnName, string? format, ColumnCellContext? ctx)
    {
        var factory = new FrameworkElementFactory(typeof(DatePicker));
        factory.SetBinding(DatePicker.SelectedDateProperty,
            EditableBinding(columnName, DateOnlyDateTimeConverter.Instance));
        factory.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is DatePicker dp)
                CellContextMenu.Attach(dp, columnName, ctx, withClipboard: false);
        }));
        factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        factory.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        factory.SetValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);
        // Estilos MaterialDesign para el control y su popup de calendario (elegante, oscuro).
        factory.SetValue(FrameworkElement.StyleProperty, new DynamicResourceExtension("MaterialDesignDatePicker"));
        factory.SetValue(DatePicker.CalendarStyleProperty, new DynamicResourceExtension("MaterialDesignCalendarPortrait"));
        // El calendario debe abrirse DEBAJO de la celda, no montado encima de ella.
        factory.SetValue(Behaviors.PopupPlacement.BelowProperty, true);
        if (!string.IsNullOrEmpty(format))
            factory.SetValue(DatePicker.ToolTipProperty, $"Formato: {format}");
        return new DataTemplate { VisualTree = factory };
    }

    /// <summary>Editor exclusivo de hora (TimePicker) para columnas TIME/TIMETZ.</summary>
    private static DataTemplate BuildTimeEditTemplate(string columnName, ColumnCellContext? ctx)
    {
        var factory = new FrameworkElementFactory(typeof(MaterialDesignTimePicker));
        factory.SetBinding(MaterialDesignTimePicker.SelectedTimeProperty,
            EditableBinding(columnName, TimeOnlyDateTimeConverter.Instance));
        factory.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is MaterialDesignTimePicker tp)
                CellContextMenu.Attach(tp, columnName, ctx, withClipboard: false);
        }));
        factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Stretch);
        factory.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        factory.SetValue(Control.VerticalContentAlignmentProperty, VerticalAlignment.Center);
        factory.SetValue(MaterialDesignTimePicker.Is24HoursProperty, true);
        factory.SetValue(MaterialDesignTimePicker.WithSecondsProperty, true);
        factory.SetValue(FrameworkElement.StyleProperty, new DynamicResourceExtension("MaterialDesignTimePicker"));
        // Reloj compacto (180px) en vez del grande por defecto, y abierto DEBAJO de la celda.
        factory.SetValue(MaterialDesignTimePicker.ClockStyleProperty, new DynamicResourceExtension("SmallClockStyle"));
        factory.SetValue(Behaviors.PopupPlacement.BelowProperty, true);
        return new DataTemplate { VisualTree = factory };
    }

    /// <summary>Editor de fecha + hora (DateTimePicker) para columnas TIMESTAMP/TIMESTAMPTZ.</summary>
    private static DataTemplate BuildDateTimeEditTemplate(string columnName, ColumnCellContext? ctx)
    {
        var factory = new FrameworkElementFactory(typeof(DateTimePicker));
        factory.SetBinding(DateTimePicker.ValueProperty, EditableBinding(columnName));
        factory.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is DateTimePicker dtp)
                CellContextMenu.Attach(dtp, columnName, ctx, withClipboard: false);
        }));
        factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Left);
        factory.SetValue(FrameworkElement.MarginProperty, new Thickness(2, 0, 2, 0));
        return new DataTemplate { VisualTree = factory };
    }

    private static bool IsNumeric(Type type) =>
        type == typeof(byte) || type == typeof(sbyte) || type == typeof(short) || type == typeof(ushort) ||
        type == typeof(int) || type == typeof(uint) || type == typeof(long) || type == typeof(ulong) ||
        type == typeof(float) || type == typeof(double) || type == typeof(decimal);

    private static Binding EditableBinding(string columnName, IValueConverter? converter = null) => new($"[{columnName}]")
    {
        Mode = BindingMode.TwoWay,
        UpdateSourceTrigger = UpdateSourceTrigger.PropertyChanged,
        Converter = converter,
        ValidatesOnExceptions = true,
        ValidatesOnDataErrors = true,
        NotifyOnValidationError = true
    };

    /// <summary>
    /// Shared by the header icon/color switch above and by ClassifyColumns below, so the two
    /// never drift apart on what counts as numeric/date/text for a given .NET column type.
    /// </summary>
    public static ColumnDataKind ClassifyKind(Type type) => type switch
    {
        _ when type == typeof(bool) => ColumnDataKind.Boolean,
        _ when type == typeof(DateTime) || type == typeof(DateTimeOffset)
            || type == typeof(DateOnly) || type == typeof(TimeOnly) => ColumnDataKind.Date,
        _ when IsNumeric(type) => ColumnDataKind.Numeric,
        _ => ColumnDataKind.Text
    };

    /// <summary>
    /// Reads the grid's schema lazily (called from the "Customizable..." click handler, not at
    /// header-build time) - by then AutoGeneratingColumn has already fired for every column, so
    /// the underlying DataView's Table.Columns is complete.
    /// </summary>
    public static IReadOnlyList<FilterColumnInfo> ClassifyColumns(DataGrid grid)
    {
        if (grid.ItemsSource is not DataView { Table: { } table })
            return Array.Empty<FilterColumnInfo>();

        return table.Columns.Cast<DataColumn>()
            .Select(col => new FilterColumnInfo(
                col.ColumnName,
                ClassifyKind(col.DataType),
                col.ExtendedProperties["PostgreSqlColumnName"] as string ?? col.ColumnName))
            .ToList();
    }

    /// <summary>
    /// Reconoce el tipo temporal de una columna a partir del tipo PostgreSQL (preferido) y,
    /// si no hay metadatos, del tipo .NET. Devuelve None si no es temporal.
    /// </summary>
    private enum TemporalKind { None, DateOnly, TimeOnly, DateTimeFull }

    private static TemporalKind TemporalOf(Type type, string dbType)
    {
        if (dbType == "date") return TemporalKind.DateOnly;
        if (dbType.StartsWith("timestamp")) return TemporalKind.DateTimeFull;
        if (dbType.StartsWith("time")) return TemporalKind.TimeOnly;
        if (type == typeof(TimeSpan)) return TemporalKind.TimeOnly;
        if (type == typeof(DateTime) || type == typeof(DateTimeOffset)) return TemporalKind.DateTimeFull;
        return TemporalKind.None;
    }

    /// <summary>
    /// Icon + column name + a funnel ToggleButton that opens a small Popup with a filter
    /// TextBox plus a "Customizable..." button. onFilterChanged lets each grid's own ViewModel
    /// decide how to combine the per-column filter text (e.g. into a DataView.RowFilter);
    /// onCustomizeRequested opens the advanced query-builder dialog for the whole grid.
    /// </summary>
    private static object BuildHeader(string columnName, PackIconKind iconKind, DataGrid grid,
        Action<string, string?>? onFilterChanged, Action<DataGrid, string>? onCustomizeRequested,
        string? typeLabel = null)
    {
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        if (typeLabel is not null)
            panel.ToolTip = $"{columnName} : {typeLabel}";
        panel.Children.Add(new PackIcon
        {
            Kind = iconKind, Width = 14, Height = 14, Opacity = 0.7,
            Margin = new Thickness(0, 0, 4, 0), VerticalAlignment = VerticalAlignment.Center
        });
        var nameBlock = new TextBlock { Text = columnName, VerticalAlignment = VerticalAlignment.Center };
        if (typeLabel is not null)
            nameBlock.ToolTip = $"{columnName} : {typeLabel}";
        panel.Children.Add(nameBlock);

        var filterToggle = new ToggleButton
        {
            Margin = new Thickness(6, 0, 0, 0),
            Padding = new Thickness(0),
            Width = 18,
            Height = 18,
            Background = Brushes.Transparent,
            BorderThickness = new Thickness(0),
            Content = new PackIcon { Kind = PackIconKind.FilterVariant, Width = 12, Height = 12 }
        };

        var filterBox = new TextBox { Width = 190, ToolTip = $"Filtro rápido para {columnName}" };
        filterBox.TextChanged += (_, _) => onFilterChanged?.Invoke(columnName, filterBox.Text);

        var customizeButton = new Button
        {
            Content = "Filtro personalizado...",
            Width = 190,
            Padding = new Thickness(4),
            Margin = new Thickness(0, 6, 0, 0)
        };

        var popupContent = new StackPanel();
        popupContent.Children.Add(filterBox);
        popupContent.Children.Add(customizeButton);

        var popup = new Popup
        {
            PlacementTarget = filterToggle,
            StaysOpen = false,
            Child = new Border
            {
                Padding = new Thickness(6),
                Background = (Brush)System.Windows.Application.Current.FindResource("MaterialDesignCardBackground"),
                BorderBrush = (Brush)System.Windows.Application.Current.FindResource("MaterialDesignDivider"),
                BorderThickness = new Thickness(1),
                Child = popupContent
            }
        };

        customizeButton.Click += (_, _) =>
        {
            popup.IsOpen = false;
            onCustomizeRequested?.Invoke(grid, columnName);
        };

        filterToggle.Checked += (_, _) => popup.IsOpen = true;
        filterToggle.Unchecked += (_, _) => popup.IsOpen = false;
        popup.Closed += (_, _) => filterToggle.IsChecked = false;

        panel.Children.Add(filterToggle);
        panel.Children.Add(popup);
        return panel;
    }

    /// <summary>Expone el mismo encabezado con icono y filtro usado por Data y Resultados
    /// para grillas manuales que no emplean AutoGenerateColumns.</summary>
    public static object CreateFilterHeader(string columnName, PackIconKind iconKind, DataGrid grid,
        Action<string, string?>? onFilterChanged, Action<DataGrid, string>? onCustomizeRequested,
        string? typeLabel = null) => BuildHeader(columnName, iconKind, grid, onFilterChanged, onCustomizeRequested, typeLabel);

    /// <summary>
    /// CheckBox editable para columnas BOOLEAN en el Data tab. Centrado, alterna con un clic y
    /// lleva el menú contextual temático (TRUE/FALSE/NULL según la columna admita nulos).
    /// </summary>
    private static DataTemplate BuildBooleanEditTemplate(string columnName, ColumnCellContext? ctx)
    {
        var factory = new FrameworkElementFactory(typeof(CheckBox));
        factory.SetBinding(ToggleButton.IsCheckedProperty, EditableBinding(columnName));
        factory.SetValue(FrameworkElement.HorizontalAlignmentProperty, HorizontalAlignment.Center);
        factory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        factory.SetValue(FrameworkElement.FocusableProperty, true);
        factory.SetValue(FrameworkElement.CursorProperty, Cursors.Hand);
        factory.AddHandler(FrameworkElement.LoadedEvent, new RoutedEventHandler((s, _) =>
        {
            if (s is CheckBox cb)
                CellContextMenu.Attach(cb, columnName, ctx, withClipboard: false);
        }));
        return new DataTemplate { VisualTree = factory };
    }

    private static DataTemplate BuildBooleanCellTemplate(string columnName)
    {
        var template = new DataTemplate();

        var panelFactory = new FrameworkElementFactory(typeof(StackPanel));
        panelFactory.SetValue(StackPanel.OrientationProperty, Orientation.Horizontal);

        var dotFactory = new FrameworkElementFactory(typeof(Ellipse));
        dotFactory.SetValue(FrameworkElement.WidthProperty, 6.0);
        dotFactory.SetValue(FrameworkElement.HeightProperty, 6.0);
        dotFactory.SetValue(FrameworkElement.MarginProperty, new Thickness(0, 0, 6, 0));
        dotFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);
        dotFactory.SetValue(Shape.FillProperty, new DynamicResourceExtension("ResultsBooleanBrush"));

        var textFactory = new FrameworkElementFactory(typeof(TextBlock));
        textFactory.SetBinding(TextBlock.TextProperty, new Binding($"[{columnName}]") { Converter = LowerCaseConverter.Instance });
        textFactory.SetValue(TextBlock.ForegroundProperty, new DynamicResourceExtension("ResultsBooleanBrush"));
        textFactory.SetValue(FrameworkElement.VerticalAlignmentProperty, VerticalAlignment.Center);

        panelFactory.AppendChild(dotFactory);
        panelFactory.AppendChild(textFactory);
        template.VisualTree = panelFactory;
        return template;
    }

    private sealed class LowerCaseConverter : IValueConverter
    {
        public static readonly LowerCaseConverter Instance = new();

        public object Convert(object value, Type targetType, object parameter, CultureInfo culture) =>
            value.ToString()?.ToLowerInvariant() ?? string.Empty;

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// Texto a mostrar en una celda: DBNull → "" (el marcador NULL se pinta aparte); fechas con
    /// formato (ConverterParameter); resto → ToString().
    /// </summary>
    private sealed class CellValueConverter : IValueConverter
    {
        public static readonly CellValueConverter Instance = new();

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            if (value is null or DBNull) return string.Empty;
            if (value is TimeSpan ts) return $"{(int)ts.TotalHours:00}:{ts.Minutes:00}:{ts.Seconds:00}";
            if (value is DateTime dt && parameter is string fmt && !string.IsNullOrEmpty(fmt))
                return dt.ToString(fmt, culture);
            return value.ToString() ?? string.Empty;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    /// <summary>DBNull → Visible; con ConverterParameter="invert" → no-DBNull Visible.</summary>
    private sealed class DBNullToVisibilityConverter : IValueConverter
    {
        public static readonly DBNullToVisibilityConverter Instance = new();

        public object Convert(object? value, Type targetType, object? parameter, CultureInfo culture)
        {
            var isNull = value is null or DBNull;
            var invert = parameter is string s && s.Equals("invert", StringComparison.OrdinalIgnoreCase);
            var show = invert ? !isNull : isNull;
            return show ? Visibility.Visible : Visibility.Collapsed;
        }

        public object ConvertBack(object value, Type targetType, object parameter, CultureInfo culture) =>
            throw new NotSupportedException();
    }

    /// <summary>
    /// El TimePicker de MaterialDesign usa SelectedTime (DateTime?) pero las columnas TIME
    /// se materializan como TimeSpan. Este converter une ambos: TimeSpan ↔ DateTime (sólo hora).
    /// </summary>
    public sealed class TimeSpanToDateTimeConverter : IValueConverter
    {
        public static readonly TimeSpanToDateTimeConverter Instance = new();

        public object? Convert(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value switch
            {
                TimeSpan ts => DateTime.Today.Add(ts),
                DateTime dt => dt,
                _ => null
            };

        public object? ConvertBack(object? value, Type targetType, object? parameter, CultureInfo culture) =>
            value is DateTime dt ? dt.TimeOfDay : null;
    }
}
