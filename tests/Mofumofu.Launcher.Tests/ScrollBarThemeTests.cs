using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoUI / OreUI 原生 ScrollBar 回归：两套主题都基于原生 Track + Thumb，
/// 无过渡动画；Neko 是 12px 命中区 + 6px 胶囊，Ore 是 12px 方块轨道 + 8px 方块滑块。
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
            Assert.Equal(12, bar.Bounds.Width, 3);

            // 新主题不再画上下箭头按钮：只有轨道两侧的翻页按钮。
            Assert.DoesNotContain(bar.GetVisualDescendants().OfType<RepeatButton>(),
                button => button.Name is "PART_LineUpButton" or "PART_LineDownButton");

            Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.True(thumb.Bounds.Width <= 8.5, "静默态滑块应是一条细胶囊");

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
            Assert.Equal(12, bar.Bounds.Height, 3);

            Thumb thumb = bar.GetVisualDescendants().OfType<Thumb>().Single();
            Assert.True(thumb.Bounds.Height <= 8.5, "静默态滑块应是一条细胶囊");
            Assert.True(thumb.Bounds.Width >= 24, "滑块长度不应短于最小长度");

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
            Assert.Equal(6, thumb.Bounds.Width, 0.5);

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
            Assert.Equal(6, collapsedWidth, 0.5);

            // 尺寸（Margin）不能参与过渡动画，否则每一帧都会重排 Track。
            Assert.DoesNotContain(
                expanded.Transitions?.OfType<ThicknessTransition>() ?? Enumerable.Empty<ThicknessTransition>(),
                transition => transition.Property == Thumb.MarginProperty);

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
                    Assert.Equal(12, vertical.Bounds.Width, 0.5);
                    Assert.DoesNotContain(vertical.GetVisualDescendants().OfType<RepeatButton>(),
                        button => button.Name is "PART_LineUpButton" or "PART_LineDownButton");

                    Track track = vertical.GetVisualDescendants().OfType<Track>().Single();
                    Assert.Equal(Orientation.Vertical, track.Orientation);
                    Assert.True(track.IsDirectionReversed);

                    Thumb thumb = vertical.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(new CornerRadius(0), thumb.CornerRadius);
                    Assert.Equal(8, thumb.Bounds.Width, 1.0);
                    Assert.True(thumb.Bounds.Height >= 24, "纵向滑块长度不应短于最小长度");

                    Border thumbBorder = thumb.GetVisualDescendants().OfType<Border>().First();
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
                    Assert.Equal(12, horizontal.Bounds.Height, 0.5);

                    Track track = horizontal.GetVisualDescendants().OfType<Track>().Single();
                    Assert.Equal(Orientation.Horizontal, track.Orientation);
                    Assert.False(track.IsDirectionReversed);

                    Thumb thumb = horizontal.GetVisualDescendants().OfType<Thumb>().Single();
                    Assert.Equal(new CornerRadius(0), thumb.CornerRadius);
                    Assert.Equal(8, thumb.Bounds.Height, 1.0);
                    Assert.True(thumb.Bounds.Width >= 24, "横向滑块长度不应短于最小长度");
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
                    Assert.Equal(6, thumb.Bounds.Width, 0.5);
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
                    Assert.Equal(8, thumb.Bounds.Width, 1.0);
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
                    Assert.Equal(6, thumb.Bounds.Width, 0.5);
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
}
