using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Services;

namespace Mofumofu.Launcher.Views;

/// <summary>
/// 调试页里的 Rewind UI 演示。
///
/// 单独放在 partial 文件里：调试页本身已经很长，这一块只服务于
/// "在动手改弹窗之前先看看效果"，跟正式逻辑无关。
///
/// 演示数据全是假的：不读磁盘、不建快照、不起定时器，
/// 回滚 / 删除 / 新建也都只在内存里改。
/// </summary>
public partial class DebugView
{
    /// <summary>造一批覆盖各种情况的假快照：跨天、不同原因、不同颜色、有备注。</summary>
    private static List<RewindDialogContent.SnapshotEntry> BuildRewindDemoEntries()
    {
        DateTime now = DateTime.Now;
        DateTime yesterday = now.AddDays(-1);

        return
        [
            new RewindDialogContent.SnapshotEntry(
                "demo-1", now.AddHours(-5).AddMinutes(-12),
                "换了下建筑", "手动", "primary", "1.8 MB", "primary", false, false),
            new RewindDialogContent.SnapshotEntry(
                "demo-2", now.AddHours(-4).AddMinutes(-30),
                "装了个新模组", "定时", "success", "12.4 MB", "success", false, false),
            new RewindDialogContent.SnapshotEntry(
                "demo-3", now.AddHours(-3),
                string.Empty, "启动前", "info", "12.9 MB", string.Empty, false, false),
            new RewindDialogContent.SnapshotEntry(
                "demo-4", yesterday.AddHours(-2),
                "整理背包", "手动", "warning", "13.1 MB", "warning", false, false),
            new RewindDialogContent.SnapshotEntry(
                "demo-5", yesterday.AddMinutes(-40),
                string.Empty, "回滚前自动", "danger", "13.3 MB", "danger", true, false),
        ];
    }

    /// <summary>打开带演示数据的完整弹窗（含遮罩、卡片、入场动画）。</summary>
    private void OnOpenRewindDemoClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Control content = RewindDialogContent.Build(
            "樱之庭",
            demoEntries: BuildRewindDemoEntries());
        Shell.Dialog(content, "Rewind", sender as Control);
    }

    /// <summary>打开空态弹窗：一条快照都没有时长什么样。</summary>
    private void OnOpenRewindEmptyDemoClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        Control content = RewindDialogContent.Build(
            "樱之庭",
            demoEntries: []);
        Shell.Dialog(content, "Rewind", sender as Control);
    }
}
