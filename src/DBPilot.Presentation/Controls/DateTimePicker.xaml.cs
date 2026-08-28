using System;
using System.Windows;
using System.Windows.Controls;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Editor combinado de fecha + hora para columnas TIMESTAMP / TIMESTAMPTZ. Expone
/// <see cref="Value"/> (DateTime?) para enlazarlo a la celda; internamente reparte la fecha
/// en el <see cref="System.Windows.Controls.DatePicker"/> y la hora en un TimePicker,
/// conservando cada parte al editar la otra (el DatePicker no pisaría la hora ni viceversa).
/// </summary>
public partial class DateTimePicker : UserControl
{
    public static readonly DependencyProperty ValueProperty = DependencyProperty.Register(
        nameof(Value), typeof(DateTime?), typeof(DateTimePicker),
        new FrameworkPropertyMetadata(null, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault, OnValueChanged));

    /// <summary>True mientras sincronizamos los controles internos desde <see cref="Value"/> (evita reentrada).</summary>
    private bool _syncing;

    public DateTime? Value
    {
        get => (DateTime?)GetValue(ValueProperty);
        set => SetValue(ValueProperty, value);
    }

    public DateTimePicker()
    {
        InitializeComponent();
        DatePart.SelectedDateChanged += (_, _) => SyncFromDate();
        TimePart.SelectedTimeChanged += (_, _) => SyncFromTime();
    }

    private static void OnValueChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var c = (DateTimePicker)d;
        if (c._syncing) return;

        c._syncing = true;
        try
        {
            if (e.NewValue is DateTime v)
            {
                c.DatePart.SelectedDate = v.Date;
                c.TimePart.SelectedTime = v;
            }
            else
            {
                c.DatePart.SelectedDate = null;
                c.TimePart.SelectedTime = null;
            }
        }
        finally { c._syncing = false; }
    }

    private void SyncFromDate()
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            var date = DatePart.SelectedDate ?? DateTime.Today;
            var time = Value?.TimeOfDay ?? TimeSpan.Zero;
            Value = date.Date + time;
        }
        finally { _syncing = false; }
    }

    private void SyncFromTime()
    {
        if (_syncing) return;
        _syncing = true;
        try
        {
            var date = Value?.Date ?? DateTime.Today;
            var time = TimePart.SelectedTime?.TimeOfDay ?? TimeSpan.Zero;
            Value = date + time;
        }
        finally { _syncing = false; }
    }
}
