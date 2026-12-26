using System;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoTabControl 的 shadcn/ui Tabs 圆角皮肤：外层底轨与内层选中指示器各用自己的圆角令牌，
/// 选中项不再铺整块底色或加粗，指示器仍然跟随 SelectedIndex 滑动。
/// </summary>
[Trait("Category", "UI")]
public class NekoTabControlTests
{
    private static readonly string[] Labels =
    {
        "概览", "启动设置", "Java 设置", "内容", "游戏设置", "管理", "Replay", "资源包与光影",
    };

    [Fact]
    public void NekoTabControlUsesRoundedTabListAndSlidingIndicator()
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
                ThemeManager.Apply("dark", "klein");

                var tabs = new NekoTabControl
                {
                    SelectedIndex = 0,
                    Margin = new Thickness(24),
                    Background = Brushes.Transparent,
                };
                tabs.Classes.Add("strip");
                foreach (string label in Labels)
                {
                    tabs.Items.Add(new TabItem { Header = label });
                }

                var window = new Window
                {
                    Width = 1242,
                    Height = 100,
                    Background = new SolidColorBrush(Color.Parse("#0B1118")),
                    Content = tabs,
                };
                window.Show();
                Pump(window, 1242, 100);
                try
                {
                    Border indicator = tabs.GetVisualDescendants().OfType<Border>()
                        .Single(border => border.Name == "PART_Indicator");
                    var strip = tabs.GetVisualDescendants().OfType<Panel>()
                        .Single(panel => panel.Name == "PART_StripPanel");
                    Border track = Assert.IsType<Border>(strip.GetVisualParent());
                    TabItem[] items = Enumerable.Range(0, tabs.ItemCount)
                        .Select(index => Assert.IsType<TabItem>(tabs.ContainerFromIndex(index)))
                        .ToArray();

                    Assert.Equal(new CornerRadius(8), track.CornerRadius);
                    Assert.Equal(new CornerRadius(6), indicator.CornerRadius);
                    Assert.Equal(new Thickness(4), track.Padding);
                    Assert.Equal(new Thickness(0), track.BorderThickness);
                    Assert.Equal(ColorOf(window, "NekoFieldSoftBrush"), ColorOf(track.Background));
                    Assert.Equal(ColorOf(window, "NekoCardSolidBrush"), ColorOf(indicator.Background));
                    Assert.Equal(ColorOf(window, "NekoBorderSubtleBrush"), ColorOf(indicator.BorderBrush));
                    Assert.Equal(new Thickness(1), indicator.BorderThickness);
                    Assert.Equal(
                        Assert.IsType<BoxShadows>(window.FindResource("NekoTabIndicatorShadow")),
                        indicator.BoxShadow);

                    Color text = ColorOf(window, "NekoTextBrush");
                    Color muted = ColorOf(window, "NekoMutedBrush");
                    Assert.All(items, item =>
                    {
                        Assert.Equal(FontWeight.Medium, item.FontWeight);
                        Assert.Equal(new Thickness(14, 6), item.Padding);
                        Assert.Equal(new CornerRadius(6), item.CornerRadius);
                    });
                    Assert.Equal(text, ColorOf(items[0].Foreground));
                    Assert.Equal(muted, ColorOf(items[1].Foreground));

                    // 指示器宽度由过渡动画逼近目标值：PumpUntil 的条件是「误差 < 0.05px」，
                    // 条件刚满足时动画可能还差 0.004~0.05px；下面断言的精度必须和等待窗口一致，
                    // 否则会在毫秒级动画收尾阶段偶发失败（实测 52.9951 vs 53，精度 3 位）。
                    PumpUntil(
                        window,
                        () => Math.Abs(indicator.Width - items[0].Bounds.Width) < 0.05,
                        $"指示器没有落到初始选中项上：宽度 {indicator.Width}/{items[0].Bounds.Width}");
                    Shot(window, "neko-tabs-dark");

                    Assert.Equal(items[0].Bounds.Width, indicator.Width, 1);
                    Assert.Equal(text, ColorOf(items[0].Foreground));

                    tabs.SelectedIndex = 3;
                    TabItem target = items[3];
                    Point targetOrigin = target.TranslatePoint(new Point(0, 0), strip)
                        ?? throw new InvalidOperationException("选中的标签没有挂到可视树上");
                    PumpUntil(
                        window,
                        () =>
                        {
                            return Math.Abs(indicator.Width - target.Bounds.Width) < 0.5
                                   && Math.Abs(indicator.Margin.Left - targetOrigin.X) < 0.5;
                        },
                        $"指示器没有跟随新的选中项：宽度 {indicator.Width}/{target.Bounds.Width}，"
                        + $"左边距 {indicator.Margin.Left}/{targetOrigin.X}");
                    Shot(window, "neko-tabs-dark-selected");

                    Assert.Equal(text, ColorOf(target.Foreground));
                    Assert.Equal(muted, ColorOf(items[0].Foreground));

                    settings.Theme = "light";
                    ThemeManager.Apply("light", "klein");
                    Pump(window, 1242, 100);
                    Shot(window, "neko-tabs-light");
                }
                finally
                {
                    window.Close();
                }
            }
            finally
            {
                settings.Theme = originalTheme;
                settings.UiStyle = originalStyle;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }

    private static Color ColorOf(Window window, string resourceKey) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(window.FindResource(resourceKey)).Color;

    private static Color ColorOf(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static void Pump(Window window, double width, double height)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Window window, Func<bool> condition, string message, int timeoutMs = 4000)
    {
        var watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            // 无头环境主要靠渲染帧推进 Transition；持续取帧直到指示器滑动结束。
            using var frame = window.CaptureRenderedFrame();
            if (condition()) return;
            Thread.Sleep(20);
        }

        Dispatcher.UIThread.RunJobs();
        Assert.True(condition(), message);
    }

    private static void Shot(Window window, string name)
    {
        string? dir = Environment.GetEnvironmentVariable("MOFU_TAB_SHOTS");
        if (string.IsNullOrWhiteSpace(dir)) return;
        Directory.CreateDirectory(dir);
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(dir, name + ".png"), Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
    }
}
