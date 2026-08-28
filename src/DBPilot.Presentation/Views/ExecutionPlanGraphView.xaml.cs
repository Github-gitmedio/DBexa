using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Shapes;
using DBPilot.Presentation.ViewModels;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Views;

/// <summary>
/// Mapa y flame graph de EXPLAIN JSON. La visualización usa primitivas WPF para conservar
/// virtualización del resto de la pantalla, respetar el theme y admitir cualquier nodo futuro.
/// </summary>
public partial class ExecutionPlanGraphView : UserControl
{
    private const double NodeWidth = 266;
    private const double NodeHeight = 152;
    private const double ColumnGap = 105;
    private const double RowGap = 42;
    private const double FlameHeight = 62;
    private const double FlameGap = 5;
    private INotifyCollectionChanged? _nodesNotifier;
    private IReadOnlyDictionary<ExecutionPlanNodeViewModel, NodeLayout> _lastLayouts =
        new Dictionary<ExecutionPlanNodeViewModel, NodeLayout>();

    public ExecutionPlanGraphView()
    {
        InitializeComponent();
        Loaded += (_, _) => RenderDiagram();
        SizeChanged += (_, _) => RenderDiagram();
    }

    public static readonly DependencyProperty NodesProperty = DependencyProperty.Register(
        nameof(Nodes), typeof(IEnumerable<ExecutionPlanNodeViewModel>), typeof(ExecutionPlanGraphView),
        new PropertyMetadata(null, OnNodesChanged));
    public static readonly DependencyProperty EmptyMessageProperty = DependencyProperty.Register(
        nameof(EmptyMessage), typeof(string), typeof(ExecutionPlanGraphView),
        new PropertyMetadata("Ejecute Explain para generar el mapa del plan."));
    public static readonly DependencyProperty SearchTextProperty = DependencyProperty.Register(
        nameof(SearchText), typeof(string), typeof(ExecutionPlanGraphView),
        new PropertyMetadata(string.Empty, OnVisualPropertyChanged));
    public static readonly DependencyProperty ZoomProperty = DependencyProperty.Register(
        nameof(Zoom), typeof(double), typeof(ExecutionPlanGraphView),
        new PropertyMetadata(1d, OnVisualPropertyChanged, CoerceZoom));
    public static readonly DependencyProperty IsFlameGraphProperty = DependencyProperty.Register(
        nameof(IsFlameGraph), typeof(bool), typeof(ExecutionPlanGraphView),
        new PropertyMetadata(false, OnVisualPropertyChanged));

    public IEnumerable<ExecutionPlanNodeViewModel>? Nodes
    {
        get => (IEnumerable<ExecutionPlanNodeViewModel>?)GetValue(NodesProperty);
        set => SetValue(NodesProperty, value);
    }
    public string EmptyMessage
    {
        get => (string)GetValue(EmptyMessageProperty);
        set => SetValue(EmptyMessageProperty, value);
    }
    public string SearchText
    {
        get => (string)GetValue(SearchTextProperty);
        set => SetValue(SearchTextProperty, value);
    }
    public double Zoom
    {
        get => (double)GetValue(ZoomProperty);
        set => SetValue(ZoomProperty, value);
    }
    public bool IsFlameGraph
    {
        get => (bool)GetValue(IsFlameGraphProperty);
        set => SetValue(IsFlameGraphProperty, value);
    }

    /// <summary>Calcula un zoom que conserva visible el mapa completo sin ampliarlo innecesariamente.</summary>
    public double CalculateFitZoom()
    {
        if (_lastLayouts.Count == 0 || PlanScroll.ActualWidth <= 0 || PlanScroll.ActualHeight <= 0)
            return 1;

        var contentWidth = _lastLayouts.Values.Max(layout => layout.X + layout.Width) + 28;
        var contentHeight = _lastLayouts.Values.Max(layout => layout.Y + layout.Height) + 26;
        var horizontal = Math.Max(1, PlanScroll.ActualWidth - 18) / Math.Max(1, contentWidth);
        var vertical = Math.Max(1, PlanScroll.ActualHeight - 18) / Math.Max(1, contentHeight);
        return Math.Clamp(Math.Min(1, Math.Min(horizontal, vertical)), 0.35, 1);
    }

