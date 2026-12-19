using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>实例页左栏底部的排版回归：扫描状态独占一行，不再被「导入实例」按钮截断。</summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstancesSidebarFooterTests
{
    [Fact]
    public void ScanStatusGetsItsOwnRowAboveDiskUsageAndImport()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();

            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);

                Rect status = BoundsIn(view.FindControl<TextBlock>("ScanStatusText")!, window);
                Rect disk = BoundsIn(view.FindControl<TextBlock>("DiskUsageText")!, window);
                Rect import = BoundsIn(view.FindControl<Button>("ImportButton")!, window);

                // 扫描状态在上一行：整行宽度都给它，不再和按钮分一行
                Assert.True(status.Bottom <= disk.Top + 0.5, "扫描状态应独占一行，排在磁盘占用上方");
                Assert.True(status.Width > disk.Width, "扫描状态应吃满左栏内宽");
                // 磁盘占用和导入实例并排在下一行
                Assert.True(import.Top >= status.Bottom - 0.5, "导入实例应在扫描状态下方");
                Assert.True(Math.Abs(import.Top - disk.Top) <= disk.Height, "导入实例应和磁盘占用同一行");
                Assert.True(import.Left >= disk.Right, "导入实例不应压住磁盘占用");
                // 窄窗口或长文案时换行而不是截断
                Assert.Equal(TextWrapping.Wrap, view.FindControl<TextBlock>("ScanStatusText")!.TextWrapping);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
