using System.Diagnostics;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 弹窗宿主生命周期回归：浮层里的「添加账号」会先关浮层、再立刻弹居中创建弹窗。
/// 旧浮层的 160ms 收尾计时器以前会在新弹窗打开后触发，把刚出现的创建弹窗一起清掉（闪退）。
/// </summary>
[Trait("Category", "UI")]
public class DialogHostLifecycleTests
{
    [Trait("Gate", "Smoke")]
    [Fact]
    public void DialogOpenedRightAfterPopoverCloseSurvivesOldDismissTimer()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            bool previousAnimations = UiAnimations.Enabled;
            bool previousSuspended = UiAnimations.Suspended;
            var host = new MofuDialogHost();
            var anchor = new Button { Content = "账号" };
            var root = new Panel { Children = { anchor, host } };
            var window = new Window { Width = 1000, Height = 700, Content = root };
            try
            {
                UiAnimations.Suspended = false;
                UiAnimations.Enabled = true;

                window.Show();
                Dispatcher.UIThread.RunJobs();

                // 打开账号浮层，再像点击「添加账号」那样先关浮层、立刻打开创建弹窗。
                var popover = new Border { Width = 200, Height = 120 };
                Assert.True(MofuPopover.Show(anchor, popover, true));
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.IsOpen);

                MofuPopover.Close(popover);
                var body = new TextBlock { Text = "add-account-body" };
                host.Manager.CreateDialog()
                    .WithTitle("添加账号")
                    .WithContent(body)
                    .From(anchor)
                    .Dismiss()
                    .ByClickingBackground()
                    .TryShow();
                Dispatcher.UIThread.RunJobs();
                Assert.True(host.IsOpen);

                // 等过旧浮层 160ms 的收尾点：新弹窗必须还在。
                var watch = Stopwatch.StartNew();
                while (watch.ElapsedMilliseconds < 350)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(10);
                }

                Assert.True(host.IsVisible);
                Assert.True(host.IsOpen);
                Assert.Contains(body, host.GetVisualDescendants().OfType<TextBlock>());
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Suspended = previousSuspended;
                UiAnimations.Enabled = previousAnimations;
            }
        });
    }
}
