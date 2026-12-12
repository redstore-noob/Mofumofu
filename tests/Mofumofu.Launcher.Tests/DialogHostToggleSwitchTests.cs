using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 弹窗宿主回归：卡片里带 ToggleSwitch 时，打开弹窗不能把应用带崩。
///
/// Avalonia 12.2 的 ToggleSwitch.OnApplyTemplate 用 NameScope.Get 强取模板部件
/// PART_MovingKnobs，取不到直接抛 KeyNotFoundException。而控件在挂进可视树之前
/// 是拿不到 Application 主题的，ToggleSwitch 会被套上一个没有该部件的兜底模板，
/// 于是一 Measure 就炸。宿主以前正是"先 Measure 未入树的卡片、最后才入树"，
/// 点开 Rewind 弹窗就整应用崩溃。
/// </summary>
public class DialogHostToggleSwitchTests
{
    [Fact]
    public void OpeningDialogWithToggleSwitchDoesNotCrash()
    {
        HeadlessUi.Run(() =>
        {
            var host = new MofuDialogHost();
            var anchor = new Button { Content = "打开" };
            var root = new StackPanel { Children = { anchor, host } };
            var window = new Window { Width = 1200, Height = 800, Content = root };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            // 弹窗内容里放一个 ToggleSwitch：它正是会触发 PART_MovingKnobs 的控件
            var content = new StackPanel
            {
                Children =
                {
                    new TextBlock { Text = "定时创建快照" },
                    new ToggleSwitch { IsChecked = true },
                },
            };

            host.Manager.CreateDialog()
                .WithContent(content)
                .From(anchor)
                .ByClickingBackground()
                .TryShow();

            Dispatcher.UIThread.RunJobs();

            // 卡片确实入树了，并且 ToggleSwitch 拿到了 Neko 主题的模板（部件齐全）
            ToggleSwitch toggle = host.GetVisualDescendants().OfType<ToggleSwitch>().Single();
            Assert.NotNull(toggle.Template);
            Assert.NotNull(toggle.GetVisualDescendants()
                .OfType<Panel>()
                .FirstOrDefault(panel => panel.Name == "PART_MovingKnobs"));

            window.Close();
        });
    }

    [Fact]
    public void MeasuringToggleSwitchDetachedStillThrows()
    {
        // 把"脱离可视树测量会炸"这个前提钉住：上面的修复依赖它。
        // 若哪天 Avalonia 改了兜底模板，这条会失败，提醒我们重新评估宿主的测量时机。
        HeadlessUi.Run(() =>
        {
            var toggle = new ToggleSwitch { IsChecked = true };
            var stack = new StackPanel { Children = { toggle } };

            Assert.Throws<System.Collections.Generic.KeyNotFoundException>(
                () => stack.Measure(new Size(400, 200)));
        });
    }
}
