using Mofumofu.Launcher.Controls;
using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Transformation;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views.Widgets;
using Mofumofu.Launcher.Web;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views;

public partial class HomeView : UserControl, IRetainedPage
{
    private const int HintPulseDelayMs = 110;
    private const int GridLinesHideDelayMs = 240;
    private const int WidgetDrawerCloseDelayMs = 240;

    private const int DefaultGridColumns = LocalSettings.DefaultHomeGridColumns;
    private const int DefaultGridRows = LocalSettings.DefaultHomeGridRows;
    private const int FreeRowLimit = 400;
    private const int FreeExtraRows = 8;

    private const double Gap = 12;
    private const double HoldMilliseconds = 1000;
    private const double HoldTolerance = 10;

    private const double RowMinHeight = 36;

    private const int LayoutVersion = 5;

    private sealed class WidgetHost
    {
        public WidgetHost(WidgetDefinition definition, Grid host, Border resizeHandle)
        {
            Definition = definition;
            Host = host;
            ResizeHandle = resizeHandle;
        }

        public WidgetDefinition Definition { get; }
        public Grid Host { get; }
        public Border ResizeHandle { get; }

        /// <summary>玻璃卡外壳：尺寸变化时只换里面的内容，卡片本身不重建。</summary>
        public NekoCard? Card { get; set; }

        /// <summary>当前生效的尺寸上下文（网格列 / 行数）。</summary>
        public WidgetSizeContext Size { get; set; }
    }

    private readonly List<WidgetHost> _widgets = new();
    private readonly Dictionary<string, DesktopWidgetPlacement> _placements = new();
    private List<DesktopWidgetPage> _widgetPages = new();
    private int _activeWidgetPage;

    private DispatcherTimer? _holdProgressTimer;
    private long _holdStartedAt;
    /// <summary>长按进度动画代次：新一轮按下时 +1，让上一轮还在淡出的描边收尾逻辑不再隐藏新描边。</summary>
    private int _holdGeneration;
    private WidgetHost? _pressHost;
    private WidgetHost? _dragHost;
    private WidgetHost? _resizeHost;
    private WidgetHost? _libraryCandidate;
    private IPointer? _pressPointer;
    private Point _libraryPressPoint;
    private bool _dragFromLibrary;

    private Point _pressPoint;
    private Point _lastPointer;
    private Point _grabOffsetBoard;
    private int _targetX;
    private int _targetY;
    private bool _pressing;
    private bool _dragging;
    private bool _resizing;
    private bool _overDelete;
    private double _cellWidth = 48;
    private double _rowHeight = 66;
    private int _cols = DefaultGridColumns;
    private int _rows = DefaultGridRows;
    private bool _freeScroll;
    private int _appliedGridColumns = DefaultGridColumns;
    private int _appliedGridRows = DefaultGridRows;
    private bool _appliedFreeScroll;
    private bool _boardReady;
    private int _resizeStartW;
    private int _resizeStartH;
    private string _drawerQuery = string.Empty;

    /// <summary>正在播放删除动画的组件 id：防止连点 / 重复触发导致动画被打断。</summary>
    private readonly HashSet<string> _removingIds = new();

    private const int LiftMs = 150;
    private const int LandMs = 220;
    private const int DeleteMs = 240;

    /// <summary>当前模式允许的最大行数：固定模式只到网格行数，自由滚动给到很深的放置范围。</summary>
    private int RowLimit => _freeScroll ? FreeRowLimit : _rows;

    public HomeView()
    {
        InitializeComponent();

        WidgetBoard.Background = Brushes.Transparent;
        BuildWidgetHosts();
        BuildBoardInteractions();

        // 插件动态小组件增删改 → 增量同步宿主（不走全量重建，避免闪烁）
        WidgetRegistry.Changed += OnDynamicWidgetsChanged;
        DetachedFromVisualTree += (_, _) => WidgetRegistry.Changed -= OnDynamicWidgetsChanged;

        AddHandler(PointerMovedEvent, OnRootPointerMoved, RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, OnRootPointerReleased, RoutingStrategies.Bubble, true);

        BoardScroll.SizeChanged += (_, _) => LayoutBoard();
        Loaded += (_, _) =>
        {
            _boardReady = true;
            LoadLayout();
            LayoutBoard();
            RefreshDrawer();
        };

        _themeVersion = ThemeManager.Version;
        // 真实挂载 / 摘挂与导航宿主的停用 / 启用走同一对方法，
        // 页面被保留在树上时（停用）也能拿到一样的收尾语义。
        AttachedToVisualTree += (_, _) => ((IRetainedPage)this).ActivatePage();
        DetachedFromVisualTree += (_, _) => ((IRetainedPage)this).DeactivatePage();
    }

    void IRetainedPage.ActivatePage()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
        ThemeManager.ThemeChanged += OnThemeChanged;
        if (_themeVersion != ThemeManager.Version)
        {
            OnThemeChanged();
        }

