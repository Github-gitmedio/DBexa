using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Shapes;
using System.Windows.Threading;
using DBPilot.Application.Diagrams;
using DBPilot.Domain.Entities;
using DBPilot.Domain.Enums;
using DBPilot.Presentation.ViewModels;
using MaterialDesignThemes.Wpf;

namespace DBPilot.Presentation.Views;

/// <summary>Canvas ER interactivo con posiciones manuales y conexiones dinámicas.</summary>
public partial class DatabaseDiagramView : UserControl
{
    private const double CardWidth = 310;
    private const double HeaderHeight = 40;
    private const double ColumnHeight = 25;
    private const double ConstraintFooterHeight = 27;
    private const int MaxVisibleColumns = 20;
    private const double HorizontalGap = 160;
    private const double VerticalGap = 92;
    private readonly Dictionary<string, TableLayout> _layouts = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _cards = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Point> _manualPositions = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Size> _manualSizes = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _collapsedTables = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Thumb> _resizeThumbs = new(StringComparer.OrdinalIgnoreCase);
    private readonly Dictionary<string, Border> _columnRows = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _relatedColumnKeys = new(StringComparer.OrdinalIgnoreCase);
    private DatabaseDiagramViewModel? _viewModel;
    private Point? _panStart;
    private double _panHorizontalOffset;
    private double _panVerticalOffset;
    private Point? _tableDragStart;
    private Point _tableDragOrigin;
    private TableLayout? _draggedLayout;
    private Border? _draggedCard;
    private bool _relationshipUpdatePending;
    private ColumnSelection? _selectedColumn;

