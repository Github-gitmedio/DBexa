using System.Runtime.CompilerServices;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Media;

namespace DBPilot.Presentation.Services;

/// <summary>
/// Traduce propiedades estáticas de controles WPF sin reemplazar bindings. Mantiene el texto
/// original por control para alternar de idioma en caliente y para respetar contenido dinámico.
/// </summary>
public static class UiLocalization
{
    private sealed class PropertyState
    {
        public required string Original { get; set; }
        public required string LastApplied { get; set; }
    }

    private sealed class ElementState
    {
        public Dictionary<DependencyProperty, PropertyState> Properties { get; } = [];
    }

    private static readonly ConditionalWeakTable<DependencyObject, ElementState> States = new();
    private static ILocalizationService? _service;
    private static bool _initialized;

    public static void Initialize(ILocalizationService service)
    {
        if (_initialized)
        {
            if (!ReferenceEquals(_service, service))
            {
                if (_service is not null) _service.LanguageChanged -= OnLanguageChanged;
                _service = service;
                _service.LanguageChanged += OnLanguageChanged;
            }
            return;
        }

        _initialized = true;
        _service = service;
        _service.LanguageChanged += OnLanguageChanged;
        EventManager.RegisterClassHandler(typeof(FrameworkElement), FrameworkElement.LoadedEvent,
            new RoutedEventHandler(OnElementLoaded), handledEventsToo: true);
    }

    public static void RefreshOpenWindows()
    {
        var application = System.Windows.Application.Current;
        if (application is null) return;
        foreach (Window window in application.Windows)
            LocalizeTree(window);
    }

    private static void OnElementLoaded(object sender, RoutedEventArgs e)
    {
        if (sender is FrameworkElement element)
            LocalizeElement(element);
    }

    private static void OnLanguageChanged(object? sender, EventArgs e)
    {
        var dispatcher = System.Windows.Application.Current?.Dispatcher;
        if (dispatcher is null) return;
        if (dispatcher.CheckAccess()) RefreshOpenWindows();
        else _ = dispatcher.BeginInvoke(RefreshOpenWindows);
    }

    private static void LocalizeTree(DependencyObject root)
    {
        if (root is FrameworkElement element)
            LocalizeElement(element);

        var count = VisualTreeHelper.GetChildrenCount(root);
        for (var index = 0; index < count; index++)
            LocalizeTree(VisualTreeHelper.GetChild(root, index));
    }

    private static void LocalizeElement(FrameworkElement element)
    {
        if (_service is null) return;

        if (element is Window window)
            Apply(window, Window.TitleProperty);
        if (element is TextBlock textBlock)
            Apply(textBlock, TextBlock.TextProperty);
        if (element is HeaderedContentControl headeredContent)
            Apply(headeredContent, HeaderedContentControl.HeaderProperty);
        if (element is HeaderedItemsControl headeredItems)
            Apply(headeredItems, HeaderedItemsControl.HeaderProperty);
        if (element is ContentControl contentControl)
            Apply(contentControl, ContentControl.ContentProperty);
        if (element is DataGrid dataGrid)
        {
            foreach (var column in dataGrid.Columns)
                Apply(column, DataGridColumn.HeaderProperty);
        }

        Apply(element, FrameworkElement.ToolTipProperty);
    }

    private static void Apply(DependencyObject element, DependencyProperty property)
    {
        if (_service is null || BindingOperations.IsDataBound(element, property)) return;
        if (element.GetValue(property) is not string current || string.IsNullOrWhiteSpace(current)) return;

        var elementState = States.GetOrCreateValue(element);
        if (!elementState.Properties.TryGetValue(property, out var state))
        {
            state = new PropertyState { Original = current, LastApplied = current };
            elementState.Properties[property] = state;
        }
        else if (!string.Equals(current, state.LastApplied, StringComparison.Ordinal) &&
                 !string.Equals(current, state.Original, StringComparison.Ordinal))
        {
            // El control cambió su contenido por lógica de aplicación: el nuevo valor se
            // convierte en la fuente y no se restaura un literal obsoleto.
            state.Original = current;
        }

        var translated = _service.Translate(state.Original);
        state.LastApplied = translated;
        if (!string.Equals(current, translated, StringComparison.Ordinal))
            element.SetCurrentValue(property, translated);
    }
}