        // 主页是保留页（停用时不卸载），离开设置页切回主页时不会重走 Loaded；
        // 网格行列 / 自由滚动改过后要在这里按最新设置重载并重排，否则仍按旧格子显示。
        if (_boardReady && GridSettingsChanged())
        {
            LoadLayout();
            LayoutBoard();
            RefreshDrawer();
        }
    }

    void IRetainedPage.DeactivatePage()
    {
        ThemeManager.ThemeChanged -= OnThemeChanged;
    }

    private int _themeVersion = -1;

    private void BuildWidgetHosts()
    {
        foreach (var definition in WidgetRegistry.All)
        {
            CreateWidgetHost(definition);
        }
    }

    private void CreateWidgetHost(WidgetDefinition definition)
    {
        {
            var host = new Grid
            {
                ClipToBounds = true,
                IsVisible = false,
                RenderTransformOrigin = RelativePoint.Center,
            };

            SetWidgetTransitions(host, LiftMs, new CubicEaseOut());

            // 先按默认尺寸建一份，等布局读出真实格子数后再决定要不要按新断点重建。
            var size = new WidgetSizeContext(definition.DefaultW, definition.DefaultH);
            var card = BuildCard(definition, size);
            host.Children.Add(card);

            var marker = new Border
            {
                Width = 10,
                Height = 10,
                Margin = new Thickness(0, 0, 4, 4),
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                BorderBrush = ThemeTokens.Brush("NekoAccentBrush"),
                BorderThickness = new Thickness(0, 0, 2, 2),
                CornerRadius = UiShapes.BottomRightSmall,
            };

            var resizeHandle = new Border
            {
                Width = 20,
                Height = 20,
                Background = Brushes.Transparent,
                HorizontalAlignment = HorizontalAlignment.Right,
                VerticalAlignment = VerticalAlignment.Bottom,
                Opacity = 0,
                Cursor = new Cursor(StandardCursorType.BottomRightCorner),
                Child = marker,
            };
            host.Children.Add(resizeHandle);

            WidgetLayer.Children.Add(host);
            _widgets.Add(new WidgetHost(definition, host, resizeHandle) { Card = card, Size = size });
        }
    }

    private void OnDynamicWidgetsChanged()
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(OnDynamicWidgetsChanged);
            return;
        }

        List<string> dynamicIds = WidgetRegistry.DynamicIds.ToList();

        foreach (WidgetHost stale in _widgets
                     .Where(widget => IsDynamicWidgetId(widget.Definition.Id) &&
                                      dynamicIds.Contains(widget.Definition.Id) == false)
                     .ToList())
        {
            WidgetLayer.Children.Remove(stale.Host);
            _widgets.Remove(stale);
            _placements.Remove(stale.Definition.Id);
        }

        foreach (WidgetHost existing in _widgets
                     .Where(widget => IsDynamicWidgetId(widget.Definition.Id))
                     .ToList())
        {
            var fresh = WidgetRegistry.ById(existing.Definition.Id);
            if (fresh is null || ReferenceEquals(fresh, existing.Definition)) continue;

            bool wasVisible = existing.Host.IsVisible;
            var placement = _placements.TryGetValue(existing.Definition.Id, out var current)
                ? new { current.X, current.Y, current.W, current.H }
                : null;

            WidgetLayer.Children.Remove(existing.Host);
            _widgets.Remove(existing);
            _placements.Remove(existing.Definition.Id);

            CreateWidgetHost(fresh);
            if (placement is not null && _widgets.FirstOrDefault(w => w.Definition.Id == fresh.Id) is { } created)
            {
                _placements[fresh.Id] = new DesktopWidgetPlacement
                {
                    Id = fresh.Id, X = placement.X, Y = placement.Y, W = placement.W, H = placement.H,
                };
                created.Host.IsVisible = wasVisible;
            }
        }

        foreach (string id in dynamicIds)
        {
            if (_widgets.Any(widget => widget.Definition.Id == id)) continue;
            var definition = WidgetRegistry.ById(id);
            if (definition is not null) CreateWidgetHost(definition);
        }

        RefreshDrawer();
        LayoutBoard();
        SaveLayout();
    }

    private static bool IsDynamicWidgetId(string id) => id.Contains('.');

    private NekoCard BuildCard(WidgetDefinition definition, WidgetSizeContext size)
    {
        var glass = new NekoCard
        {
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(0),
        };
        glass.Loaded += (_, _) => GlassEffects.ApplyToCard(glass);
        glass.Content = BuildInner(definition, size);
        return glass;
    }

    /// <summary>
    /// 按尺寸构建小组件内容；构建失败时退回一条提示，而不是让整块桌面报错。
    /// </summary>
    private Control BuildInner(WidgetDefinition definition, WidgetSizeContext size)
    {
        try
        {
            var inner = definition.BuildFor(size);
            if (inner is Border border)
            {
                // 外观交给外层玻璃卡：内层退化成纯内容容器，去掉底色和描边，
                // 否则会和玻璃卡的边框叠成「卡中卡」。
                border.Background = Brushes.Transparent;
                border.BorderThickness = new Thickness(0);
                // 小组件工厂（WidgetChrome.Card）会给每张卡挂一层原生背影模糊。
                // 外层 NekoCard 已经负责毛玻璃，这层内层模糊藏在透明底后面看不见，
                // 却会让 Avalonia 为每张小组件多留一份 Retained 背景快照。实测去掉后
                // 稳态工作集少约三十兆，详见 docs/PERFORMANCE_OPTIMIZATION.md 第 21 节。
                border.BackdropEffect = null;
                border.BackdropEffectCache = null;
            }

            return inner;
        }
        catch (Exception ex)
        {
            try
            {
                System.IO.File.AppendAllText(
                    System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mofu-widget-build.log"),
                    $"{DateTime.Now:O} render failed: {definition.Id}: {ex.GetType().Name}: {ex.Message}{Environment.NewLine}");
            }
            catch
            {
            }

            return WidgetChrome.Notice(L.T("Home.Widget.RenderFailed", "「{0}」渲染失败：{1}", definition.Title, ex.Message));
        }
    }

    /// <summary>
    /// 尺寸跨断点时按新尺寸重建内容：换掉上一套布局，而不是把它拉伸。
    /// </summary>
    private void RebuildWidget(WidgetHost widget)
    {
        if (widget.Card is null) return;
        widget.Card.Content = BuildInner(widget.Definition, widget.Size);
    }

    /// <summary>
    /// 把小组件的当前格子数同步到尺寸上下文；跨断点时重建内容。
    /// 同一断点内只改格子数不重建，避免拖拽过程中反复构建内容。
    /// </summary>
    private void ApplyWidgetSize(WidgetHost widget, int columns, int rows)
    {
        var size = new WidgetSizeContext(columns, rows);
        if (widget.Size == size) return;

        var previous = widget.Size;
        widget.Size = size;

        if (widget.Definition.BuildResponsive is null) return;
        if (previous.Breakpoint == size.Breakpoint) return;

        RebuildWidget(widget);
    }

    private void BuildBoardInteractions()
    {
        foreach (var widget in _widgets)
        {
            var captured = widget;
            captured.Host.PointerPressed += (_, e) => OnWidgetPointerPressed(captured, e);
            captured.Host.PointerEntered += (_, _) => captured.ResizeHandle.Opacity = 1;
            captured.Host.PointerExited += (_, _) =>
            {
                if (!_resizing) captured.ResizeHandle.Opacity = 0;
            };
            captured.ResizeHandle.PointerPressed += (_, e) => OnResizeHandlePressed(captured, e);
            captured.ResizeHandle.PointerReleased += (_, _) => EndResize();
            captured.ResizeHandle.DoubleTapped += (_, _) => ResetWidgetSize(captured);

            var removeItem = new MenuItem { Header = L.T("Home.Menu.RemoveWidget", "移除组件") };
            removeItem.Click += (_, _) => RemoveWidget(captured);
            var resetItem = new MenuItem { Header = L.T("Home.Menu.ResetSize", "恢复默认大小") };
            resetItem.Click += (_, _) => ResetWidgetSize(captured);
            captured.Host.ContextMenu = new ContextMenu { ItemsSource = new[] { removeItem, resetItem } };
        }

        WidgetBoard.ContextMenu = BuildDesktopMenu();
    }

    private ContextMenu BuildDesktopMenu()
    {
        var wallpaper = new MenuItem { Header = L.T("Home.Menu.Wallpaper", "更换壁纸") };
        wallpaper.Click += (_, _) => Shell.Go("settings");

        var arrange = new MenuItem { Header = L.T("Home.Menu.Arrange", "整理桌面") };
        arrange.Click += (_, _) => ArrangeDesktop();

        var library = new MenuItem { Header = L.T("Home.Menu.OpenLibrary", "打开组件盒") };
        library.Click += (_, _) => OpenWidgetDrawer();

        return new ContextMenu { ItemsSource = new[] { wallpaper, arrange, library } };
    }

    private void OnThemeChanged()
    {
        _themeVersion = ThemeManager.Version;
        foreach (var widget in _widgets)
        {
            widget.Host.Children.Clear();
            var card = BuildCard(widget.Definition, widget.Size);
            widget.Card = card;
            widget.Host.Children.Add(card);
            widget.Host.Children.Add(widget.ResizeHandle);
        }

        ApplyDragVisualBrushes(false);
        RefreshDrawer();
    }

    private static void SetWidgetTransitions(Control target, int milliseconds, Easing easing)
    {
        var duration = TimeSpan.FromMilliseconds(milliseconds);
        target.Transitions = new Transitions
        {
            new DoubleTransition { Property = Visual.OpacityProperty, Duration = duration, Easing = easing },
            new TransformOperationsTransition
            {
                Property = Visual.RenderTransformProperty, Duration = duration, Easing = easing,
            },
        };
    }

    /// <summary>
    /// 瞬时把控件摆到起点，再在下一次渲染过渡到终点。
    /// 一次性动画（落位 / 坍缩 / 脉冲）都走这里：先改起点不会被过渡成「反向动画」。
    /// </summary>
    private static void PlayMotion(Control target, string from, string to, int milliseconds, Easing easing,
        double? fromOpacity = null, double? toOpacity = null)
    {
        if (!UiAnimations.Enabled)
        {
            target.RenderTransform = ParseTransform(to);
            if (toOpacity is { } final) target.Opacity = final;
            return;
        }

        var opacity = target.Opacity;
        target.Transitions = null;
        target.Opacity = fromOpacity ?? opacity;
        target.RenderTransform = ParseTransform(from);
        SetWidgetTransitions(target, milliseconds, easing);

        Dispatcher.UIThread.Post(() =>
        {
            target.Opacity = toOpacity ?? target.Opacity;
            target.RenderTransform = ParseTransform(to);
        }, DispatcherPriority.Render);
    }

    private static TransformOperations ParseTransform(string value)
    {
        try
        {
            return TransformOperations.Parse(value);
        }
        catch (Exception)
        {
            return TransformOperations.Parse("translate(0px, 0px) scale(1)");
        }
    }

    private static string Transform(double x, double y, double scale, double rotate = 0)
    {
        var text = $"translate({Number(x)}px, {Number(y)}px) scale({Number(scale)})";
        return rotate == 0 ? text : text + $" rotate({Number(rotate)}deg)";
    }

    /// <summary>TransformOperations 按 InvariantCulture 解析，小数点不能跟着系统语言走。</summary>
    private static string Number(double value) => value.ToString("0.###", CultureInfo.InvariantCulture);

    private void PlayLandAnimation(WidgetHost widget, double fromLeft, double fromTop)
    {
        Control host = widget.Host;
        var dx = fromLeft - Canvas.GetLeft(host);
        var dy = fromTop - Canvas.GetTop(host);
        if (double.IsNaN(dx) || double.IsNaN(dy) || double.IsInfinity(dx) || double.IsInfinity(dy))
        {
            dx = 0;
            dy = 0;
        }

        // 原地放下也给一点回弹，否则看起来像什么都没发生
        var from = Math.Abs(dx) < 0.5 && Math.Abs(dy) < 0.5
            ? Transform(0, 0, 1.025)
            : Transform(dx, dy, 0.985);

        PlayMotion(host, from, Transform(0, 0, 1), LandMs, new CubicEaseOut(), toOpacity: 1);
    }

    private Point? DeleteZoneCenterInBoard()
    {
        if (DeleteHint.IsVisible && DeleteHint.Bounds.Width > 0
            && DeleteHint.TranslatePoint(
                new Point(DeleteHint.Bounds.Width / 2, DeleteHint.Bounds.Height / 2), WidgetBoard) is { } hint)
        {
            return hint;
        }

        return this.TranslatePoint(
            new Point(BoardScroll.Bounds.Width / 2, Math.Max(0, BoardScroll.Bounds.Height - 46)), WidgetBoard);
    }

    private (double Dx, double Dy) DeleteZonePull(WidgetHost widget)
    {
        var host = widget.Host;
        var width = host.Width > 0 ? host.Width : host.Bounds.Width;
        var height = host.Height > 0 ? host.Height : host.Bounds.Height;
        var center = new Point(Canvas.GetLeft(host) + width / 2, Canvas.GetTop(host) + height / 2);

        if (DeleteZoneCenterInBoard() is not { } target) return (0, 34);

        return ((target.X - center.X) * 0.72, (target.Y - center.Y) * 0.72);
    }

    private async void PulseDeleteZone()
    {
        if (!UiAnimations.Enabled || !DeleteHint.IsVisible) return;

        DeleteHint.RenderTransformOrigin = RelativePoint.Center;
        PlayMotion(DeleteHint, Transform(0, 0, 1.04), Transform(0, 0, 1.16), 110, new CubicEaseOut());
        await Task.Delay(HintPulseDelayMs);
        PlayMotion(DeleteHint, Transform(0, 0, 1.16), Transform(0, 0, 1), 180, new CubicEaseOut());
    }

    private void SetDeleteZoneHover(bool over)
    {
        DeleteHint.RenderTransformOrigin = RelativePoint.Center;
        DragGhost.RenderTransformOrigin = RelativePoint.Center;

        PlayMotion(DeleteHint,
            Transform(0, 0, over ? 1 : 1.08),
            Transform(0, 0, over ? 1.08 : 1),
            150, new CubicEaseOut());

        PlayMotion(DragGhost,
            Transform(0, 0, over ? 1 : 0.9),
            Transform(0, 0, over ? 0.9 : 1),
            150, new CubicEaseOut());
    }

    /// <summary>
    /// 从本地设置读取主页网格：固定模式（默认）下页面锁在一屏内、不滚动；
    /// 自由滚动模式下只锁定列数，行方向随组件数量增长。
    /// </summary>
    private void ApplyGridSettings()
    {
        var settings = LocalSettings.Current;
        int columns = LocalSettings.NormalizeHomeGridColumns(settings.HomeGridColumns);
        int rows = LocalSettings.NormalizeHomeGridRows(settings.HomeGridRows);
        if (columns != settings.HomeGridColumns) settings.HomeGridColumns = columns;
        if (rows != settings.HomeGridRows) settings.HomeGridRows = rows;

        _cols = columns;
        _rows = rows;
        _freeScroll = settings.HomeFreeScroll;
        _appliedGridColumns = columns;
        _appliedGridRows = rows;
        _appliedFreeScroll = _freeScroll;

        BoardScroll.VerticalScrollBarVisibility = _freeScroll
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;

        if (!_freeScroll) BoardScroll.Offset = new Vector(0, 0);
    }

    private bool GridSettingsChanged()
    {
        var settings = LocalSettings.Current;
        return LocalSettings.NormalizeHomeGridColumns(settings.HomeGridColumns) != _appliedGridColumns ||
               LocalSettings.NormalizeHomeGridRows(settings.HomeGridRows) != _appliedGridRows ||
               settings.HomeFreeScroll != _appliedFreeScroll;
    }

    private void LoadLayout()
    {
        ApplyGridSettings();

        _widgetPages = LocalSettings.Current.DesktopWidgetPages;
        if (_widgetPages.Count == 0)
        {
            var first = new DesktopWidgetPage
            {
                Id = "page-1",
                Name = "1",
                Widgets = LocalSettings.Current.DesktopWidgets ?? new(),
            };
            _widgetPages.Add(first);
        }

        foreach (DesktopWidgetPage page in _widgetPages)
        {
            page.Widgets ??= new();
        }

        _activeWidgetPage = Math.Clamp(LocalSettings.Current.ActiveDesktopWidgetPage, 0, _widgetPages.Count - 1);
        LoadActivePage(applyDefault: true);
        RebuildPageTabs();
    }

    private void LoadActivePage(bool applyDefault)
    {
        _placements.Clear();
        DesktopWidgetPage page = _widgetPages[_activeWidgetPage];
        var needsDefault = applyDefault && LocalSettings.Current.DesktopLayoutVersion < LayoutVersion &&
                           _activeWidgetPage == 0;

        if (!needsDefault && page.Widgets.Count > 0)
        {
            foreach (var placement in page.Widgets)
            {
                var definition = WidgetRegistry.ById(placement.Id);
                if (definition is null) continue;
                if (placement.W < 1 || placement.H < 1) continue;
                _placements[placement.Id] = placement;
            }
        }

        if (_placements.Count == 0 && applyDefault && _activeWidgetPage == 0)
        {
            foreach (var item in WidgetRegistry.DefaultLayout)
            {
                var definition = WidgetRegistry.ById(item.Id);
                if (definition is null) continue;

                _placements[item.Id] = new DesktopWidgetPlacement
                {
                    Id = item.Id,
                    X = item.X,
                    Y = item.Y,
                    W = item.W,
                    H = item.H,
                };
            }
        }

        if (needsDefault) LocalSettings.Current.DesktopLayoutVersion = LayoutVersion;
        NormalizePlacements();
        SaveLayout();
    }

    /// <summary>
    /// 网格设置变化（尤其关闭自由滚动、缩小行列）后，把旧摆放夹回可用范围，避免组件被裁掉。
    /// 固定模式下行数上限就是用户设置的行数；自由滚动模式只限制列。
    /// </summary>
    private void NormalizePlacements()
    {
        foreach (var placement in _placements.Values)
        {
            placement.W = Math.Clamp(placement.W, 1, _cols);
            placement.H = Math.Clamp(placement.H, 1, _freeScroll ? FreeRowLimit : _rows);
            placement.X = Math.Clamp(placement.X, 0, Math.Max(0, _cols - placement.W));
            placement.Y = Math.Clamp(placement.Y, 0, Math.Max(0, RowLimit - placement.H));
        }
    }

    private void SwitchWidgetPage(int index)
    {
        if (index < 0 || index >= _widgetPages.Count || index == _activeWidgetPage) return;

        SaveLayout();
        _activeWidgetPage = index;
        LoadActivePage(applyDefault: false);
        BoardScroll.Offset = new Vector(0, 0);
        LayoutBoard();
        RebuildPageTabs();
        _ = CloseWidgetDrawerAsync();
    }

    private void RebuildPageTabs()
    {
        WidgetPageTabs.Children.Clear();
        for (var index = 0; index < _widgetPages.Count; index++)
        {
            int pageIndex = index;
            var button = new Button
            {
                Content = (index + 1).ToString(),
                Height = 34,
                MinWidth = 34,
                Padding = new Thickness(10, 0),
                CornerRadius = UiShapes.Button,
                FontSize = 12,
                VerticalAlignment = VerticalAlignment.Center,
            };
            button.Classes.Add("page-tab");
            if (index == _activeWidgetPage) button.Classes.Add("active");
            button.Click += (_, _) => SwitchWidgetPage(pageIndex);

            WidgetPageTabs.Children.Add(button);
        }
    }

    private void AddWidgetPage()
    {
        SaveLayout();
        var page = new DesktopWidgetPage
        {
            Id = "page-" + Guid.NewGuid().ToString("N")[..8],
            Name = (_widgetPages.Count + 1).ToString(),
        };
        _widgetPages.Add(page);
        _activeWidgetPage = _widgetPages.Count - 1;
        LoadActivePage(applyDefault: false);
        LayoutBoard();
        RebuildPageTabs();
        LocalSettings.Save();
        Shell.Toast(L.T("Home.Page.Added", "已新建组件页面「{0}」", page.Name));
    }

    private void ConfirmDeleteWidgetPage(int index)
    {
        if (index < 0 || index >= _widgetPages.Count) return;
        if (_widgetPages.Count <= 1)
        {
            Shell.Toast(L.T("Home.Page.LastOne", "至少保留一个组件页面"));
            return;
        }

        DesktopWidgetPage page = _widgetPages[index];
        var content = MofuDialog.Stack();
        content.Children.Add(MofuDialog.Message(
            L.T("Home.Page.DeleteConfirm", "确定删除「{0}」吗？页面里的组件摆放会被移除。", index + 1)));

        var cancel = MofuDialog.Cancel(L.T("Common.Cancel", "取消"), () => MofuDialog.Close(content));
        var confirm = MofuDialog.Confirm(L.T("Common.Ok", "确定"), () =>
        {
            MofuDialog.Close(content);
            DeleteWidgetPage(index);
        });
        content.Children.Add(MofuDialog.Footer(cancel, confirm));
        Shell.Dialog(content, L.T("Home.Page.Delete", "删除页面"));
    }

    private void DeleteWidgetPage(int index)
    {
        if (index < 0 || index >= _widgetPages.Count || _widgetPages.Count <= 1) return;

        SaveLayout();
        _widgetPages.RemoveAt(index);
        if (_activeWidgetPage >= _widgetPages.Count) _activeWidgetPage = _widgetPages.Count - 1;
        else if (_activeWidgetPage > index) _activeWidgetPage--;
        for (var i = 0; i < _widgetPages.Count; i++)
        {
            _widgetPages[i].Name = (i + 1).ToString();
        }
        LocalSettings.Current.DesktopWidgetPages = _widgetPages;
        LocalSettings.Current.ActiveDesktopWidgetPage = _activeWidgetPage;
        LocalSettings.Save();
        LoadActivePage(applyDefault: false);
        LayoutBoard();
        RebuildPageTabs();
        Shell.Toast(L.T("Home.Page.Deleted", "已删除组件页面"));
    }

    private static void DismissDialog(Control control) =>
        control.FindAncestorOfType<MofuDialogHost>(true)?.Manager?.DismissDialog();

    private void LayoutBoard()
    {
        var width = BoardScroll.Viewport.Width;
        if (width <= 1) width = BoardScroll.Bounds.Width;
        if (width <= 1) return;

        width = Math.Max(360, width);
        WidgetBoard.Width = width;
        WidgetLayer.Width = width;
        _cellWidth = Math.Max(16, (width - (_cols - 1) * Gap) / _cols);

        var viewportHeight = BoardScroll.Viewport.Height;
        if (viewportHeight <= 1) viewportHeight = BoardScroll.Bounds.Height;
        if (viewportHeight > 1)
        {
            // 固定模式把用户设置的行数铺满一屏；自由滚动模式沿用同一行高，只让画布向下增长。
            double available = Math.Max(120, viewportHeight - 24 - (_rows - 1) * Gap);
            _rowHeight = Math.Max(RowMinHeight, available / _rows);
        }

        foreach (var widget in _widgets)
        {
            if (!_placements.TryGetValue(widget.Definition.Id, out var placement))
            {
                widget.Host.IsVisible = false;
                continue;
            }

            // 尺寸变了就按新断点重建内容（跨断点时才重建）。
            ApplyWidgetSize(widget, placement.W, placement.H);

            var left = placement.X * (_cellWidth + Gap);
            var top = placement.Y * (_rowHeight + Gap);
            var widgetWidth = placement.W * _cellWidth + (placement.W - 1) * Gap;
            var widgetHeight = placement.H * _rowHeight + (placement.H - 1) * Gap;

            widget.Host.IsVisible = true;
            Canvas.SetLeft(widget.Host, left);
            Canvas.SetTop(widget.Host, top);
            // 严格按格子尺寸摆放：不要再用 180×120 的最小像素撑开，
            // 否则列/行调密之后卡片会越出自己的格子压到邻居上。
            widget.Host.Width = Math.Max(1, widgetWidth);
            widget.Host.Height = Math.Max(1, widgetHeight);
        }

        int usedRows = _placements.Count == 0
            ? _rows
            : Math.Max(_rows, _placements.Values.Max(p => p.Y + p.H));
        int boardRows = _freeScroll ? usedRows + FreeExtraRows : _rows;
        double height = boardRows * _rowHeight + (boardRows - 1) * Gap + 24;

        // 固定模式画布与视口同高，ScrollViewer 没有可滚动区间；内容已被 NormalizePlacements 夹进网格。
        if (!_freeScroll && viewportHeight > 1) height = viewportHeight;

        WidgetBoard.Height = height;
        WidgetLayer.Height = height;

        BuildGridLines();
        EmptyBoardHint.IsVisible = _placements.Count == 0;
        UpdateDrawerHint();
    }

    private void BuildGridLines()
    {
        var width = WidgetBoard.Width;
        var height = WidgetBoard.Height;
        if (width <= 1 || height <= 1) return;

        var geometry = new StreamGeometry();
        using (var context = geometry.Open())
        {
            var stepX = _cellWidth + Gap;
            for (var index = 0; index <= _cols; index++)
            {
                var x = Math.Min(width, index * stepX);
                context.BeginFigure(new Point(x, 0), false);
                context.LineTo(new Point(x, height));
            }

            var stepY = _rowHeight + Gap;
            var rowCount = Math.Max(1, (int)Math.Ceiling(height / stepY));
            for (var index = 0; index <= rowCount; index++)
            {
                var y = Math.Min(height, index * stepY);
                context.BeginFigure(new Point(0, y), false);
                context.LineTo(new Point(width, y));
            }
        }

        GridLines.Data = geometry;
        GridLines.Width = width;
        GridLines.Height = height;
    }

    private void SaveLayout()
    {
        if (_widgetPages.Count == 0) return;

        DesktopWidgetPage page = _widgetPages[_activeWidgetPage];
        page.Widgets = _placements.Values
            .Select(p => new DesktopWidgetPlacement
            {
                Id = p.Id,
                X = p.X,
                Y = p.Y,
                W = p.W,
                H = p.H,
            })
            .ToList();

        LocalSettings.Current.DesktopWidgetPages = _widgetPages;
        LocalSettings.Current.ActiveDesktopWidgetPage = _activeWidgetPage;
        LocalSettings.Current.DesktopWidgets = _widgetPages[0].Widgets;
        LocalSettings.Save();
    }

    private void OnWidgetPointerPressed(WidgetHost widget, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (IsInteractiveSource(e.Source, widget.Host)) return;

        CancelPress();
        _pressHost = widget;
        _pressing = true;
        _pressPoint = e.GetPosition(this);
        _lastPointer = _pressPoint;
        _pressPointer = e.Pointer;

        // 长按计时与进度动画共用同一个计时器：爪印按满的瞬间就进入拖拽，不会两者错拍。
        StartHoldProgress(widget);
    }

    private void OnRootPointerMoved(object? sender, PointerEventArgs e)
    {
        _lastPointer = e.GetPosition(this);

        if (_resizing)
        {
            UpdateResize(_lastPointer);
            return;
        }

        if (_dragging)
        {
            UpdateDrag(_lastPointer);
            return;
        }

        if (_libraryCandidate is not null)
        {
            if (Distance(_lastPointer, _libraryPressPoint) > 5)
            {
                BeginLibraryDrag(_libraryCandidate);
            }

            return;
        }

        if (!_pressing) return;
        if (Distance(_lastPointer, _pressPoint) > HoldTolerance)
        {
            CancelPress();
        }
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_resizing)
        {
            EndResize();
            return;
        }

        if (_dragging)
        {
            CompleteDrag(_lastPointer);
            return;
        }

        if (_libraryCandidate is not null)
        {
            var widget = _libraryCandidate;
            _libraryCandidate = null;
            _pressPointer = null;
            AddWidget(widget);
            return;
        }

        CancelPress();
    }

    private void BeginLibraryDrag(WidgetHost widget)
    {
        _libraryCandidate = null;
        _pressing = false;
        _pressHost = null;
        _dragging = true;
        _dragHost = widget;
        _dragFromLibrary = true;
        _grabOffsetBoard = new Point(
            (widget.Definition.DefaultW * _cellWidth + (widget.Definition.DefaultW - 1) * Gap) / 2,
            (widget.Definition.DefaultH * _rowHeight + (widget.Definition.DefaultH - 1) * Gap) / 2);

        _pressPointer?.Capture(this);

        DragGhostIcon.Kind = widget.Definition.IconKey;
        DragGhostText.Text = widget.Definition.Title;
        DragGhostHint.Text = L.T("Home.Drag.DropAnywhere", "拖到桌面任意位置放置");
        DragGhost.RenderTransformOrigin = RelativePoint.Center;
        PlayMotion(DragGhost, Transform(0, -4, 0.92), Transform(0, 0, 1), 160, new CubicEaseOut(), 0, 1);
        DragOverlay.IsVisible = true;
        DeleteHint.IsVisible = false;

        BuildGridLines();
        GridLines.IsVisible = true;
        GridLines.Opacity = 0.6;

        UpdateDrag(_lastPointer);
    }

    private void OnLibraryRowPressed(WidgetHost widget, Border row, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (IsInteractiveSource(e.Source, row)) return;
        if (_placements.ContainsKey(widget.Definition.Id)) return;

        CancelPress();
        _libraryCandidate = widget;
        _libraryPressPoint = e.GetPosition(this);
        _lastPointer = _libraryPressPoint;
        _pressPointer = e.Pointer;
    }

    private void BeginDrag(WidgetHost widget)
    {
        if (!_placements.TryGetValue(widget.Definition.Id, out var placement)) return;

        StopHoldProgress(completed: true);
        _pressing = false;
        _pressHost = null;
        _dragging = true;
        _dragHost = widget;
        _dragFromLibrary = false;
        _grabOffsetBoard = new Point(0, 0);

        GridLines.IsVisible = true;
        GridLines.Opacity = 0.6;

        if (this.TranslatePoint(_lastPointer, WidgetBoard) is { } boardPoint)
        {
            _grabOffsetBoard = boardPoint - new Point(
                Canvas.GetLeft(widget.Host),
                Canvas.GetTop(widget.Host));
        }

        widget.Host.Opacity = 0.35;
        SetWidgetTransitions(widget.Host, LiftMs, new CubicEaseOut());
        widget.Host.RenderTransform = ParseTransform(Transform(0, 0, 0.965));
        _pressPointer?.Capture(widget.Host);
        DragGhostIcon.Kind = widget.Definition.IconKey;
        DragGhostText.Text = widget.Definition.Title;
        DragGhostHint.Text = L.T("Home.Drag.Hint", "拖到格子放下 · 拖到开始栏移除");
        DragGhost.RenderTransformOrigin = RelativePoint.Center;
        PlayMotion(DragGhost, Transform(0, -4, 0.92), Transform(0, 0, 1), 160, new CubicEaseOut(), 0, 1);
        DragOverlay.IsVisible = true;
        DeleteHint.IsVisible = true;
        DeleteHint.RenderTransformOrigin = RelativePoint.Center;
        PlayMotion(DeleteHint, Transform(0, 12, 0.92), Transform(0, 0, 1), 200, new CubicEaseOut(), 0, 1);
        DeleteHintText.Text = L.T("Home.Drag.MoveHint", "拖到开始栏或组件盒可移除");
        ApplyDragVisualBrushes(false);

        _targetX = placement.X;
        _targetY = placement.Y;
        UpdateDrag(_lastPointer);
    }

    private void UpdateDrag(Point point)
    {
        if (_dragHost is null) return;
        if (!_placements.TryGetValue(_dragHost.Definition.Id, out var placement))
        {
            if (!_dragFromLibrary) return;
            placement = new DesktopWidgetPlacement
            {
                Id = _dragHost.Definition.Id,
                W = _dragHost.Definition.DefaultW,
                H = _dragHost.Definition.DefaultH,
            };
        }

        Canvas.SetLeft(DragGhost, point.X + 16);
        Canvas.SetTop(DragGhost, point.Y + 14);

        var wasOverDelete = _overDelete;
        _overDelete = !_dragFromLibrary && ComputeOverDelete(point);
        if (wasOverDelete != _overDelete) SetDeleteZoneHover(_overDelete);
        if (!_dragFromLibrary)
        {
            _dragHost.Host.Opacity = _overDelete ? 0.12 : 0.35;
        }

        var boardPoint = this.TranslatePoint(point, WidgetBoard);

        if (boardPoint is { } local)
        {
            var stepX = _cellWidth + Gap;
            var stepY = _rowHeight + Gap;
            var targetX = (int)Math.Round((local.X - _grabOffsetBoard.X) / stepX);
            var targetY = (int)Math.Round((local.Y - _grabOffsetBoard.Y) / stepY);

            _targetX = Math.Clamp(targetX, 0, Math.Max(0, _cols - placement.W));
            _targetY = Math.Clamp(targetY, 0, Math.Max(0, RowLimit - placement.H));
        }

        if (_overDelete || boardPoint is null)
        {
            DropPreview.Opacity = 0;
            DropPreview.IsVisible = false;
        }
        else
        {
            var stepX = _cellWidth + Gap;
            var stepY = _rowHeight + Gap;
            DropPreview.IsVisible = true;
            DropPreview.Opacity = 1;
            Canvas.SetLeft(DropPreview, _targetX * stepX);
            Canvas.SetTop(DropPreview, _targetY * stepY);
            DropPreview.Width = placement.W * _cellWidth + (placement.W - 1) * Gap;
            DropPreview.Height = placement.H * _rowHeight + (placement.H - 1) * Gap;
        }

        DragGhostHint.Text = _dragFromLibrary
            ? L.T("Home.Drag.DropAnywhere", "拖到桌面任意位置放置")
            : _overDelete
                ? L.T("Home.Drag.OverDelete", "松开以移除")
                : L.T("Home.Drag.Hint", "拖到格子放下 · 拖到开始栏移除");
        DeleteHint.IsVisible = !_dragFromLibrary;
        DeleteHintText.Text = _overDelete
            ? L.T("Home.Drag.ReleaseToRemove", "松开以移除该组件")
            : L.T("Home.Drag.MoveHint", "拖到开始栏或组件盒可移除");
        ApplyDragVisualBrushes(_overDelete);
    }

    private void ApplyDragVisualBrushes(bool overDelete)
    {
        DeleteHint.Background = overDelete
            ? ThemeTokens.WithAlpha("NekoDanger", 0.32)
            : ThemeTokens.Brush("NekoDangerSoftBrush");
        DeleteHint.BorderBrush = ThemeTokens.Brush(overDelete ? "NekoDangerBrush" : "NekoBorderBrush");
        DeleteHintText.Foreground = ThemeTokens.Brush(overDelete ? "NekoTextBrush" : "NekoDangerBrush");
        DragGhost.BorderBrush = ThemeTokens.Brush(overDelete ? "NekoDangerBrush" : "NekoAccentBrush");
        DragGhostHint.Foreground = ThemeTokens.Brush(overDelete ? "NekoDangerBrush" : "NekoDimBrush");
    }

    private void CompleteDrag(Point point)
    {
        if (_dragHost is null) return;

        var widget = _dragHost;
        var wasOverDelete = _overDelete;
        var targetX = _targetX;
        var targetY = _targetY;
        var fromLibrary = _dragFromLibrary;

        var intoDeleteZone = wasOverDelete && !fromLibrary;
        (double Dx, double Dy) pull = intoDeleteZone ? DeleteZonePull(widget) : default;
        if (intoDeleteZone) PulseDeleteZone();

        // 删除要保留「抬起时」的缩小半透明，从那一帧直接被吸走；其他情况先恢复正常外观
        ResetDragVisuals(widget, resetHost: !intoDeleteZone);

        if (fromLibrary)
        {
            if (wasOverDelete) return;
            AddWidgetAt(widget, targetX, targetY);
            return;
        }

        if (intoDeleteZone)
        {
            _ = RemoveWidgetAsync(widget, pull, Transform(0, 0, 0.965), 0.7);
            return;
        }

        PlaceWidget(widget.Definition.Id, targetX, targetY);
    }

    private void ResetDragVisuals(WidgetHost widget, bool resetHost = true)
    {
        _pressPointer?.Capture(null);
        _pressPointer = null;
        if (resetHost && !_dragFromLibrary)
        {
            SetWidgetTransitions(widget.Host, LiftMs, new CubicEaseOut());
            widget.Host.Opacity = 1;
            widget.Host.RenderTransform = ParseTransform(Transform(0, 0, 1));
        }

        _dragging = false;
        _dragHost = null;
        _dragFromLibrary = false;
        _libraryCandidate = null;
        _overDelete = false;
        DragGhost.Opacity = 0;
        DragOverlay.IsVisible = false;
        DropPreview.Opacity = 0;
        DropPreview.IsVisible = false;
        DeleteHint.IsVisible = false;
        ApplyDragVisualBrushes(false);
        HideGridLinesAnimated();
    }

    private bool ComputeOverDelete(Point point)
    {
        if (WidgetDrawer.IsVisible
            && this.TranslatePoint(point, WidgetDrawer) is { } drawerPoint
            && drawerPoint.X >= 0 && drawerPoint.Y >= 0
            && drawerPoint.X <= WidgetDrawer.Bounds.Width
            && drawerPoint.Y <= WidgetDrawer.Bounds.Height)
        {
            return true;
        }

        var topLevel = TopLevel.GetTopLevel(this);
        if (topLevel is not null
            && this.TranslatePoint(point, topLevel) is { } topPoint
            && topPoint.Y >= topLevel.ClientSize.Height - 78)
        {
            return true;
        }

        return false;
    }

    private void CancelPress()
    {
        StopHoldProgress();
        _pressing = false;
        _pressHost = null;
        _pressPointer = null;
        _libraryCandidate = null;
        HideGridLinesAnimated();
    }

    private void StartHoldProgress(WidgetHost widget)
    {
        BuildGridLines();
        GridLines.IsVisible = true;
        GridLines.Opacity = 0;

        // 新一轮长按：作废上一轮描边的收尾计时器（它可能还在淡出）
        _holdGeneration++;
        PositionHoldRing(widget);
        HoldRing.Progress = 0;
        HoldRing.IsVisible = true;
        PlayMotion(HoldRing, Transform(0, 0, 1), Transform(0, 0, 1), 120, new CubicEaseOut(), 0, 1);

        _holdStartedAt = Environment.TickCount64;
        _holdProgressTimer = AmbientTimers.Create(TimeSpan.FromMilliseconds(16));
        _holdProgressTimer.Tick += (_, _) => TickHoldProgress();
        _holdProgressTimer.Start();
    }

    /// <summary>把描边铺到被按的那张卡片上：与卡片同位置、同尺寸、同圆角，线才正好压在卡片边框上。</summary>
    private void PositionHoldRing(WidgetHost widget)
    {
        Control target = (Control?)widget.Card ?? widget.Host;
        if (target.TranslatePoint(new Point(0, 0), HoldOverlay) is not { } origin) return;

        Canvas.SetLeft(HoldRing, origin.X);
        Canvas.SetTop(HoldRing, origin.Y);
        HoldRing.Width = target.Bounds.Width;
        HoldRing.Height = target.Bounds.Height;
        HoldRing.CornerRadius = target is Border card ? card.CornerRadius : UiShapes.Card;
    }

    private void TickHoldProgress()
    {
        // 按真实经过时间算进度，而不是按 tick 次数累加，掉帧时也准时按满
        var progress = Math.Min(1, (Environment.TickCount64 - _holdStartedAt) / HoldMilliseconds);
        HoldRing.Progress = progress;
        GridLines.Opacity = 0.6 * progress;
        if (progress < 1) return;

        if (_pressing && _pressHost is not null)
        {
            BeginDrag(_pressHost);
        }

        // BeginDrag 正常会自己收尾；万一它提前返回（例如布局里已没有该组件），这里兜底停掉计时器
        StopHoldProgress();
    }

    private void HideGridLinesAnimated()
    {
        if (!GridLines.IsVisible) return;
        GridLines.Opacity = 0;
        _ = HideGridLinesLaterAsync();
    }

    private async System.Threading.Tasks.Task HideGridLinesLaterAsync()
    {
        await System.Threading.Tasks.Task.Delay(GridLinesHideDelayMs);
        if (!_pressing && !_dragging)
        {
            GridLines.IsVisible = false;
        }
    }

    /// <summary>
    /// 结束长按进度。<paramref name="completed"/> 为 true 表示按满（描边走满一整圈后淡出），
    /// 否则是中途松手 / 移出容差（描边直接淡出）。
    /// </summary>
    private void StopHoldProgress(bool completed = false)
    {
        var timer = _holdProgressTimer;
        _holdProgressTimer = null;
        _holdStartedAt = 0;
        if (timer is null) return;

        timer.Stop();
        var generation = ++_holdGeneration;
        if (completed) HoldRing.Progress = 1;

        // 描边贴在卡片上，不做位移 / 缩放，只淡出
        PlayMotion(HoldRing, Transform(0, 0, 1), Transform(0, 0, 1), completed ? 200 : 140,
            new CubicEaseOut(), 1, 0);

        DispatcherTimer.RunOnce(() =>
        {
            if (generation != _holdGeneration) return;
            HoldRing.IsVisible = false;
            HoldRing.Progress = 0;
        }, TimeSpan.FromMilliseconds(completed ? 230 : 170));
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static bool IsInteractiveSource(object? source, Control boundary)
    {
        if (source is not Visual visual) return false;

        foreach (var ancestor in visual.GetVisualAncestors())
        {
            if (ReferenceEquals(ancestor, boundary)) break;
            if (ancestor is Button or TextBox or ComboBox or Slider or ToggleSwitch or ToggleButton
                or ScrollBar)
            {
                return true;
            }
        }

        return false;
    }

    private void PlaceWidget(string id, int x, int y)
    {
        if (!_placements.TryGetValue(id, out var placement)) return;
        var widget = _widgets.FirstOrDefault(item => item.Definition.Id == id);
        if (widget is null) return;

        if (!Fits(id, x, y, placement.W, placement.H))
        {
            var spot = FindNearestFreeSpot(id, placement.W, placement.H, x, y);
            if (spot is null)
            {
                Shell.Toast(L.T("Home.Toast.NoRoom", "桌面摆不下了，先移掉几个组件"));
                return;
            }

            x = spot.Value.X;
            y = spot.Value.Y;
        }

        placement.X = x;
        placement.Y = y;

        var fromLeft = Canvas.GetLeft(widget.Host);
        var fromTop = Canvas.GetTop(widget.Host);
        SaveLayout();
        LayoutBoard();
        PlayLandAnimation(widget, fromLeft, fromTop);
    }

    private void RemoveWidget(WidgetHost widget) =>
        _ = RemoveWidgetAsync(widget, (0, 36), Transform(0, 0, 1), 1);

    /// <summary>
    /// 删除动画：往删除区（或下方）吸过去，同时缩小、淡出。
    /// <paramref name="pull"/> 为吸过去的位移，<paramref name="fromState"/> / <paramref name="fromOpacity"/>
    /// 是动画起始帧（从删除区松手时，起点用「抬起」那张缩小半透明的卡）。
    /// </summary>
    private async Task RemoveWidgetAsync(WidgetHost widget, (double Dx, double Dy) pull,
        string fromState, double fromOpacity)
    {
        string id = widget.Definition.Id;
        if (!_placements.ContainsKey(id)) return;
        if (!_removingIds.Add(id)) return;

        Control host = widget.Host;
        try
        {
            PlayMotion(host,
                fromState,
                Transform(pull.Dx, pull.Dy, 0.12, -7),
                DeleteMs,
                new CubicEaseIn(),
                fromOpacity,
                0);

            if (UiAnimations.Enabled) await Task.Delay(DeleteMs);

            if (!_placements.Remove(id))
            {
                host.IsVisible = true;
                SetWidgetTransitions(host, LiftMs, new CubicEaseOut());
                host.RenderTransform = ParseTransform(Transform(0, 0, 1));
                host.Opacity = 1;
                return;
            }

            host.IsVisible = false;
            host.Transitions = null;
            host.RenderTransform = ParseTransform(Transform(0, 0, 1));
            host.Opacity = 1;

            SaveLayout();
            LayoutBoard();
            RefreshDrawer();
            Shell.Toast(L.T("Home.Toast.Removed", "已移除「{0}」", widget.Definition.Title));
        }
        finally
        {
            _removingIds.Remove(id);
        }
    }

    private void AddWidget(WidgetHost widget)
    {
        if (_placements.ContainsKey(widget.Definition.Id))
        {
            Shell.Toast(L.T("Home.Toast.AlreadyPlaced", "「{0}」已经在桌面上了", widget.Definition.Title));
            return;
        }

        var spot = FindFreeSpot(widget.Definition.DefaultW, widget.Definition.DefaultH);
        if (spot is null)
        {
            Shell.Toast(L.T("Home.Toast.NoRoom", "桌面摆不下了，先移掉几个组件"));
            return;
        }

        AddWidgetAt(widget, spot.Value.X, spot.Value.Y);
    }

    private void AddWidgetAt(WidgetHost widget, int x, int y)
    {
        if (_placements.ContainsKey(widget.Definition.Id)) return;

        var width = widget.Definition.DefaultW;
        var height = widget.Definition.DefaultH;

        if (!Fits(null, x, y, width, height))
        {
            var spot = FindNearestFreeSpot(widget.Definition.Id, width, height, x, y);
            if (spot is null)
            {
                Shell.Toast(L.T("Home.Toast.NoRoom", "桌面摆不下了，先移掉几个组件"));
                return;
            }

            x = spot.Value.X;
            y = spot.Value.Y;
        }

        _placements[widget.Definition.Id] = new DesktopWidgetPlacement
        {
            Id = widget.Definition.Id,
            X = x,
            Y = y,
            W = width,
            H = height,
        };

        SaveLayout();
        LayoutBoard();
        PlayMotion(widget.Host,
            Transform(0, 14, 0.88),
            Transform(0, 0, 1),
            260,
            new CubicEaseOut(),
            0,
            1);
        RefreshDrawer();
        Shell.Toast(L.T("Home.Toast.Added", "已添加「{0}」", widget.Definition.Title));
    }

    private void ArrangeDesktop()
    {
        if (_placements.Count == 0) return;

        var ordered = _placements.Values
            .OrderBy(placement => placement.Y)
            .ThenBy(placement => placement.X)
            .ToList();

        var before = _widgets
            .Where(widget => _placements.ContainsKey(widget.Definition.Id))
            .ToDictionary(widget => widget.Definition.Id,
                widget => (Left: Canvas.GetLeft(widget.Host), Top: Canvas.GetTop(widget.Host)));

        _placements.Clear();
        foreach (var placement in ordered)
        {
            var spot = FindFreeSpot(placement.W, placement.H);
            if (spot is null) continue;

            placement.X = spot.Value.X;
            placement.Y = spot.Value.Y;
            _placements[placement.Id] = placement;
        }

        SaveLayout();
        LayoutBoard();

        foreach (var widget in _widgets)
        {
            if (!before.TryGetValue(widget.Definition.Id, out var from)) continue;
            if (!_placements.ContainsKey(widget.Definition.Id)) continue;
            PlayLandAnimation(widget, from.Left, from.Top);
        }

        RefreshDrawer();
        Shell.Toast(L.T("Home.Toast.Arranged", "桌面已整理"));
    }

    private (int X, int Y)? FindFreeSpot(int width, int height)
    {
        for (var y = 0; y <= RowLimit - height; y++)
        {
            for (var x = 0; x <= _cols - width; x++)
            {
                if (Fits(null, x, y, width, height)) return (x, y);
            }
        }

        return null;
    }

    private (int X, int Y)? FindNearestFreeSpot(string id, int width, int height, int nearX, int nearY)
    {
        (int X, int Y)? best = null;
        var bestDistance = double.MaxValue;

        for (var y = 0; y <= RowLimit - height; y++)
        {
            for (var x = 0; x <= _cols - width; x++)
            {
                if (!Fits(id, x, y, width, height)) continue;

                var distance = (x - nearX) * (x - nearX) + (y - nearY) * (y - nearY);
                if (distance >= bestDistance) continue;

                bestDistance = distance;
                best = (x, y);
            }
        }

        return best;
    }

    private bool Fits(string? ignoreId, int x, int y, int width, int height)
    {
        if (x < 0 || y < 0 || x + width > _cols || y + height > RowLimit) return false;

        foreach (var placement in _placements.Values)
        {
            if (ignoreId is not null && placement.Id == ignoreId) continue;

            var overlaps = x < placement.X + placement.W
                           && x + width > placement.X
                           && y < placement.Y + placement.H
                           && y + height > placement.Y;
            if (overlaps) return false;
        }

        return true;
    }

    private void OnResizeHandlePressed(WidgetHost widget, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (!_placements.TryGetValue(widget.Definition.Id, out var placement)) return;

        e.Handled = true;
        CancelPress();
        _resizing = true;
        _resizeHost = widget;
        widget.ResizeHandle.Opacity = 1;
        _pressPoint = e.GetPosition(this);
        _lastPointer = _pressPoint;
        _resizeStartW = placement.W;
        _resizeStartH = placement.H;
        e.Pointer.Capture(widget.ResizeHandle);
    }

    private void UpdateResize(Point point)
    {
        if (_resizeHost is null || !_placements.TryGetValue(_resizeHost.Definition.Id, out var placement)) return;

        var deltaColumns = (point.X - _pressPoint.X) / (_cellWidth + Gap);
        var deltaRows = (point.Y - _pressPoint.Y) / (_rowHeight + Gap);
        var width = (int)Math.Round(_resizeStartW + deltaColumns);
        var height = (int)Math.Round(_resizeStartH + deltaRows);

        width = Math.Clamp(width, _resizeHost.Definition.MinW, Math.Max(_resizeHost.Definition.MinW, _cols - placement.X));
        height = Math.Clamp(height, _resizeHost.Definition.MinH,
            Math.Max(_resizeHost.Definition.MinH, RowLimit - placement.Y));

        if (width == placement.W && height == placement.H) return;

        placement.W = width;
        placement.H = height;
        LayoutBoard();
    }

    private void EndResize()
    {
        if (!_resizing) return;
        _resizing = false;
        _resizeHost = null;
        SaveLayout();
        LayoutBoard();
        RefreshDrawer();
    }

    private void ResetWidgetSize(WidgetHost widget)
    {
        if (!_placements.TryGetValue(widget.Definition.Id, out var placement)) return;

        placement.W = widget.Definition.DefaultW;
        placement.H = widget.Definition.DefaultH;
        placement.W = Math.Min(placement.W, _cols);
        placement.H = Math.Min(placement.H, _freeScroll ? FreeRowLimit : _rows);
        if (placement.X + placement.W > _cols) placement.X = Math.Max(0, _cols - placement.W);
        if (!_freeScroll && placement.Y + placement.H > _rows)
            placement.Y = Math.Max(0, _rows - placement.H);

        SaveLayout();
        LayoutBoard();
        RefreshDrawer();
    }

    private void OnWidgetSearchChanged(object? sender, TextChangedEventArgs e)
    {
        _drawerQuery = WidgetSearchBox.Text ?? string.Empty;
        RefreshDrawer();
    }

    /// <summary>刷新抽屉头部的计数徽标：已放 / 总数。</summary>
    private void UpdateDrawerHint()
    {
        var total = _widgets.Count;
        var placed = _placements.Count;
        WidgetDrawerCountText.Text = $"{placed} / {total.ToString(CultureInfo.InvariantCulture)}";
    }

    /// <summary>组件库的分组小标题。</summary>
    private static TextBlock LibrarySectionCaption(string text)
    {
        var caption = new TextBlock
        {
            Text = text,
            FontSize = WidgetChrome.CaptionSize,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoDimBrush"),
            Margin = new Thickness(4, 6, 0, 2),
        };

        return caption;
    }

    /// <summary>
    /// 组件库里的单行：图标底托 + 标题 + 描述 + 尺寸徽标 + 右侧操作按钮。
    /// 描述行是关键：注册表里每个组件都写了说明，之前一行只显示名字，看不出组件做什么。
    /// </summary>
    private Control BuildLibraryRow(WidgetHost widget, bool placed)
    {
        var definition = widget.Definition;

        var glyph = new Border
        {
            Width = 32,
            Height = 32,
            CornerRadius = UiShapes.IconContainer,
            Background = ThemeTokens.Brush(placed ? "NekoFieldBrush" : "NekoAccentSoftBrush"),
            Child = new IconParkIcon
            {
                Kind = definition.IconKey,
                Width = 16,
                Height = 16,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var title = new TextBlock
        {
            Text = definition.Title,
            FontSize = 12.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
        };

        var titleRow = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6, Children = { title } };
        if (placed)
        {
            titleRow.Children.Add(WidgetChrome.Pill(
                L.T("Home.Library.OnDesktop", "已在桌面"), "NekoMutedBrush", "NekoFieldBrush"));
        }

        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { titleRow },
        };

        // 尺寸徽标：默认占几格几行，让用户拖之前就知道大概多大。
        var sizeBadge = new Border
        {
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(5, 1, 5, 1),
            VerticalAlignment = VerticalAlignment.Center,
            Child = new TextBlock
            {
                Text = $"{definition.DefaultW}×{definition.DefaultH}",
                FontSize = WidgetChrome.CaptionSize - 0.5,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var action = new Button
        {
            Classes = { "icon" },
            Width = 28,
            Height = 28,
            Content = new IconParkIcon
            {
                Kind = placed ? "IconCheck" : "IconPlus",
                Width = 12,
                Height = 12,
            },
        };
        ToolTip.SetTip(action, placed
            ? L.T("Home.Library.RemoveTip", "从桌面移除")
            : L.T("Home.Library.AddTip", "添加到桌面"));
        action.Click += (_, _) =>
        {
            if (placed) RemoveWidget(widget);
            else AddWidget(widget);
        };

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto,Auto") };
        row.Children.Add(glyph);
        Grid.SetColumn(text, 1);
        text.Margin = new Thickness(9, 0, 8, 0);
        row.Children.Add(text);
        Grid.SetColumn(sizeBadge, 2);
        sizeBadge.VerticalAlignment = VerticalAlignment.Center;
        row.Children.Add(sizeBadge);
        Grid.SetColumn(action, 3);
        row.Children.Add(action);

        var rowBorder = new Border
        {
            Background = ThemeTokens.Brush(placed ? "NekoFieldSoftBrush" : "NekoCardSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Card,
            Padding = new Thickness(10, 8),
            Child = row,
        };

        // 悬停：抬一点底色 + 轻微上浮，和桌面上的组件卡片一个手感。
        // 这里不能挂本地 Transitions：错峰入场会整体接管并清空行的 Transitions，
        // 挂上去的悬停过渡会被抹掉，底色变成硬切。
        if (!placed)
        {
            rowBorder.Cursor = new Cursor(StandardCursorType.Hand);
            rowBorder.PointerPressed += (_, e) => OnLibraryRowPressed(widget, rowBorder, e);
            rowBorder.PointerEntered += (_, _) =>
            {
                rowBorder.Background = ThemeTokens.Brush("NekoCardHoverBrush");
                rowBorder.RenderTransform = TransformOperations.Parse("translateY(-1px)");
            };
            rowBorder.PointerExited += (_, _) =>
            {
                rowBorder.Background = ThemeTokens.Brush("NekoCardSoftBrush");
                rowBorder.RenderTransform = TransformOperations.Parse("none");
            };
        }

        return rowBorder;
    }

    private void RefreshDrawer()
    {
        // 列表会被整体重建：先把旧行的入场计时器作废，
        // 否则它们会继续往已经脱离视觉树的旧控件上写姿态。
        foreach (var child in WidgetDrawerList.Children)
        {
            UiAnimations.Reset(child);
        }

        WidgetDrawerList.Children.Clear();

        var query = _drawerQuery.Trim();
        var matches = _widgets
            .Where(widget => query.Length == 0
                             || widget.Definition.Title.Contains(query, StringComparison.OrdinalIgnoreCase)
                             || widget.Definition.Description.Contains(query, StringComparison.OrdinalIgnoreCase))
            .OrderBy(widget => WidgetRegistry.All.ToList().FindIndex(item => item.Id == widget.Definition.Id))
            .ToList();

        if (matches.Count == 0)
        {
            WidgetDrawerList.Children.Add(WidgetChrome.Empty(query.Length == 0
                ? L.T("Home.Library.None", "没有可用组件")
                : L.T("Home.Library.NoMatch", "没有匹配的组件")));
            UpdateDrawerHint();
            return;
        }

        // 已在桌面的排前面（用户多半在管已放的东西），其余按注册顺序。
        var placedWidgets = matches
            .Where(widget => _placements.ContainsKey(widget.Definition.Id))
            .ToList();
        var restWidgets = matches
            .Where(widget => !_placements.ContainsKey(widget.Definition.Id))
            .ToList();

        if (placedWidgets.Count > 0)
        {
            WidgetDrawerList.Children.Add(LibrarySectionCaption(
                L.T("Home.Library.Section.Placed", "已放置")));
            foreach (var widget in placedWidgets)
            {
                WidgetDrawerList.Children.Add(BuildLibraryRow(widget, placed: true));
            }
        }

        if (restWidgets.Count > 0)
        {
            WidgetDrawerList.Children.Add(LibrarySectionCaption(
                L.T("Home.Library.Section.Available", "可添加")));
            foreach (var widget in restWidgets)
            {
                WidgetDrawerList.Children.Add(BuildLibraryRow(widget, placed: false));
            }
        }

        UpdateDrawerHint();
    }

    private void OnWidgetLibraryClick(object? sender, RoutedEventArgs e) => OpenWidgetDrawer();

    private void OnPageManageClick(object? sender, RoutedEventArgs e)
    {
        // 当前页的摆放还在 _placements 里（切页 / 增删时才写回页面），其余页直接读各自的列表。
        var pages = new List<PageManagerEntry>(_widgetPages.Count);
        for (var index = 0; index < _widgetPages.Count; index++)
        {
            int widgetCount = index == _activeWidgetPage
                ? _placements.Count
                : _widgetPages[index].Widgets?.Count ?? 0;
            pages.Add(new PageManagerEntry(index, widgetCount));
        }

        var popover = new PageManagerPopover(
            pages,
            _activeWidgetPage,
            SwitchWidgetPage,
            AddWidgetPage,
            () => ConfirmDeleteWidgetPage(_activeWidgetPage));
        MofuPopover.Show(WidgetPageManageButton, popover, dismissOnBackdrop: true);
    }

    private void OpenWidgetDrawer()
    {
        RefreshDrawer();
        WidgetDrawer.IsVisible = true;
        GlassEffects.ApplyToCardSurface(WidgetDrawer);

        // 抽屉从右侧带一点缩放弹进来：位移 + 缩放走弹簧缓动（冲过目标再回落），
        // 透明度在前 40% 淡入，所以能看清"弹"的过程。
        UiAnimations.DrawerPopIn(WidgetDrawer, 380);

        // 列表逐行错峰浮现：等面板基本到位（150ms）再开始，行像卡片一样一张张落下。
        UiAnimations.StaggerFromLeft(WidgetDrawerList.Children, 22, 260, -18, initialDelay: 150);
    }

    private async void OnCloseWidgetDrawerClick(object? sender, RoutedEventArgs e) =>
        await CloseWidgetDrawerAsync();

    private async System.Threading.Tasks.Task CloseWidgetDrawerAsync()
    {
        if (!WidgetDrawer.IsVisible) return;

        // 缩回：往右退的同时略微缩小、淡出，比直接滑走更有收束感。
        // 行随面板一起淡出，不单独复位——复位会让入场到一半的行瞬间跳到全不透明。
        // 下次打开时 RefreshDrawer 会在重建前统一作废旧行。
        UiAnimations.DrawerPopOut(WidgetDrawer, 380);

        await System.Threading.Tasks.Task.Delay(WidgetDrawerCloseDelayMs);
        WidgetDrawer.IsVisible = false;

        // 收尾：把姿态和透明度归位，下次打开从干净状态起手。
        UiAnimations.Reset(WidgetDrawer);
    }

}
