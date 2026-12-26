using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>星图里一个节点的布局结果（世界坐标）。</summary>
internal sealed class StarMapNodeLayout
{
    public StarMapNode Node { get; init; } = null!;
    public Rect Bounds { get; init; }
    public bool IsRoot { get; init; }
    public string Key => Node.KeyOrDefault;
}

/// <summary>星图里一条连接线的布局结果（世界坐标）与世界空间几何。</summary>
internal sealed class StarMapEdgeLayout
{
    public StarMapLaneKind Kind { get; init; }
    public string FromKey { get; init; } = string.Empty;
    public string ToKey { get; init; } = string.Empty;
    public Point Start { get; init; }
    public Point Control1 { get; init; }
    public Point Control2 { get; init; }
    public Point End { get; init; }
    public Geometry Geometry { get; init; } = null!;
    public bool IsRootEdge { get; init; }
}

/// <summary>一条关系泳道（前置 / 可选 / 不兼容 / 内嵌 / 被依赖）。</summary>
internal sealed class StarMapLaneBand
{
    public StarMapLaneKind Kind { get; init; }
    public Rect Bounds { get; init; }
    public int Count { get; init; }
    public string Label { get; init; } = string.Empty;
}

/// <summary>
/// 依赖星图：深色画布 + 根项目节点 + 按关系分组的依赖泳道 + 贝塞尔连接线。
/// 支持滚轮缩放、拖拽平移、点击节点打开项目；纯自绘（不依赖子控件），
/// 因此可以在无头测试里直接对布局 / 命中检测 / 点击事件做确定性断言。
/// </summary>
public sealed class StarMapView : Control
{
    private const double Pad = 20;
    private const double RootWidth = 208;
    private const double RootHeight = 84;
    private const double RootGap = 48;
    private const double NodeWidth = 168;
    private const double NodeHeight = 52;
    private const double NodeGapX = 12;
    private const double NodeGapY = 10;
    private const double LanePadX = 14;
    private const double LaneHeader = 34;
    private const double LanePadBottom = 12;
    private const double LaneGap = 10;
    private const int ColumnsPerRow = 4;
    private const double SurfaceRadius = 16;

    internal const double MinZoom = 0.5;
    internal const double MaxZoom = 2.0;
    private const double MinFitZoom = 0.72;

    private const double LaneWidth = LanePadX * 2 + ColumnsPerRow * NodeWidth + (ColumnsPerRow - 1) * NodeGapX;
    internal const double WorldWidth = Pad + RootWidth + RootGap + LaneWidth + Pad;

    // 固定的深色星图配色：不跟随浅色主题，像一块独立的「夜空」画布。
    private static readonly Color TitleColor = Color.Parse("#EEF4FF");
    private static readonly Color DimTitleColor = Color.Parse("#C7D6EF");
    private static readonly Color RootFillTop = Color.Parse("#203A66");
    private static readonly Color RootFillBottom = Color.Parse("#12223D");
    private static readonly Color RootBorderColor = Color.Parse("#7EB0FF");
    private static readonly Color RootSubColor = Color.Parse("#B7CFF7");
    private static readonly Color NodeFillColor = Color.Parse("#152238");
    private static readonly Color NodeHoverColor = Color.Parse("#1D3050");
    private static readonly Color SurfaceBorderColor = Color.Parse("#2B3D5E");
    private static readonly Color StarColor = Color.Parse("#FFFFFF");

    private static readonly Color RequiredColor = Color.Parse("#5B9DFF");
    private static readonly Color OptionalColor = Color.Parse("#F5B955");
    private static readonly Color IncompatibleColor = Color.Parse("#F87171");
    private static readonly Color EmbeddedColor = Color.Parse("#34D399");
    private static readonly Color DependentColor = Color.Parse("#C084FC");

