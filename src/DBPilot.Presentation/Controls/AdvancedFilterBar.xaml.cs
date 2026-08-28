using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;

namespace DBPilot.Presentation.Controls;

public partial class AdvancedFilterBar : UserControl
{
    public static readonly DependencyProperty SummaryProperty = DependencyProperty.Register(
        nameof(Summary), typeof(string), typeof(AdvancedFilterBar), new PropertyMetadata("Sin filtro personalizado"));

    public static readonly DependencyProperty IsActiveProperty = DependencyProperty.Register(
        nameof(IsActive), typeof(bool), typeof(AdvancedFilterBar), new PropertyMetadata(false));

    public static readonly DependencyProperty ClearCommandProperty = DependencyProperty.Register(
        nameof(ClearCommand), typeof(ICommand), typeof(AdvancedFilterBar));

    public AdvancedFilterBar() => InitializeComponent();

    public string Summary
    {
        get => (string)GetValue(SummaryProperty);
        set => SetValue(SummaryProperty, value);
    }

    public bool IsActive
    {
        get => (bool)GetValue(IsActiveProperty);
        set => SetValue(IsActiveProperty, value);
    }

    public ICommand? ClearCommand
    {
        get => (ICommand?)GetValue(ClearCommandProperty);
        set => SetValue(ClearCommandProperty, value);
    }

    public event RoutedEventHandler? CustomizeRequested;

    private void OnCustomizeClick(object sender, RoutedEventArgs e) => CustomizeRequested?.Invoke(this, e);
}
