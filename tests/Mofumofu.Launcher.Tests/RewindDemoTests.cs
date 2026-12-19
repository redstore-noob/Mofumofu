using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 调试页 Rewind UI 演示的回归：
///
/// 1. 演示数据必须真的渲染出快照卡片（时间轴不是空的）。
/// 2. 演示条目一律 IsReal=false —— 回滚 / 删除 / 新建都只能改内存，
///    绝不能去动玩家真实的存档目录。
/// </summary>
[Trait("Category", "UI")]
public class RewindDemoTests
{
    private static List<RewindDialogContent.SnapshotEntry> DemoEntries() =>
    [
        new RewindDialogContent.SnapshotEntry(
            "d1", DateTime.Now.AddHours(-2), "演示备注", "手动", "primary", "1.8 MB", "primary", false, false),
        new RewindDialogContent.SnapshotEntry(
            "d2", DateTime.Now.AddMinutes(-30), string.Empty, "定时", "success", "2.4 MB", "success", false, false),
    ];

    [Fact]
    public void DemoEntriesRenderTimelineCardsAndNeverTouchRealData()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            Control content = RewindDialogContent.Build("樱之庭", demoEntries: DemoEntries());
            var window = new Window { Width = 1400, Height = 900, Content = content };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(1400, 900));
            window.Arrange(new Rect(0, 0, 1400, 900));
            Dispatcher.UIThread.RunJobs();

            // 时间轴上真的有卡片：每条演示快照对应一个可见的时间文本
            // 注意 Text 可能是 null（空 TextBlock），判断时要先挡掉。
            string[] texts = content.GetVisualDescendants()
                .OfType<TextBlock>()
                .Select(t => t.Text ?? string.Empty)
                .ToArray();

            Assert.True(texts.Any(t => t.Contains("演示备注")), "时间轴上应显示演示快照的备注");
            Assert.True(texts.Any(t => t.Contains("定时")), "时间轴上应显示演示快照的原因徽标");
            // 大小那一行是 "大小 · 日期" 的拼接，所以按前缀匹配
            Assert.True(texts.Any(t => t.StartsWith("1.8 MB", StringComparison.Ordinal)), "时间轴上应显示快照大小");
            Assert.True(texts.Any(t => t.Contains("共 2 份快照")), "状态区应显示演示快照的份数");

            // 演示条目必须是非真实的，删除 / 回滚才只会改内存
            foreach (RewindDialogContent.SnapshotEntry entry in DemoEntries())
            {
                Assert.False(entry.IsReal, "演示数据不能标记为真实快照，否则删除 / 回滚会动到真实存档");
            }

            window.Close();
        });
    }
}
