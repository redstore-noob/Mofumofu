using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>实例页左栏底部的排版回归：不再显示扫描状态，磁盘占用与「导入实例」并排在同一行。</summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstancesSidebarFooterTests
{
    [Fact]
    public void FooterShowsDiskUsageAndImportWithoutScanStatus()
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

                Assert.Null(view.FindControl<TextBlock>("ScanStatusText"));

                Rect disk = BoundsIn(view.FindControl<TextBlock>("DiskUsageText")!, window);
                Rect import = BoundsIn(view.FindControl<Button>("ImportButton")!, window);

                // 扫描状态行移除后，底部只剩磁盘占用和导入实例，两者并排在同一行
                Assert.True(disk.Width > 0 && disk.Height > 0, "磁盘占用应实际完成布局");
                Assert.True(import.Width > 0 && import.Height > 0, "导入实例应实际完成布局");
                Assert.True(Math.Abs(import.Top - disk.Top) <= disk.Height, "导入实例应和磁盘占用同一行");
                Assert.True(import.Left >= disk.Right, "导入实例不应压住磁盘占用");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
