using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 启动失败浮层的布局回归：窗口高度较紧时正文（失败原因 / 阶段 / 日志）在卡片内部滚动，
/// 「查看日志 / 重试 / 关闭」固定在卡片底部始终可见，卡片整体不顶出窗口、不被底部开始栏遮挡。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class LaunchOverlayLayoutTests
{
    [Theory]
    [InlineData(1000, 660)]
    [InlineData(1280, 720)]
    public void Failed_overlay_fits_window_and_keeps_actions_reachable_at_tight_heights(double width, double height)
    {
        HeadlessUi.Run(() =>
        {
            bool suspended = UiAnimations.Suspended;
            bool windowActive = UiAnimations.WindowActive;
            bool animations = UiAnimations.Enabled;
            string closeAction = LocalSettings.Current.CloseAction;
            string language = L.CurrentLanguage;
            bool suppress = LocalSettings.SuppressPersistence;
            MainWindow? window = null;
            try
            {
                UiAnimations.Suspended = false;
                LocalSettings.SuppressPersistence = true;
                LocalSettings.Current.CloseAction = "exit";
                L.SetLanguage("zh-CN");
                SettleLaunchState();

                window = new MainWindow { Width = width, Height = height };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                LaunchFlowOverlay overlay = window.GetVisualDescendants().OfType<LaunchFlowOverlay>().Single();

                Assert.True(LaunchProgress.Shared.BeginSimulatedRun("布局回归实例", "1.21.4-fabric", System.IO.Path.GetTempPath()));
                Dispatcher.UIThread.RunJobs();
                LaunchProgress.Shared.MarkStage("verify");
                LaunchProgress.Shared.ReportStage("download", 0.4, "正在补全 1 个缺失的依赖文件…");
                Dispatcher.UIThread.RunJobs();

                string reason = string.Join("", Enumerable.Repeat(
                    "依赖文件补全失败（1/2）：下载失败：Minecraft 客户端（下载地址主机不在允许列表：https://example.invalid/client.jar）", 3));
                LaunchProgress.Shared.FailStage("download", reason);
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(width, height));
                window.Arrange(new Rect(0, 0, width, height));
                Dispatcher.UIThread.RunJobs();

                Assert.Equal(LaunchFlowPhase.Failed, overlay.Phase);
                Assert.True(overlay.IsVisible);
                Assert.True(overlay.FailureVisible);
                Assert.NotNull(overlay.BodyScroll);

                double clientHeight = window.ClientSize.Height;
                double clientWidth = window.ClientSize.Width;
                Assert.True(clientHeight > 0 && clientWidth > 0);
                // 卡片高度受限，且明显小于整窗高度（为开始栏及边距留出空间）。
                Assert.True(overlay.CardMaxHeight < clientHeight, "MaxHeight 应小于窗口高度，避免失败态撑出窗口");
                Assert.True(overlay.CardMaxHeight >= 240, "窗口再矮也要保留可用的浮层高度");
                Assert.True(overlay.Bounds.Height <= overlay.CardMaxHeight + 1,
                    "浮层实际高度 " + overlay.Bounds.Height + " 不应超过上限 " + overlay.CardMaxHeight);

                // 浮层整体位于窗口内，底部高于开始栏（开始栏 58 + 页面底边距 12 = 70）。
                Point origin = overlay.TranslatePoint(new Point(0, 0), window) ?? default;
                Assert.True(origin.Y >= -0.5, "浮层顶部溢出窗口：" + origin.Y);
                Assert.True(origin.X >= -0.5, "浮层左侧溢出窗口：" + origin.X);
                double bottom = origin.Y + overlay.Bounds.Height;
                Assert.True(bottom <= clientHeight - 70 + 1,
                    "浮层底部 " + bottom + " 侵入了底部开始栏（窗口高 " + clientHeight + "）");
                Assert.True(origin.X + overlay.Bounds.Width <= clientWidth + 1, "浮层宽度溢出窗口");

                // 操作按钮固定可见且完整落在卡片内部。
                foreach (Button button in new[] { overlay.LogsButton, overlay.RetryButton, overlay.CloseButton })
                {
                    Assert.True(button.IsVisible);
                    Assert.True(button.Bounds.Height >= 28, "操作按钮高度不足：" + button.Bounds.Height);
                    Assert.True(button.Bounds.Width > 0);
                    Point? bottomPoint = button.TranslatePoint(new Point(button.Bounds.Width - 1, button.Bounds.Height - 1), overlay);
                    Assert.NotNull(bottomPoint);
                    Assert.True(bottomPoint!.Value.Y <= overlay.Bounds.Height + 1,
                        "按钮 " + button.Content + " 被卡片底部裁切：按钮底 " + bottomPoint.Value.Y + "，卡片高 " + overlay.Bounds.Height);
                    Assert.True(bottomPoint.Value.X <= overlay.Bounds.Width + 1,
                        "按钮 " + button.Content + " 被卡片右侧裁切");
                }

                // 失败原因文本必须可读：允许内部滚动，但不应把滚动区压到 0 高度。
                Assert.True(overlay.BodyScroll.Bounds.Height >= 80,
                    "失败原因滚动区高度过小：" + overlay.BodyScroll.Bounds.Height);
                Assert.Contains("example.invalid", overlay.FailureReasonText);

                overlay.CloseButton.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(LaunchFlowPhase.Hidden, overlay.Phase);
            }
            finally
            {
                window?.Close();
                SettleLaunchState();
                UiAnimations.Suspended = suspended;
                UiAnimations.WindowActive = windowActive;
                UiAnimations.Enabled = animations;
                LocalSettings.Current.CloseAction = closeAction;
                LocalSettings.SuppressPersistence = suppress;
                L.SetLanguage(language);
            }
        });
    }

    private static void SettleLaunchState()
    {
        if (LaunchController.Shared.State != LaunchUiState.Idle) LaunchController.Shared.Cancel();
        if (LaunchProgress.Shared.IsRunning) LaunchProgress.Shared.Cancel();
        Dispatcher.UIThread.RunJobs();

        LaunchCompletedEventArgs? last = LaunchProgress.Shared.LastCompleted;
        if (last is not null && !last.Cancelled)
        {
            if (LaunchProgress.Shared.BeginSimulatedRun("__cleanup__")) LaunchProgress.Shared.Cancel();
            Dispatcher.UIThread.RunJobs();
        }

        if (LaunchController.Shared.State != LaunchUiState.Idle) LaunchController.Shared.Cancel();
        Dispatcher.UIThread.RunJobs();
    }
}