    public void ScrollToOrigin()
    {
        Dispatcher.BeginInvoke(() =>
        {
            PlanScroll.ScrollToHorizontalOffset(0);
            PlanScroll.ScrollToVerticalOffset(0);
        });
    }

    private static object CoerceZoom(DependencyObject d, object value) => Math.Clamp((double)value, 0.35, 2.5);

    private static void OnNodesChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        var view = (ExecutionPlanGraphView)d;
        if (view._nodesNotifier is not null)
            view._nodesNotifier.CollectionChanged -= view.OnNodesCollectionChanged;
        view._nodesNotifier = e.NewValue as INotifyCollectionChanged;
        if (view._nodesNotifier is not null)
            view._nodesNotifier.CollectionChanged += view.OnNodesCollectionChanged;
        view.RenderDiagram();
    }

    private static void OnVisualPropertyChanged(DependencyObject d, DependencyPropertyChangedEventArgs e) =>
        ((ExecutionPlanGraphView)d).RenderDiagram();

    private void OnNodesCollectionChanged(object? sender, NotifyCollectionChangedEventArgs e) => RenderDiagram();

    private void RenderDiagram()
    {
        if (!IsLoaded || DiagramCanvas is null)
            return;

        DiagramCanvas.Children.Clear();
        DiagramCanvas.LayoutTransform = new ScaleTransform(Zoom, Zoom);
        var roots = Nodes?.ToList() ?? [];
        EmptyState.Visibility = roots.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MiniMapBorder.Visibility = roots.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (roots.Count == 0)
            return;

        var layouts = IsFlameGraph ? LayoutFlameGraph(roots) : LayoutOperatorMap(roots);
        _lastLayouts = layouts;
        if (!IsFlameGraph)
            foreach (var root in roots)
                AddConnectors(root, layouts);
        foreach (var root in roots)
            AddNodeCards(root, layouts, IsFlameGraph);
        RenderMiniMap();
    }

    private Dictionary<ExecutionPlanNodeViewModel, NodeLayout> LayoutOperatorMap(
        IReadOnlyList<ExecutionPlanNodeViewModel> roots)
    {
        var layouts = new Dictionary<ExecutionPlanNodeViewModel, NodeLayout>();
        var leaf = 0;
        var maxDepth = 0;
        foreach (var root in roots)
            LayoutTreeNode(root, 0, ref leaf, ref maxDepth, layouts);

        DiagramCanvas.Width = Math.Max(Math.Max(ActualWidth / Zoom, 700), 56 + ((maxDepth + 1) * (NodeWidth + ColumnGap)));
        DiagramCanvas.Height = Math.Max(Math.Max(ActualHeight / Zoom, 300), 52 + (Math.Max(1, leaf) * (NodeHeight + RowGap)));
        return layouts;
    }

    private static double LayoutTreeNode(ExecutionPlanNodeViewModel node, int depth, ref int leaf, ref int maxDepth,
        IDictionary<ExecutionPlanNodeViewModel, NodeLayout> layouts)
    {
        maxDepth = Math.Max(maxDepth, depth);
        var x = 28 + (depth * (NodeWidth + ColumnGap));
        double y;
        if (node.Children.Count == 0)
        {
            y = 26 + (leaf++ * (NodeHeight + RowGap));
        }
        else
        {
            var childYs = new List<double>(node.Children.Count);
            foreach (var child in node.Children)
                childYs.Add(LayoutTreeNode(child, depth + 1, ref leaf, ref maxDepth, layouts));
            y = childYs.Average();
        }
        layouts[node] = new NodeLayout(x, y, NodeWidth, NodeHeight);
        return y;
    }

    private Dictionary<ExecutionPlanNodeViewModel, NodeLayout> LayoutFlameGraph(
        IReadOnlyList<ExecutionPlanNodeViewModel> roots)
    {
        var layouts = new Dictionary<ExecutionPlanNodeViewModel, NodeLayout>();
        var width = Math.Max(1_100, ActualWidth / Zoom - 48);
        var y = 24d;
        var maxDepth = 0;
        foreach (var root in roots)
        {
            LayoutFlameNode(root, 24, y, width, 0, layouts, ref maxDepth);
            y += (maxDepth + 2) * (FlameHeight + FlameGap);
        }
        DiagramCanvas.Width = width + 48;
        DiagramCanvas.Height = Math.Max(300, y + 24);
        return layouts;
    }

    private static void LayoutFlameNode(ExecutionPlanNodeViewModel node, double x, double y, double width, int depth,
        IDictionary<ExecutionPlanNodeViewModel, NodeLayout> layouts, ref int maxDepth)
    {
        maxDepth = Math.Max(maxDepth, depth);
        layouts[node] = new NodeLayout(x, y, Math.Max(2, width), FlameHeight);
        if (node.Children.Count == 0)
            return;

        var weights = node.Children.Select(child => Math.Max(0.0001,
            node.HasActualStatistics ? child.EffectiveTime : child.TotalCost)).ToArray();
        var total = weights.Sum();
        var currentX = x;
        for (var i = 0; i < node.Children.Count; i++)
        {
            var childWidth = i == node.Children.Count - 1
                ? x + width - currentX
                : width * weights[i] / total;
            LayoutFlameNode(node.Children[i], currentX, y + FlameHeight + FlameGap,
                childWidth, depth + 1, layouts, ref maxDepth);
            currentX += childWidth;
        }
    }

    private void AddConnectors(ExecutionPlanNodeViewModel parent,
        IReadOnlyDictionary<ExecutionPlanNodeViewModel, NodeLayout> layouts)
    {
        var parentLayout = layouts[parent];
        foreach (var child in parent.Children)
        {
            var childLayout = layouts[child];
            var startX = parentLayout.X + parentLayout.Width;
            var startY = parentLayout.Y + (parentLayout.Height / 2);
            var endX = childLayout.X;
            var endY = childLayout.Y + (childLayout.Height / 2);
            var elbowX = startX + ((endX - startX) / 2);
            AddLine(startX, startY, elbowX, startY, child.IsCriticalPath);
            AddLine(elbowX, startY, elbowX, endY, child.IsCriticalPath);
            AddLine(elbowX, endY, endX, endY, child.IsCriticalPath);
            AddArrow(startX + 3, startY, child.IsCriticalPath);
            AddConnectors(child, layouts);
        }
    }

    private void AddLine(double x1, double y1, double x2, double y2, bool critical)
    {
        var line = new Line
        {
            X1 = x1, Y1 = y1, X2 = x2, Y2 = y2,
            StrokeThickness = critical ? 4 : 2, SnapsToDevicePixels = true
        };
        line.SetResourceReference(Shape.StrokeProperty, critical ? "DesignTertiaryBrush" : "MaterialDesignDivider");
        DiagramCanvas.Children.Add(line);
    }

    private void AddArrow(double x, double y, bool critical)
    {
        var arrow = new Polygon { Points = [new Point(x, y), new Point(x + 12, y - 7), new Point(x + 12, y + 7)] };
        arrow.SetResourceReference(Shape.FillProperty, critical ? "DesignTertiaryBrush" : "MaterialDesignDivider");
        DiagramCanvas.Children.Add(arrow);
    }

    private void AddNodeCards(ExecutionPlanNodeViewModel node,
        IReadOnlyDictionary<ExecutionPlanNodeViewModel, NodeLayout> layouts, bool compact)
    {
        var layout = layouts[node];
        var card = CreateNodeCard(node, layout.Width, layout.Height, compact);
        Canvas.SetLeft(card, layout.X);
        Canvas.SetTop(card, layout.Y);
        DiagramCanvas.Children.Add(card);
        foreach (var child in node.Children)
            AddNodeCards(child, layouts, compact);
    }

    private Border CreateNodeCard(ExecutionPlanNodeViewModel node, double width, double height, bool compact)
    {
        var matches = string.IsNullOrWhiteSpace(SearchText) ||
                      node.SearchableText.Contains(SearchText.Trim(), StringComparison.OrdinalIgnoreCase);
        var panel = new StackPanel { Margin = compact ? new Thickness(6, 4, 6, 3) : new Thickness(10, 8, 10, 8) };
        var header = new DockPanel();
        var percent = Text($"{node.ImpactPercentage:N1}%", compact ? 9 : 10, FontWeights.Bold,
            node.IsCriticalPath ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
        DockPanel.SetDock(percent, Dock.Right);
        header.Children.Add(percent);
        var icon = new PackIcon { Kind = GetIconKind(node), Width = 18, Height = 18, Margin = new Thickness(0, 0, 7, 0) };
        icon.SetResourceReference(Control.ForegroundProperty, GetAccentResource(node));
        DockPanel.SetDock(icon, Dock.Left);
        header.Children.Add(icon);
        header.Children.Add(Text(node.NodeType, compact ? 10 : 13, FontWeights.SemiBold, "MaterialDesignBody"));
        panel.Children.Add(header);
        panel.Children.Add(Text(node.QualifiedRelation ?? node.Index ?? "Resultado PostgreSQL", compact ? 9 : 11,
            FontWeights.Normal, "MaterialDesignBody"));
        if (!compact)
        {
            if (!string.IsNullOrWhiteSpace(node.Index) && node.Relation is not null)
                panel.Children.Add(Text(node.Index, 10, FontWeights.Normal, "PrimaryHueMidBrush"));
            panel.Children.Add(Text(node.HasActualStatistics
                    ? $"Tiempo: {node.ActualTime:N2} ms   Filas: {node.ActualRows:N0}/{node.EstimatedRows:N0}"
                    : $"Filas estimadas: {node.EstimatedRows:N0}",
                10, FontWeights.Normal, "MaterialDesignBodyLight"));
            panel.Children.Add(Text($"Costo: {node.TotalCost:N2}   Loops: {node.Loops:N0}", 10,
                FontWeights.Normal, "MaterialDesignBodyLight"));
            if (!string.IsNullOrWhiteSpace(node.Warning))
            {
                var warning = Text(node.Warning, 10, FontWeights.Normal, "MaterialDesignValidationErrorBrush");
                warning.TextWrapping = TextWrapping.Wrap;
                warning.TextTrimming = TextTrimming.CharacterEllipsis;
                warning.MaxHeight = 29;
                panel.Children.Add(warning);
            }
        }

        var card = new Border
        {
            Width = width,
            Height = height,
            BorderThickness = node.IsCriticalPath || matches && !string.IsNullOrWhiteSpace(SearchText)
                ? new Thickness(3)
                : new Thickness(2, 1, 1, 1),
            Child = panel,
            Opacity = matches ? 1 : 0.28,
            ToolTip = string.IsNullOrWhiteSpace(node.Details) ? node.Metrics : $"{node.Metrics}{Environment.NewLine}{node.Details}"
        };
        card.SetResourceReference(Border.BackgroundProperty, "MaterialDesignCardBackground");
        card.SetResourceReference(Border.BorderBrushProperty, GetAccentResource(node));
        return card;
    }

    private void RenderMiniMap()
    {
        MiniMapCanvas.Children.Clear();
        if (_lastLayouts.Count == 0 || DiagramCanvas.Width <= 0 || DiagramCanvas.Height <= 0)
            return;
        var sx = MiniMapCanvas.Width / DiagramCanvas.Width;
        var sy = MiniMapCanvas.Height / DiagramCanvas.Height;
        foreach (var (node, layout) in _lastLayouts)
        {
            var rectangle = new Rectangle
            {
                Width = Math.Max(2, layout.Width * sx),
                Height = Math.Max(2, layout.Height * sy),
                Opacity = node.IsCriticalPath ? 0.95 : 0.55
            };
            rectangle.SetResourceReference(Shape.FillProperty, node.IsCriticalPath ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
            Canvas.SetLeft(rectangle, layout.X * sx);
            Canvas.SetTop(rectangle, layout.Y * sy);
            MiniMapCanvas.Children.Add(rectangle);
        }

        var extentWidth = Math.Max(1, PlanScroll.ExtentWidth);
        var extentHeight = Math.Max(1, PlanScroll.ExtentHeight);
        var viewport = new Rectangle
        {
            Width = Math.Max(8, PlanScroll.ViewportWidth / extentWidth * MiniMapCanvas.Width),
            Height = Math.Max(8, PlanScroll.ViewportHeight / extentHeight * MiniMapCanvas.Height),
            StrokeThickness = 2,
            Fill = Brushes.Transparent
        };
        viewport.SetResourceReference(Shape.StrokeProperty, "MaterialDesignBody");
        Canvas.SetLeft(viewport, PlanScroll.HorizontalOffset / extentWidth * MiniMapCanvas.Width);
        Canvas.SetTop(viewport, PlanScroll.VerticalOffset / extentHeight * MiniMapCanvas.Height);
        MiniMapCanvas.Children.Add(viewport);
    }

    private void OnPlanScrollChanged(object sender, ScrollChangedEventArgs e)
    {
        if (MiniMapBorder.Visibility == Visibility.Visible)
            RenderMiniMap();
    }

    private static TextBlock Text(string value, double size, FontWeight weight, string foregroundResource)
    {
        var text = new TextBlock
        {
            Text = value, FontSize = size, FontWeight = weight,
            TextTrimming = TextTrimming.CharacterEllipsis, TextWrapping = TextWrapping.NoWrap,
            Margin = new Thickness(0, 1, 0, 1)
        };
        text.SetResourceReference(TextElement.ForegroundProperty, foregroundResource);
        return text;
    }

    private static string GetAccentResource(ExecutionPlanNodeViewModel node)
    {
        if (node.IsCriticalPath) return "DesignTertiaryBrush";
        if (!string.IsNullOrWhiteSpace(node.Warning)) return "MaterialDesignValidationErrorBrush";
        return "PrimaryHueMidBrush";
    }

    private static PackIconKind GetIconKind(ExecutionPlanNodeViewModel node)
    {
        if (node.NodeType.Contains("Index Only", StringComparison.OrdinalIgnoreCase)) return PackIconKind.TableSearch;
        if (node.NodeType.Contains("Index", StringComparison.OrdinalIgnoreCase)) return PackIconKind.Magnify;
        if (node.NodeType.Contains("Seq Scan", StringComparison.OrdinalIgnoreCase)) return PackIconKind.TableLarge;
        if (node.NodeType.Contains("Bitmap", StringComparison.OrdinalIgnoreCase)) return PackIconKind.ViewGridOutline;
        if (node.NodeType.Contains("Join", StringComparison.OrdinalIgnoreCase) || node.NodeType.Contains("Loop", StringComparison.OrdinalIgnoreCase)) return PackIconKind.SitemapOutline;
        if (node.NodeType.Contains("Aggregate", StringComparison.OrdinalIgnoreCase)) return PackIconKind.ChartBarStacked;
        if (node.NodeType.Contains("Sort", StringComparison.OrdinalIgnoreCase)) return PackIconKind.Sort;
        if (node.NodeType.Contains("Gather", StringComparison.OrdinalIgnoreCase)) return PackIconKind.CallMerge;
        if (node.NodeType.Contains("Modify", StringComparison.OrdinalIgnoreCase) || node.NodeType.Contains("Insert", StringComparison.OrdinalIgnoreCase) || node.NodeType.Contains("Update", StringComparison.OrdinalIgnoreCase) || node.NodeType.Contains("Delete", StringComparison.OrdinalIgnoreCase)) return PackIconKind.DatabaseEditOutline;
        if (node.NodeType.Contains("Result", StringComparison.OrdinalIgnoreCase)) return PackIconKind.CheckCircleOutline;
        return PackIconKind.Play;
    }

    private readonly record struct NodeLayout(double X, double Y, double Width, double Height);
}
