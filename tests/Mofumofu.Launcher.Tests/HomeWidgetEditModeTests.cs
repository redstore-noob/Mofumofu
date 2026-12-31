using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 桌面小组件编辑模式回归：编辑模式不改变网格行列数与原版格子尺寸逻辑、组件盒只在编辑模式弹出、
/// 长按进编辑模式（不直接拖走、无描边圆圈动画）、空白处点击退出、左上角点阵手柄、直接拖动与移除角标。
/// </summary>
[Trait("Category", "UI")]
public sealed class HomeWidgetEditModeTests
{
    [Fact]
    public void EditModeDoesNotChangeGridColumnRowCountsOrOriginalSizing()
    {
        RunWithHome(
            [Placement("clock", 1, 1, 4, 2), Placement("luck", 10, 1, 4, 3)],
            (view, window, findHost) =>
            {
                Grid clock = findHost("clock");
                Relayout(view, window, 1400, 900);
                double cellWBefore = Field<double>(view, "_cellWidth");
                double rowHBefore = Field<double>(view, "_rowHeight");
                double clockWBefore = clock.Bounds.Width;
                double clockHBefore = clock.Bounds.Height;

                view.FindControl<Button>("WidgetEditButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.True(view.IsEditMode);
                Assert.Equal(20, Field<int>(view, "_cols"));
                Assert.Equal(9, Field<int>(view, "_rows"));
                Assert.Equal(cellWBefore, Field<double>(view, "_cellWidth"), 3);
                Assert.Equal(rowHBefore, Field<double>(view, "_rowHeight"), 3);
                Assert.Equal(clockWBefore, clock.Bounds.Width, 1);
                Assert.Equal(clockHBefore, clock.Bounds.Height, 1);

                // 原版固定模式下画布与视口同高，不因打开网格线撑出额外滚动区域改变行列观感。
                var scroll = view.FindControl<ScrollViewer>("BoardScroll")!;
                Assert.Equal(scroll.Viewport.Height, view.FindControl<Canvas>("WidgetBoard")!.Height, 2);
                Assert.True(view.FindControl<Avalonia.Controls.Shapes.Path>("GridLines")!.IsVisible);

                // 窗口尺寸变化回到原版「行列数取设置、单格像素按视口铺满」逻辑，行列数本身不变。
                Relayout(view, window, 1100, 720);
                Assert.Equal(20, Field<int>(view, "_cols"));
                Assert.Equal(9, Field<int>(view, "_rows"));
                Assert.True(Math.Abs(Field<double>(view, "_cellWidth") - cellWBefore) > 1);

                view.FindControl<Button>("WidgetEditButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.False(view.IsEditMode);
                Assert.Equal(20, Field<int>(view, "_cols"));
                Assert.Equal(9, Field<int>(view, "_rows"));
            });
    }

    [Fact]
    public void WidgetLibraryOnlyOpensInEditMode()
    {
        RunWithHome(
            [Placement("clock", 1, 1, 4, 2)],
            (view, window, _) =>
            {
                var libraryBtn = view.FindControl<Button>("WidgetLibraryButton")!;
                var drawer = view.FindControl<Border>("WidgetDrawer")!;
                Assert.False(view.IsEditMode);
                Assert.False(libraryBtn.IsVisible);
                Assert.False(drawer.IsVisible);

                // 非编辑模式下：即使直接触发按钮或打开方法也不会弹出组件盒。
                libraryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                InvokePrivate(view, "OpenWidgetDrawer");
                PumpJobs();
                Assert.False(drawer.IsVisible);

                MenuItem LibraryMenuItem()
                {
                    var items = view.FindControl<Canvas>("WidgetBoard")!.ContextMenu!.ItemsSource as IEnumerable<MenuItem>;
                    return items!.First(m => Equals(m.Header, L.T("Home.Menu.OpenLibrary", "打开组件盒")));
                }
                Assert.False(LibraryMenuItem().IsVisible);

                // 进入编辑模式后可打开组件盒；退出编辑模式抽屉立即关闭。
                var editBtn = view.FindControl<Button>("WidgetEditButton")!;
                editBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.True(view.IsEditMode);
                Assert.True(libraryBtn.IsVisible);
                Assert.True(LibraryMenuItem().IsVisible);

                libraryBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.True(drawer.IsVisible);

                editBtn.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.False(view.IsEditMode);
                Assert.False(drawer.IsVisible);
                Assert.False(libraryBtn.IsVisible);
            });
    }

    [Fact]
    public void LongPressEntersEditModeWithGripAndRemoveHandleAndBlankClickExits()
    {
        RunWithHome(
            [Placement("clock", 1, 1, 4, 2)],
            (view, window, findHost) =>
            {
                Assert.Null(view.FindControl<Control>("HoldRing"));
                Assert.Null(view.FindControl<Control>("HoldOverlay"));

                Grid clock = findHost("clock");
                Point pressPoint = FindNonInteractivePointOnHost(clock, window, view);

                window.MouseDown(pressPoint, MouseButton.Left);
                PumpJobs();
                Assert.False(view.IsEditMode);
                Assert.True(Field<bool>(view, "_pressing"));
                var timer = Field<DispatcherTimer?>(view, "_editHoldTimer");
                Assert.NotNull(timer);
                Assert.True(timer!.IsEnabled);

                // 触发长按完成：只进入编辑模式，不直接拖起组件。
                InvokePrivate(view, "CompleteEditHold");
                window.MouseUp(pressPoint, MouseButton.Left);
                PumpJobs();

                Assert.True(view.IsEditMode);
                Assert.False(Field<bool>(view, "_dragging"));
                Assert.False(Field<bool>(view, "_pressing"));

                var handle = clock.GetVisualDescendants().OfType<Border>()
                    .First(b => b.Name == "WidgetDragHandle");
                Assert.True(handle.IsVisible);
                Assert.Equal(6, handle.GetVisualDescendants().OfType<Avalonia.Controls.Shapes.Ellipse>().Count());
                Assert.True(clock.GetVisualDescendants().OfType<Button>().First(b => b.Name == "WidgetRemoveButton").IsVisible);
                Assert.True(view.FindControl<Avalonia.Controls.Shapes.Path>("GridLines")!.IsVisible);

                Point blankPoint = FindBlankBoardPoint(view, window);
                window.MouseDown(blankPoint, MouseButton.Left);
                window.MouseUp(blankPoint, MouseButton.Left);
                PumpJobs();

                Assert.False(view.IsEditMode);
                Assert.False(handle.IsVisible);
                Assert.False(clock.GetVisualDescendants().OfType<Button>().First(b => b.Name == "WidgetRemoveButton").IsVisible);
                PumpUntil(() => !view.FindControl<Avalonia.Controls.Shapes.Path>("GridLines")!.IsVisible, 1500);
            });
    }

    [Fact]
    public void EditButtonEnablesImmediateDragAndRemoveBadge()
    {
        RunWithHome(
            [Placement("clock", 0, 0, 4, 2), Placement("luck", 12, 4, 4, 3)],
            (view, window, findHost) =>
            {
                var editButton = view.FindControl<Button>("WidgetEditButton")!;
                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.True(view.IsEditMode);
                var editIcon = Assert.IsType<NekoUI.Controls.IconParkIcon>(editButton.Content);
                Assert.Equal("IconCreator", editIcon.Kind);
                Assert.Equal(L.T("Home.Edit.Done", "完成"), ToolTip.GetTip(editButton)?.ToString());

                Grid clock = findHost("clock");
                Point start = FindNonInteractivePointOnHost(clock, window, view);
                double stepX = Field<double>(view, "_cellWidth") + 12;
                Point moved = start + new Vector(2 * stepX, 0); // 正好向右两格

                window.MouseDown(start, MouseButton.Left);
                window.MouseMove(moved);
                PumpJobs();
                Assert.True(Field<bool>(view, "_dragging"), "编辑模式下移动几像素应立即开始拖动，无需长按等待");

                window.MouseUp(moved, MouseButton.Left);
                PumpJobs();
                Assert.False(Field<bool>(view, "_dragging"));

                var placements = Field<Dictionary<string, DesktopWidgetPlacement>>(view, "_placements");
                Assert.Equal(2, placements["clock"].X);
                Assert.Equal(0, placements["clock"].Y);

                var remove = clock.GetVisualDescendants().OfType<Button>().First(b => b.Name == "WidgetRemoveButton");
                Assert.True(remove.IsVisible);
                remove.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.False(placements.ContainsKey("clock"));

                editButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                PumpJobs();
                Assert.False(view.IsEditMode);
            });
    }

    private static void RunWithHome(
        List<DesktopWidgetPlacement> placements,
        Action<HomeView, Window, Func<string, Grid>> body)
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string oldLang = L.CurrentLanguage;
            var s = LocalSettings.Current;
            int oldCols = s.HomeGridColumns, oldRows = s.HomeGridRows, oldVer = s.DesktopLayoutVersion, oldPage = s.ActiveDesktopWidgetPage;
            string oldStyle = s.UiStyle;
            bool oldFree = s.HomeFreeScroll, oldAnim = UiAnimations.Enabled, oldSettingAnim = s.UiAnimations;
            var oldWidgets = s.DesktopWidgets;
            var oldPages = s.DesktopWidgetPages;

            string dir = Path.Combine(AppContext.BaseDirectory, "test-data", "home-edit-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            Window? window = null;
            try
            {
                YamlRead.DataRoot = dir;
                Localization.Localization.Initialize();
                L.SetLanguage("zh-CN");
                s.HomeGridColumns = 20; s.HomeGridRows = 9; s.HomeFreeScroll = false;
                s.DesktopLayoutVersion = 5; s.ActiveDesktopWidgetPage = 0;
                s.DesktopWidgetPages = new List<DesktopWidgetPage>
                {
                    new() { Id = "page-1", Name = "1", Widgets = placements.Select(Clone).ToList() },
                };
                s.DesktopWidgets = s.DesktopWidgetPages[0].Widgets;
                s.UiAnimations = false; UiAnimations.Enabled = false;
                s.UiStyle = "neko";
                ThemeManager.Apply("dark", "klein");

                var view = new HomeView();
                window = new Window { Width = 1400, Height = 900, Content = view, Position = new PixelPoint(4000, 4000) };
                window.Show();
                Relayout(view, window, 1400, 900);

                var widgets = (IEnumerable)typeof(HomeView)
                    .GetField("_widgets", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
                var hosts = new Dictionary<string, Grid>();
                foreach (object item in widgets)
                {
                    string id = (string)item.GetType().GetProperty("Definition")!.GetValue(item)!
                        .GetType().GetProperty("Id")!.GetValue(item.GetType().GetProperty("Definition")!.GetValue(item)!)!;
                    Grid host = (Grid)item.GetType().GetProperty("Host")!.GetValue(item)!;
                    hosts[id] = host;
                }

                body(view, window, id => hosts[id]);
            }
            finally
            {
                if (window is not null)
                {
                    try { window.Close(); } catch { }
                }
                UiAnimations.Enabled = oldAnim;
                s.UiAnimations = oldSettingAnim;
                s.HomeGridColumns = oldCols; s.HomeGridRows = oldRows; s.HomeFreeScroll = oldFree;
                s.UiStyle = oldStyle;
                ThemeManager.Apply(s.Theme, s.AccentColor);
                s.DesktopLayoutVersion = oldVer; s.ActiveDesktopWidgetPage = oldPage;
                s.DesktopWidgetPages = oldPages; s.DesktopWidgets = oldWidgets;
                YamlRead.DataRoot = oldRoot;
                L.SetLanguage(oldLang);
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static DesktopWidgetPlacement Clone(DesktopWidgetPlacement p) =>
        new() { Id = p.Id, X = p.X, Y = p.Y, W = p.W, H = p.H };

    private static DesktopWidgetPlacement Placement(string id, int x, int y, int w, int h) =>
        new() { Id = id, X = x, Y = y, W = w, H = h };

    private static void Relayout(HomeView view, Window window, double width, double height)
    {
        window.Width = width; window.Height = height;
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        PumpJobs();
        InvokePrivate(view, "LayoutBoard");
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        PumpJobs();
    }

    private static Point FindNonInteractivePointOnHost(Control host, Window window, HomeView view)
    {
        // 卡片挂进视觉树后 Loaded 还会触发 GlassEffects.ApplyToCard 写底色；CI 机子慢时这一步可能排在
        // 第一次布局之后，过早命中测试会穿透透明卡片落到下面的画布上。这里按就绪状态轮询一小段时间。
        MethodInfo interactive = typeof(HomeView).GetMethod("IsInteractiveSource",
            BindingFlags.NonPublic | BindingFlags.Static)!;
        var wait = System.Diagnostics.Stopwatch.StartNew();
        while (true)
        {
            try { window.Activate(); } catch { }
            window.Measure(new Size(window.Width, window.Height));
            window.Arrange(new Rect(0, 0, window.Width, window.Height));
            Dispatcher.UIThread.RunJobs();

            for (double x = 4; x < host.Bounds.Width - 4; x += 5)
            {
                for (double y = 4; y < host.Bounds.Height - 4; y += 5)
                {
                    Point inWindow = host.TranslatePoint(new Point(x, y), window) ?? default;
                    if (window.InputHitTest(inWindow) is not Visual hit) continue;
                    bool isInteractive = (bool)interactive.Invoke(null, new object?[] { hit, host })!;
                    if (!isInteractive && IsDescendantOrSelf(hit, host)) return inWindow;
                }
            }

            if (wait.ElapsedMilliseconds >= 2500) break;
            Thread.Sleep(15);
        }

        Point origin = host.TranslatePoint(new Point(0, 0), window) ?? default;
        var sampleHit = window.InputHitTest(origin + new Vector(host.Bounds.Width / 2, host.Bounds.Height / 2));
        string children = host is Panel panel
            ? string.Join(",", panel.Children.Select(child =>
            {
                string background = child is NekoUI.Controls.NekoCard card
                    ? $" bg={card.Background?.GetType().Name ?? "null"}:{card.Background}"
                    : string.Empty;
                return $"{child.GetType().Name}(visible={child.IsVisible},hit={child.IsHitTestVisible}," +
                       $"effective={child.IsEffectivelyVisible},bounds={child.Bounds}{background})";
            }))
            : host.GetType().Name;
        throw new InvalidOperationException(
            $"找不到小组件上的非交互按压点 hostBounds={host.Bounds} originInWindow={origin} " +
            $"centerHit={sampleHit?.GetType().FullName} windowVisible={window.IsVisible} " +
            $"hostVisible={host.IsVisible} hostEffectiveVisible={host.IsEffectivelyVisible} " +
            $"hostHitVisible={host.IsHitTestVisible} editMode={view.IsEditMode} windowBounds={window.Bounds} " +
            $"children=[{children}]");
    }

    private static Point FindBlankBoardPoint(HomeView view, Window window)
    {
        var board = view.FindControl<Canvas>("WidgetBoard")!;
        var layer = view.FindControl<Canvas>("WidgetLayer")!;
        for (double x = 12; x < 700; x += 23)
        {
            for (double y = 12; y < 560; y += 23)
            {
                Point boardPt = new(x, y);
                bool onWidget = layer.Children.OfType<Grid>().Any(g => g.IsVisible &&
                    new Rect(Canvas.GetLeft(g), Canvas.GetTop(g), g.Bounds.Width, g.Bounds.Height).Contains(boardPt));
                if (onWidget) continue;
                Point inWindow = board.TranslatePoint(boardPt, window) ?? default;
                if (inWindow.X < 0 || inWindow.Y < 0 || inWindow.X >= window.Bounds.Width || inWindow.Y >= window.Bounds.Height) continue;
                if (window.InputHitTest(inWindow) is Visual hit &&
                    (ReferenceEquals(hit, board) || ReferenceEquals(hit, layer)))
                {
                    return inWindow;
                }
            }
        }
        throw new InvalidOperationException("找不到桌面空白点");
    }

    private static bool IsDescendantOrSelf(Visual node, Visual ancestor)
    {
        for (Visual? v = node; v is not null; v = v.GetVisualParent())
            if (ReferenceEquals(v, ancestor)) return true;
        return false;
    }

    private static void PumpJobs() => Dispatcher.UIThread.RunJobs();

    private static void PumpUntil(Func<bool> condition, int timeoutMs)
    {
        var sw = System.Diagnostics.Stopwatch.StartNew();
        while (sw.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), "等待状态超时");
    }

    private static void InvokePrivate(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
}
