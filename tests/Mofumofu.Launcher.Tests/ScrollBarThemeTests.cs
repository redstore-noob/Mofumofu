using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoUI / OreUI 原生 ScrollBar 回归：两套主题都基于原生 Track + Thumb，
/// 无过渡动画。两套主题都能从滑块留白处拖拽，Neko 保留圆角，Ore 保留方角。
/// </summary>
[Trait("Category", "UI")]
public class ScrollBarThemeTests
{
    private static ScrollViewer Viewer(Orientation orientation)
    {
        Panel content;
        if (orientation == Orientation.Vertical)
        {
            var stack = new StackPanel { Spacing = 6, Margin = new Thickness(12) };
            for (int i = 0; i < 40; i++) stack.Children.Add(new TextBlock { Text = "行 " + i });
            content = stack;
        }
        else
        {
            var stack = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 8, Margin = new Thickness(12) };
            for (int i = 0; i < 30; i++) stack.Children.Add(new TextBlock { Text = "列 " + i });
            content = stack;
        }

        return new ScrollViewer
        {
            Content = content,
            Width = 240,
            Height = orientation == Orientation.Vertical ? 120 : 56,
            HorizontalScrollBarVisibility = orientation == Orientation.Vertical ? ScrollBarVisibility.Disabled : ScrollBarVisibility.Visible,
            VerticalScrollBarVisibility = orientation == Orientation.Vertical ? ScrollBarVisibility.Auto : ScrollBarVisibility.Disabled,
        };
    }

    private static ScrollBar Host(ScrollViewer viewer, out Window window)
    {
        window = new Window { Width = 280, Height = 180, Content = viewer };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(280, 180));
        window.Arrange(new Rect(0, 0, 280, 180));
        Dispatcher.UIThread.RunJobs();

        Orientation wanted = viewer.VerticalScrollBarVisibility == ScrollBarVisibility.Disabled
            ? Orientation.Horizontal
            : Orientation.Vertical;

        return viewer.GetVisualDescendants().OfType<ScrollBar>().First(bar => bar.Orientation == wanted);
    }

    [Fact]
    public void VerticalSlimScrollBarLaysOutWithoutArrowButtons()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar bar = Host(Viewer(Orientation.Vertical), out Window window);

            Assert.True(bar.IsVisible, "内容溢出时纵向滚动条应可见");
            Assert.Equal(14, bar.Bounds.Width, 0.5);

            // 新主题不再画上下箭头按钮：只有轨道两侧的翻页按钮。
            Assert.DoesNotContain(bar.GetVisualDescendants().OfType<RepeatButton>(),
                button => button.Name is "PART_LineUpButton" or "PART_LineDownButton");

            Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.Equal(bar.Bounds.Width, thumb.Bounds.Width, 0.5);
            Assert.Equal(6, ThumbFill(thumb).Bounds.Width, 0.5);

            window.Close();
        });
    }

    [Fact]
    public void HorizontalSlimScrollBarLaysOut()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar bar = Host(Viewer(Orientation.Horizontal), out Window window);

            Assert.True(bar.IsVisible, "内容溢出时横向滚动条应可见");
            Assert.Equal(14, bar.Bounds.Height, 0.5);

            Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.Equal(bar.Bounds.Height, thumb.Bounds.Height, 0.5);
            Assert.Equal(6, ThumbFill(thumb).Bounds.Height, 0.5);
            Assert.True(thumb.Bounds.Width >= 28, "滑块长度不应短于最小长度");

            window.Close();
        });
    }

    private static ScrollBar PinnedBar(Window window)
    {
        var bar = new ScrollBar
        {
            Orientation = Orientation.Vertical,
            Height = 120,
            Minimum = 0,
            Maximum = 100,
            Value = 30,
            ViewportSize = 30,
        };

        window.Content = bar;
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(120, 160));
        window.Arrange(new Rect(0, 0, 120, 160));
        Dispatcher.UIThread.RunJobs();
        return bar;
    }

    [Fact]
    public void PinnedScrollBarKeepsExpandedThumb()
    {
        HeadlessUi.Run(() =>
        {
            var window = new Window { Width = 120, Height = 160 };
            ScrollBar bar = PinnedBar(window);
            bar.AllowAutoHide = false;
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(120, 160));
            window.Arrange(new Rect(0, 0, 120, 160));
            Dispatcher.UIThread.RunJobs();

            Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.Equal(6, ThumbFill(thumb).Bounds.Width, 0.5);

            window.Close();
        });
    }

    /// <summary>
    /// 滚动条不做任何过渡动画：悬停 / 按下直接切状态，轨道底色直接显隐。
    /// 淡入淡出会让「按下」和「松手」之间对不上，拖动时尤其明显。
    /// </summary>
    [Fact]
    public void ScrollBarHasNoTransitions()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar bar = Host(Viewer(Orientation.Vertical), out Window window);

            Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.True(thumb.Transitions is null || thumb.Transitions.Count == 0,
                "滑块不允许有过渡动画");

            Border trackBackground = bar.GetVisualDescendants()
                .OfType<Border>()
                .First(b => b.Name == "PART_TrackBackground");
            Assert.True(trackBackground.Transitions is null || trackBackground.Transitions.Count == 0,
                "轨道底色不允许有淡入淡出动画");

            window.Close();
        });
    }

    /// <summary>
    /// 惯性滚动默认关掉：滚轮停下内容就停下，不会有「飘一段」的手感。
    /// </summary>
    [Fact]
    public void ScrollViewerDisablesScrollInertiaByDefault()
    {
        HeadlessUi.Run(() =>
        {
            var viewer = new ScrollViewer
            {
                Content = new StackPanel
                {
                    Children =
                    {
                        new TextBlock { Text = "行" },
                        new TextBlock { Text = "行" },
                    },
                },
            };

            var window = new Window { Width = 280, Height = 180, Content = viewer };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Assert.False(viewer.IsScrollInertiaEnabled, "滚动惯性应默认关闭");

            window.Close();
        });
    }

    /// <summary>
    /// 滑块宽度必须与展开状态无关：尺寸一变，Track 就会按新长度重算滑块位置，
    /// 滚动过程中滑块会一直来回跳（用户反馈「滑动的时候老是跳」）。
    /// </summary>
    [Fact]
    public void ThumbWidthIsConstantAcrossExpandStates()
    {
        HeadlessUi.Run(() =>
        {
            var window = new Window { Width = 120, Height = 160 };
            ScrollBar bar = PinnedBar(window);

            Thumb collapsed = bar.GetVisualDescendants().OfType<Thumb>().Single();
            double collapsedWidth = collapsed.Bounds.Width;

            bar.AllowAutoHide = false;
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(120, 160));
            window.Arrange(new Rect(0, 0, 120, 160));
            Dispatcher.UIThread.RunJobs();

            Thumb expanded = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.Equal(collapsedWidth, expanded.Bounds.Width, 0.5);
            Assert.Equal(14, collapsedWidth, 0.5);
            Assert.Equal(6, ThumbFill(expanded).Bounds.Width, 0.5);

            Assert.DoesNotContain(
                expanded.Transitions?.OfType<ThicknessTransition>() ?? Enumerable.Empty<ThicknessTransition>(),
                transition => transition.Property == Thumb.MarginProperty || transition.Property == Thumb.PaddingProperty);

            window.Close();
        });
    }

    private static void AssertNoTransitions(Animatable element, string label)
    {
        Assert.True(element.Transitions is null || element.Transitions.Count == 0,
            label + " 不允许有过渡动画");
    }

    private static void AssertScrollBarTreeHasNoAnimations(ScrollBar bar)
    {
        AssertNoTransitions(bar, "ScrollBar");
        foreach (Animatable element in bar.GetVisualDescendants().OfType<Animatable>())
        {
            AssertNoTransitions(element, element.GetType().Name + (element is Control { Name: { Length: > 0 } name } ? "#" + name : string.Empty));
        }
    }

    /// <summary>
    /// 原生 Track 必须真正绑定 ScrollBar 的方向；否则横向滚动条内部仍是纵向 Track，
    /// 滑块长度与位置会全部算错。
    /// </summary>
    [Fact]
    public void NativeTrackMatchesScrollBarOrientation()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar vertical = Host(Viewer(Orientation.Vertical), out Window vWindow);
            try
            {
                Track vTrack = vertical.GetVisualDescendants().OfType<Track>().Single();
                Assert.Equal(Orientation.Vertical, vTrack.Orientation);
                Assert.True(vTrack.IsDirectionReversed);
                AssertScrollBarTreeHasNoAnimations(vertical);
            }
            finally
            {
                vWindow.Close();
            }

            ScrollBar horizontal = Host(Viewer(Orientation.Horizontal), out Window hWindow);
            try
            {
                Track hTrack = horizontal.GetVisualDescendants().OfType<Track>().Single();
                Assert.Equal(Orientation.Horizontal, hTrack.Orientation);
                Assert.False(hTrack.IsDirectionReversed);
                AssertScrollBarTreeHasNoAnimations(horizontal);
            }
            finally
            {
                hWindow.Close();
            }
        });
    }

    /// <summary>
    /// OreUI 原生 ScrollBar：12px 方块轨道 + 8px 方块滑块、直角、无箭头、无任何过渡动画，
    /// 并跟随 OreUI 深浅色令牌切换轨道底色。
    /// </summary>
    [Fact]
    public void OreUiScrollBarUsesNativeSquareStyleWithoutAnimations()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.UiStyle = "oreui";
                settings.Theme = "light";
                ThemeManager.Apply("light", settings.AccentColor);

                ScrollBar vertical = Host(Viewer(Orientation.Vertical), out Window vWindow);
                try
                {
                    Assert.True(vertical.IsVisible, "内容溢出时纵向滚动条应可见");
                    Assert.Equal(14, vertical.Bounds.Width, 0.5);
                    Assert.DoesNotContain(vertical.GetVisualDescendants().OfType<RepeatButton>(),
                        button => button.Name is "PART_LineUpButton" or "PART_LineDownButton");

                    Track track = vertical.GetVisualDescendants().OfType<Track>().Single();
                    Assert.Equal(Orientation.Vertical, track.Orientation);
                    Assert.True(track.IsDirectionReversed);

                    Thumb thumb = vertical.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(new CornerRadius(0), thumb.CornerRadius);
                    Assert.Equal(8, ThumbFill(thumb).Bounds.Width, 1.0);
                    Assert.True(thumb.Bounds.Height >= 28, "纵向滑块长度不应短于最小长度");

                    Border thumbBorder = ThumbFill(thumb);
                    Assert.Equal(new CornerRadius(0), thumbBorder.CornerRadius);
                    Assert.Equal(Color.Parse("#F4F6F9"), Assert.IsType<SolidColorBrush>(vertical.Background).Color);

                    AssertScrollBarTreeHasNoAnimations(vertical);
                }
                finally
                {
                    vWindow.Close();
                }

                ScrollBar horizontal = Host(Viewer(Orientation.Horizontal), out Window hWindow);
                try
                {
                    Assert.True(horizontal.IsVisible, "内容溢出时横向滚动条应可见");
                    Assert.Equal(14, horizontal.Bounds.Height, 0.5);

                    Track track = horizontal.GetVisualDescendants().OfType<Track>().Single();
                    Assert.Equal(Orientation.Horizontal, track.Orientation);
                    Assert.False(track.IsDirectionReversed);

                    Thumb thumb = horizontal.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(new CornerRadius(0), thumb.CornerRadius);
                    Assert.Equal(8, ThumbFill(thumb).Bounds.Height, 1.0);
                    Assert.True(thumb.Bounds.Width >= 28, "横向滑块长度不应短于最小长度");
                    AssertScrollBarTreeHasNoAnimations(horizontal);
                }
                finally
                {
                    hWindow.Close();
                }

                settings.Theme = "dark";
                ThemeManager.Apply("dark", settings.AccentColor);
                ScrollBar darkBar = Host(Viewer(Orientation.Vertical), out Window dWindow);
                try
                {
                    Assert.Equal(Color.Parse("#242425"), Assert.IsType<SolidColorBrush>(darkBar.Background).Color);
                }
                finally
                {
                    dWindow.Close();
                }
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }

    /// <summary>
    /// NekoUI ↔ OreUI 热切换时，已经挂载的 ScrollBar 必须同步换成对应原生主题，
    /// 不能残留上一套 UI 的滑块尺寸或圆角。
    /// </summary>
    [Fact]
    public void ScrollBarFollowsUiStyleSwitchWithoutResidue()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.Theme = "dark";
                settings.UiStyle = "neko";
                ThemeManager.Apply("dark", settings.AccentColor);

                ScrollViewer viewer = Viewer(Orientation.Vertical);
                ScrollBar bar = Host(viewer, out Window window);
                try
                {
                    Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(6, ThumbFill(thumb).Bounds.Width, 0.5);
                    Assert.NotEqual(new CornerRadius(0), thumb.CornerRadius);

                    settings.UiStyle = "oreui";
                    ThemeManager.Apply("dark", settings.AccentColor);
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(280, 180));
                    window.Arrange(new Rect(0, 0, 280, 180));
                    Dispatcher.UIThread.RunJobs();

                    // ScrollViewer 自身也会随风格切换模板，重新从当前视觉树取新的 ScrollBar。
                    bar = viewer.GetVisualDescendants().OfType<ScrollBar>()
                        .First(candidate => candidate.Orientation == Orientation.Vertical);
                    thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(new CornerRadius(0), thumb.CornerRadius);
                    Assert.Equal(8, ThumbFill(thumb).Bounds.Width, 1.0);
                    AssertScrollBarTreeHasNoAnimations(bar);

                    settings.UiStyle = "neko";
                    ThemeManager.Apply("dark", settings.AccentColor);
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(280, 180));
                    window.Arrange(new Rect(0, 0, 280, 180));
                    Dispatcher.UIThread.RunJobs();

                    bar = viewer.GetVisualDescendants().OfType<ScrollBar>()
                        .First(candidate => candidate.Orientation == Orientation.Vertical);
                    thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(6, ThumbFill(thumb).Bounds.Width, 0.5);
                    Assert.NotEqual(new CornerRadius(0), thumb.CornerRadius);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }

    // ===================== 重写版补充回归 =====================

    private static void Relayout(Window window, double width, double height)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    /// <summary>控件本地坐标 → 窗口坐标（无头鼠标注入按窗口坐标命中）。</summary>
    private static Point ToWindow(Control control, Window window, Point local) =>
        control.TranslatePoint(local, window)!.Value;

    private static Border ThumbFill(Thumb thumb) =>
        thumb.GetVisualDescendants().OfType<Border>().Single(border => border.Name == "PART_ThumbFill");

    private static SolidColorBrush TokenBrush(string key)
    {
        Assert.True(Application.Current!.TryFindResource(key, out var value), "缺少令牌 " + key);
        return Assert.IsType<SolidColorBrush>(value);
    }

    /// <summary>
    /// 真实指针拖拽：按住滑块往下拖，滚动值必须跟着走，松手后停在新位置，
    /// 不能回跳、不能卡死（重写前的核心验收点）。
    /// </summary>
    [Fact]
    public void ThumbDragScrollsContentAndSettlesWithoutJumpBack()
    {
        HeadlessUi.Run(() =>
        {
            ScrollViewer viewer = Viewer(Orientation.Vertical);
            ScrollBar bar = Host(viewer, out Window window);
            try
            {
                Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                Point start = ToWindow(thumb, window,
                    new Point(1, thumb.Bounds.Height / 2));

                window.MouseDown(start, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.True(viewer.Offset.Y >= 0);

                window.MouseMove(start + new Vector(0, 20));
                Dispatcher.UIThread.RunJobs();
                double afterFirst = viewer.Offset.Y;
                Assert.True(afterFirst > 0, "往下拖滑块应带动内容向下滚动");

                window.MouseMove(start + new Vector(0, 40));
                Dispatcher.UIThread.RunJobs();
                Assert.True(viewer.Offset.Y > afterFirst, "继续拖动应继续滚动，不能停滞");

                window.MouseUp(start + new Vector(0, 40), MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                double settled = viewer.Offset.Y;
                Assert.True(settled > 0, "松手后应停在新位置");

                // 松手后再泵几轮布局：值不允许自己往回跳。
                Relayout(window, 280, 180);
                Assert.Equal(settled, viewer.Offset.Y, 1);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 点击滑块下方的轨道空白应翻一页；点击滑块上方应往回翻。
    /// </summary>
    [Fact]
    public void ClickingTrackPagesScrollViewer()
    {
        HeadlessUi.Run(() =>
        {
            ScrollViewer viewer = Viewer(Orientation.Vertical);
            ScrollBar bar = Host(viewer, out Window window);
            try
            {
                Point belowThumb = ToWindow(bar, window,
                    new Point(bar.Bounds.Width / 2, bar.Bounds.Height - 2));

                window.MouseDown(belowThumb, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                window.MouseUp(belowThumb, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.True(viewer.Offset.Y > 0, "点轨道下段应向下翻一页");

                Point aboveThumb = ToWindow(bar, window, new Point(bar.Bounds.Width / 2, 2));
                window.MouseDown(aboveThumb, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                window.MouseUp(aboveThumb, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, viewer.Offset.Y, 1);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Theory]
    [InlineData("neko", Orientation.Vertical)]
    [InlineData("neko", Orientation.Horizontal)]
    [InlineData("oreui", Orientation.Vertical)]
    [InlineData("oreui", Orientation.Horizontal)]
    public void WheelOverTrackScrollsTheSameViewer(string style, Orientation orientation)
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            try
            {
                settings.UiStyle = style;
                ThemeManager.Apply(settings.Theme, settings.AccentColor);
                ScrollViewer viewer = Viewer(orientation);
                ScrollBar bar = Host(viewer, out Window window);
                try
                {
                    Point overTrack = ToWindow(bar, window, new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2));
                    window.MouseWheel(overTrack, new Vector(0, -0.5));
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(orientation == Orientation.Vertical ? viewer.Offset.Y > 0 : viewer.Offset.X > 0);
                    window.MouseWheel(overTrack, new Vector(0, 0.5));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(default, viewer.Offset);
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(settings.Theme, settings.AccentColor);
            }
        });
    }

    [Fact]
    public void HorizontalTrackPassesTheWheelToTheOuterViewerAtItsBoundary()
    {
        HeadlessUi.Run(() =>
        {
            ScrollViewer inner = Viewer(Orientation.Horizontal);
            var outer = new ScrollViewer
            {
                VerticalScrollBarVisibility = ScrollBarVisibility.Auto,
                HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled,
                Content = new StackPanel { Children = { inner, new Border { Height = 300 } } },
            };
            var window = new Window { Width = 280, Height = 180, Content = outer };
            try
            {
                window.Show();
                Relayout(window, 280, 180);
                inner.Offset = new Vector(inner.Extent.Width, 0);
                Relayout(window, 280, 180);
                ScrollBar bar = inner.GetVisualDescendants().OfType<ScrollBar>().Single(b => b.Orientation == Orientation.Horizontal);
                window.MouseWheel(ToWindow(bar, window, new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2)), new Vector(0, -1));
                Dispatcher.UIThread.RunJobs();
                Assert.True(outer.Offset.Y > 0);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 轨道底色只在指针悬停时出现，移开立刻消失；滑块透明度不受轨道显隐影响。
    /// </summary>
    [Fact]
    public void TrackBackgroundAppearsOnlyOnPointerOver()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar bar = Host(Viewer(Orientation.Vertical), out Window window);
            try
            {
                Border trackBackground = bar.GetVisualDescendants()
                    .OfType<Border>().First(b => b.Name == "PART_TrackBackground");
                Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();

                Assert.Equal(0, trackBackground.Opacity, 3);
                double idleThumbOpacity = thumb.Opacity;
                Assert.True(idleThumbOpacity > 0, "静默态滑块必须可见");

                Point over = ToWindow(bar, window,
                    new Point(bar.Bounds.Width / 2, bar.Bounds.Height / 2));
                window.MouseMove(over);
                Dispatcher.UIThread.RunJobs();
                Assert.True(bar.IsPointerOver, "指针应命中滚动条");
                Assert.Equal(1, trackBackground.Opacity, 3);
                Assert.Equal(idleThumbOpacity, thumb.Opacity, 3);

                window.MouseMove(new Point(2, 2));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, trackBackground.Opacity, 3);
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 轨道底色用更高一档的边框令牌，浅色 / 深色下都看得见（旧 NekoBorderBrush 太淡）。
    /// </summary>
    [Fact]
    public void TrackBackgroundUsesVisibleBorderToken()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar bar = Host(Viewer(Orientation.Vertical), out Window window);
            try
            {
                SolidColorBrush expected = TokenBrush("NekoBorderStrongBrush");
                SolidColorBrush actual = Assert.IsType<SolidColorBrush>(bar.Background);
                Assert.Equal(expected.Color, actual.Color);
                Assert.True(actual.Color.A > 0x24, "轨道底色透明度应高于旧边框令牌，否则浅色下看不见");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 禁用态整条滚动条降透明度但保持可见；滑块不许整个隐形。
    /// </summary>
    [Fact]
    public void DisabledScrollBarStaysVisible()
    {
        HeadlessUi.Run(() =>
        {
            ScrollBar bar = Host(Viewer(Orientation.Vertical), out Window window);
            try
            {
                bar.IsEnabled = false;
                Relayout(window, 280, 180);

                Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                Assert.True(thumb.IsVisible, "禁用态滑块不应被隐藏");
                Assert.True(thumb.Opacity > 0, "禁用态滑块不应整个隐形");
                Assert.True(bar.Opacity > 0, "禁用态滚动条整体仍应可见");
                Assert.True(bar.Opacity < 1, "禁用态应有明确的降透明度反馈");
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 常态 / 悬停 / 拖拽三档反馈只动透明度与颜色，滑块尺寸全程不变。
    /// </summary>
    [Fact]
    public void ThumbFeedbackChangesOnlyOpacityAndColor()
    {
        HeadlessUi.Run(() =>
        {
            var window = new Window { Width = 120, Height = 160 };
            ScrollBar bar = PinnedBar(window);
            try
            {
                Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                double idleWidth = thumb.Bounds.Width;
                double idleOpacity = thumb.Opacity;
                Assert.True(idleOpacity > 0.5, "常态滑块应比旧版更醒目");

                Point thumbCenter = ToWindow(thumb, window,
                    new Point(thumb.Bounds.Width / 2, thumb.Bounds.Height / 2));

                window.MouseMove(thumbCenter);
                Dispatcher.UIThread.RunJobs();
                Assert.True(thumb.IsPointerOver, "指针应命中滑块");
                Assert.True(thumb.Opacity > idleOpacity, "悬停应加深滑块");
                Assert.Equal(idleWidth, thumb.Bounds.Width, 0.5);

                window.MouseDown(thumbCenter, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1, thumb.Opacity, 3);
                SolidColorBrush accent = TokenBrush("NekoAccentBrush");
                Assert.Equal(accent.Color, Assert.IsType<SolidColorBrush>(thumb.Background).Color);
                Assert.Equal(idleWidth, thumb.Bounds.Width, 0.5);

                window.MouseUp(thumbCenter, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                window.Close();
            }
        });
    }

    /// <summary>
    /// 内容不足一屏时 Track 自己收起滑块与翻页区，不画任何残留；内容变多后恢复。
    /// </summary>
    [Fact]
    public void TrackHidesThumbWhenContentFits()
    {
        HeadlessUi.Run(() =>
        {
            var window = new Window { Width = 120, Height = 160 };
            ScrollBar bar = PinnedBar(window);
            try
            {
                Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
                Assert.True(thumb.IsVisible);

                bar.Maximum = 0;
                Relayout(window, 120, 160);
                Assert.False(thumb.IsVisible, "没有可滚动内容时滑块应隐藏");

                bar.Maximum = 100;
                Relayout(window, 120, 160);
                Assert.True(thumb.IsVisible, "内容恢复溢出后滑块应重新出现");
            }
            finally
            {
                window.Close();
            }
        });
    }
}
