using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例列表行的排版回归：行高收紧（主题默认内边距下同样的行有 64 高），
/// 右下角用相对时间，完整时间放进 ToolTip。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstanceListRowTests
{
    [Fact]
    public void LastPlayedUsesRelativeTimeAndKeepsTheExactTimeForTooltip()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            var now = new DateTime(2026, 12, 19, 2, 40, 0);

            Assert.Equal("今天 09:52", InstancesView.FormatLastPlayed(new DateTime(2026, 12, 19, 9, 52, 0), now, out string exact));
            Assert.Equal("2026-12-19 09:52", exact);
            Assert.Equal("昨天 23:10", InstancesView.FormatLastPlayed(new DateTime(2026, 12, 18, 23, 10, 0), now, out _));
            Assert.Equal("3 天前", InstancesView.FormatLastPlayed(new DateTime(2026, 12, 16, 8, 0, 0), now, out _));
            Assert.Equal("12-06", InstancesView.FormatLastPlayed(new DateTime(2026, 12, 6, 10, 54, 0), now, out _));
            Assert.Equal("2025-12-06", InstancesView.FormatLastPlayed(new DateTime(2025, 12, 6, 10, 54, 0), now, out _));
            // 时钟被拨到未来：不出现「-3 天前」，只显示日期
            Assert.Equal("2026-12-20", InstancesView.FormatLastPlayed(new DateTime(2026, 12, 20, 1, 0, 0), now, out _));
        });
    }

    [Fact]
    public void InstanceRowsStayCompactAndCarryTheExactTimeOnTheDate()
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

                ListBox list = view.FindControl<ListBox>("InstanceList")!;
                ListBoxItem row = list.GetVisualDescendants().OfType<ListBoxItem>().First();
                // 图标 36 + 模板上下外边距 4 + 行内边距 6 + 两层内容宿主各 1 的描边
                Assert.True(row.Bounds.Height <= 52, $"实例行应收紧到 52 以内，实际 {row.Bounds.Height}");

                // 图标贴着两行文字的垂直中线：没有被撑到行顶或行底
                Rect icon = BoundsIn(row.GetVisualDescendants().OfType<Border>().First(), window);
                Assert.True(Math.Abs(icon.Center.Y - BoundsIn(row, window).Center.Y) <= 1.5,
                    $"图标应垂直居中，图标中心 {icon.Center.Y}");

                // 名称独占首行，日期与加载器对齐，完整时间挂在日期的 ToolTip 上。
                TextBlock date = row.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.Text?.StartsWith("今天", StringComparison.Ordinal) == true);
                TextBlock name = row.GetVisualDescendants().OfType<TextBlock>()
                    .Single(block => block.IsEffectivelyVisible && block.Text == "one");
                Rect nameRect = BoundsIn(name, window);
                Rect dateRect = BoundsIn(date, window);
                Assert.True(nameRect.Bottom <= dateRect.Top);
                Assert.True(nameRect.Right >= dateRect.Right - 1);
                Assert.StartsWith("今天", date.Text);
                Assert.Matches(@"^\d{4}-\d{2}-\d{2} \d{2}:\d{2}$", Assert.IsType<string>(ToolTip.GetTip(date)));
                Assert.True(date.Bounds.Width < 70, $"相对时间应比完整日期时间窄，实际 {date.Bounds.Width}");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void BaseVersionInheritedByLoaderIsNotShownAsASecondInstance()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "loader-base-" + Guid.NewGuid().ToString("N"));
            string baseDirectory = Path.Combine(root, "versions", "1.20.1");
            string loaderDirectory = Path.Combine(root, "versions", "fabric-1.20.1");
            Directory.CreateDirectory(baseDirectory);
            Directory.CreateDirectory(loaderDirectory);
            File.WriteAllText(
                Path.Combine(baseDirectory, "1.20.1.json"),
                "{\"id\":\"1.20.1\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
            File.WriteAllText(
                Path.Combine(loaderDirectory, "fabric-1.20.1.json"),
                "{\"id\":\"fabric-1.20.1\",\"type\":\"release\",\"inheritsFrom\":\"1.20.1\"," +
                "\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
                "\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.0\"}]}");
            YamlRead.SetPrimaryGameDirectory(root);
            InstanceCatalog.ClearCaches();

            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);

                ListBox list = view.FindControl<ListBox>("InstanceList")!;
                InstanceInfo instance = Assert.Single(list.Items.Cast<InstanceInfo>());
                Assert.Equal("fabric-1.20.1", instance.Id);
                Assert.Equal("Fabric", instance.Loader);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                InstanceCatalog.ClearCaches();
                try
                {
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
                catch (IOException)
                {
                }
                catch (UnauthorizedAccessException)
                {
                }
            }
        });
    }
}