    private static readonly LinearGradientBrush BackdropBrush = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.Parse("#0A1120"), 0),
            new GradientStop(Color.Parse("#0E1A30"), 0.52),
            new GradientStop(Color.Parse("#0B1427"), 1),
        },
    };

    private static readonly RadialGradientBrush BlueGlow = new()
    {
        Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0x44, 0x3B, 0x82, 0xF6), 0),
            new GradientStop(Color.FromArgb(0x14, 0x3B, 0x82, 0xF6), 0.55),
            new GradientStop(Color.FromArgb(0x00, 0x3B, 0x82, 0xF6), 1),
        },
    };

    private static readonly RadialGradientBrush VioletGlow = new()
    {
        Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
        RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(Color.FromArgb(0x3A, 0x8B, 0x5C, 0xF6), 0),
            new GradientStop(Color.FromArgb(0x10, 0x8B, 0x5C, 0xF6), 0.55),
            new GradientStop(Color.FromArgb(0x00, 0x8B, 0x5C, 0xF6), 1),
        },
    };

    private static readonly LinearGradientBrush RootBodyBrush = new()
    {
        StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
        EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
        GradientStops =
        {
            new GradientStop(RootFillTop, 0),
            new GradientStop(RootFillBottom, 1),
        },
    };

    private static readonly IBrush NodeBodyBrush = new SolidColorBrush(NodeFillColor);
    private static readonly IBrush NodeHoverBrush = new SolidColorBrush(NodeHoverColor);
    private static readonly IBrush TitleBrush = new SolidColorBrush(TitleColor);
    private static readonly IBrush RootSubBrush = new SolidColorBrush(RootSubColor);
    private static readonly IPen SurfaceBorderPen = new Pen(new SolidColorBrush(SurfaceBorderColor), 1);
    private static readonly IPen RootBorderPen = new Pen(new SolidColorBrush(RootBorderColor), 1.3);

    private static readonly StarPoint[] Stars = CreateStars();
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);

    private StarMapGraph? _graph;
    private readonly List<StarMapNodeLayout> _nodes = new();
    private readonly List<StarMapEdgeLayout> _edges = new();
    private readonly List<StarMapLaneBand> _laneBands = new();
    private readonly Dictionary<string, Bitmap> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _iconRequests = new(StringComparer.OrdinalIgnoreCase);
    private int _iconGeneration;

    private double _viewWidth;
    private double _viewHeight;
    private double _layoutWidth;
    private double _layoutHeight;
    private StarMapGraph? _layoutGraph;
    private bool _layoutValid;
    private Rect _world;

    private double _zoom = 1;
    private double _panX;
    private double _panY;
    private bool _userAdjusted;
    private double _lastNotifiedZoom = double.NaN;

    private string? _hoverKey;
    private Point? _pressPoint;
    private bool _dragging;
    private bool _pressedOnNode;

    public StarMapView()
    {
        ClipToBounds = true;
        Focusable = true;
    }

    /// <summary>当前依赖图；赋值后自动布局、加载图标并在允许时自动适配视口。</summary>
    internal StarMapGraph? Graph
    {
        get => _graph;
        set
        {
            if (ReferenceEquals(_graph, value)) return;
            _graph = value;
            _icons.Clear();
            _iconRequests.Clear();
            _iconGeneration++;
            _hoverKey = null;
            _userAdjusted = false;
            _layoutValid = false;
            _layoutGraph = null;
            if (_viewWidth > 1 && _viewHeight > 1) BuildLayout(_viewWidth, _viewHeight);
            // 异步图在首次布局之后才到达时，BuildLayout/ApplyFit 会改变自动适配缩放，必须同步通知外部读数。
            NotifyZoomIfChanged();
            LoadIcons(value);
            InvalidateVisual();
        }
    }

    internal double Zoom => _zoom;
    internal bool IsUserAdjusted => _userAdjusted;
    internal bool IsAutoFit => !_userAdjusted;
    internal Rect WorldBounds => _world;
    internal IReadOnlyList<StarMapNodeLayout> NodeLayouts => _nodes;
    internal IReadOnlyList<StarMapEdgeLayout> EdgeLayouts => _edges;
    internal IReadOnlyList<StarMapLaneBand> LaneBands => _laneBands;
    internal bool HasIcon(string key) => _icons.ContainsKey(key);
    internal int IconCount => _icons.Count;
    internal string? HoverKey => _hoverKey;

    /// <summary>点击了可打开的节点（非根节点且带项目 id）。</summary>
    internal event EventHandler<StarMapNode>? NodeActivated;

    /// <summary>缩放比例变化（按钮、滚轮或自动适配）。</summary>
    internal event EventHandler? ZoomChanged;

    private double ViewWidth => _viewWidth > 1 ? _viewWidth : Bounds.Width;
    private double ViewHeight => _viewHeight > 1 ? _viewHeight : Bounds.Height;

    internal static Color LaneAccent(StarMapLaneKind kind) => kind switch
    {
        StarMapLaneKind.Required => RequiredColor,
        StarMapLaneKind.Optional => OptionalColor,
        StarMapLaneKind.Incompatible => IncompatibleColor,
        StarMapLaneKind.Embedded => EmbeddedColor,
        _ => DependentColor,
    };

    internal static string LaneLabel(StarMapLaneKind kind) => kind switch
    {
        StarMapLaneKind.Required => L.T("Download.Detail.StarMap.Lane.Required", "前置"),
        StarMapLaneKind.Optional => L.T("Download.Detail.StarMap.Lane.Optional", "可选"),
        StarMapLaneKind.Incompatible => L.T("Download.Detail.StarMap.Lane.Incompatible", "不兼容"),
        StarMapLaneKind.Embedded => L.T("Download.Detail.StarMap.Lane.Embedded", "内嵌"),
        _ => L.T("Download.Detail.StarMap.Lane.Dependent", "被依赖"),
    };

    protected override Size MeasureOverride(Size availableSize)
    {
        double width = double.IsInfinity(availableSize.Width) ? 720 : availableSize.Width;
        double height = double.IsInfinity(availableSize.Height) ? 420 : availableSize.Height;
        return new Size(Math.Max(0, width), Math.Max(0, height));
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        Size arranged = base.ArrangeOverride(finalSize);
        _viewWidth = finalSize.Width;
        _viewHeight = finalSize.Height;
        BuildLayout(finalSize.Width, finalSize.Height);
        NotifyZoomIfChanged();
        return arranged;
    }

    private void NotifyZoomIfChanged()
    {
        if (double.IsNaN(_lastNotifiedZoom) || Math.Abs(_lastNotifiedZoom - _zoom) > 0.0005)
        {
            _lastNotifiedZoom = _zoom;
            ZoomChanged?.Invoke(this, EventArgs.Empty);
        }
    }

    private void EnsureLayout()
    {
        double width = ViewWidth;
        double height = ViewHeight;
        if (width <= 1 || height <= 1) return;
        if (_layoutValid && ReferenceEquals(_layoutGraph, _graph) &&
            Math.Abs(_layoutWidth - width) < 0.5 && Math.Abs(_layoutHeight - height) < 0.5)
        {
            return;
        }
        BuildLayout(width, height);
    }

    private void BuildLayout(double viewWidth, double viewHeight)
    {
        _viewWidth = viewWidth;
        _viewHeight = viewHeight;
        _layoutWidth = viewWidth;
        _layoutHeight = viewHeight;
        _layoutGraph = _graph;
        _layoutValid = true;
        _nodes.Clear();
        _edges.Clear();
        _laneBands.Clear();

        StarMapGraph? graph = _graph;
        if (graph?.Root is null)
        {
            _world = new Rect(0, 0, Math.Max(viewWidth, 320), Math.Max(viewHeight, 180));
            return;
        }

        double laneX = Pad + RootWidth + RootGap;
        double y = Pad;
        var lanes = new List<(StarMapLaneKind Kind, double Top, double Height, List<StarMapNode> Nodes)>();
        foreach (StarMapLaneKind kind in Enum.GetValues<StarMapLaneKind>())
        {
            List<StarMapNode> laneNodes = graph.NodesInLane(kind).ToList();
            if (laneNodes.Count == 0) continue;
            int rows = (laneNodes.Count + ColumnsPerRow - 1) / ColumnsPerRow;
            double laneHeight = LaneHeader + rows * NodeHeight + Math.Max(0, rows - 1) * NodeGapY + LanePadBottom;
            lanes.Add((kind, y, laneHeight, laneNodes));
            _laneBands.Add(new StarMapLaneBand
            {
                Kind = kind,
                Bounds = new Rect(laneX, y, LaneWidth, laneHeight),
                Count = laneNodes.Count,
                Label = LaneLabel(kind),
            });
            for (int i = 0; i < laneNodes.Count; i++)
            {
                int column = i % ColumnsPerRow;
                int row = i / ColumnsPerRow;
                double nx = laneX + LanePadX + column * (NodeWidth + NodeGapX);
                double ny = y + LaneHeader + row * (NodeHeight + NodeGapY);
                _nodes.Add(new StarMapNodeLayout
                {
                    Node = laneNodes[i],
                    Bounds = new Rect(nx, ny, NodeWidth, NodeHeight),
                    IsRoot = false,
                });
            }
            y += laneHeight + LaneGap;
        }

        double lanesBottom = lanes.Count > 0 ? y - LaneGap : Pad;
        double worldHeight = Math.Max(lanesBottom + Pad, RootHeight + Pad * 2);
        _world = new Rect(0, 0, WorldWidth, worldHeight);

        double rootY = (worldHeight - RootHeight) / 2;
        var rootLayout = new StarMapNodeLayout
        {
            Node = graph.Root,
            Bounds = new Rect(Pad, rootY, RootWidth, RootHeight),
            IsRoot = true,
        };
        _nodes.Insert(0, rootLayout);

        var byKey = new Dictionary<string, StarMapNodeLayout>(StringComparer.OrdinalIgnoreCase);
        foreach (StarMapNodeLayout layout in _nodes) byKey[layout.Key] = layout;

        string? rootKey = rootLayout.Key;
        IEnumerable<StarMapEdge> edges;
        if (graph.Edges.Count > 0)
        {
            edges = graph.Edges;
        }
        else
        {
            edges = _nodes.Where(layout => !layout.IsRoot && !string.Equals(layout.Key, rootKey, StringComparison.OrdinalIgnoreCase))
                .Select(layout => new StarMapEdge { FromKey = rootKey, ToKey = layout.Key, Kind = layout.Node.Lane })
                .ToList();
        }

        foreach (StarMapEdge edge in edges)
        {
            if (edge is null) continue;
            if (!byKey.TryGetValue(edge.FromKey ?? string.Empty, out StarMapNodeLayout? from)) continue;
            if (!byKey.TryGetValue(edge.ToKey ?? string.Empty, out StarMapNodeLayout? to)) continue;
            if (ReferenceEquals(from, to)) continue;

            Point start;
            Point end;
            Point c1;
            Point c2;
            if (from.IsRoot || to.Bounds.Left >= from.Bounds.Right)
            {
                start = new Point(from.Bounds.Right, from.Bounds.Center.Y);
                end = new Point(to.Bounds.Left, to.Bounds.Center.Y);
                double bend = Math.Max(22, (end.X - start.X) * 0.46);
                c1 = new Point(start.X + bend, start.Y);
                c2 = new Point(end.X - bend, end.Y);
            }
            else if (to.Bounds.Right <= from.Bounds.Left)
            {
                start = new Point(from.Bounds.Left, from.Bounds.Center.Y);
                end = new Point(to.Bounds.Right, to.Bounds.Center.Y);
                double bend = Math.Max(22, (start.X - end.X) * 0.46);
                c1 = new Point(start.X - bend, start.Y);
                c2 = new Point(end.X + bend, end.Y);
            }
            else
            {
                start = new Point(from.Bounds.Center.X, from.Bounds.Bottom);
                end = new Point(to.Bounds.Center.X, to.Bounds.Top);
                c1 = new Point(start.X, start.Y + 34);
                c2 = new Point(end.X, end.Y - 34);
            }

            var geometry = new StreamGeometry();
            using (StreamGeometryContext context = geometry.Open())
            {
                context.BeginFigure(start, false);
                context.CubicBezierTo(c1, c2, end);
                context.EndFigure(false);
            }

            _edges.Add(new StarMapEdgeLayout
            {
                Kind = edge.Kind,
                FromKey = from.Key,
                ToKey = to.Key,
                Start = start,
                Control1 = c1,
                Control2 = c2,
                End = end,
                Geometry = geometry,
                IsRootEdge = from.IsRoot,
            });
        }

        if (!_userAdjusted)
        {
            ApplyFit(viewWidth, viewHeight);
        }
        else
        {
            ClampPan(viewWidth, viewHeight);
        }
    }

    private void ApplyFit(double viewWidth, double viewHeight)
    {
        if (_world.Width <= 0 || _world.Height <= 0) return;
        double fitWidth = (viewWidth - 12) / _world.Width;
        double fitHeight = (viewHeight - 12) / _world.Height;
        double fit = Math.Clamp(Math.Min(1.0, Math.Min(fitWidth, fitHeight)), MinFitZoom, 1.0);
        _zoom = fit;
        _panX = (viewWidth - _world.Width * _zoom) / 2;
        double scaledHeight = _world.Height * _zoom;
        _panY = scaledHeight <= viewHeight - 8 ? (viewHeight - scaledHeight) / 2 : 4;
        ClampPan(viewWidth, viewHeight);
    }

    private void ClampPan(double viewWidth, double viewHeight)
    {
        double scaledWidth = _world.Width * _zoom;
        double scaledHeight = _world.Height * _zoom;
        double minX = Math.Min(0, viewWidth - scaledWidth) - 32;
        double maxX = Math.Max(0, viewWidth - scaledWidth) + 32;
        double minY = Math.Min(0, viewHeight - scaledHeight) - 32;
        double maxY = Math.Max(0, viewHeight - scaledHeight) + 32;
        _panX = Math.Clamp(_panX, minX, maxX);
        _panY = Math.Clamp(_panY, minY, maxY);
    }

    internal void ZoomIn() => SetZoomCore(_zoom * 1.16, null);
    internal void ZoomOut() => SetZoomCore(_zoom / 1.16, null);

    internal void ResetView()
    {
        _userAdjusted = false;
        _hoverKey = null;
        if (ViewWidth > 1 && ViewHeight > 1)
        {
            _layoutValid = false;
            BuildLayout(ViewWidth, ViewHeight);
        }
        NotifyZoomIfChanged();
        InvalidateVisual();
    }

    private void SetZoomCore(double target, Point? anchor)
    {
        double viewWidth = ViewWidth;
        double viewHeight = ViewHeight;
        if (viewWidth <= 1 || viewHeight <= 1 || _world.Width <= 0) return;
        target = Math.Clamp(target, MinZoom, MaxZoom);
        if (Math.Abs(target - _zoom) < 0.0001) return;
        Point pivot = anchor ?? new Point(viewWidth / 2, viewHeight / 2);
        double worldX = (pivot.X - _panX) / _zoom;
        double worldY = (pivot.Y - _panY) / _zoom;
        _zoom = target;
        _panX = pivot.X - worldX * _zoom;
        _panY = pivot.Y - worldY * _zoom;
        _userAdjusted = true;
        ClampPan(viewWidth, viewHeight);
        NotifyZoomIfChanged();
        InvalidateVisual();
    }

    private Point ToWorld(Point screen) => new((screen.X - _panX) / _zoom, (screen.Y - _panY) / _zoom);

    /// <summary>世界坐标 → 屏幕坐标（与命中检测 / 点击共用同一套缩放平移）。</summary>
    internal Point ToScreen(Point world) => new(world.X * _zoom + _panX, world.Y * _zoom + _panY);

    internal StarMapNode? HitTestNode(Point point)
    {
        EnsureLayout();
        Point world = ToWorld(point);
        for (int i = _nodes.Count - 1; i >= 0; i--)
        {
            if (_nodes[i].Bounds.Contains(world)) return _nodes[i].Node;
        }
        return null;
    }

    /// <summary>模拟一次点击命中（真实点击与无头测试共用同一命中逻辑）。</summary>
    internal bool ActivateAt(Point point)
    {
        StarMapNode? node = HitTestNode(point);
        if (node is null || !node.CanOpen) return false;
        NodeActivated?.Invoke(this, node);
        return true;
    }

    internal void HoverAt(Point point)
    {
        EnsureLayout();
        StarMapNode? node = HitTestNode(point);
        string? key = node is { CanOpen: true } ? node.KeyOrDefault : null;
        if (string.Equals(key, _hoverKey, StringComparison.OrdinalIgnoreCase)) return;
        _hoverKey = key;
        Cursor = key is not null ? HandCursor : ArrowCursor;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        PointerPoint point = e.GetCurrentPoint(this);
        if (!point.Properties.IsLeftButtonPressed) return;
        Point position = point.Position;
        StarMapNode? node = HitTestNode(position);
        _pressPoint = position;
        _dragging = false;
        _pressedOnNode = node is { CanOpen: true };
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        if (_pressPoint is Point start)
        {
            double dx = position.X - start.X;
            double dy = position.Y - start.Y;
            if (!_dragging && Math.Abs(dx) + Math.Abs(dy) > 4) _dragging = true;
            if (_dragging)
            {
                _panX += dx;
                _panY += dy;
                _userAdjusted = true;
                ClampPan(ViewWidth, ViewHeight);
                _pressPoint = position;
                Cursor = ArrowCursor;
                InvalidateVisual();
            }
            return;
        }
        HoverAt(position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (_pressPoint is null) return;
        Point position = e.GetPosition(this);
        bool wasDrag = _dragging;
        bool wasOnNode = _pressedOnNode;
        _pressPoint = null;
        _dragging = false;
        _pressedOnNode = false;
        e.Pointer.Capture(null);
        if (!wasDrag && wasOnNode && e.InitialPressMouseButton == MouseButton.Left)
        {
            ActivateAt(position);
        }
        HoverAt(position);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (Math.Abs(e.Delta.Y) < 0.0001) return;
        double factor = e.Delta.Y > 0 ? 1.12 : 1 / 1.12;
        SetZoomCore(_zoom * factor, e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_pressPoint is not null) return;
        if (_hoverKey is null) return;
        _hoverKey = null;
        Cursor = ArrowCursor;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        _pressPoint = null;
        _dragging = false;
        _pressedOnNode = false;
    }

    private void LoadIcons(StarMapGraph? graph)
    {
        if (graph?.Root is null) return;
        int generation = _iconGeneration;
        foreach (StarMapNode node in Enumerable.Repeat(graph.Root, 1).Concat(graph.Nodes))
        {
            if (node is null || string.IsNullOrWhiteSpace(node.IconUrl)) continue;
            string key = node.KeyOrDefault;
            if (_icons.ContainsKey(key) || !_iconRequests.Add(key)) continue;
            string url = node.IconUrl!;
            string cacheKey = string.Equals(node.Source, "curseforge", StringComparison.OrdinalIgnoreCase)
                ? "curseforge:" + node.ProjectId
                : "modrinth:" + (string.IsNullOrWhiteSpace(node.ProjectId) ? url : node.ProjectId);
            _ = LoadIconAsync(generation, key, url, cacheKey);
        }
    }

    private async Task LoadIconAsync(int generation, string key, string url, string cacheKey)
    {
        try
        {
            Bitmap? bitmap = await ResourceIconCache.LoadAsync(url, cacheKey);
            if (bitmap is null || generation != _iconGeneration) return;
            _icons[key] = bitmap;
            InvalidateVisual();
        }
        catch (Exception)
        {
            // 图标加载失败不抛出：节点会退回首字母色块占位。
        }
    }

    public override void Render(DrawingContext context)
    {
        base.Render(context);
        double width = ViewWidth;
        double height = ViewHeight;
        if (width <= 1 || height <= 1) return;
        EnsureLayout();
        var full = new Rect(0, 0, width, height);
        using (context.PushClip(new RoundedRect(full, SurfaceRadius, SurfaceRadius)))
        {
            DrawBackdrop(context, full);
            using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_panX, _panY)))
            {
                foreach (StarMapLaneBand band in _laneBands) DrawLaneBand(context, band);
                DrawEdges(context);
                foreach (StarMapNodeLayout node in _nodes) DrawNode(context, node);
            }
        }
        context.DrawRectangle(null, SurfaceBorderPen, full.Deflate(0.5), SurfaceRadius, SurfaceRadius);
    }

    private static void DrawBackdrop(DrawingContext context, Rect full)
    {
        context.DrawRectangle(BackdropBrush, null, full);
        context.DrawEllipse(BlueGlow, null, new Point(full.Width * 0.16, full.Height * 0.34), full.Width * 0.46, full.Height * 0.62);
        context.DrawEllipse(VioletGlow, null, new Point(full.Width * 0.86, full.Height * 0.78), full.Width * 0.42, full.Height * 0.55);
        foreach (StarPoint star in Stars)
        {
            double x = star.X * full.Width;
            double y = star.Y * full.Height;
            context.DrawEllipse(new SolidColorBrush(Color.FromArgb(star.Alpha, StarColor.R, StarColor.G, StarColor.B)), null,
                new Point(x, y), star.Size, star.Size);
        }
        // 极淡的纵向网格线，给深色画布一点空间感。
        var gridPen = new Pen(new SolidColorBrush(Color.FromArgb(12, 255, 255, 255)), 1);
        for (double x = 64; x < full.Width; x += 64)
        {
            context.DrawLine(gridPen, new Point(x, 0), new Point(x, full.Height));
        }
    }

    private static void DrawLaneBand(DrawingContext context, StarMapLaneBand band)
    {
        Color accent = LaneAccent(band.Kind);
        var fill = new SolidColorBrush(Color.FromArgb(17, accent.R, accent.G, accent.B));
        var border = new Pen(new SolidColorBrush(Color.FromArgb(52, accent.R, accent.G, accent.B)), 1);
        context.DrawRectangle(fill, border, band.Bounds, 14, 14);

        double dotX = band.Bounds.X + 17;
        double dotY = band.Bounds.Y + 18;
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(70, accent.R, accent.G, accent.B)), null, new Point(dotX, dotY), 7, 7);
        context.DrawEllipse(new SolidColorBrush(accent), null, new Point(dotX, dotY), 3.2, 3.2);

        string label = band.Count > 0 ? band.Label + "  ·  " + band.Count : band.Label;
        FormattedText text = MakeText(label, 11.5, FontWeight.SemiBold, accent, 0);
        context.DrawText(text, new Point(band.Bounds.X + 30, band.Bounds.Y + 18 - text.Height / 2));

        // 头部右侧一小段渐隐横线，把泳道标题和节点区分开。
        double lineStart = band.Bounds.X + 30 + text.Width + 12;
        double lineEnd = band.Bounds.Right - 16;
        if (lineEnd - lineStart > 20)
        {
            var linePen = new Pen(new SolidColorBrush(Color.FromArgb(30, accent.R, accent.G, accent.B)), 1);
            context.DrawLine(linePen, new Point(lineStart, dotY), new Point(lineEnd, dotY));
        }
    }

    private string? RootHoverKey => _graph?.Root?.KeyOrDefault;

    private void DrawEdges(DrawingContext context)
    {
        string? hover = _hoverKey;
        foreach (StarMapEdgeLayout edge in _edges)
        {
            if (hover is not null && (string.Equals(edge.ToKey, hover, StringComparison.OrdinalIgnoreCase) ||
                                      string.Equals(edge.FromKey, hover, StringComparison.OrdinalIgnoreCase)))
            {
                continue;
            }
            Color accent = LaneAccent(edge.Kind);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(112, accent.R, accent.G, accent.B)), 1.5, lineCap: PenLineCap.Round);
            context.DrawGeometry(null, pen, edge.Geometry);
        }

        // 高亮悬停节点相关的连线：加粗、加亮，并给终点画一个小圆点。
        foreach (StarMapEdgeLayout edge in _edges)
        {
            if (hover is null) continue;
            if (!string.Equals(edge.ToKey, hover, StringComparison.OrdinalIgnoreCase) &&
                !string.Equals(edge.FromKey, hover, StringComparison.OrdinalIgnoreCase)) continue;
            Color accent = LaneAccent(edge.Kind);
            var glowPen = new Pen(new SolidColorBrush(Color.FromArgb(52, accent.R, accent.G, accent.B)), 5.5, lineCap: PenLineCap.Round);
            var pen = new Pen(new SolidColorBrush(Color.FromArgb(240, accent.R, accent.G, accent.B)), 1.9, lineCap: PenLineCap.Round);
            context.DrawGeometry(null, glowPen, edge.Geometry);
            context.DrawGeometry(null, pen, edge.Geometry);
            context.DrawEllipse(new SolidColorBrush(accent), null, edge.End, 3.2, 3.2);
        }
    }

    private void DrawNode(DrawingContext context, StarMapNodeLayout layout)
    {
        StarMapNode node = layout.Node;
        Rect rect = layout.Bounds;
        if (node.IsRoot)
        {
            DrawRootNode(context, node, rect);
            return;
        }

        Color accent = LaneAccent(node.Lane);
        bool hovered = _hoverKey is not null && string.Equals(node.KeyOrDefault, _hoverKey, StringComparison.OrdinalIgnoreCase);
        const double radius = 12;
        if (hovered)
        {
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(46, accent.R, accent.G, accent.B)), null, rect.Inflate(2.5), radius + 2, radius + 2);
        }
        IBrush fill = hovered ? NodeHoverBrush : NodeBodyBrush;
        var border = new Pen(new SolidColorBrush(Color.FromArgb((byte)(hovered ? 235 : 120), accent.R, accent.G, accent.B)), hovered ? 1.4 : 1);
        context.DrawRectangle(fill, border, rect, radius, radius);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(hovered ? 240 : 150), accent.R, accent.G, accent.B)), null,
            new Rect(rect.X, rect.Y + 12, 2.6, rect.Height - 24), 1.3, 1.3);

        DrawNodeIcon(context, node, new Rect(rect.X + 11, rect.Y + (rect.Height - 30) / 2, 30, 30), 9);

        double textX = rect.X + 49;
        double maxWidth = rect.Right - textX - (node.CanOpen ? 20 : 8);
        FormattedText title = MakeText(node.DisplayTitle, 12.5, FontWeight.SemiBold, TitleColor, maxWidth);
        context.DrawText(title, new Point(textX, rect.Y + 8.5));
        Color versionColor = Mix(accent, Colors.White, 0.22);
        FormattedText version = MakeText(node.DisplayVersion, 10.5, FontWeight.Medium, versionColor, maxWidth);
        context.DrawText(version, new Point(textX, rect.Y + 26.5));

        if (node.CanOpen)
        {
            FormattedText arrow = MakeText("›", 15, FontWeight.SemiBold, Color.FromArgb(150, accent.R, accent.G, accent.B), 0);
            context.DrawText(arrow, new Point(rect.Right - 15, rect.Y + (rect.Height - arrow.Height) / 2));
        }
    }

    private void DrawRootNode(DrawingContext context, StarMapNode node, Rect rect)
    {
        Color accent = RootBorderColor;
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(38, accent.R, accent.G, accent.B)), null, rect.Inflate(3).Translate(new Vector(0, 2)), 19, 19);
        context.DrawRectangle(RootBodyBrush, RootBorderPen, rect, 16, 16);
        // 左上角高光，让根节点像一张微微发光的卡片。
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(28, 255, 255, 255)), null, new Rect(rect.X + 12, rect.Y + 1.5, rect.Width - 24, 1.5), 0.75, 0.75);

        DrawNodeIcon(context, node, new Rect(rect.X + 13, rect.Y + (rect.Height - 42) / 2, 42, 42), 11);

        double textX = rect.X + 66;
        double maxWidth = rect.Right - textX - 10;
        FormattedText title = MakeText(node.DisplayTitle, 14, FontWeight.SemiBold, Colors.White, maxWidth);
        context.DrawText(title, new Point(textX, rect.Y + 13));
        FormattedText version = MakeText(node.DisplayVersion, 11, FontWeight.Medium, RootSubColor, maxWidth);
        context.DrawText(version, new Point(textX, rect.Y + 35));

        string badgeText = L.T("Download.Detail.StarMap.RootBadge", "当前项目");
        FormattedText badge = MakeText(badgeText, 9.5, FontWeight.SemiBold, Color.Parse("#BBD4FF"), 0);
        var badgeRect = new Rect(textX, rect.Y + 56, badge.Width + 14, 17);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(40, 126, 176, 255)), null, badgeRect, 8.5, 8.5);
        context.DrawText(badge, new Point(textX + 7, rect.Y + 56 + (17 - badge.Height) / 2));
    }

    private void DrawNodeIcon(DrawingContext context, StarMapNode node, Rect iconRect, double radius)
    {
        if (_icons.TryGetValue(node.KeyOrDefault, out Bitmap? bitmap) && bitmap is not null)
        {
            using (context.PushGeometryClip(new RectangleGeometry(iconRect, radius, radius)))
            {
                double pixelWidth = bitmap.PixelSize.Width;
                double pixelHeight = bitmap.PixelSize.Height;
                if (pixelWidth > 0 && pixelHeight > 0)
                {
                    double scale = Math.Max(iconRect.Width / pixelWidth, iconRect.Height / pixelHeight);
                    double sourceWidth = iconRect.Width / scale;
                    double sourceHeight = iconRect.Height / scale;
                    var source = new Rect((pixelWidth - sourceWidth) / 2, (pixelHeight - sourceHeight) / 2, sourceWidth, sourceHeight);
                    // Avalonia 的参数顺序是 (source, sourceRect, destRect)：先裁剪原图像素，再绘制到节点图标区域。
                    context.DrawImage(bitmap, source, iconRect);
                }
            }
            return;
        }

        // 没有图标（尚未加载完 / 加载失败 / 本来就没有）：用分组色画一个带首字母的宝石底色。
        Color accent = node.IsRoot ? RootBorderColor : LaneAccent(node.Lane);
        var baseColor = Color.FromArgb(255, (byte)(18 + accent.R * 0.24), (byte)(30 + accent.G * 0.24), (byte)(52 + accent.B * 0.24));
        context.DrawRectangle(new SolidColorBrush(baseColor), new Pen(new SolidColorBrush(Color.FromArgb(120, accent.R, accent.G, accent.B)), 1), iconRect, radius, radius);
        string initial = InitialOf(node.DisplayTitle);
        FormattedText text = MakeText(initial, iconRect.Width * 0.46, FontWeight.Bold, Mix(accent, Colors.White, 0.35), 0);
        context.DrawText(text, new Point(iconRect.Center.X - text.Width / 2, iconRect.Center.Y - text.Height / 2));
    }

    private static string InitialOf(string title)
    {
        string trimmed = (title ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "?";
        // 中文取第一个字；拉丁字母取大写首字母。
        return trimmed[..1].ToUpperInvariant();
    }

    private static Color Mix(Color a, Color b, double amount)
    {
        amount = Math.Clamp(amount, 0, 1);
        return Color.FromArgb(
            (byte)Math.Round(a.A + (b.A - a.A) * amount),
            (byte)Math.Round(a.R + (b.R - a.R) * amount),
            (byte)Math.Round(a.G + (b.G - a.G) * amount),
            (byte)Math.Round(a.B + (b.B - a.B) * amount));
    }

    private static FormattedText MakeText(string text, double fontSize, FontWeight weight, Color color, double maxWidth)
    {
        string value = text ?? string.Empty;
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, weight);
        var brush = new SolidColorBrush(color);
        FormattedText Create(string content) => new(content, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight, typeface, fontSize, brush);
        FormattedText formatted = Create(value);
        if (maxWidth <= 0 || formatted.Width <= maxWidth || value.Length == 0) return formatted;
        // 按实际字宽二分截断，保证中英文混排都能贴着右边界收成省略号。
        int low = 0;
        int high = value.Length;
        while (low < high)
        {
            int mid = (low + high + 1) / 2;
            FormattedText candidate = Create(value[..mid].TrimEnd() + "…");
            if (candidate.Width <= maxWidth) low = mid;
            else high = mid - 1;
        }
        return Create(value[..Math.Max(0, low)].TrimEnd() + "…");
    }

    private static StarPoint[] CreateStars()
    {
        var random = new Random(20261226);
        var stars = new StarPoint[54];
        for (int i = 0; i < stars.Length; i++)
        {
            stars[i] = new StarPoint
            {
                X = random.NextDouble(),
                Y = random.NextDouble(),
                Size = 0.5 + random.NextDouble() * 1.15,
                Alpha = (byte)(26 + random.Next(0, 74)),
            };
        }
        return stars;
    }

    private readonly struct StarPoint
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Size { get; init; }
        public byte Alpha { get; init; }
    }
}
