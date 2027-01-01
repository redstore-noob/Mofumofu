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
using Avalonia.Styling;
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
    public Rect Bounds { get; init; }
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

    // 根节点到后排节点的绕行轨道：全部放在根节点与泳道之间的留白和行间留白中，不穿过任何卡片。
    private const double RootTrackInset = 8;
    private const double RootTrackStep = 8;
    private const double RootPortStep = 8;
    private const double RouteCornerRadius = 8;
    private const double RouteHandle = 0.5522847498307936; // 半径 1 的四分之一圆三次贝塞尔控制点距离。
    private const int LaneKindCount = 5;

    internal const double MinZoom = 0.5;
    internal const double MaxZoom = 2.0;
    private const double MinFitZoom = 0.72;

    // 两套完整配色：深色保持原来的「夜空」画布，浅色是明亮的「日轨」画布；跟随应用主题实时切换。
    private static readonly StarPoint[] Stars = CreateStars();
    private static readonly StarMapPalette DarkPalette = StarMapPalette.CreateDark();
    private static readonly StarMapPalette LightPalette = StarMapPalette.CreateLight();
    private static readonly Cursor HandCursor = new(StandardCursorType.Hand);
    private static readonly Cursor ArrowCursor = new(StandardCursorType.Arrow);
    private static readonly Cursor PanCursor = new(StandardCursorType.SizeAll);

    private StarMapGraph? _graph;
    private readonly List<StarMapNodeLayout> _nodes = new();
    private readonly List<StarMapEdgeLayout> _edges = new();
    private readonly List<StarMapLaneBand> _laneBands = new();
    private readonly Dictionary<(string Value, double Size, FontWeight Weight, Color Color, double Width), FormattedText> _labels = new();
    private string? _labelCulture;
    private readonly Dictionary<string, Bitmap> _icons = new(StringComparer.OrdinalIgnoreCase);
    private readonly HashSet<string> _iconRequests = new(StringComparer.OrdinalIgnoreCase);
    private int _iconGeneration;

    private double _viewWidth;
    private double _viewHeight;
    private double _layoutWidth;
    private double _layoutHeight;
    private string? _layoutLanguage;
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
    private IPointer? _panPointer;
    private bool _dragging;
    private string? _pressedKey;

    public StarMapView()
    {
        ClipToBounds = true;
        Focusable = true;
        // 主题切换时只重绘，不改布局、缩放与平移状态。
        ActualThemeVariantChanged += (_, _) => InvalidateVisual();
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
            _labels.Clear();
            _iconGeneration++;
            ClearPointerInteraction();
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

    internal static Color LaneAccent(StarMapLaneKind kind) => DarkPalette.Accent(kind);

    /// <summary>按主题取关系强调色：浅色下使用更深的同色系，保证文字在亮底上的对比度。</summary>
    internal static Color LaneAccent(StarMapLaneKind kind, bool light) => (light ? LightPalette : DarkPalette).Accent(kind);

    /// <summary>当前是否使用浅色画布（由 Avalonia 实际主题决定，Default 解析后同样生效）。</summary>
    internal bool UsesLightPalette => ActualThemeVariant == ThemeVariant.Light;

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
        EnsureLayout();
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
            _layoutLanguage == L.CurrentLanguage &&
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
        _layoutLanguage = L.CurrentLanguage;
        _layoutValid = true;
        _nodes.Clear();
        _edges.Clear();
        _laneBands.Clear();

        StarMapGraph? graph = _graph;
        if (graph?.Root is null)
        {
            _world = new Rect(0, 0, Math.Max(viewWidth, 320), Math.Max(viewHeight, 180));
            _zoom = 1;
            _panX = 0;
            _panY = 0;
            return;
        }

        double laneX = Pad + RootWidth + RootGap;
        double y = Pad;
        var lanes = Enum.GetValues<StarMapLaneKind>()
            .Select(kind => (Kind: kind, Nodes: graph.NodesInLane(kind).ToList()))
            .Where(lane => lane.Nodes.Count > 0)
            .ToList();
        int columns = Math.Min(ColumnsPerRow, lanes.Count == 0 ? 0 : lanes.Max(lane => lane.Nodes.Count));
        double laneWidth = LanePadX * 2 + columns * NodeWidth + Math.Max(0, columns - 1) * NodeGapX;
        foreach (var (kind, laneNodes) in lanes)
        {
            int rows = (laneNodes.Count + columns - 1) / columns;
            double laneHeight = LaneHeader + rows * NodeHeight + Math.Max(0, rows - 1) * NodeGapY + LanePadBottom;
            _laneBands.Add(new StarMapLaneBand
            {
                Kind = kind,
                Bounds = new Rect(laneX, y, laneWidth, laneHeight),
                Count = laneNodes.Count,
                Label = LaneLabel(kind),
            });
            for (int i = 0; i < laneNodes.Count; i++)
            {
                int column = i % columns;
                int row = i / columns;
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
        double worldWidth = lanes.Count == 0 ? RootWidth + Pad * 2 : laneX + laneWidth + Pad;
        _world = new Rect(0, 0, worldWidth, worldHeight);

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
            Geometry geometry;
            if (from.IsRoot && TryBuildRootRoute(from, to, edge.Kind, laneX, out start, out end, out geometry))
            {
                // 绕行线由直线与圆角组成，没有旧版三次贝塞尔的两个控制点。
                c1 = start;
                c2 = end;
            }
            else
            {
                if (from.IsRoot || to.Bounds.Left >= from.Bounds.Right)
                {
                    start = new Point(from.Bounds.Right, from.Bounds.Center.Y);
                    end = new Point(to.Bounds.Left, to.Bounds.Center.Y);
                    // 相邻节点之间的间距可能只有十几像素，弯度不能超过一半间距，否则控制点会越过终点形成回环。
                    double bend = (end.X - start.X) * 0.46;
                    c1 = new Point(start.X + bend, start.Y);
                    c2 = new Point(end.X - bend, end.Y);
                }
                else if (to.Bounds.Right <= from.Bounds.Left)
                {
                    start = new Point(from.Bounds.Left, from.Bounds.Center.Y);
                    end = new Point(to.Bounds.Right, to.Bounds.Center.Y);
                    double bend = (start.X - end.X) * 0.46;
                    c1 = new Point(start.X - bend, start.Y);
                    c2 = new Point(end.X + bend, end.Y);
                }
                else
                {
                    start = new Point(from.Bounds.Center.X, from.Bounds.Bottom);
                    end = new Point(to.Bounds.Center.X, to.Bounds.Top);
                    double bend = Math.Min(34, (end.Y - start.Y) * 0.46);
                    c1 = new Point(start.X, start.Y + bend);
                    c2 = new Point(end.X, end.Y - bend);
                }

                var curve = new StreamGeometry();
                using (StreamGeometryContext context = curve.Open())
                {
                    context.BeginFigure(start, false);
                    context.CubicBezierTo(c1, c2, end);
                    context.EndFigure(false);
                }
                geometry = curve;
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
                Bounds = geometry.Bounds.Inflate(6),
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

    /// <summary>
    /// 根节点连线统一从按关系分色的独立轨道引出，避免纵向相隔较远的第一列节点曲线在窄留白中粘连。
    /// 第一列从轨道水平接入卡片左侧；后面的列沿目标行下方留白横穿，从卡片底边进入，避免穿过前排卡片。
    /// </summary>
    private static bool TryBuildRootRoute(
        StarMapNodeLayout root,
        StarMapNodeLayout target,
        StarMapLaneKind kind,
        double laneX,
        out Point start,
        out Point end,
        out Geometry geometry)
    {
        start = default;
        end = default;
        geometry = null!;

        int laneIndex = (int)kind;
        if (laneIndex < 0 || laneIndex >= LaneKindCount) return false;

        double firstColumnX = laneX + LanePadX;
        double offsetX = target.Bounds.Left - firstColumnX;
        if (offsetX < -0.5) return false;
        int column = (int)Math.Round(offsetX / (NodeWidth + NodeGapX));
        if (column < 0 || column >= ColumnsPerRow) return false;
        if (Math.Abs(offsetX - column * (NodeWidth + NodeGapX)) > 0.5) return false;

        // 根节点右侧的走线区只有 RootGap 宽，各关系的干线以 8px 等距排开并留出边距。
        double trackX = laneX - RootTrackInset - (LaneKindCount - 1 - laneIndex) * RootTrackStep;
        if (trackX <= root.Bounds.Right + 0.5) return false;

        double trackY = root.Bounds.Center.Y + (laneIndex - (LaneKindCount - 1) / 2.0) * RootPortStep;
        if (trackY <= root.Bounds.Top + SurfaceRadius || trackY >= root.Bounds.Bottom - SurfaceRadius) return false;

        // 第一列从卡片左侧中点接入；后排只能走行间留白，从底边中点进入。
        bool firstColumn = column == 0;
        double railY = firstColumn ? target.Bounds.Center.Y : target.Bounds.Bottom + 2.75 + (column - 1) * 2.25;
        start = new Point(root.Bounds.Right, trackY);
        end = firstColumn ? new Point(target.Bounds.Left, target.Bounds.Center.Y) : new Point(target.Bounds.Center.X, target.Bounds.Bottom);
        geometry = BuildRoundedPolyline(
        [
            start,
            new Point(trackX, trackY),
            new Point(trackX, railY),
            new Point(end.X, railY),
            end,
        ], RouteCornerRadius);
        return true;
    }

    private static Geometry BuildRoundedPolyline(IReadOnlyList<Point> rawPoints, double radius)
    {
        var points = new List<Point>(rawPoints.Count);
        foreach (Point point in rawPoints)
        {
            if (points.Count == 0 || !IsNearlySame(points[^1], point)) points.Add(point);
        }

        // 去掉重复点后，如果连续三点共线且同向，中间点不构成拐角，直接并成一条直线。
        for (int i = 1; i < points.Count - 1;)
        {
            Point a = points[i - 1];
            Point b = points[i];
            Point c = points[i + 1];
            double cross = (b.X - a.X) * (c.Y - b.Y) - (b.Y - a.Y) * (c.X - b.X);
            double dot = (b.X - a.X) * (c.X - b.X) + (b.Y - a.Y) * (c.Y - b.Y);
            if (Math.Abs(cross) < 1e-6 && dot > 0)
            {
                points.RemoveAt(i);
                continue;
            }
            i++;
        }

        var geometry = new StreamGeometry();
        using (StreamGeometryContext context = geometry.Open())
        {
            context.BeginFigure(points[0], false);
            for (int i = 1; i < points.Count - 1; i++)
            {
                Point previous = points[i - 1];
                Point corner = points[i];
                Point next = points[i + 1];
                double inX = corner.X - previous.X;
                double inY = corner.Y - previous.Y;
                double outX = next.X - corner.X;
                double outY = next.Y - corner.Y;
                double inLength = Math.Sqrt(inX * inX + inY * inY);
                double outLength = Math.Sqrt(outX * outX + outY * outY);
                double cornerRadius = Math.Min(radius, Math.Min(inLength, outLength) / 2);
                if (cornerRadius < 0.01)
                {
                    context.LineTo(corner);
                    continue;
                }

                double inUnitX = inX / inLength;
                double inUnitY = inY / inLength;
                double outUnitX = outX / outLength;
                double outUnitY = outY / outLength;
                var entry = new Point(corner.X - inUnitX * cornerRadius, corner.Y - inUnitY * cornerRadius);
                var exit = new Point(corner.X + outUnitX * cornerRadius, corner.Y + outUnitY * cornerRadius);
                double handle = cornerRadius * RouteHandle;
                context.LineTo(entry);
                context.CubicBezierTo(
                    new Point(entry.X + inUnitX * handle, entry.Y + inUnitY * handle),
                    new Point(exit.X - outUnitX * handle, exit.Y - outUnitY * handle),
                    exit);
            }
            context.LineTo(points[^1]);
            context.EndFigure(false);
        }
        return geometry;
    }

    private static bool IsNearlySame(Point a, Point b) =>
        Math.Abs(a.X - b.X) < 0.01 && Math.Abs(a.Y - b.Y) < 0.01;

    private void ApplyFit(double viewWidth, double viewHeight)
    {
        if (_graph?.Root is null || _world.Width <= 0 || _world.Height <= 0) return;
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
        Cursor = ArrowCursor;
        EnsureLayout();
        ApplyFit(ViewWidth, ViewHeight);
        NotifyZoomIfChanged();
        InvalidateVisual();
    }

    private void SetZoomCore(double target, Point? anchor)
    {
        double viewWidth = ViewWidth;
        double viewHeight = ViewHeight;
        if (_graph?.Root is null || viewWidth <= 1 || viewHeight <= 1 || _world.Width <= 0) return;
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
        StarMapNode? node = HitTestNode(point);
        string? key = node?.KeyOrDefault;
        Cursor = node is { CanOpen: true } ? HandCursor : ArrowCursor;
        if (string.Equals(key, _hoverKey, StringComparison.OrdinalIgnoreCase)) return;
        _hoverKey = key;
        InvalidateVisual();
    }

    protected override void OnPointerPressed(PointerPressedEventArgs e)
    {
        base.OnPointerPressed(e);
        PointerPoint point = e.GetCurrentPoint(this);
        if (_panPointer is not null || !point.Properties.IsLeftButtonPressed || _graph?.Root is null) return;
        Point position = point.Position;
        StarMapNode? node = HitTestNode(position);
        _pressPoint = position;
        _panPointer = e.Pointer;
        _dragging = false;
        _pressedKey = node is { CanOpen: true } ? node.KeyOrDefault : null;
        e.Pointer.Capture(this);
        e.Handled = true;
    }

    protected override void OnPointerMoved(PointerEventArgs e)
    {
        base.OnPointerMoved(e);
        Point position = e.GetPosition(this);
        if (_panPointer is not null)
        {
            if (e.Pointer != _panPointer || _pressPoint is not Point start) return;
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
                _hoverKey = null;
                Cursor = PanCursor;
                InvalidateVisual();
                e.Handled = true;
            }
            return;
        }
        HoverAt(position);
    }

    protected override void OnPointerReleased(PointerReleasedEventArgs e)
    {
        base.OnPointerReleased(e);
        if (e.Pointer != _panPointer || e.InitialPressMouseButton != MouseButton.Left) return;
        Point position = e.GetPosition(this);
        bool wasDrag = _dragging;
        string? pressedKey = _pressedKey;
        ClearPointerInteraction();
        e.Handled = true;
        if (!new Rect(Bounds.Size).Contains(position)) return;
        if (!wasDrag && pressedKey is not null &&
            HitTestNode(position) is { CanOpen: true } node &&
            string.Equals(pressedKey, node.KeyOrDefault, StringComparison.OrdinalIgnoreCase))
        {
            NodeActivated?.Invoke(this, node);
        }
        HoverAt(position);
    }

    protected override void OnPointerWheelChanged(PointerWheelEventArgs e)
    {
        base.OnPointerWheelChanged(e);
        if (_graph?.Root is null || _panPointer is not null || Math.Abs(e.Delta.Y) < 0.0001) return;
        double factor = Math.Pow(1.12, e.Delta.Y);
        SetZoomCore(_zoom * factor, e.GetPosition(this));
        HoverAt(e.GetPosition(this));
        e.Handled = true;
    }

    protected override void OnPointerExited(PointerEventArgs e)
    {
        base.OnPointerExited(e);
        if (_panPointer is not null) return;
        if (_hoverKey is null) return;
        _hoverKey = null;
        Cursor = ArrowCursor;
        InvalidateVisual();
    }

    protected override void OnPointerCaptureLost(PointerCaptureLostEventArgs e)
    {
        base.OnPointerCaptureLost(e);
        if (e.Pointer == _panPointer) ClearPointerInteraction();
    }

    private void ClearPointerInteraction()
    {
        IPointer? pointer = _panPointer;
        _panPointer = null;
        _pressPoint = null;
        _dragging = false;
        _pressedKey = null;
        _hoverKey = null;
        Cursor = ArrowCursor;
        if (pointer?.Captured == this) pointer.Capture(null);
        InvalidateVisual();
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
        var visible = new Rect(ToWorld(full.TopLeft), ToWorld(full.BottomRight)).Inflate(8);
        StarMapPalette palette = UsesLightPalette ? LightPalette : DarkPalette;
        if (_labelCulture != CultureInfo.CurrentUICulture.Name)
        {
            _labelCulture = CultureInfo.CurrentUICulture.Name;
            _labels.Clear();
        }
        using (context.PushClip(new RoundedRect(full, SurfaceRadius, SurfaceRadius)))
        {
            DrawBackdrop(context, full, palette);
            using (context.PushTransform(Matrix.CreateScale(_zoom, _zoom) * Matrix.CreateTranslation(_panX, _panY)))
            {
                foreach (StarMapLaneBand band in _laneBands)
                    if (band.Bounds.Intersects(visible)) DrawLaneBand(context, band, palette);
                DrawEdges(context, palette, visible);
                foreach (StarMapNodeLayout node in _nodes)
                    if (node.Bounds.Intersects(visible)) DrawNode(context, node, palette);
            }
        }
        context.DrawRectangle(null, palette.SurfaceBorderPen, full.Deflate(0.5), SurfaceRadius, SurfaceRadius);
    }

    private static void DrawBackdrop(DrawingContext context, Rect full, StarMapPalette palette)
    {
        context.DrawRectangle(palette.BackdropBrush, null, full);
        context.DrawEllipse(palette.BlueGlow, null, new Point(full.Width * 0.16, full.Height * 0.34), full.Width * 0.46, full.Height * 0.62);
        context.DrawEllipse(palette.VioletGlow, null, new Point(full.Width * 0.86, full.Height * 0.78), full.Width * 0.42, full.Height * 0.55);
        foreach (var (star, brush) in palette.StarBrushes)
        {
            double x = star.X * full.Width;
            double y = star.Y * full.Height;
            context.DrawEllipse(brush, null, new Point(x, y), star.Size, star.Size);
        }
    }

    private void DrawLaneBand(DrawingContext context, StarMapLaneBand band, StarMapPalette palette)
    {
        Color accent = palette.Accent(band.Kind);
        var fill = new SolidColorBrush(Color.FromArgb(palette.BandFillAlpha, accent.R, accent.G, accent.B));
        var border = new Pen(new SolidColorBrush(Color.FromArgb(palette.BandBorderAlpha, accent.R, accent.G, accent.B)), 1);
        context.DrawRectangle(fill, border, band.Bounds, 14, 14);

        double dotX = band.Bounds.X + 17;
        double dotY = band.Bounds.Y + 18;
        context.DrawEllipse(new SolidColorBrush(Color.FromArgb(palette.BandDotHaloAlpha, accent.R, accent.G, accent.B)), null, new Point(dotX, dotY), 7, 7);
        context.DrawEllipse(new SolidColorBrush(accent), null, new Point(dotX, dotY), 3.2, 3.2);

        string label = band.Count > 0 ? band.Label + "  ·  " + band.Count : band.Label;
        FormattedText text = MakeText(label, 11.5, FontWeight.SemiBold, accent, 0);
        context.DrawText(text, new Point(band.Bounds.X + 30, band.Bounds.Y + 18 - text.Height / 2));

        // 头部右侧一小段渐隐横线，把泳道标题和节点区分开。
        double lineStart = band.Bounds.X + 30 + text.Width + 12;
        double lineEnd = band.Bounds.Right - 16;
        if (lineEnd - lineStart > 20)
        {
            var linePen = new Pen(new SolidColorBrush(Color.FromArgb(palette.BandLineAlpha, accent.R, accent.G, accent.B)), 1);
            context.DrawLine(linePen, new Point(lineStart, dotY), new Point(lineEnd, dotY));
        }
    }

    private void DrawEdges(DrawingContext context, StarMapPalette palette, Rect visible)
    {
        string? hover = _hoverKey;
        foreach (StarMapEdgeLayout edge in _edges)
        {
            if (!edge.Bounds.Intersects(visible) || IsRelated(edge, hover)) continue;
            var paints = palette.EdgePaints[edge.Kind];
            context.DrawGeometry(null, hover is null ? paints.Line : paints.Dimmed, edge.Geometry);
        }

        if (hover is null) return;
        foreach (StarMapEdgeLayout edge in _edges)
        {
            if (!edge.Bounds.Intersects(visible) || !IsRelated(edge, hover)) continue;
            var paints = palette.EdgePaints[edge.Kind];
            context.DrawGeometry(null, paints.Halo, edge.Geometry);
            context.DrawGeometry(null, paints.Highlight, edge.Geometry);
            context.DrawEllipse(paints.Port, null, edge.End, 3.2, 3.2);
        }
    }

    private static bool IsRelated(StarMapEdgeLayout edge, string? key) => key is not null &&
        (string.Equals(edge.ToKey, key, StringComparison.OrdinalIgnoreCase) ||
         string.Equals(edge.FromKey, key, StringComparison.OrdinalIgnoreCase));

    private void DrawNode(DrawingContext context, StarMapNodeLayout layout, StarMapPalette palette)
    {
        StarMapNode node = layout.Node;
        Rect rect = layout.Bounds;
        if (node.IsRoot)
        {
            DrawRootNode(context, node, rect, palette);
            return;
        }

        Color accent = palette.Accent(node.Lane);
        bool hovered = _hoverKey is not null && string.Equals(node.KeyOrDefault, _hoverKey, StringComparison.OrdinalIgnoreCase);
        const double radius = 12;
        if (hovered)
        {
            // 浅色下悬停光晕稍收一点，避免白卡片外沿出现明显色边。
            context.DrawRectangle(new SolidColorBrush(Color.FromArgb(palette.NodeHoverHaloAlpha, accent.R, accent.G, accent.B)), null, rect.Inflate(2.5), radius + 2, radius + 2);
        }
        IBrush fill = hovered ? palette.NodeHoverBrush : palette.NodeBodyBrush;
        var border = new Pen(new SolidColorBrush(Color.FromArgb((byte)(hovered ? 235 : palette.NodeBorderAlpha), accent.R, accent.G, accent.B)), hovered ? 1.4 : 1);
        context.DrawRectangle(fill, border, rect, radius, radius);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb((byte)(hovered ? 240 : palette.NodeBarAlpha), accent.R, accent.G, accent.B)), null,
            new Rect(rect.X, rect.Y + 12, 2.6, rect.Height - 24), 1.3, 1.3);

        DrawNodeIcon(context, node, new Rect(rect.X + 11, rect.Y + (rect.Height - 30) / 2, 30, 30), 9, palette);

        double textX = rect.X + 49;
        double maxWidth = rect.Right - textX - (node.CanOpen ? 20 : 8);
        FormattedText title = MakeText(node.DisplayTitle, 12.5, FontWeight.SemiBold, palette.TitleColor, maxWidth);
        context.DrawText(title, new Point(textX, rect.Y + 8.5));
        Color versionColor = palette.VersionColor(accent);
        FormattedText version = MakeText(node.DisplayVersion, 10.5, FontWeight.Medium, versionColor, maxWidth);
        context.DrawText(version, new Point(textX, rect.Y + 26.5));

        if (node.CanOpen)
        {
            FormattedText arrow = MakeText("›", 15, FontWeight.SemiBold, Color.FromArgb(palette.NodeArrowAlpha, accent.R, accent.G, accent.B), 0);
            context.DrawText(arrow, new Point(rect.Right - 15, rect.Y + (rect.Height - arrow.Height) / 2));
        }
    }

    private void DrawRootNode(DrawingContext context, StarMapNode node, Rect rect, StarMapPalette palette)
    {
        Color accent = palette.RootBorderColor;
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(palette.RootShadowAlpha, accent.R, accent.G, accent.B)), null, rect.Inflate(3).Translate(new Vector(0, 2)), 19, 19);
        context.DrawRectangle(palette.RootBodyBrush, palette.RootBorderPen, rect, 16, 16);
        // 左上角高光，让根节点像一张微微发光的卡片。
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(palette.RootHighlightAlpha, 255, 255, 255)), null, new Rect(rect.X + 12, rect.Y + 1.5, rect.Width - 24, 1.5), 0.75, 0.75);

        DrawNodeIcon(context, node, new Rect(rect.X + 13, rect.Y + (rect.Height - 42) / 2, 42, 42), 11, palette);

        double textX = rect.X + 66;
        double maxWidth = rect.Right - textX - 10;
        FormattedText title = MakeText(node.DisplayTitle, 14, FontWeight.SemiBold, palette.RootTitleColor, maxWidth);
        context.DrawText(title, new Point(textX, rect.Y + 13));
        FormattedText version = MakeText(node.DisplayVersion, 11, FontWeight.Medium, palette.RootSubColor, maxWidth);
        context.DrawText(version, new Point(textX, rect.Y + 35));

        string badgeText = L.T("Download.Detail.StarMap.RootBadge", "当前项目");
        FormattedText badge = MakeText(badgeText, 9.5, FontWeight.SemiBold, palette.RootBadgeColor, 0);
        var badgeRect = new Rect(textX, rect.Y + 56, badge.Width + 14, 17);
        context.DrawRectangle(new SolidColorBrush(Color.FromArgb(palette.RootBadgeBackdropAlpha, accent.R, accent.G, accent.B)), null, badgeRect, 8.5, 8.5);
        context.DrawText(badge, new Point(textX + 7, rect.Y + 56 + (17 - badge.Height) / 2));
    }

    private void DrawNodeIcon(DrawingContext context, StarMapNode node, Rect iconRect, double radius, StarMapPalette palette)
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
        Color accent = node.IsRoot ? palette.RootBorderColor : palette.Accent(node.Lane);
        var baseColor = palette.IconFallbackFill(accent);
        context.DrawRectangle(new SolidColorBrush(baseColor), new Pen(new SolidColorBrush(Color.FromArgb(palette.IconBorderAlpha, accent.R, accent.G, accent.B)), 1), iconRect, radius, radius);
        string initial = InitialOf(node.DisplayTitle);
        FormattedText text = MakeText(initial, iconRect.Width * 0.46, FontWeight.Bold, palette.IconFallbackGlyph(accent), 0);
        context.DrawText(text, new Point(iconRect.Center.X - text.Width / 2, iconRect.Center.Y - text.Height / 2));
    }

    private static string InitialOf(string title)
    {
        string trimmed = (title ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "?";
        // 中文取第一个字；拉丁字母取大写首字母。
        return StringInfo.GetNextTextElement(trimmed).ToUpperInvariant();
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

    private FormattedText MakeText(string text, double fontSize, FontWeight weight, Color color, double maxWidth)
    {
        string value = text ?? string.Empty;
        var key = (value, fontSize, weight, color, maxWidth);
        if (_labels.TryGetValue(key, out FormattedText? cached)) return cached;
        var typeface = new Typeface(FontFamily.Default, FontStyle.Normal, weight);
        var formatted = new FormattedText(value, CultureInfo.CurrentUICulture, FlowDirection.LeftToRight,
            typeface, fontSize, new SolidColorBrush(color));
        if (maxWidth > 0)
        {
            formatted.MaxTextWidth = maxWidth;
            formatted.MaxLineCount = 1;
            formatted.Trimming = TextTrimming.CharacterEllipsis;
        }
        _labels.Add(key, formatted);
        return formatted;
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

    /// <summary>星图的一整套自绘配色与透明度。深色与旧版逐值一致；浅色为亮底重新调配文字、描边与连线对比度。</summary>
    private sealed class StarMapPalette
    {
        public bool IsLight { get; init; }
        public Color TitleColor { get; init; }
        public Color RootBorderColor { get; init; }
        public Color RootSubColor { get; init; }
        public Color RootTitleColor { get; init; }
        public Color RootBadgeColor { get; init; }
        public Color SurfaceBorderColor { get; init; }
        public Color StarColor { get; init; }
        public double StarOpacity { get; init; }
        public Color RequiredAccent { get; init; }
        public Color OptionalAccent { get; init; }
        public Color IncompatibleAccent { get; init; }
        public Color EmbeddedAccent { get; init; }
        public Color DependentAccent { get; init; }
        public IBrush BackdropBrush { get; set; } = null!;
        public IBrush BlueGlow { get; set; } = null!;
        public IBrush VioletGlow { get; set; } = null!;
        public IBrush RootBodyBrush { get; set; } = null!;
        public IBrush NodeBodyBrush { get; set; } = null!;
        public IBrush NodeHoverBrush { get; set; } = null!;
        public IPen SurfaceBorderPen { get; set; } = null!;
        public IPen RootBorderPen { get; set; } = null!;
        public byte BandFillAlpha { get; init; }
        public byte BandBorderAlpha { get; init; }
        public byte BandDotHaloAlpha { get; init; }
        public byte BandLineAlpha { get; init; }
        public byte EdgeAlpha { get; init; }
        public byte EdgeHoverGlowAlpha { get; init; }
        public byte EdgeHoverAlpha { get; init; }
        public byte NodeHoverHaloAlpha { get; init; }
        public byte NodeBorderAlpha { get; init; }
        public byte NodeBarAlpha { get; init; }
        public byte NodeArrowAlpha { get; init; }
        public byte RootShadowAlpha { get; init; }
        public byte RootHighlightAlpha { get; init; }
        public byte RootBadgeBackdropAlpha { get; init; }
        public byte IconBorderAlpha { get; init; }
        public (StarPoint Star, IBrush Brush)[] StarBrushes { get; private set; } = [];
        public Dictionary<StarMapLaneKind, (Pen Line, Pen Dimmed, Pen Halo, Pen Highlight, IBrush Port)> EdgePaints { get; } = new();

        private void PreparePaints()
        {
            StarBrushes = Stars.Select(star =>
            {
                byte alpha = (byte)Math.Clamp(Math.Round(star.Alpha * StarOpacity), 0, 255);
                return (star, (IBrush)new SolidColorBrush(Color.FromArgb(alpha, StarColor.R, StarColor.G, StarColor.B)));
            }).ToArray();
            foreach (StarMapLaneKind kind in Enum.GetValues<StarMapLaneKind>())
            {
                Color accent = Accent(kind);
                EdgePaints.Add(kind, (Line(EdgeAlpha, 1.5), Line((byte)(EdgeAlpha / 3), 1.2),
                    Line(EdgeHoverGlowAlpha, 5), Line(EdgeHoverAlpha, 2), new SolidColorBrush(accent)));

                Pen Line(byte alpha, double width) =>
                    new(new SolidColorBrush(Color.FromArgb(alpha, accent.R, accent.G, accent.B)), width, lineCap: PenLineCap.Round);
            }
        }

        public Color Accent(StarMapLaneKind kind) => kind switch
        {
            StarMapLaneKind.Required => RequiredAccent,
            StarMapLaneKind.Optional => OptionalAccent,
            StarMapLaneKind.Incompatible => IncompatibleAccent,
            StarMapLaneKind.Embedded => EmbeddedAccent,
            _ => DependentAccent,
        };

        /// <summary>节点副标题（版本号）：深色提亮强调色，浅色把强调色压向深蓝以保证小字号可读。</summary>
        public Color VersionColor(Color accent) => IsLight
            ? Mix(accent, Color.Parse("#172B4D"), 0.34)
            : Mix(accent, Colors.White, 0.22);

        public Color IconFallbackFill(Color accent) => IsLight
            ? Mix(Color.Parse("#EEF5FF"), accent, 0.24)
            : Color.FromArgb(255, (byte)(18 + accent.R * 0.24), (byte)(30 + accent.G * 0.24), (byte)(52 + accent.B * 0.24));

        public Color IconFallbackGlyph(Color accent) => IsLight
            ? Mix(accent, Color.Parse("#10244A"), 0.30)
            : Mix(accent, Colors.White, 0.35);

        private static LinearGradientBrush DiagonalGradient(Color from, Color to) => new()
        {
            StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
            EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(from, 0),
                new GradientStop(to, 1),
            },
        };

        private static RadialGradientBrush Glow(Color center, Color mid) => new()
        {
            Center = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            GradientOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RadiusX = new RelativeScalar(0.5, RelativeUnit.Relative),
            RadiusY = new RelativeScalar(0.5, RelativeUnit.Relative),
            GradientStops =
            {
                new GradientStop(center, 0),
                new GradientStop(mid, 0.55),
                new GradientStop(Color.FromArgb(0x00, center.R, center.G, center.B), 1),
            },
        };

        public static StarMapPalette CreateDark()
        {
            // 深色沿用初始版的夜空配色，所有 alpha 与旧实现一致。
            const string rootBorder = "#7EB0FF";
            var palette = new StarMapPalette
            {
                IsLight = false,
                TitleColor = Color.Parse("#EEF4FF"),
                RootBorderColor = Color.Parse(rootBorder),
                RootSubColor = Color.Parse("#B7CFF7"),
                RootTitleColor = Colors.White,
                RootBadgeColor = Color.Parse("#BBD4FF"),
                SurfaceBorderColor = Color.Parse("#2B3D5E"),
                StarColor = Color.Parse("#FFFFFF"),
                StarOpacity = 1.0,
                RequiredAccent = Color.Parse("#5B9DFF"),
                OptionalAccent = Color.Parse("#F5B955"),
                IncompatibleAccent = Color.Parse("#F87171"),
                EmbeddedAccent = Color.Parse("#34D399"),
                DependentAccent = Color.Parse("#C084FC"),
                BandFillAlpha = 17,
                BandBorderAlpha = 52,
                BandDotHaloAlpha = 70,
                BandLineAlpha = 30,
                EdgeAlpha = 112,
                EdgeHoverGlowAlpha = 52,
                EdgeHoverAlpha = 240,
                NodeHoverHaloAlpha = 46,
                NodeBorderAlpha = 120,
                NodeBarAlpha = 150,
                NodeArrowAlpha = 150,
                RootShadowAlpha = 38,
                RootHighlightAlpha = 28,
                RootBadgeBackdropAlpha = 40,
                IconBorderAlpha = 120,
            };
            palette.BackdropBrush = new LinearGradientBrush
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
            var rootBorderColor = Color.Parse(rootBorder);
            palette.BlueGlow = Glow(Color.FromArgb(0x44, 0x3B, 0x82, 0xF6), Color.FromArgb(0x14, 0x3B, 0x82, 0xF6));
            palette.VioletGlow = Glow(Color.FromArgb(0x3A, 0x8B, 0x5C, 0xF6), Color.FromArgb(0x10, 0x8B, 0x5C, 0xF6));
            palette.RootBodyBrush = DiagonalGradient(Color.Parse("#203A66"), Color.Parse("#12223D"));
            palette.NodeBodyBrush = new SolidColorBrush(Color.Parse("#152238"));
            palette.NodeHoverBrush = new SolidColorBrush(Color.Parse("#1D3050"));
            palette.SurfaceBorderPen = new Pen(new SolidColorBrush(palette.SurfaceBorderColor), 1);
            palette.RootBorderPen = new Pen(new SolidColorBrush(rootBorderColor), 1.3);
            palette.PreparePaints();
            return palette;
        }

        public static StarMapPalette CreateLight()
        {
            // 浅色是明亮、低饱和的蓝紫白天画布：白卡片、深蓝正文、同色系加深的强调色与描边。
            var palette = new StarMapPalette
            {
                IsLight = true,
                TitleColor = Color.Parse("#172B4D"),
                RootBorderColor = Color.Parse("#2B63D9"),
                RootSubColor = Color.Parse("#E6F0FF"),
                RootTitleColor = Colors.White,
                RootBadgeColor = Colors.White,
                SurfaceBorderColor = Color.Parse("#C7D6EC"),
                StarColor = Color.Parse("#6C8CD5"),
                StarOpacity = 0.42,
                RequiredAccent = Color.Parse("#2563EB"),
                OptionalAccent = Color.Parse("#B45309"),
                IncompatibleAccent = Color.Parse("#DC2626"),
                EmbeddedAccent = Color.Parse("#047857"),
                DependentAccent = Color.Parse("#7C3AED"),
                BandFillAlpha = 30,
                BandBorderAlpha = 64,
                BandDotHaloAlpha = 58,
                BandLineAlpha = 44,
                EdgeAlpha = 124,
                EdgeHoverGlowAlpha = 38,
                EdgeHoverAlpha = 235,
                NodeHoverHaloAlpha = 38,
                NodeBorderAlpha = 132,
                NodeBarAlpha = 215,
                NodeArrowAlpha = 195,
                RootShadowAlpha = 30,
                RootHighlightAlpha = 54,
                RootBadgeBackdropAlpha = 44,
                IconBorderAlpha = 110,
            };
            palette.BackdropBrush = new LinearGradientBrush
            {
                StartPoint = new RelativePoint(0, 0, RelativeUnit.Relative),
                EndPoint = new RelativePoint(1, 1, RelativeUnit.Relative),
                GradientStops =
                {
                    new GradientStop(Color.Parse("#F8FBFF"), 0),
                    new GradientStop(Color.Parse("#EEF4FF"), 0.52),
                    new GradientStop(Color.Parse("#F3F1FF"), 1),
                },
            };
            palette.BlueGlow = Glow(Color.FromArgb(0x32, 0x60, 0xA5, 0xFA), Color.FromArgb(0x14, 0x60, 0xA5, 0xFA));
            palette.VioletGlow = Glow(Color.FromArgb(0x2C, 0xA7, 0x8B, 0xFA), Color.FromArgb(0x10, 0xA7, 0x8B, 0xFA));
            palette.RootBodyBrush = DiagonalGradient(Color.Parse("#4F8DFF"), Color.Parse("#2E6BE6"));
            palette.NodeBodyBrush = new SolidColorBrush(Color.Parse("#FFFFFF"));
            palette.NodeHoverBrush = new SolidColorBrush(Color.Parse("#F0F6FF"));
            palette.SurfaceBorderPen = new Pen(new SolidColorBrush(palette.SurfaceBorderColor), 1);
            palette.RootBorderPen = new Pen(new SolidColorBrush(palette.RootBorderColor), 1.3);
            palette.PreparePaints();
            return palette;
        }
    }

    private readonly struct StarPoint
    {
        public double X { get; init; }
        public double Y { get; init; }
        public double Size { get; init; }
        public byte Alpha { get; init; }
    }
}
