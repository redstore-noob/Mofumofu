using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 「预模糊底图」毛玻璃的结构契约：玻璃层必须在卡片底下、卡片自己的底色与描边照旧留在卡片本体上。
/// 这一条是设置页滚动「画面逐像素不变」的前提，改模板时踩坏它会让卡片描边发亮。
/// </summary>
public sealed class PreBlurGlassTests
{
    [Trait("Category", "UI")]
    [Fact]
    public void Glass_layer_stays_below_the_card_body_without_a_native_backdrop()
    {
        HeadlessUi.Run(() =>
        {
            var card = new NekoCard { Width = 240, Height = 120, Padding = new Thickness(12), Background = Brushes.Red };
            var window = new Window { Width = 400, Height = 300, Content = card };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Border glass = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_GlassBackdrop");
                Border body = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderCard");
                Panel root = Assert.IsType<Panel>(card.GetVisualChildren().Single());
                Assert.False(glass.IsVisible);
                Assert.Null(glass.Background);
                Assert.Same(glass, card.GlassBackdropLayer);
                Assert.True(root.Children.IndexOf(glass) < root.Children.IndexOf(body));
                Assert.Same(card.Background, body.Background);
                Assert.Equal(card.Padding, body.Padding);
                Assert.Equal(card.CornerRadius, body.CornerRadius);

                GlassEffects.ApplyToPage(card);
                Assert.Null(glass.BackdropEffect);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Sample_rect_puts_the_wallpaper_origin_under_the_card_corner()
    {
        RelativeRect rect = PreBlurGlass.CreateDestinationRect(new Point(258, 64), 1960, 1292);

        Assert.Equal(RelativeUnit.Absolute, rect.Unit);
        Assert.Equal(-258, rect.Rect.X);
        Assert.Equal(-64, rect.Rect.Y);
        Assert.Equal(1960, rect.Rect.Width);
        Assert.Equal(1292, rect.Rect.Height);
    }

    /// <summary>
    /// 普通 Border 做的玻璃面（Border.card / stat-card / ComboBox 字段模糊层等）也必须走预模糊：
    /// 原生 backdrop 在滚动时每帧重算；切到预模糊后 Background 变成 DrawingBrush、BackdropEffect 摘掉。
    /// 关闭毛玻璃时要原样还原背景与特效，重新打开后再切回预模糊。
    /// </summary>
    [Trait("Category", "UI")]
    [Fact]
    public void Border_glass_surfaces_adopt_preblurred_background_and_restore_it_when_glass_is_disabled()
    {
        HeadlessUi.Run(() =>
        {
            LocalSettings settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalAccent = settings.AccentColor;
            bool originalPanelBlur = settings.PanelBlur;
            bool originalGlass = GlassEffects.Enabled;
            WallpaperSettings wallpaper = WallpaperService.Instance.Settings;
            bool originalWallpaperEnabled = wallpaper.Enabled;
            var window = new Window { Width = 600, Height = 500 };
            try
            {
                settings.UiStyle = "neko";
                settings.PanelBlur = true;
                wallpaper.Enabled = false;
                ThemeManager.Apply("dark", originalAccent);
                GlassEffects.SetEnabled(true);
                PreBlurGlass.DeferBuildFor(TimeSpan.Zero);

                IBrush outerBrush = ThemeTokens.Brush("NekoCardBrush");
                IBrush innerBrush = ThemeTokens.Brush("NekoCardSoftBrush");
                var inner = new Border
                {
                    Name = "InnerCard",
                    Width = 140,
                    Height = 70,
                    Background = innerBrush,
                    BackdropEffect = new BlurEffect { Radius = GlassEffects.BlurRadius },
                };
                var outer = new Border
                {
                    Name = "OuterCard",
                    Width = 320,
                    Height = 220,
                    Background = outerBrush,
                    CornerRadius = new CornerRadius(8),
                    BackdropEffect = new BlurEffect { Radius = GlassEffects.BlurRadius },
                    Child = inner,
                };
                var page = new Grid();
                page.Children.Add(outer);
                var host = new Panel { Name = "PageHost" };
                host.Children.Add(page);
                window.Content = host;
                window.Show();
                Dispatcher.UIThread.RunJobs();

                GlassEffects.ApplyToPage(page);
                Assert.True(WaitUntil(() => outer.Background is DrawingBrush && inner.Background is DrawingBrush),
                    $"外层={outer.Background?.GetType().Name} 内层={inner.Background?.GetType().Name} " +
                    $"外层Backdrop={(outer.BackdropEffect is null ? "null" : "native")} 内层Backdrop={(inner.BackdropEffect is null ? "null" : "native")} " +
                    $"BlurActive={GlassEffects.BlurActive} Static={PreBlurGlass.IsStaticWallpaper()}");

                Assert.Null(outer.BackdropEffect);
                Assert.Null(inner.BackdropEffect);

                // 内层玻璃：预模糊位图 + 外层底色（Red）+ 自己的底色（Blue），与原生 backdrop 背后的复合画面一致。
                var outerGroup = Assert.IsType<DrawingGroup>(Assert.IsType<DrawingBrush>(outer.Background).Drawing);
                Assert.Equal(2, outerGroup.Children.Count);
                var innerGroup = Assert.IsType<DrawingGroup>(Assert.IsType<DrawingBrush>(inner.Background).Drawing);
                Assert.Equal(3, innerGroup.Children.Count);
                var outerTint = Assert.IsType<GeometryDrawing>(outerGroup.Children[^1]);
                Assert.Same(outerBrush, outerTint.Brush);
                var innerAncestorTint = Assert.IsType<GeometryDrawing>(innerGroup.Children[1]);
                Assert.Same(outerBrush, innerAncestorTint.Brush);
                var innerTint = Assert.IsType<GeometryDrawing>(innerGroup.Children[^1]);
                Assert.Same(innerBrush, innerTint.Brush);

                // 关闭毛玻璃：原背景与「不模糊」状态要还原（背景变回原画刷、特效摘除）。
                // 无头宿主没有桌面生命周期，GlassEffects.Refresh 不会遍历窗口，这里直接按页面重刷。
                GlassEffects.SetEnabled(false);
                GlassEffects.ApplyToPage(page);
                Assert.True(WaitUntil(() => ReferenceEquals(outer.Background, outerBrush) &&
                                            ReferenceEquals(inner.Background, innerBrush)),
                    $"关闭后 外层={outer.Background?.GetType().Name} 内层={inner.Background?.GetType().Name}");
                Assert.Null(outer.BackdropEffect);
                Assert.Null(inner.BackdropEffect);

                // 重新打开：回到预模糊底图。
                GlassEffects.SetEnabled(true);
                GlassEffects.ApplyToPage(page);
                Assert.True(WaitUntil(() => outer.Background is DrawingBrush && inner.Background is DrawingBrush),
                    "重新打开毛玻璃后没有切回预模糊底图");
                Assert.Null(outer.BackdropEffect);

                // 尺寸变化：准入不变，换一张新尺寸的快照后要重新接管（期间退回原生 backdrop）。
                window.Width = 640;
                window.Height = 540;
                Assert.True(WaitUntil(() => outer.Background is DrawingBrush && inner.Background is DrawingBrush &&
                                            outer.BackdropEffect is null && inner.BackdropEffect is null),
                    $"尺寸变化后没有恢复预模糊：外层={outer.Background?.GetType().Name} 内层={inner.Background?.GetType().Name}");

                // 游戏会话挂起：尽快退回原背景并释放快照位图；恢复后重新接管。
                GlassEffects.SetSessionSuspended(true);
                PreBlurGlass.Suspend();
                Assert.False(GlassEffects.BlurActive);
                Assert.True(ReferenceEquals(outer.Background, outerBrush) && ReferenceEquals(inner.Background, innerBrush));
                Assert.Null(outer.BackdropEffect);
                Assert.Null(inner.BackdropEffect);
                Assert.Equal(0, PreBlurGlass.SnapshotCount);

                GlassEffects.SetSessionSuspended(false);
                Assert.True(GlassEffects.BlurActive);
                GlassEffects.ApplyToPage(page);
                Assert.True(WaitUntil(() => outer.Background is DrawingBrush && inner.Background is DrawingBrush &&
                                            PreBlurGlass.SnapshotCount > 0),
                    "游戏会话结束后没有重新接管预模糊底图");

                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
            finally
            {
                try { window.Close(); } catch { }
                wallpaper.Enabled = originalWallpaperEnabled;
                settings.UiStyle = originalStyle;
                settings.PanelBlur = originalPanelBlur;
                GlassEffects.SetSessionSuspended(false);
                if (GlassEffects.Enabled != originalGlass) GlassEffects.SetEnabled(originalGlass);
                ThemeManager.Apply(originalTheme, originalAccent);
            }
        });
    }

    private static bool WaitUntil(Func<bool> condition, int timeoutMs = 4000)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return true;
            using var slice = new CancellationTokenSource(TimeSpan.FromMilliseconds(30));
            Dispatcher.UIThread.MainLoop(slice.Token);
        }

        Dispatcher.UIThread.RunJobs();
        return condition();
    }
}
