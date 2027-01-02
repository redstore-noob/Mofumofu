using System;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 开始栏下载进度弹窗回归：
/// 1. 每个任务必须有明了的进度条（而不是只有一行文字）。
/// 2. 弹窗打开期间进度要实时刷新；关闭后不再接收回调。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class DownloadTasksPanelTests
{
    /// <summary>下载任务是进程级全局状态：每个用例都从空列表开始，
    /// 否则别的用例（更新中心下载会往里塞任务）留下的已完成任务会让这里数到多出来的进度条。</summary>
    public DownloadTasksPanelTests() => DownloadTaskService.ResetForTests();

    private static void Pump()
    {
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void Panel_shows_progress_bar_and_updates_in_real_time()
    {
        HeadlessUi.Run(() =>
        {
            string previousDataRoot = YamlRead.DataRoot;
            string root = System.IO.Path.Combine(
                AppContext.BaseDirectory, "test-data", "dlpanel-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;

            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");

            // 关掉进度条过渡动画：断言要拿到即时值，而不是动画中间帧
            bool previousAnimations = UiAnimations.Enabled;
            UiAnimations.Enabled = false;

            DownloadTaskHandle? task = null;
            Window? window = null;
            try
            {
                task = DownloadTaskService.Start("测试下载", "准备中", canPause: true);
                task.Report(30, "正在下载", "1.0 MB/s", "3 / 10 MB");
                Pump();

                var panel = new DownloadTasksPanel();
                window = new Window { Width = 620, Height = 560, Content = panel };
                window.Show();
                window.Measure(new Size(620, 560));
                window.Arrange(new Rect(0, 0, 620, 560));
                Pump();

                ProgressBar bar = panel.GetVisualDescendants().OfType<ProgressBar>().Single();
                Assert.Equal(30, bar.Value);
                Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == "30%");

                // 实时刷新：上报新进度后进度条与百分比必须跟着走
                // （等过通知合并窗口，确保 Changed 立即投递）
                Thread.Sleep(150);
                task.Report(65, "正在下载", "2.0 MB/s", "6.5 / 10 MB");
                Pump();
                Assert.Equal(65, bar.Value);
                Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == "65%");

                // 打开期间新增任务：面板要跟着多出一条
                DownloadTaskHandle second = DownloadTaskService.Start("第二个任务", "准备中");
                Pump();
                Assert.Equal(2, panel.GetVisualDescendants().OfType<ProgressBar>().Count());
                DownloadTaskService.TryCancel(second.Id);
                DownloadTaskService.RemoveFinished();
                Pump();
                Assert.Single(panel.GetVisualDescendants().OfType<ProgressBar>());

                // 完成：进度条满格，状态徽章变成「已完成」
                task.Complete("下载完成");
                Pump();
                Assert.Equal(100, bar.Value);
                Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == L.T("Shell.Download.State.Done", "已完成"));
            }
            finally
            {
                window?.Close();
                if (task is not null) DownloadTaskService.TryCancel(task.Id);
                DownloadTaskService.RemoveFinished();
                Pump();
                UiAnimations.Enabled = previousAnimations;
                YamlRead.DataRoot = previousDataRoot;
                try { System.IO.Directory.Delete(root, true); } catch { }
            }
        });
    }

    [Fact]
    public void Panel_stops_updating_after_dialog_closed()
    {
        HeadlessUi.Run(() =>
        {
            string previousDataRoot = YamlRead.DataRoot;
            string root = System.IO.Path.Combine(
                AppContext.BaseDirectory, "test-data", "dlpanel-" + Guid.NewGuid().ToString("N"));
            System.IO.Directory.CreateDirectory(root);
            YamlRead.DataRoot = root;

            DownloadTaskHandle? task = null;
            Window? window = null;
            try
            {
                task = DownloadTaskService.Start("测试下载", "准备中");
                task.Report(20);
                Pump();

                var panel = new DownloadTasksPanel();
                window = new Window { Width = 620, Height = 560, Content = panel };
                window.Show();
                Pump();

                ProgressBar bar = panel.GetVisualDescendants().OfType<ProgressBar>().Single();
                Assert.Equal(20, bar.Value);

                // 关闭弹窗（脱离可视树）后必须退订：后续进度不再改动面板
                window.Close();
                Pump();

                Thread.Sleep(150);
                task.Report(80);
                Pump();
                Assert.Equal(20, bar.Value);
            }
            finally
            {
                window?.Close();
                if (task is not null) DownloadTaskService.TryCancel(task.Id);
                DownloadTaskService.RemoveFinished();
                Pump();
                YamlRead.DataRoot = previousDataRoot;
                try { System.IO.Directory.Delete(root, true); } catch { }
            }
        });
    }

    [Fact]
    public void Empty_panel_shows_hint_instead_of_blank()
    {
        HeadlessUi.Run(() =>
        {
            DownloadTaskService.RemoveFinished();
            Pump();

            var panel = new DownloadTasksPanel();
            var window = new Window { Width = 620, Height = 560, Content = panel };
            window.Show();
            Pump();
            try
            {
                Assert.Empty(panel.GetVisualDescendants().OfType<ProgressBar>());
                Assert.Contains(panel.GetVisualDescendants().OfType<TextBlock>(),
                    t => t.Text == L.T("Shell.Download.NoTasks", "当前没有下载任务。") && t.IsVisible);
            }
            finally
            {
                window.Close();
                Pump();
            }
        });
    }
}