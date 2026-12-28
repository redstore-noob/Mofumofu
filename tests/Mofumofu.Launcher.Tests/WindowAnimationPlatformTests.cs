using System;
using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 窗口自绘动画的平台开关回归：Linux（KDE/KWin 等合成器）下统一关闭窗口自绘动画，
/// 其它平台保持用户/策略设置的默认开关与开关切换时的清理行为。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class WindowAnimationPlatformTests
{
    [Fact]
    public void WindowAnimationsSupported_matches_platform()
    {
        Assert.Equal(!OperatingSystem.IsLinux(), NekoWindow.WindowAnimationsSupported);
    }

    [Fact]
    public void Linux_disables_window_animations_and_closes_immediately_without_cancel_or_root_transform()
    {
        HeadlessUi.Run(() =>
        {
            bool previousGlobal = NekoWindow.GlobalAnimationsEnabled;
            NekoWindow window = null!;
            try
            {
                NekoWindow.GlobalAnimationsEnabled = true;
                window = new NekoWindow { Width = 1000, Height = 700, Title = "PlatformAnimProbe" };

                if (OperatingSystem.IsLinux())
                {
                    Assert.False(window.AnimationsEnabled);

                    // 显式写 true 或再广播全局开启，都必须压回 false。
                    window.AnimationsEnabled = true;
                    Assert.False(window.AnimationsEnabled);
                    NekoWindow.GlobalAnimationsEnabled = true;
                    Assert.False(window.AnimationsEnabled);

                    bool closed = false;
                    window.Closed += (_, _) => closed = true;
                    window.Show();
                    Dispatcher.UIThread.RunJobs();

                    window.WindowState = WindowState.Maximized;
                    Dispatcher.UIThread.RunJobs();
                    window.WindowState = WindowState.Normal;
                    PumpFor(600);

                    var root = FindRoot(window);
                    Assert.Null(root.RenderTransform);
                    Assert.Null(root.Transitions);
                    Assert.Equal(1.0, root.Opacity);
                    Assert.True(root.IsHitTestVisible);

                    // 关闭自绘动画后不能再拦截 OnClosing 去播延迟关窗：Close() 当次调用即真正关闭。
                    window.Close();
                    Assert.True(closed, "Linux 下 Close() 应立即完成，不应走 180ms 退出动画延迟。");
                    Assert.False(window.IsVisible);
                    window = null!;
                }
                else
                {
                    Assert.True(window.AnimationsEnabled);
                    window.Close();
                }
            }
            finally
            {
                if (window is not null)
                {
                    window.AnimationsEnabled = false;
                    window.Close();
                }
                NekoWindow.GlobalAnimationsEnabled = previousGlobal;
            }
        });
    }

    [Fact]
    public void NonLinux_keeps_window_animations_by_default_and_turning_them_off_resets_root()
    {
        if (OperatingSystem.IsLinux()) return;

        HeadlessUi.Run(() =>
        {
            bool previousGlobal = NekoWindow.GlobalAnimationsEnabled;
            NekoWindow window = null!;
            try
            {
                NekoWindow.GlobalAnimationsEnabled = true;
                window = new NekoWindow { Width = 1000, Height = 700, Title = "NonLinuxAnimProbe" };
                Assert.True(window.AnimationsEnabled);

                window.Show();
                Dispatcher.UIThread.RunJobs();

                window.WindowState = WindowState.Maximized;
                Dispatcher.UIThread.RunJobs();

                var root = FindRoot(window);
                Assert.NotNull(root.RenderTransform);

                // 中途关掉窗口动画：根节点变换与过渡立即还原，不留半路缩放。
                window.AnimationsEnabled = false;
                Assert.Null(root.RenderTransform);
                Assert.Null(root.Transitions);
                Assert.Equal(1.0, root.Opacity);

                window.Close();
            }
            finally
            {
                if (window is not null)
                {
                    window.AnimationsEnabled = false;
                    window.Close();
                }
                NekoWindow.GlobalAnimationsEnabled = previousGlobal;
            }
        });
    }

    private static Panel FindRoot(NekoWindow window) =>
        window.GetVisualDescendants().OfType<Panel>().First(p => p.Name == "PART_Root");

    private static void PumpFor(int milliseconds)
    {
        var watch = Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < milliseconds)
        {
            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }
        Dispatcher.UIThread.RunJobs();
    }
}
