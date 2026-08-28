using System.Collections;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Input;

namespace DBPilot.Presentation.Controls;

/// <summary>
/// Barra visual compartida por Datos y Resultados. Solo adapta propiedades/comandos existentes;
/// no ejecuta consultas ni mantiene estado de navegación propio.
/// </summary>
public partial class CompactPaginator : UserControl
{
    public CompactPaginator() => InitializeComponent();

    public static readonly DependencyProperty PageSizesProperty = DependencyProperty.Register(
        nameof(PageSizes), typeof(IEnumerable), typeof(CompactPaginator));
    public static readonly DependencyProperty PageSizeProperty = DependencyProperty.Register(
        nameof(PageSize), typeof(int), typeof(CompactPaginator),
        new FrameworkPropertyMetadata(50, FrameworkPropertyMetadataOptions.BindsTwoWayByDefault));
    public static readonly DependencyProperty RangeLabelProperty = DependencyProperty.Register(
        nameof(RangeLabel), typeof(string), typeof(CompactPaginator), new PropertyMetadata("0-0"));
    public static readonly DependencyProperty TotalLabelProperty = DependencyProperty.Register(
        nameof(TotalLabel), typeof(string), typeof(CompactPaginator), new PropertyMetadata("de 0"));
    public static readonly DependencyProperty FirstPageCommandProperty = CommandProperty(nameof(FirstPageCommand));
    public static readonly DependencyProperty PreviousPageCommandProperty = CommandProperty(nameof(PreviousPageCommand));
    public static readonly DependencyProperty NextPageCommandProperty = CommandProperty(nameof(NextPageCommand));
    public static readonly DependencyProperty LastPageCommandProperty = CommandProperty(nameof(LastPageCommand));
    public static readonly DependencyProperty IsPagingEnabledProperty = DependencyProperty.Register(
        nameof(IsPagingEnabled), typeof(bool), typeof(CompactPaginator), new PropertyMetadata(true));
    public static readonly DependencyProperty IsLoadingProperty = DependencyProperty.Register(
        nameof(IsLoading), typeof(bool), typeof(CompactPaginator), new PropertyMetadata(false));

    public IEnumerable? PageSizes { get => (IEnumerable?)GetValue(PageSizesProperty); set => SetValue(PageSizesProperty, value); }
    public int PageSize { get => (int)GetValue(PageSizeProperty); set => SetValue(PageSizeProperty, value); }
    public string RangeLabel { get => (string)GetValue(RangeLabelProperty); set => SetValue(RangeLabelProperty, value); }
    public string TotalLabel { get => (string)GetValue(TotalLabelProperty); set => SetValue(TotalLabelProperty, value); }
    public ICommand? FirstPageCommand { get => (ICommand?)GetValue(FirstPageCommandProperty); set => SetValue(FirstPageCommandProperty, value); }
    public ICommand? PreviousPageCommand { get => (ICommand?)GetValue(PreviousPageCommandProperty); set => SetValue(PreviousPageCommandProperty, value); }
    public ICommand? NextPageCommand { get => (ICommand?)GetValue(NextPageCommandProperty); set => SetValue(NextPageCommandProperty, value); }
    public ICommand? LastPageCommand { get => (ICommand?)GetValue(LastPageCommandProperty); set => SetValue(LastPageCommandProperty, value); }
    public bool IsPagingEnabled { get => (bool)GetValue(IsPagingEnabledProperty); set => SetValue(IsPagingEnabledProperty, value); }
    public bool IsLoading { get => (bool)GetValue(IsLoadingProperty); set => SetValue(IsLoadingProperty, value); }

    private static DependencyProperty CommandProperty(string name) =>
        DependencyProperty.Register(name, typeof(ICommand), typeof(CompactPaginator));

    private void OnOpenPageSizes(object sender, RoutedEventArgs e)
    {
        if (!IsPagingEnabled || PageSizes is null || sender is not Button button)
            return;

        var menu = new ContextMenu { PlacementTarget = button, Placement = PlacementMode.Bottom };
        foreach (var value in PageSizes.Cast<object>().Select(item => Convert.ToInt32(item)))
        {
            var item = new MenuItem
            {
                Header = $"{value} registros por página",
                IsCheckable = true,
                IsChecked = value == PageSize,
                Tag = value
            };
            item.Click += (_, _) => SetCurrentValue(PageSizeProperty, (int)item.Tag);
            menu.Items.Add(item);
        }
        menu.IsOpen = true;
    }
}