    public DatabaseDiagramView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Loaded += OnLoaded;
        SizeChanged += (_, _) => RenderMiniMap();
    }

    private async void OnLoaded(object sender, RoutedEventArgs e)
    {
        AttachViewModel(DataContext as DatabaseDiagramViewModel);
        if (_viewModel is { Diagram: null, IsLoading: false })
            await _viewModel.LoadCommand.ExecuteAsync(null);
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e) =>
        AttachViewModel(e.NewValue as DatabaseDiagramViewModel);

    private void AttachViewModel(DatabaseDiagramViewModel? viewModel)
    {
        if (ReferenceEquals(_viewModel, viewModel)) return;
        if (_viewModel is not null) _viewModel.PropertyChanged -= OnViewModelPropertyChanged;
        _viewModel = viewModel;
        if (_viewModel is not null) _viewModel.PropertyChanged += OnViewModelPropertyChanged;
        RenderDiagram();
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        switch (e.PropertyName)
        {
            case nameof(DatabaseDiagramViewModel.Diagram):
            case nameof(DatabaseDiagramViewModel.ErrorMessage):
                Dispatcher.BeginInvoke(RenderDiagram);
                break;
            case nameof(DatabaseDiagramViewModel.SearchText):
                Dispatcher.BeginInvoke(ApplyVisualFilters);
                break;
            case nameof(DatabaseDiagramViewModel.SelectedQualifiedTable):
                Dispatcher.BeginInvoke(() =>
                {
                    UpdateCardSelection();
                    RenderRelationships();
                    RenderMiniMap();
                });
                break;
        }
    }

    private void RenderDiagram()
    {
        if (!IsLoaded || DiagramCanvas is null) return;
        RelationshipCanvas.Children.Clear();
        DiagramCanvas.Children.Clear();
        _layouts.Clear();
        _cards.Clear();
        _resizeThumbs.Clear();
        _columnRows.Clear();
        var result = _viewModel?.Diagram;
        var tables = result?.Tables ?? [];
        var currentKeys = tables.Select(QualifiedName).ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var obsolete in _manualPositions.Keys.Where(key => !currentKeys.Contains(key)).ToArray())
            _manualPositions.Remove(obsolete);
        foreach (var obsolete in _manualSizes.Keys.Where(key => !currentKeys.Contains(key)).ToArray())
            _manualSizes.Remove(obsolete);
        _collapsedTables.RemoveWhere(key => !currentKeys.Contains(key));
        if (_selectedColumn is { } selected && !currentKeys.Contains(selected.Table))
            ClearColumnSelection();
        EmptyState.Visibility = tables.Count == 0 ? Visibility.Visible : Visibility.Collapsed;
        MiniMapBorder.Visibility = tables.Count == 0 ? Visibility.Collapsed : Visibility.Visible;
        if (tables.Count == 0)
        {
            RenderMiniMap();
            return;
        }

        var ordered = OrderTables(tables, result!.Relationships, _viewModel?.SelectedQualifiedTable);
        BuildLayouts(ordered);
        RenderRelationships();
        foreach (var table in ordered) AddTableCard(table);
        ApplyVisualFilters();
        UpdateColumnSelection();
        ApplyZoom();
        RenderMiniMap();
    }

    private static IReadOnlyList<DatabaseTable> OrderTables(IReadOnlyList<DatabaseTable> tables,
        IReadOnlyList<ERRelationship> relationships, string? preferred)
    {
        var byKey = tables.ToDictionary(QualifiedName, StringComparer.OrdinalIgnoreCase);
        var adjacency = byKey.Keys.ToDictionary(key => key,
            _ => new HashSet<string>(StringComparer.OrdinalIgnoreCase), StringComparer.OrdinalIgnoreCase);
        foreach (var relationship in relationships)
        {
            if (!adjacency.ContainsKey(relationship.FromTable) || !adjacency.ContainsKey(relationship.ToTable)) continue;
            adjacency[relationship.FromTable].Add(relationship.ToTable);
            adjacency[relationship.ToTable].Add(relationship.FromTable);
        }
        var roots = byKey.Keys.OrderBy(key => key, StringComparer.OrdinalIgnoreCase).ToList();
        if (!string.IsNullOrWhiteSpace(preferred) && roots.RemoveAll(key =>
                string.Equals(key, preferred, StringComparison.OrdinalIgnoreCase)) > 0)
            roots.Insert(0, preferred);
        var result = new List<DatabaseTable>(tables.Count);
        var visited = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (var root in roots)
        {
            if (!visited.Add(root)) continue;
            var queue = new Queue<string>();
            queue.Enqueue(root);
            while (queue.Count > 0)
            {
                var current = queue.Dequeue();
                result.Add(byKey[current]);
                foreach (var neighbor in adjacency[current].OrderBy(key => key, StringComparer.OrdinalIgnoreCase))
                    if (visited.Add(neighbor)) queue.Enqueue(neighbor);
            }
        }
        return result;
    }

    private void BuildLayouts(IReadOnlyList<DatabaseTable> tables)
    {
        var columns = tables.Count == 1 ? 1 : Math.Clamp((int)Math.Ceiling(Math.Sqrt(tables.Count * 1.25)), 2, 7);
        var rows = (int)Math.Ceiling(tables.Count / (double)columns);
        var rowHeights = new double[rows];
        for (var index = 0; index < tables.Count; index++)
            rowHeights[index / columns] = Math.Max(rowHeights[index / columns], GetDesiredSize(tables[index]).Height);
        var rowOffsets = new double[rows];
        var y = 54d;
        for (var row = 0; row < rows; row++)
        {
            rowOffsets[row] = y;
            y += rowHeights[row] + VerticalGap;
        }
        for (var index = 0; index < tables.Count; index++)
        {
            var table = tables[index];
            var key = QualifiedName(table);
            var fallback = new Point(54 + index % columns * (CardWidth + HorizontalGap), rowOffsets[index / columns]);
            var position = _manualPositions.GetValueOrDefault(key, fallback);
            var size = GetDesiredSize(table);
            _layouts[key] = new TableLayout(position.X, position.Y, size.Width, size.Height, table);
        }
        EnsureWorkspaceBounds();
    }

    private void EnsureWorkspaceBounds()
    {
        var width = _layouts.Count == 0 ? 1200 : _layouts.Values.Max(layout => layout.X + layout.Width) + 320;
        var height = _layouts.Count == 0 ? 760 : _layouts.Values.Max(layout => layout.Y + layout.Height) + 260;
        DiagramWorkspace.Width = Math.Max(1200, width);
        DiagramWorkspace.Height = Math.Max(760, height);
    }

    private void RenderRelationships()
    {
        if (RelationshipCanvas is null) return;
        RelationshipCanvas.Children.Clear();
        var counts = new Dictionary<string, int>(StringComparer.OrdinalIgnoreCase);
        foreach (var relationship in _viewModel?.Diagram?.Relationships ?? [])
        {
            var pair = string.Compare(relationship.FromTable, relationship.ToTable, StringComparison.OrdinalIgnoreCase) <= 0
                ? $"{relationship.FromTable}|{relationship.ToTable}" : $"{relationship.ToTable}|{relationship.FromTable}";
            var offset = counts.GetValueOrDefault(pair);
            counts[pair] = offset + 1;
            AddRelationship(relationship, offset * 11);
        }
    }

    private void ScheduleRelationshipUpdate()
    {
        if (_relationshipUpdatePending) return;
        _relationshipUpdatePending = true;
        Dispatcher.BeginInvoke(() =>
        {
            _relationshipUpdatePending = false;
            RenderRelationships();
            RenderMiniMap();
        }, DispatcherPriority.Render);
    }

    private void AddRelationship(ERRelationship relationship, double routeOffset)
    {
        if (!_layouts.TryGetValue(relationship.FromTable, out var source) ||
            !_layouts.TryGetValue(relationship.ToTable, out var target)) return;
        var points = BuildConnectionPoints(source, target, relationship, routeOffset);
        var selected = IsRelationshipSelected(relationship);
        var searchVisible = IsSearchMatch(relationship.FromTable) || IsSearchMatch(relationship.ToTable);
        var visible = searchVisible && (_selectedColumn is null || selected);
        var line = new Polyline
        {
            Points = new PointCollection(points), StrokeThickness = selected ? 3 : 1.8,
            Opacity = visible ? 1 : _selectedColumn is null ? 0.18 : 0.08, ToolTip = RelationshipToolTip(relationship),
            SnapsToDevicePixels = true, Cursor = Cursors.Help,
            StrokeDashArray = relationship.IsJunctionRelation ? [5, 3] : null
        };
        line.SetResourceReference(Shape.StrokeProperty,
            relationship.IsJunctionRelation || selected ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
        line.MouseEnter += (_, _) => line.StrokeThickness = selected ? 4 : 3;
        line.MouseLeave += (_, _) => line.StrokeThickness = selected ? 3 : 1.8;
        if (selected && _selectedColumn is not null)
        {
            line.StrokeDashArray = [8, 4];
            line.BeginAnimation(Shape.StrokeDashOffsetProperty, new DoubleAnimation
            {
                From = 12,
                To = 0,
                Duration = TimeSpan.FromMilliseconds(750),
                RepeatBehavior = RepeatBehavior.Forever
            });
        }
        RelationshipCanvas.Children.Add(line);
        var sourceMany = relationship.Cardinality is "1:N" or "N:N";
        var targetMany = relationship.Cardinality == "N:N";
        AddCardinalityMarker(points[0], points[1], sourceMany, true, relationship);
        AddCardinalityMarker(points[^1], points[^2], targetMany, relationship.IsOptional, relationship);
        AddEndpointLabel(sourceMany ? "N" : "1", points[0], points[1], relationship);
        AddEndpointLabel(targetMany ? "N" : relationship.IsOptional ? "0..1" : "1",
            points[^1], points[^2], relationship);
        AddRelationshipBadge(relationship, points, visible, selected);
        if (selected && _selectedColumn is { } selectedColumn)
            AddFlowArrow(points, string.Equals(selectedColumn.Table, relationship.ToTable,
                StringComparison.OrdinalIgnoreCase));
    }

    private void AddFlowArrow(IReadOnlyList<Point> points, bool reverse)
    {
        var destination = reverse ? points[0] : points[^1];
        var preceding = reverse ? points[1] : points[^2];
        var direction = destination - preceding;
        if (direction.Length < 0.1) return;
        direction.Normalize();
        var perpendicular = new Vector(-direction.Y, direction.X);
        var tip = destination - direction * 4;
        var basis = tip - direction * 15;
        var arrow = new Polygon
        {
            Points = [tip, basis + perpendicular * 7, basis - perpendicular * 7],
            ToolTip = "Dirección de la relación seleccionada"
        };
        arrow.SetResourceReference(Shape.FillProperty, "DesignTertiaryBrush");
        RelationshipCanvas.Children.Add(arrow);
    }

    private IReadOnlyList<Point> BuildConnectionPoints(TableLayout source, TableLayout target,
        ERRelationship relationship, double routeOffset)
    {
        var (sourceColumn, targetColumn) = ResolveAnchorColumns(relationship);
        var sourceCenter = new Point(source.X + source.Width / 2, source.Y + source.Height / 2);
        var targetCenter = new Point(target.X + target.Width / 2, target.Y + target.Height / 2);
        var dx = targetCenter.X - sourceCenter.X;
        var sameVerticalLane = Math.Abs(dx) < Math.Min(source.Width, target.Width) * 0.55;
        if (!sameVerticalLane)
        {
            var right = dx >= 0;
            var start = new Point(right ? source.X + source.Width : source.X, ColumnAnchorY(source, sourceColumn));
            var end = new Point(right ? target.X : target.X + target.Width, ColumnAnchorY(target, targetColumn));
            var middleX = start.X + (end.X - start.X) / 2 + routeOffset;
            return [start, new Point(middleX, start.Y), new Point(middleX, end.Y), end];
        }
        // Si las tarjetas están una sobre otra, ambas líneas salen por el borde derecho.
        // Así el conector sigue naciendo exactamente en la fila de la columna seleccionada.
        var laneX = Math.Max(source.X + source.Width, target.X + target.Width) + 58 + routeOffset;
        var laneStart = new Point(source.X + source.Width, ColumnAnchorY(source, sourceColumn));
        var laneEnd = new Point(target.X + target.Width, ColumnAnchorY(target, targetColumn));
        return [laneStart, new Point(laneX, laneStart.Y), new Point(laneX, laneEnd.Y), laneEnd];
    }

    private (string SourceColumn, string TargetColumn) ResolveAnchorColumns(ERRelationship relationship)
    {
        var sourceColumns = SplitColumns(relationship.FromColumn);
        var targetColumns = SplitColumns(relationship.ToColumn);
        if (_selectedColumn is not { } selected) return (sourceColumns[0], targetColumns[0]);
        var index = string.Equals(selected.Table, relationship.FromTable, StringComparison.OrdinalIgnoreCase)
            ? Array.FindIndex(sourceColumns, column => string.Equals(column, selected.Column, StringComparison.OrdinalIgnoreCase))
            : string.Equals(selected.Table, relationship.ToTable, StringComparison.OrdinalIgnoreCase)
                ? Array.FindIndex(targetColumns, column => string.Equals(column, selected.Column, StringComparison.OrdinalIgnoreCase))
                : -1;
        if (index < 0) return (sourceColumns[0], targetColumns[0]);
        return (sourceColumns[Math.Min(index, sourceColumns.Length - 1)],
            targetColumns[Math.Min(index, targetColumns.Length - 1)]);
    }

    private void AddCardinalityMarker(Point endpoint, Point inner, bool many, bool optional, ERRelationship relationship)
    {
        var vector = inner - endpoint;
        if (vector.Length < 0.1) return;
        vector.Normalize();
        var perpendicular = new Vector(-vector.Y, vector.X);
        var resource = relationship.IsJunctionRelation ? "DesignTertiaryBrush" : "PrimaryHueMidBrush";
        var basePoint = endpoint + vector * 7;
        if (many)
        {
            AddMarkerLine(endpoint + vector * 2, basePoint + perpendicular * 7, resource);
            AddMarkerLine(endpoint + vector * 2, basePoint - perpendicular * 7, resource);
            AddMarkerLine(endpoint + vector * 2, basePoint, resource);
        }
        else AddMarkerLine(basePoint + perpendicular * 7, basePoint - perpendicular * 7, resource);
        if (!optional) return;
        var circle = new Ellipse { Width = 7, Height = 7, StrokeThickness = 1.6 };
        circle.SetResourceReference(Shape.StrokeProperty, resource);
        circle.SetResourceReference(Shape.FillProperty, "EditorBackground");
        var center = endpoint + vector * 14;
        Canvas.SetLeft(circle, center.X - 3.5);
        Canvas.SetTop(circle, center.Y - 3.5);
        RelationshipCanvas.Children.Add(circle);
    }

    private void AddMarkerLine(Point start, Point end, string resource)
    {
        var line = new Line { X1 = start.X, Y1 = start.Y, X2 = end.X, Y2 = end.Y, StrokeThickness = 1.7 };
        line.SetResourceReference(Shape.StrokeProperty, resource);
        RelationshipCanvas.Children.Add(line);
    }

    private void AddEndpointLabel(string value, Point endpoint, Point inner, ERRelationship relationship)
    {
        var direction = inner - endpoint;
        if (direction.Length > 0.1) direction.Normalize();
        var position = endpoint + direction * 20;
        var text = CreateText(value, 9, FontWeights.SemiBold,
            relationship.IsJunctionRelation ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
        text.ToolTip = RelationshipToolTip(relationship);
        Canvas.SetLeft(text, position.X + (direction.X < 0 ? -23 : 3));
        Canvas.SetTop(text, position.Y - 16);
        RelationshipCanvas.Children.Add(text);
    }

    private void AddRelationshipBadge(ERRelationship relationship, IReadOnlyList<Point> points, bool visible, bool selected)
    {
        var middle = new Point((points[1].X + points[2].X) / 2, (points[1].Y + points[2].Y) / 2);
        var panel = new StackPanel { Orientation = Orientation.Horizontal };
        panel.Children.Add(CreateText(relationship.Cardinality, 9, FontWeights.Bold,
            relationship.IsJunctionRelation ? "DesignTertiaryBrush" : "PrimaryHueMidBrush"));
        if (!string.IsNullOrWhiteSpace(relationship.Name))
        {
            var name = CreateText($"  {relationship.Name}", 9, FontWeights.Normal, "MaterialDesignBodyLight");
            name.MaxWidth = 150;
            panel.Children.Add(name);
        }
        var badge = new Border
        {
            Padding = new Thickness(5, 2, 5, 2), Child = panel, Opacity = visible ? 1 : 0.18,
            BorderThickness = selected ? new Thickness(1) : new Thickness(0),
            ToolTip = RelationshipToolTip(relationship), Cursor = Cursors.Help
        };
        badge.SetResourceReference(Border.BackgroundProperty, "MaterialDesignCardBackground");
        badge.SetResourceReference(Border.BorderBrushProperty,
            relationship.IsJunctionRelation ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
        badge.MouseLeftButtonDown += (_, args) =>
        {
            ClearColumnSelection();
            if (_viewModel is not null) _viewModel.SelectedQualifiedTable = relationship.FromTable;
            args.Handled = true;
        };
        Canvas.SetLeft(badge, middle.X + 6);
        Canvas.SetTop(badge, middle.Y - 13);
        RelationshipCanvas.Children.Add(badge);
    }

    private void AddTableCard(DatabaseTable table)
    {
        var qualified = QualifiedName(table);
        var layout = _layouts[qualified];
        var collapsed = _collapsedTables.Contains(qualified);
        var panel = new StackPanel();
        panel.Children.Add(CreateTableHeader(table, qualified, collapsed));
        if (!collapsed)
        {
            var foreign = table.Constraints.Where(item => item.Type == ConstraintType.ForeignKey)
                .SelectMany(item => item.Columns).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var unique = table.Constraints.Where(item => item.Type == ConstraintType.Unique)
                .SelectMany(item => item.Columns).ToHashSet(StringComparer.OrdinalIgnoreCase);
            var visible = GetVisibleColumns(table);
            foreach (var column in visible)
                panel.Children.Add(CreateColumnRow(qualified, column, foreign.Contains(column.Name), unique.Contains(column.Name)));
            if (table.Columns.Count > visible.Count)
            {
                var remaining = CreateText($"+ {table.Columns.Count - visible.Count} columna(s) más", 9,
                    FontWeights.Normal, "MaterialDesignBodyLight");
                remaining.Margin = new Thickness(34, 5, 8, 5);
                panel.Children.Add(remaining);
            }
            panel.Children.Add(CreateConstraintFooter(table));
        }
        var content = new Grid { ClipToBounds = true };
        content.Children.Add(panel);
        var resizeThumb = new Thumb
        {
            Width = 19,
            Height = 19,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Bottom,
            Cursor = Cursors.SizeNWSE,
            Tag = qualified,
            Template = (ControlTemplate)FindResource("DiagramResizeThumbTemplate"),
            Visibility = Visibility.Collapsed,
            ToolTip = "Arrastre para redimensionar la tabla"
        };
        resizeThumb.DragStarted += OnResizeStarted;
        resizeThumb.DragDelta += OnResizeDelta;
        resizeThumb.DragCompleted += OnResizeCompleted;
        Panel.SetZIndex(resizeThumb, 20);
        content.Children.Add(resizeThumb);
        var card = new Border
        {
            Width = layout.Width, Height = layout.Height, Child = content, BorderThickness = new Thickness(1),
            ClipToBounds = true,
            Cursor = PanModeToggle.IsChecked == true ? Cursors.Hand : Cursors.SizeAll, Tag = qualified,
            ToolTip = $"{qualified}{Environment.NewLine}{table.Columns.Count} columna(s) · arrastre para mover · doble clic para abrir propiedades",
            ContextMenu = CreateTableContextMenu(qualified)
        };
        card.SetResourceReference(Border.BackgroundProperty, "MaterialDesignCardBackground");
        card.PreviewMouseLeftButtonDown += OnTableCardMouseDown;
        card.PreviewMouseMove += OnTableCardMouseMove;
        card.PreviewMouseLeftButtonUp += OnTableCardMouseUp;
        Canvas.SetLeft(card, layout.X);
        Canvas.SetTop(card, layout.Y);
        DiagramCanvas.Children.Add(card);
        _cards[qualified] = card;
        _resizeThumbs[qualified] = resizeThumb;
        ApplyCardVisual(card, qualified);
    }

    private Grid CreateTableHeader(DatabaseTable table, string qualified, bool collapsed)
    {
        var header = new Grid { Height = HeaderHeight, Margin = new Thickness(10, 0, 6, 0) };
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        header.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new PackIcon { Kind = PackIconKind.Table, Width = 16, Height = 16, VerticalAlignment = VerticalAlignment.Center };
        icon.SetResourceReference(Control.ForegroundProperty, "PrimaryHueMidBrush");
        header.Children.Add(icon);
        var name = CreateText(table.Name, 12, FontWeights.SemiBold, "MaterialDesignBody");
        name.Margin = new Thickness(7, 0, 0, 0);
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(name, 1);
        header.Children.Add(name);
        var schema = CreateText(table.Schema, 9, FontWeights.Normal, "MaterialDesignBodyLight");
        schema.VerticalAlignment = VerticalAlignment.Center;
        schema.Margin = new Thickness(5, 0, 7, 0);
        Grid.SetColumn(schema, 2);
        header.Children.Add(schema);
        var expand = new Button
        {
            Width = 25, Height = 25, Padding = new Thickness(4), Background = Brushes.Transparent,
            BorderThickness = new Thickness(0), Cursor = Cursors.Hand,
            ToolTip = collapsed ? "Expandir tabla" : "Contraer tabla",
            Content = new PackIcon { Kind = collapsed ? PackIconKind.ChevronRight : PackIconKind.ChevronDown,
                Width = 15, Height = 15 }
        };
        expand.Click += (_, args) => { ToggleTableCollapsed(qualified); args.Handled = true; };
        Grid.SetColumn(expand, 3);
        header.Children.Add(expand);
        return header;
    }

    private Border CreateColumnRow(string qualifiedTable, DatabaseColumn column, bool isForeignKey, bool isUnique)
    {
        var row = new Grid { Height = ColumnHeight };
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(30) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        row.ColumnDefinitions.Add(new ColumnDefinition { Width = GridLength.Auto });
        var icon = new PackIcon
        {
            Kind = column.IsPrimaryKey ? PackIconKind.KeyVariant : isForeignKey ? PackIconKind.LinkVariant :
                isUnique ? PackIconKind.DiamondOutline : PackIconKind.CircleSmall,
            Width = column.IsPrimaryKey || isForeignKey || isUnique ? 14 : 9,
            Height = column.IsPrimaryKey || isForeignKey || isUnique ? 14 : 9,
            HorizontalAlignment = HorizontalAlignment.Center, VerticalAlignment = VerticalAlignment.Center,
            ToolTip = column.IsPrimaryKey ? "Clave primaria" : isForeignKey ? "Clave foránea" :
                isUnique ? "Columna UNIQUE" : "Columna"
        };
        icon.SetResourceReference(Control.ForegroundProperty,
            column.IsPrimaryKey ? "DesignTertiaryBrush" : isForeignKey ? "PrimaryHueMidBrush" : "MaterialDesignBodyLight");
        row.Children.Add(icon);
        var name = CreateText(column.Name, 10, column.IsPrimaryKey || isForeignKey ? FontWeights.SemiBold : FontWeights.Normal,
            "MaterialDesignBody");
        name.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(name, 1);
        row.Children.Add(name);
        var type = CreateText(column.DataType, 9, FontWeights.Normal, "MaterialDesignBodyLight");
        type.Margin = new Thickness(8, 0, 7, 0);
        type.MaxWidth = 115;
        type.VerticalAlignment = VerticalAlignment.Center;
        Grid.SetColumn(type, 2);
        row.Children.Add(type);
        if (!column.IsNullable)
        {
            var required = CreateText("NN", 8, FontWeights.SemiBold, "MaterialDesignBodyLight");
            required.Margin = new Thickness(0, 0, 8, 0);
            required.VerticalAlignment = VerticalAlignment.Center;
            required.ToolTip = "NOT NULL";
            Grid.SetColumn(required, 3);
            row.Children.Add(required);
        }
        var selection = new ColumnSelection(qualifiedTable, column.Name);
        var border = new Border
        {
            Child = row,
            BorderThickness = new Thickness(0, 1, 0, 0),
            Tag = selection,
            Cursor = Cursors.Hand,
            ToolTip = $"Seleccionar {qualifiedTable}.{column.Name}"
        };
        border.SetResourceReference(Border.BorderBrushProperty, "MaterialDesignDivider");
        border.MouseLeftButtonDown += OnColumnMouseLeftButtonDown;
        _columnRows[ColumnKey(qualifiedTable, column.Name)] = border;
        return border;
    }

    private Border CreateConstraintFooter(DatabaseTable table)
    {
        var counts = table.Constraints.GroupBy(item => item.Type).ToDictionary(group => group.Key, group => group.Count());
        var value = $"PK {counts.GetValueOrDefault(ConstraintType.PrimaryKey)}   " +
                    $"FK {counts.GetValueOrDefault(ConstraintType.ForeignKey)}   " +
                    $"UQ {counts.GetValueOrDefault(ConstraintType.Unique)}   " +
                    $"CHECK {counts.GetValueOrDefault(ConstraintType.Check)}";
        var text = CreateText(value, 8.5, FontWeights.SemiBold, "MaterialDesignBodyLight");
        text.Margin = new Thickness(10, 0, 8, 0);
        text.VerticalAlignment = VerticalAlignment.Center;
        var footer = new Border { Height = ConstraintFooterHeight, Child = text, BorderThickness = new Thickness(0, 1, 0, 0) };
        footer.SetResourceReference(Border.BorderBrushProperty, "MaterialDesignDivider");
        return footer;
    }

    private ContextMenu CreateTableContextMenu(string qualified)
    {
        var menu = new ContextMenu();
        var open = new MenuItem { Header = "Abrir propiedades", Icon = new PackIcon { Kind = PackIconKind.TableEye } };
        open.Click += (_, _) => _viewModel?.NavigateToTable(qualified);
        var toggle = new MenuItem
        {
            Header = _collapsedTables.Contains(qualified) ? "Expandir tabla" : "Contraer tabla",
            Icon = new PackIcon { Kind = _collapsedTables.Contains(qualified) ? PackIconKind.ArrowExpandVertical : PackIconKind.ArrowCollapseVertical }
        };
        toggle.Click += (_, _) => ToggleTableCollapsed(qualified);
        var center = new MenuItem { Header = "Centrar en el canvas", Icon = new PackIcon { Kind = PackIconKind.CrosshairsGps } };
        center.Click += (_, _) => { if (_layouts.TryGetValue(qualified, out var layout)) CenterOn(layout); };
        var reset = new MenuItem { Header = "Restablecer posición", Icon = new PackIcon { Kind = PackIconKind.Restore } };
        reset.Click += (_, _) => { _manualPositions.Remove(qualified); RenderDiagram(); };
        menu.Items.Add(open);
        menu.Items.Add(toggle);
        menu.Items.Add(new Separator());
        menu.Items.Add(center);
        menu.Items.Add(reset);
        return menu;
    }

    private void ToggleTableCollapsed(string qualified)
    {
        if (!_collapsedTables.Add(qualified)) _collapsedTables.Remove(qualified);
        RenderDiagram();
    }

    private void OnResizeStarted(object sender, DragStartedEventArgs e)
    {
        if (sender is not Thumb { Tag: string qualified } || !_cards.TryGetValue(qualified, out var card)) return;
        Panel.SetZIndex(card, 1000);
    }

    private void OnResizeDelta(object sender, DragDeltaEventArgs e)
    {
        if (sender is not Thumb { Tag: string qualified } ||
            !_layouts.TryGetValue(qualified, out var layout) || !_cards.TryGetValue(qualified, out var card)) return;
        var zoom = Math.Max(0.01, ZoomSlider.Value);
        var width = Math.Max(230, layout.Width + e.HorizontalChange / zoom);
        var minimumHeight = _collapsedTables.Contains(qualified) ? HeaderHeight : HeaderHeight + 30;
        var height = Math.Max(minimumHeight, layout.Height + e.VerticalChange / zoom);
        layout.Width = width;
        layout.Height = height;
        card.Width = width;
        card.Height = height;
        _manualSizes[qualified] = new Size(width, height);
        EnsureWorkspaceBounds();
        ScheduleRelationshipUpdate();
    }

    private void OnResizeCompleted(object sender, DragCompletedEventArgs e)
    {
        if (sender is Thumb { Tag: string qualified } && _cards.TryGetValue(qualified, out var card))
            Panel.SetZIndex(card, 1);
        RenderRelationships();
        RenderMiniMap();
    }

    private void OnColumnMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (PanModeToggle.IsChecked == true || sender is not Border { Tag: ColumnSelection selection }) return;
        _selectedColumn = selection;
        _relatedColumnKeys.Clear();
        var relationships = (_viewModel?.Diagram?.Relationships ?? [])
            .Where(relationship => RelationshipContainsColumn(relationship, selection.Table, selection.Column))
            .ToList();
        foreach (var relationship in relationships)
        {
            foreach (var column in SplitColumns(relationship.FromColumn))
                _relatedColumnKeys.Add(ColumnKey(relationship.FromTable, column));
            foreach (var column in SplitColumns(relationship.ToColumn))
                _relatedColumnKeys.Add(ColumnKey(relationship.ToTable, column));
        }
        if (_viewModel is not null)
        {
            _viewModel.SelectedQualifiedTable = selection.Table;
            _viewModel.SelectedRelationshipDescription = relationships.Count == 0
                ? $"{selection.Table}.{selection.Column} · sin relaciones"
                : BuildSelectedFlowDescription(selection, relationships);
        }
        UpdateColumnSelection();
        UpdateCardSelection();
        RenderRelationships();
        e.Handled = true;
    }

    private static string BuildSelectedFlowDescription(ColumnSelection selected,
        IReadOnlyList<ERRelationship> relationships)
    {
        var first = relationships[0];
        var selectedIsSource = string.Equals(selected.Table, first.FromTable, StringComparison.OrdinalIgnoreCase);
        var destinationTable = selectedIsSource ? first.ToTable : first.FromTable;
        var selectedColumns = SplitColumns(selectedIsSource ? first.FromColumn : first.ToColumn);
        var destinationCandidates = SplitColumns(selectedIsSource ? first.ToColumn : first.FromColumn);
        var selectedIndex = Array.FindIndex(selectedColumns, column =>
            string.Equals(column, selected.Column, StringComparison.OrdinalIgnoreCase));
        var destinationColumns = destinationCandidates[Math.Clamp(selectedIndex, 0, destinationCandidates.Length - 1)];
        var suffix = relationships.Count > 1 ? $" · +{relationships.Count - 1} relación(es)" : string.Empty;
        return $"Flujo {first.Cardinality}: {selected.Table}.{selected.Column} → " +
               $"{destinationTable}.({destinationColumns}){suffix}";
    }

    private void ClearColumnSelection()
    {
        _selectedColumn = null;
        _relatedColumnKeys.Clear();
        if (_viewModel is not null) _viewModel.SelectedRelationshipDescription = null;
        UpdateColumnSelection();
        RenderRelationships();
    }

    private void UpdateColumnSelection()
    {
        foreach (var (key, row) in _columnRows)
        {
            var selected = _selectedColumn is { } value &&
                           string.Equals(key, ColumnKey(value.Table, value.Column), StringComparison.OrdinalIgnoreCase);
            var related = !selected && _relatedColumnKeys.Contains(key);
            row.BorderThickness = selected ? new Thickness(4, 1, 0, 0) :
                related ? new Thickness(3, 1, 0, 0) : new Thickness(0, 1, 0, 0);
            row.SetResourceReference(Border.BorderBrushProperty,
                selected ? "DesignTertiaryBrush" : related ? "PrimaryHueMidBrush" : "MaterialDesignDivider");
            row.Opacity = _selectedColumn is null || selected || related ? 1 : 0.55;
        }
    }

    private static bool RelationshipContainsColumn(ERRelationship relationship, string table, string column)
    {
        if (string.Equals(table, relationship.FromTable, StringComparison.OrdinalIgnoreCase) &&
            SplitColumns(relationship.FromColumn).Contains(column, StringComparer.OrdinalIgnoreCase)) return true;
        return string.Equals(table, relationship.ToTable, StringComparison.OrdinalIgnoreCase) &&
               SplitColumns(relationship.ToColumn).Contains(column, StringComparer.OrdinalIgnoreCase);
    }

    private static string[] SplitColumns(string columns) =>
        columns.Split(',', StringSplitOptions.TrimEntries | StringSplitOptions.RemoveEmptyEntries);

    private static string ColumnKey(string table, string column) => $"{table}\u001F{column}";

    private void OnTableCardMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (PanModeToggle.IsChecked == true || sender is not Border { Tag: string qualified } card ||
            IsInsideInteractiveElement(e.OriginalSource as DependencyObject)) return;
        if (!_layouts.TryGetValue(qualified, out var layout)) return;
        ClearColumnSelection();
        if (_viewModel is not null) _viewModel.SelectedQualifiedTable = qualified;
        if (e.ClickCount == 2)
        {
            _viewModel?.NavigateToTable(qualified);
            e.Handled = true;
            return;
        }
        _tableDragStart = e.GetPosition(DiagramWorkspace);
        _tableDragOrigin = new Point(layout.X, layout.Y);
        _draggedLayout = layout;
        _draggedCard = card;
        card.CaptureMouse();
        Panel.SetZIndex(card, 1000);
        e.Handled = true;
    }

    private void OnTableCardMouseMove(object sender, MouseEventArgs e)
    {
        if (_tableDragStart is null || _draggedLayout is null || _draggedCard is null ||
            e.LeftButton != MouseButtonState.Pressed) return;
        var current = e.GetPosition(DiagramWorkspace);
        var x = Math.Max(18, _tableDragOrigin.X + current.X - _tableDragStart.Value.X);
        var y = Math.Max(18, _tableDragOrigin.Y + current.Y - _tableDragStart.Value.Y);
        _draggedLayout.X = x;
        _draggedLayout.Y = y;
        _manualPositions[QualifiedName(_draggedLayout.Table)] = new Point(x, y);
        Canvas.SetLeft(_draggedCard, x);
        Canvas.SetTop(_draggedCard, y);
        EnsureWorkspaceBounds();
        ScheduleRelationshipUpdate();
        e.Handled = true;
    }

    private void OnTableCardMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_draggedCard is null) return;
        _draggedCard.ReleaseMouseCapture();
        Panel.SetZIndex(_draggedCard, 1);
        _tableDragStart = null;
        _draggedLayout = null;
        _draggedCard = null;
        RenderRelationships();
        RenderMiniMap();
        e.Handled = true;
    }

    private static bool IsInsideInteractiveElement(DependencyObject? source)
    {
        for (var current = source; current is not null; current = VisualTreeHelper.GetParent(current))
            if (current is ButtonBase or Thumb || current is Border { Tag: ColumnSelection }) return true;
        return false;
    }

    private void ApplyVisualFilters()
    {
        foreach (var (qualified, card) in _cards)
            card.Opacity = _layouts.TryGetValue(qualified, out var layout) && IsTableMatch(layout.Table) ? 1 : 0.22;
        RenderRelationships();
    }

    private void UpdateCardSelection()
    {
        foreach (var (qualified, card) in _cards) ApplyCardVisual(card, qualified);
    }

    private void ApplyCardVisual(Border card, string qualified)
    {
        var selected = string.Equals(_viewModel?.SelectedQualifiedTable, qualified, StringComparison.OrdinalIgnoreCase);
        card.BorderThickness = selected ? new Thickness(3) : new Thickness(1);
        card.SetResourceReference(Border.BorderBrushProperty, selected ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
        if (_resizeThumbs.TryGetValue(qualified, out var thumb))
            thumb.Visibility = selected && !_collapsedTables.Contains(qualified)
                ? Visibility.Visible : Visibility.Collapsed;
    }

    private bool IsRelationshipSelected(ERRelationship relationship)
    {
        if (_selectedColumn is { } selectedColumn)
            return RelationshipContainsColumn(relationship, selectedColumn.Table, selectedColumn.Column);
        return !string.IsNullOrWhiteSpace(_viewModel?.SelectedQualifiedTable) &&
               (string.Equals(_viewModel.SelectedQualifiedTable, relationship.FromTable, StringComparison.OrdinalIgnoreCase) ||
                string.Equals(_viewModel.SelectedQualifiedTable, relationship.ToTable, StringComparison.OrdinalIgnoreCase));
    }

    private double ColumnAnchorY(TableLayout layout, string columnNames)
    {
        if (_collapsedTables.Contains(QualifiedName(layout.Table))) return layout.Y + HeaderHeight / 2;
        var columnName = columnNames.Split(',')[0].Trim();
        var columns = GetVisibleColumns(layout.Table);
        var index = columns.FindIndex(column => string.Equals(column.Name, columnName, StringComparison.OrdinalIgnoreCase));
        var anchor = layout.Y + HeaderHeight +
                     (index >= 0 ? index * ColumnHeight + ColumnHeight / 2 : layout.Height - 12);
        return Math.Clamp(anchor, layout.Y + HeaderHeight / 2, layout.Y + Math.Max(HeaderHeight / 2, layout.Height - 10));
    }

    private Size GetDesiredSize(DatabaseTable table)
    {
        var key = QualifiedName(table);
        var visibleCount = GetVisibleColumns(table).Count;
        var naturalHeight = HeaderHeight + visibleCount * ColumnHeight +
                            (table.Columns.Count > visibleCount ? 27 : 0) + ConstraintFooterHeight;
        var manual = _manualSizes.GetValueOrDefault(key, new Size(CardWidth, naturalHeight));
        return new Size(Math.Max(230, manual.Width), _collapsedTables.Contains(key)
            ? HeaderHeight
            : Math.Max(HeaderHeight + 30, manual.Height));
    }

    private static List<DatabaseColumn> GetVisibleColumns(DatabaseTable table)
    {
        var ordered = table.Columns.OrderBy(column => column.OrdinalPosition).ToList();
        var visible = ordered.Take(MaxVisibleColumns).ToList();
        var relationshipColumns = table.Constraints
            .Where(constraint => constraint.Type is ConstraintType.PrimaryKey or ConstraintType.ForeignKey or ConstraintType.Unique)
            .SelectMany(constraint => constraint.Columns)
            .ToHashSet(StringComparer.OrdinalIgnoreCase);
        foreach (var column in ordered.Where(column => relationshipColumns.Contains(column.Name)))
            if (visible.All(item => !string.Equals(item.Name, column.Name, StringComparison.OrdinalIgnoreCase)))
                visible.Add(column);
        return visible;
    }

    private bool IsTableMatch(DatabaseTable table)
    {
        var query = _viewModel?.SearchText?.Trim();
        return string.IsNullOrWhiteSpace(query) || QualifiedName(table).Contains(query, StringComparison.OrdinalIgnoreCase) ||
               table.Columns.Any(column => column.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
                                           column.DataType.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
               table.Constraints.Any(constraint => constraint.Name.Contains(query, StringComparison.OrdinalIgnoreCase));
    }

    private bool IsSearchMatch(string qualifiedTable)
    {
        var query = _viewModel?.SearchText?.Trim();
        return string.IsNullOrWhiteSpace(query) ||
               _layouts.TryGetValue(qualifiedTable, out var layout) && IsTableMatch(layout.Table);
    }

    private static string QualifiedName(DatabaseTable table) => $"{table.Schema}.{table.Name}";

    private static string RelationshipToolTip(ERRelationship relationship)
    {
        var actions = string.Join(" · ", new[]
        {
            string.IsNullOrWhiteSpace(relationship.UpdateAction) ? null : $"ON UPDATE {relationship.UpdateAction}",
            string.IsNullOrWhiteSpace(relationship.DeleteAction) ? null : $"ON DELETE {relationship.DeleteAction}"
        }.Where(value => value is not null));
        var bridge = relationship.IsJunctionRelation ? $"{Environment.NewLine}Relación N:N mediante tabla puente" : string.Empty;
        return $"{relationship.Name ?? "Foreign key"} · {relationship.Cardinality}{Environment.NewLine}" +
               $"{relationship.FromTable}.({relationship.FromColumn}) → {relationship.ToTable}.({relationship.ToColumn})" +
               bridge + (actions.Length == 0 ? string.Empty : $"{Environment.NewLine}{actions}");
    }

    private static TextBlock CreateText(string value, double size, FontWeight weight, string resource)
    {
        var text = new TextBlock { Text = value, FontSize = size, FontWeight = weight,
            TextTrimming = TextTrimming.CharacterEllipsis };
        text.SetResourceReference(TextElement.ForegroundProperty, resource);
        return text;
    }

    private void OnRefreshClick(object sender, RoutedEventArgs e)
    {
        if (_viewModel is not null) _ = _viewModel.LoadCommand.ExecuteAsync(null);
    }
    private void OnZoomOutClick(object sender, RoutedEventArgs e) => ZoomSlider.Value -= 0.15;
    private void OnZoomInClick(object sender, RoutedEventArgs e) => ZoomSlider.Value += 0.15;
    private void OnActualSizeClick(object sender, RoutedEventArgs e) => ZoomSlider.Value = 1;
    private void OnFitClick(object sender, RoutedEventArgs e) => FitDiagram();
    private void OnZoomValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) => ApplyZoom();

    private void ApplyZoom()
    {
        if (DiagramWorkspace is null || ZoomSlider is null) return;
        DiagramWorkspace.LayoutTransform = new ScaleTransform(ZoomSlider.Value, ZoomSlider.Value);
        RenderMiniMap();
    }

    private void FitDiagram()
    {
        if (_layouts.Count == 0 || DiagramScroll.ViewportWidth <= 0 || DiagramScroll.ViewportHeight <= 0) return;
        var width = _layouts.Values.Max(layout => layout.X + layout.Width) + 60;
        var height = _layouts.Values.Max(layout => layout.Y + layout.Height) + 60;
        var horizontal = (DiagramScroll.ViewportWidth - 28) / Math.Max(1, width);
        var vertical = (DiagramScroll.ViewportHeight - 28) / Math.Max(1, height);
        ZoomSlider.Value = Math.Clamp(Math.Min(horizontal, vertical), ZoomSlider.Minimum, 1);
        DiagramScroll.ScrollToHome();
    }

    private void OnPreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if ((Keyboard.Modifiers & ModifierKeys.Control) == 0) return;
        ZoomSlider.Value += e.Delta > 0 ? 0.1 : -0.1;
        e.Handled = true;
    }

    private void OnPanModeClick(object sender, RoutedEventArgs e)
    {
        var active = PanModeToggle.IsChecked == true;
        DiagramWorkspace.Cursor = active ? Cursors.Hand : Cursors.Arrow;
        foreach (var card in _cards.Values) card.Cursor = active ? Cursors.Hand : Cursors.SizeAll;
    }

    private void OnWorkspaceMouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        var background = ReferenceEquals(e.OriginalSource, DiagramWorkspace) ||
                         ReferenceEquals(e.OriginalSource, DiagramCanvas) ||
                         ReferenceEquals(e.OriginalSource, RelationshipCanvas);
        if (PanModeToggle.IsChecked != true && !background) return;
        _panStart = e.GetPosition(this);
        _panHorizontalOffset = DiagramScroll.HorizontalOffset;
        _panVerticalOffset = DiagramScroll.VerticalOffset;
        DiagramWorkspace.CaptureMouse();
        DiagramWorkspace.Cursor = Cursors.ScrollAll;
        e.Handled = true;
    }

    private void OnWorkspaceMouseMove(object sender, MouseEventArgs e)
    {
        if (_panStart is null || e.LeftButton != MouseButtonState.Pressed) return;
        var current = e.GetPosition(this);
        DiagramScroll.ScrollToHorizontalOffset(_panHorizontalOffset + _panStart.Value.X - current.X);
        DiagramScroll.ScrollToVerticalOffset(_panVerticalOffset + _panStart.Value.Y - current.Y);
        e.Handled = true;
    }

    private void OnWorkspaceMouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_panStart is null) return;
        _panStart = null;
        DiagramWorkspace.ReleaseMouseCapture();
        DiagramWorkspace.Cursor = PanModeToggle.IsChecked == true ? Cursors.Hand : Cursors.Arrow;
        e.Handled = true;
    }

    private void OnSearchKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Enter || _viewModel is null) return;
        var match = _layouts.Values.FirstOrDefault(layout => IsTableMatch(layout.Table));
        if (match is null) return;
        _viewModel.SelectedQualifiedTable = QualifiedName(match.Table);
        CenterOn(match);
        e.Handled = true;
    }

    private void CenterOn(TableLayout layout)
    {
        var zoom = ZoomSlider.Value;
        DiagramScroll.ScrollToHorizontalOffset((layout.X + layout.Width / 2) * zoom - DiagramScroll.ViewportWidth / 2);
        DiagramScroll.ScrollToVerticalOffset((layout.Y + layout.Height / 2) * zoom - DiagramScroll.ViewportHeight / 2);
    }

    private void OnDiagramScrollChanged(object sender, ScrollChangedEventArgs e) => RenderMiniMap();

    private void RenderMiniMap()
    {
        if (MiniMapCanvas is null) return;
        MiniMapCanvas.Children.Clear();
        if (_layouts.Count == 0 || DiagramWorkspace.Width <= 0 || DiagramWorkspace.Height <= 0) return;
        var scaleX = MiniMapCanvas.Width / DiagramWorkspace.Width;
        var scaleY = MiniMapCanvas.Height / DiagramWorkspace.Height;
        foreach (var layout in _layouts.Values)
        {
            var selected = string.Equals(_viewModel?.SelectedQualifiedTable, QualifiedName(layout.Table),
                StringComparison.OrdinalIgnoreCase);
            var rectangle = new Rectangle { Width = Math.Max(3, layout.Width * scaleX),
                Height = Math.Max(3, layout.Height * scaleY), Opacity = selected ? 0.95 : 0.5 };
            rectangle.SetResourceReference(Shape.FillProperty, selected ? "DesignTertiaryBrush" : "PrimaryHueMidBrush");
            Canvas.SetLeft(rectangle, layout.X * scaleX);
            Canvas.SetTop(rectangle, layout.Y * scaleY);
            MiniMapCanvas.Children.Add(rectangle);
        }
        var extentWidth = Math.Max(1, DiagramScroll.ExtentWidth);
        var extentHeight = Math.Max(1, DiagramScroll.ExtentHeight);
        var viewport = new Rectangle
        {
            Width = Math.Max(10, DiagramScroll.ViewportWidth / extentWidth * MiniMapCanvas.Width),
            Height = Math.Max(10, DiagramScroll.ViewportHeight / extentHeight * MiniMapCanvas.Height),
            StrokeThickness = 1.5, Fill = Brushes.Transparent
        };
        viewport.SetResourceReference(Shape.StrokeProperty, "MaterialDesignBody");
        Canvas.SetLeft(viewport, DiagramScroll.HorizontalOffset / extentWidth * MiniMapCanvas.Width);
        Canvas.SetTop(viewport, DiagramScroll.VerticalOffset / extentHeight * MiniMapCanvas.Height);
        MiniMapCanvas.Children.Add(viewport);
    }

    private void OnMiniMapMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (_layouts.Count == 0) return;
        var point = e.GetPosition(MiniMapCanvas);
        DiagramScroll.ScrollToHorizontalOffset(point.X / MiniMapCanvas.Width * DiagramScroll.ExtentWidth - DiagramScroll.ViewportWidth / 2);
        DiagramScroll.ScrollToVerticalOffset(point.Y / MiniMapCanvas.Height * DiagramScroll.ExtentHeight - DiagramScroll.ViewportHeight / 2);
        e.Handled = true;
    }

    private sealed class TableLayout(double x, double y, double width, double height, DatabaseTable table)
    {
        public double X { get; set; } = x;
        public double Y { get; set; } = y;
        public double Width { get; set; } = width;
        public double Height { get; set; } = height;
        public DatabaseTable Table { get; } = table;
    }

    private sealed record ColumnSelection(string Table, string Column);
}
