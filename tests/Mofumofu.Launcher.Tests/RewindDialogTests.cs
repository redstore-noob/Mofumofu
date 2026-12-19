using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// Rewind 弹窗回归：这个弹窗里有 ToggleSwitch（定时创建快照 / 救砖模式），
/// 以前一点开就会因为宿主"先测量未入树的卡片"而抛 KeyNotFoundException 带崩整个应用。
/// 这里直接走真实入口：构建 Rewind 弹窗内容 → 用弹窗宿主打开 → 确认不崩且开关都在。
/// </summary>
[Trait("Category", "UI")]
public class RewindDialogTests
{
    [Fact]
    public void OpeningRewindDialogDoesNotCrash()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            var host = new MofuDialogHost();
            var anchor = new Button { Content = "回档" };
            var root = new StackPanel { Children = { anchor, host } };
            var window = new Window { Width = 1400, Height = 900, Content = root };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Control content = RewindDialogContent.Build("测试实例");

            host.Manager.CreateDialog()
                .WithContent(content)
                .From(anchor)
                .ByClickingBackground()
                .TryShow();

            Dispatcher.UIThread.RunJobs();

            // 弹窗里的两个开关都要在，并且都拿到了完整的主题模板
            ToggleSwitch[] switches = host.GetVisualDescendants().OfType<ToggleSwitch>().ToArray();
            Assert.True(switches.Length >= 2, $"Rewind 弹窗应至少有两个开关，实际 {switches.Length} 个");

            foreach (ToggleSwitch toggle in switches)
            {
                Assert.NotNull(toggle.Template);
                Assert.NotNull(toggle.GetVisualDescendants()
                    .OfType<Panel>()
                    .FirstOrDefault(panel => panel.Name == "PART_MovingKnobs"));
            }

            window.Close();
        });
    }
}
