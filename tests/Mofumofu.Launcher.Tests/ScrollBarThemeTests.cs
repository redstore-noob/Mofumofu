using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Layout;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoUI 细线滚动条回归：默认主题必须解析成新的 slim 主题（12px 命中区、无箭头按钮、
/// 静默态 4px 胶囊），并且横向 / 纵向两套布局都能真正排出来。
/// </summary>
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
}
