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
    private const int GridLinesHideDelayMs = 240;
    private const int WidgetDrawerCloseDelayMs = 240;

    private const int DefaultGridColumns = LocalSettings.DefaultHomeGridColumns;
    private const int DefaultGridRows = LocalSettings.DefaultHomeGridRows;
    private const int FreeRowLimit = 400;
    private const int FreeExtraRows = 8;

    private const double Gap = 12;
    // 类手机交互：短按进入编辑模式，移动超过容差即取消长按；编辑模式下移动几像素就直接拖动。
    private const double EditHoldMilliseconds = 480;
    private const double HoldTolerance = 10;
    private const double DragThreshold = 5;

    // 固定像素格子：窗口变大或变小都不拉伸小组件，视口放不下时由 ScrollViewer 滚动。
    private const double FixedCellWidth = 48;
    private const double FixedRowHeight = 62;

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

        public Border? EditFrame { get; set; }
        public Border? DragHandle { get; set; }
        public Button? RemoveButton { get; set; }
    }

    private readonly List<WidgetHost> _widgets = new();
    private readonly Dictionary<string, DesktopWidgetPlacement> _placements = new();
    private List<DesktopWidgetPage> _widgetPages = new();
    private int _activeWidgetPage;

    private DispatcherTimer? _editHoldTimer;
    private bool _cancelingCapture;
    private bool _editMode;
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
    private bool _dropValid;
    private bool _pressing;
    private bool _dragging;
    private bool _resizing;
    private readonly double _cellWidth = FixedCellWidth;
    private readonly double _rowHeight = FixedRowHeight;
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

    public bool IsEditMode => _editMode;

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
        AddHandler(PointerCaptureLostEvent, OnRootPointerCaptureLost, RoutingStrategies.Bubble, true);
        AddHandler(KeyDownEvent, OnHomeKeyDown, RoutingStrategies.Bubble, true);
        WidgetBoard.AddHandler(PointerPressedEvent, OnBoardPointerPressed, RoutingStrategies.Bubble, false);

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
        ExitEditMode();
        CancelActiveGesture();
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

            var editFrame = new Border
            {
                Name = "WidgetEditFrame",
                BorderBrush = ThemeTokens.Brush("NekoAccentBrush"),
                BorderThickness = new Thickness(1.5),
                CornerRadius = UiShapes.Card,
                Background = Brushes.Transparent,
                IsHitTestVisible = false,
                IsVisible = false,
            };
            host.Children.Add(editFrame);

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
                IsVisible = false,
                IsHitTestVisible = false,
                Cursor = new Cursor(StandardCursorType.BottomRightCorner),
                Child = marker,
            };
            host.Children.Add(resizeHandle);

            var dragHandle = BuildDragHandle();
            host.Children.Add(dragHandle);

            var removeButton = BuildRemoveButton();
            host.Children.Add(removeButton);

            WidgetLayer.Children.Add(host);
            var widget = new WidgetHost(definition, host, resizeHandle)
            {
                Card = card,
                Size = size,
                EditFrame = editFrame,
                DragHandle = dragHandle,
                RemoveButton = removeButton,
            };
            _widgets.Add(widget);
            // 拖拽 / 缩放 / 右键移除菜单统一在创建宿主时挂载，插件后注册或内容编辑重建的组件也能正常移动和删除。
            AttachWidgetInteractions(widget);
        }
    }

    private static Border BuildDragHandle()
    {
        var dots = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,Auto"),
            RowDefinitions = new RowDefinitions("Auto,Auto,Auto"),
            HorizontalAlignment = HorizontalAlignment.Center,
            VerticalAlignment = VerticalAlignment.Center,
        };
        for (int row = 0; row < 3; row++)
        {
            for (int col = 0; col < 2; col++)
            {
                var dot = new Avalonia.Controls.Shapes.Ellipse
                {
                    Width = 2.6,
                    Height = 2.6,
                    Margin = new Thickness(1.5),
                    Fill = ThemeTokens.Brush("NekoMutedBrush"),
                };
                Grid.SetRow(dot, row);
                Grid.SetColumn(dot, col);
                dots.Children.Add(dot);
            }
        }

        return new Border
        {
            Name = "WidgetDragHandle",
            Width = 26,
            Height = 28,
            Margin = new Thickness(8, 8, 0, 0),
            HorizontalAlignment = HorizontalAlignment.Left,
            VerticalAlignment = VerticalAlignment.Top,
            Background = ThemeTokens.Brush("NekoDialogSolidBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderStrongBrush"),
            BorderThickness = new Thickness(1),
            CornerRadius = UiShapes.Chip,
            Cursor = new Cursor(StandardCursorType.SizeAll),
            IsVisible = false,
            ZIndex = 3,
            Child = dots,
        };
    }

    private static Button BuildRemoveButton()
    {
        var button = new Button
        {
            Name = "WidgetRemoveButton",
            Width = 24,
            Height = 24,
            MinWidth = 24,
            MinHeight = 24,
            Margin = new Thickness(0, 8, 8, 0),
            Padding = new Thickness(0),
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Top,
            HorizontalContentAlignment = HorizontalAlignment.Center,
            VerticalContentAlignment = VerticalAlignment.Center,
            CornerRadius = UiShapes.Full,
            IsVisible = false,
            ZIndex = 4,
            Content = new IconParkIcon
            {
                Kind = "IconClose",
                Width = 11,
                Height = 11,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
        button.Classes.Add("widget-remove");
        return button;
    }

    private void OnDynamicWidgetsChanged()
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(OnDynamicWidgetsChanged);
            return;
        }

        List<string> dynamicIds = WidgetRegistry.DynamicIds.ToList();

        // 注销只移除视觉宿主，不删除 _placements / 持久化位置：插件热重载或下次启动重新注册后按原位恢复。
        // 只有用户主动点「移除组件」（RemoveWidgetAsync）才会真正清除摆放位置。
        foreach (WidgetHost stale in _widgets
                     .Where(widget => IsDynamicWidgetId(widget.Definition.Id) &&
                                      dynamicIds.Contains(widget.Definition.Id) == false)
                     .ToList())
        {
            WidgetLayer.Children.Remove(stale.Host);
            _widgets.Remove(stale);
        }

        foreach (WidgetHost existing in _widgets
                     .Where(widget => IsDynamicWidgetId(widget.Definition.Id))
                     .ToList())
        {
            var fresh = WidgetRegistry.ById(existing.Definition.Id);
            if (fresh is null || ReferenceEquals(fresh, existing.Definition)) continue;

            WidgetLayer.Children.Remove(existing.Host);
            _widgets.Remove(existing);
            CreateWidgetHost(fresh);
        }

        foreach (string id in dynamicIds)
        {
            if (_widgets.Any(widget => widget.Definition.Id == id)) continue;
            var definition = WidgetRegistry.ById(id);
            if (definition is not null) CreateWidgetHost(definition);
        }

        RefreshDrawer();
        LayoutBoard();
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

            if (IsDynamicWidgetId(definition.Id))
            {
                // 自定义小组件同样套上与默认小组件一致的内 Border 容器（圆角与内边距），由外层 NekoCard 出边框。
                if (inner is Border innerBorder)
                {
                    innerBorder.CornerRadius = UiShapes.Card;
                    innerBorder.Padding = new Thickness(16, 14, 16, 14);
                }
                else
                {
                    inner = new Border
                    {
                        CornerRadius = UiShapes.Card,
                        Padding = new Thickness(16, 14, 16, 14),
                        Background = Brushes.Transparent,
                        Child = inner,
                    };
                }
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
        WidgetBoard.ContextMenu = BuildDesktopMenu();
    }

    private void AttachWidgetInteractions(WidgetHost captured)
    {
        captured.Host.PointerPressed += (_, e) => OnWidgetPointerPressed(captured, e);
        captured.Host.PointerEntered += (_, _) =>
        {
            if (_editMode) captured.ResizeHandle.Opacity = 1;
        };
        captured.Host.PointerExited += (_, _) =>
        {
            if (!_resizing && !_editMode) captured.ResizeHandle.Opacity = 0;
        };
        captured.ResizeHandle.PointerPressed += (_, e) => OnResizeHandlePressed(captured, e);
        captured.ResizeHandle.PointerReleased += (_, _) => EndResize();
        captured.ResizeHandle.DoubleTapped += (_, _) => ResetWidgetSize(captured);

        if (captured.RemoveButton is { } removeButton)
        {
            removeButton.Click += (_, e) =>
            {
                e.Handled = true;
                RemoveWidget(captured);
            };
        }

        var removeItem = new MenuItem { Header = L.T("Home.Menu.RemoveWidget", "移除组件") };
        removeItem.Click += (_, _) => RemoveWidget(captured);
        var resetItem = new MenuItem { Header = L.T("Home.Menu.ResetSize", "恢复默认大小") };
        resetItem.Click += (_, _) => ResetWidgetSize(captured);
        captured.Host.ContextMenu = new ContextMenu { ItemsSource = new[] { removeItem, resetItem } };
    }

    private ContextMenu BuildDesktopMenu()
    {
        var edit = new MenuItem
        {
            Header = _editMode ? L.T("Home.Edit.Done", "完成") : L.T("Home.Edit.Enter", "编辑"),
        };
        edit.Click += (_, _) => SetEditMode(!_editMode);

        var wallpaper = new MenuItem { Header = L.T("Home.Menu.Wallpaper", "更换壁纸") };
        wallpaper.Click += (_, _) => Shell.Go("settings");

        var arrange = new MenuItem { Header = L.T("Home.Menu.Arrange", "整理桌面") };
        arrange.Click += (_, _) => ArrangeDesktop();

        var library = new MenuItem { Header = L.T("Home.Menu.OpenLibrary", "打开组件盒") };
        library.Click += (_, _) => OpenWidgetDrawer();

        return new ContextMenu { ItemsSource = new[] { edit, wallpaper, arrange, library } };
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
            if (widget.EditFrame is not null) widget.Host.Children.Add(widget.EditFrame);
            widget.Host.Children.Add(widget.ResizeHandle);
            if (widget.DragHandle is not null) widget.Host.Children.Add(widget.DragHandle);
            if (widget.RemoveButton is not null) widget.Host.Children.Add(widget.RemoveButton);
        }

        RefreshEditModeChrome();
        DragGhost.BorderBrush = ThemeTokens.Brush("NekoAccentBrush");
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
                if (placement.W < 1 || placement.H < 1) continue;
                // 插件动态小组件在启动早期还没完成注册，definition 可能暂时为 null；
                // 仍然保留它的摆放位置，等插件注册完成后 LayoutBoard 会自动按原位置显示。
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
        var viewportWidth = BoardScroll.Viewport.Width;
        if (viewportWidth <= 1) viewportWidth = BoardScroll.Bounds.Width;
        if (viewportWidth <= 1) return;

        var viewportHeight = BoardScroll.Viewport.Height;
        if (viewportHeight <= 1) viewportHeight = BoardScroll.Bounds.Height;

        // 网格行列数仍来自设置（默认 20×9），单格像素尺寸固定，不随窗口拉伸或压缩。
        double gridWidth = _cols * _cellWidth + (_cols - 1) * Gap;
        double gridHeight = _rows * _rowHeight + (_rows - 1) * Gap;

        int usedRows = _placements.Count == 0
            ? _rows
            : Math.Max(_rows, _placements.Values.Max(p => p.Y + p.H));
        int boardRows = _freeScroll ? usedRows + FreeExtraRows : _rows;
        double contentHeight = boardRows * _rowHeight + (boardRows - 1) * Gap + 24;

        double boardWidth = Math.Max(viewportWidth, gridWidth);
        double boardHeight = Math.Max(Math.Max(1, viewportHeight), contentHeight);
        WidgetBoard.Width = boardWidth;
        WidgetLayer.Width = boardWidth;
        WidgetBoard.Height = boardHeight;
        WidgetLayer.Height = boardHeight;

        BoardScroll.HorizontalScrollBarVisibility = gridWidth > viewportWidth + 1
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;
        BoardScroll.VerticalScrollBarVisibility = _freeScroll || gridHeight > viewportHeight + 1
            ? ScrollBarVisibility.Auto
            : ScrollBarVisibility.Disabled;

        foreach (var widget in _widgets)
        {
            if (!_placements.TryGetValue(widget.Definition.Id, out var placement))
            {
                widget.Host.IsVisible = false;
                ApplyWidgetEditVisuals(widget, visible: false);
                continue;
            }

            // 尺寸只由占用的网格行列数决定；窗口缩放不会改变断点，也不会重建组件内容。
            ApplyWidgetSize(widget, placement.W, placement.H);

            var left = placement.X * (_cellWidth + Gap);
            var top = placement.Y * (_rowHeight + Gap);
            var widgetWidth = placement.W * _cellWidth + (placement.W - 1) * Gap;
            var widgetHeight = placement.H * _rowHeight + (placement.H - 1) * Gap;

            widget.Host.IsVisible = true;
            Canvas.SetLeft(widget.Host, left);
            Canvas.SetTop(widget.Host, top);
            widget.Host.Width = Math.Max(1, widgetWidth);
            widget.Host.Height = Math.Max(1, widgetHeight);
            ApplyWidgetEditVisuals(widget, visible: true);
        }

        BuildGridLines();
        if (_editMode && !_dragging)
        {
            GridLines.IsVisible = true;
            GridLines.Opacity = 0.35;
        }

        EmptyBoardHint.IsVisible = !_widgets.Any(widget => _placements.ContainsKey(widget.Definition.Id));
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
            double gridRight = _cols * _cellWidth + (_cols - 1) * Gap;
            for (var index = 0; index < _cols; index++)
            {
                var x = index * stepX;
                context.BeginFigure(new Point(x, 0), false);
                context.LineTo(new Point(x, height));
            }
            context.BeginFigure(new Point(gridRight, 0), false);
            context.LineTo(new Point(gridRight, height));

            var stepY = _rowHeight + Gap;
            var rowCount = _freeScroll
                ? Math.Max(_rows, (int)Math.Ceiling(Math.Max(1, height - 24) / stepY))
                : _rows;
            double gridBottom = _freeScroll
                ? Math.Min(height, rowCount * stepY - Gap)
                : Math.Min(height, _rows * _rowHeight + (_rows - 1) * Gap);
            for (var index = 0; index < rowCount; index++)
            {
                var y = index * stepY;
                context.BeginFigure(new Point(0, y), false);
                context.LineTo(new Point(width, y));
            }
            context.BeginFigure(new Point(0, gridBottom), false);
            context.LineTo(new Point(width, gridBottom));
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
        _pressPointer.Capture(this);

        // 鼠标端也能直接点右下角「编辑」或右键菜单进入编辑模式；长按图标只是手机式的快捷入口。
        // 长按时只进入编辑模式，不再按住一秒后直接拖走卡片，也不再画进度描边。
        if (!_editMode) StartEditHoldTimer();
    }

    private void OnBoardPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!_editMode) return;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        if (IsInsidePlacedWidget(e.Source)) return;

        e.Handled = true;
        ExitEditMode();
    }

    private bool IsInsidePlacedWidget(object? source)
    {
        if (source is not Visual visual) return false;
        for (Visual? node = visual; node is not null; node = node.GetVisualParent())
        {
            foreach (var widget in _widgets)
            {
                if (ReferenceEquals(node, widget.Host)) return true;
            }
        }
        return false;
    }

    private void OnHomeKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape || !_editMode) return;
        e.Handled = true;
        ExitEditMode();
    }

    private void OnRootPointerCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_cancelingCapture || _pressPointer is null || !ReferenceEquals(e.Pointer, _pressPointer)) return;
        _pressPointer = null;
        if (_dragging)
        {
            if (_dragHost is not null) ResetDragVisuals(_dragHost, resetHost: true);
        }
        else
        {
            if (_resizing)
            {
                _resizing = false;
                _resizeHost = null;
                LayoutBoard();
            }
            CancelPress();
        }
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
            if (Distance(_lastPointer, _libraryPressPoint) > DragThreshold)
            {
                BeginLibraryDrag(_libraryCandidate);
            }

            return;
        }

        if (!_pressing || _pressHost is null) return;
        double distance = Distance(_lastPointer, _pressPoint);
        if (_editMode)
        {
            if (distance > DragThreshold) BeginDrag(_pressHost);
        }
        else if (distance > HoldTolerance)
        {
            CancelPress();
        }
    }

    private void OnRootPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        _lastPointer = e.GetPosition(this);

        if (_resizing)
        {
            EndResize();
            ReleasePressCapture();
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
            CancelPress();
            AddWidget(widget);
            return;
        }

        CancelPress();
    }

    private void BeginLibraryDrag(WidgetHost widget)
    {
        _libraryCandidate = null;
        StopEditHoldTimer();
        _pressing = false;
        _pressHost = null;
        _dragging = true;
        _dragHost = widget;
        _dragFromLibrary = true;
        _dropValid = true;
        _grabOffsetBoard = new Point(
            (widget.Definition.DefaultW * _cellWidth + (widget.Definition.DefaultW - 1) * Gap) / 2,
            (widget.Definition.DefaultH * _rowHeight + (widget.Definition.DefaultH - 1) * Gap) / 2);

        _pressPointer?.Capture(this);

        DragGhostIcon.Kind = widget.Definition.IconKey;
        DragGhostText.Text = widget.Definition.Title;
        DragGhost.BorderBrush = ThemeTokens.Brush("NekoAccentBrush");
        DragGhost.RenderTransformOrigin = RelativePoint.Center;
        PlayMotion(DragGhost, Transform(0, -4, 0.92), Transform(0, 0, 1), 160, new CubicEaseOut(), 0, 1);
        DragOverlay.IsVisible = true;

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
        _pressPointer.Capture(this);
    }

    private void BeginDrag(WidgetHost widget)
    {
        if (!_placements.TryGetValue(widget.Definition.Id, out var placement))
        {
            CancelPress();
            return;
        }

        StopEditHoldTimer();
        _pressing = false;
        _pressHost = null;
        _dragging = true;
        _dragHost = widget;
        _dragFromLibrary = false;
        _dropValid = true;
        _grabOffsetBoard = new Point(0, 0);

        BuildGridLines();
        GridLines.IsVisible = true;
        GridLines.Opacity = 0.6;

        // 抓取偏移必须按「按下时」的 _pressPoint 计算：编辑模式下拖拽在第一次移动时已跨过阈值，
        // 此时 _lastPointer 已经是移动后的坐标，用它会让位移量被抵消。
        if (this.TranslatePoint(_pressPoint, WidgetBoard) is { } boardPoint)
        {
            _grabOffsetBoard = boardPoint - new Point(
                Canvas.GetLeft(widget.Host),
                Canvas.GetTop(widget.Host));
        }

        SetWidgetTransitions(widget.Host, LiftMs, new CubicEaseOut());
        widget.Host.Opacity = 0.4;
        widget.Host.RenderTransform = ParseTransform(Transform(0, 0, 0.97));
        _pressPointer?.Capture(this);
        DragGhostIcon.Kind = widget.Definition.IconKey;
        DragGhostText.Text = widget.Definition.Title;
        DragGhost.BorderBrush = ThemeTokens.Brush("NekoAccentBrush");
        DragGhost.RenderTransformOrigin = RelativePoint.Center;
        PlayMotion(DragGhost, Transform(0, -4, 0.92), Transform(0, 0, 1), 160, new CubicEaseOut(), 0, 1);
        DragOverlay.IsVisible = true;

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

        var boardPoint = this.TranslatePoint(point, WidgetBoard);
        bool insideBoard = boardPoint is { } local
            && local.X >= -Gap && local.X <= WidgetBoard.Width + Gap
            && local.Y >= -Gap && local.Y <= WidgetBoard.Height + Gap;
        if (!insideBoard)
        {
            _dropValid = false;
            DropPreview.Opacity = 0;
            DropPreview.IsVisible = false;
            return;
        }

        var stepX = _cellWidth + Gap;
        var stepY = _rowHeight + Gap;
        var localPoint = boardPoint!.Value;
        var targetX = (int)Math.Round((localPoint.X - _grabOffsetBoard.X) / stepX);
        var targetY = (int)Math.Round((localPoint.Y - _grabOffsetBoard.Y) / stepY);
        targetX = Math.Clamp(targetX, 0, Math.Max(0, _cols - placement.W));
        targetY = Math.Clamp(targetY, 0, Math.Max(0, RowLimit - placement.H));

        // 预览位置与实际落位一致：目标格被占用时预览最近空位，而不是画在重叠位置。
        if (Fits(_dragHost.Definition.Id, targetX, targetY, placement.W, placement.H))
        {
            _targetX = targetX;
            _targetY = targetY;
            _dropValid = true;
        }
        else if (FindNearestFreeSpot(_dragHost.Definition.Id, placement.W, placement.H, targetX, targetY) is { } spot)
        {
            _targetX = spot.X;
            _targetY = spot.Y;
            _dropValid = true;
        }
        else
        {
            _dropValid = false;
            DropPreview.Opacity = 0;
            DropPreview.IsVisible = false;
            return;
        }

        DropPreview.IsVisible = true;
        DropPreview.Opacity = 1;
        Canvas.SetLeft(DropPreview, _targetX * stepX);
        Canvas.SetTop(DropPreview, _targetY * stepY);
        DropPreview.Width = placement.W * _cellWidth + (placement.W - 1) * Gap;
        DropPreview.Height = placement.H * _rowHeight + (placement.H - 1) * Gap;
    }

    private void CompleteDrag(Point point)
    {
        if (_dragHost is null) return;

        var widget = _dragHost;
        var targetX = _targetX;
        var targetY = _targetY;
        var fromLibrary = _dragFromLibrary;
        var canDrop = _dropValid;

        ResetDragVisuals(widget, resetHost: true);

        if (!canDrop) return;
        if (fromLibrary)
        {
            AddWidgetAt(widget, targetX, targetY);
            return;
        }

        PlaceWidget(widget.Definition.Id, targetX, targetY);
    }

    private void ResetDragVisuals(WidgetHost widget, bool resetHost = true)
    {
        ReleasePressCapture();
        if (resetHost)
        {
            SetWidgetTransitions(widget.Host, LiftMs, new CubicEaseOut());
            widget.Host.Opacity = 1;
            widget.Host.RenderTransform = ParseTransform(Transform(0, 0, 1));
        }

        _dragging = false;
        _dragHost = null;
        _dragFromLibrary = false;
        _libraryCandidate = null;
        _dropValid = false;
        DragGhost.Opacity = 0;
        DragGhost.BorderBrush = ThemeTokens.Brush("NekoAccentBrush");
        DragOverlay.IsVisible = false;
        DropPreview.Opacity = 0;
        DropPreview.IsVisible = false;
        if (_editMode)
        {
            BuildGridLines();
            GridLines.IsVisible = true;
            GridLines.Opacity = 0.35;
        }
        else
        {
            HideGridLinesAnimated();
        }
    }

    public void EnterEditMode() => SetEditMode(true);

    public void ExitEditMode() => SetEditMode(false);

    private void SetEditMode(bool enabled)
    {
        if (_editMode == enabled) return;
        if (!enabled)
        {
            CancelActiveGesture();
            _editMode = false;
        }
        else
        {
            CancelPress();
            _editMode = true;
        }

        RefreshEditModeChrome();
    }

    private void OnWidgetEditClick(object? sender, RoutedEventArgs e) => SetEditMode(!_editMode);

    private void RefreshEditModeChrome()
    {
        WidgetEditButton.Classes.Set("active", _editMode);
        WidgetEditButtonText.Text = _editMode
            ? L.T("Home.Edit.Done", "完成")
            : L.T("Home.Edit.Enter", "编辑");
        WidgetBoard.ContextMenu = BuildDesktopMenu();

        foreach (var widget in _widgets)
        {
            bool visible = widget.Host.IsVisible && _placements.ContainsKey(widget.Definition.Id);
            ApplyWidgetEditVisuals(widget, visible);
            if (widget.EditFrame is not null) widget.EditFrame.BorderBrush = ThemeTokens.Brush("NekoAccentBrush");
            if (widget.DragHandle?.Child is Grid dots)
            {
                widget.DragHandle.Background = ThemeTokens.Brush("NekoDialogSolidBrush");
                widget.DragHandle.BorderBrush = ThemeTokens.Brush("NekoBorderStrongBrush");
                foreach (var dot in dots.Children.OfType<Avalonia.Controls.Shapes.Ellipse>())
                    dot.Fill = ThemeTokens.Brush("NekoMutedBrush");
            }
        }

        if (_editMode && !_dragging)
        {
            BuildGridLines();
            GridLines.IsVisible = true;
            GridLines.Opacity = 0.35;
        }
        else if (!_editMode && !_dragging)
        {
            HideGridLinesAnimated();
        }
    }

    private void ApplyWidgetEditVisuals(WidgetHost widget, bool visible)
    {
        bool edit = _editMode && visible;
        if (widget.EditFrame is not null) widget.EditFrame.IsVisible = edit;
        if (widget.DragHandle is not null)
        {
            widget.DragHandle.IsVisible = edit;
            widget.DragHandle.IsHitTestVisible = edit;
        }
        if (widget.RemoveButton is not null) widget.RemoveButton.IsVisible = edit;
        widget.ResizeHandle.IsVisible = edit;
        widget.ResizeHandle.IsHitTestVisible = edit;
        widget.ResizeHandle.Opacity = edit ? 1 : 0;
    }

    private void StartEditHoldTimer()
    {
        _editHoldTimer ??= CreateEditHoldTimer();
        _editHoldTimer.Stop();
        _editHoldTimer.Start();
    }

    private DispatcherTimer CreateEditHoldTimer()
    {
        var timer = AmbientTimers.Create(TimeSpan.FromMilliseconds(EditHoldMilliseconds));
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            CompleteEditHold();
        };
        return timer;
    }

    /// <summary>长按到时：只进入编辑模式，本次按压到此结束，松手后再点即可直接拖动。</summary>
    private void CompleteEditHold()
    {
        if (!_pressing || _pressHost is null) return;
        CancelPress();
        EnterEditMode();
    }

    private void StopEditHoldTimer() => _editHoldTimer?.Stop();

    private void ReleasePressCapture()
    {
        var pointer = _pressPointer;
        _pressPointer = null;
        if (pointer is null) return;
        _cancelingCapture = true;
        try { pointer.Capture(null); }
        finally { _cancelingCapture = false; }
    }

    private void CancelPress()
    {
        StopEditHoldTimer();
        _pressing = false;
        _pressHost = null;
        ReleasePressCapture();
        _libraryCandidate = null;
        if (!_editMode && !_dragging) HideGridLinesAnimated();
    }

    private void CancelActiveGesture()
    {
        CancelPress();
        if (_resizing)
        {
            _resizing = false;
            _resizeHost = null;
        }
        if (_dragging && _dragHost is not null)
        {
            ResetDragVisuals(_dragHost, resetHost: true);
        }
        else
        {
            ReleasePressCapture();
        }
    }

    private void HideGridLinesAnimated()
    {
        if (!GridLines.IsVisible || _editMode || _dragging) return;
        GridLines.Opacity = 0;
        _ = HideGridLinesLaterAsync();
    }

    private async System.Threading.Tasks.Task HideGridLinesLaterAsync()
    {
        await System.Threading.Tasks.Task.Delay(GridLinesHideDelayMs);
        if (!_pressing && !_dragging && !_editMode)
        {
            GridLines.IsVisible = false;
        }
    }

    private static double Distance(Point a, Point b) =>
        Math.Sqrt((a.X - b.X) * (a.X - b.X) + (a.Y - b.Y) * (a.Y - b.Y));

    private static bool IsInteractiveSource(object? source, Control boundary)
    {
        if (source is not Visual visual || ReferenceEquals(visual, boundary)) return false;
        if (visual is Button or TextBox or ComboBox or Slider or ToggleSwitch or ToggleButton
            or ScrollBar or ScrollViewer or ListBox)
        {
            return true;
        }

        foreach (var ancestor in visual.GetVisualAncestors())
        {
            if (ReferenceEquals(ancestor, boundary)) break;
            if (ancestor is Button or TextBox or ComboBox or Slider or ToggleSwitch or ToggleButton
                or ScrollBar or ScrollViewer or ListBox)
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
                Shell.Toast(L.T("Home.Toast.NoRoom", "桌面空间不足"));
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
            Shell.Toast(L.T("Home.Toast.NoRoom", "桌面空间不足"));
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
                Shell.Toast(L.T("Home.Toast.NoRoom", "桌面空间不足"));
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

        // 列表已按「已放置 / 可添加」分组，行内不再重复「已在桌面」徽标。
        var text = new StackPanel
        {
            Spacing = 2,
            VerticalAlignment = VerticalAlignment.Center,
            Children = { title },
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
