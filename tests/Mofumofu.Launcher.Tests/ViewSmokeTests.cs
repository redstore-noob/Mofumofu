using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Tools;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 页面级冒烟：工具页（标准 NekoSideView + 模组版本修改工具的免责标注）、联机页（开房 / 进房 NekoTabControl）、
/// 实例页（存档数量 / 上次游玩 / 游玩时间 + 全 SVG 示例图标）都在无头平台上真正构造、切换并布局一遍。
/// </summary>
public class ViewSmokeTests
{
    internal static void Prepare()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(root);
        YamlRead.DataRoot = root;

        // 断言依赖中文文案：固定语言，避免跟着本机设置走
        Localization.Localization.Initialize();
        Localization.Localization.SetLanguage("zh-CN");
    }

    internal static Window Host(Control content)
    {
        var window = new Window { Width = 1400, Height = 900, Content = content };
        window.Show();
        Relayout(window);
        return window;
    }

    internal static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static string AllText(Visual root) => UiText.Of(root);

    [Fact]
    public void CreatorViewUsesNekoSideViewAndBuildsEveryToolPage()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new CreatorView();
            Window window = Host(view);

            NekoSideView? side = view.GetVisualDescendants().OfType<NekoSideView>().FirstOrDefault();
            Assert.NotNull(side);
            Assert.Equal(CreatorToolCatalog.Tools.Count, side!.Items.Count);

            bool sawDisclaimer = false;
            for (int index = 0; index < side.Items.Count; index++)
            {
                side.SelectedIndex = index;
                Relayout(window);

                if (AllText(view).Contains(ModVersionPatcher.Disclaimer, StringComparison.Ordinal))
                {
                    sawDisclaimer = true;
                }
            }

            Assert.True(sawDisclaimer, "模组版本修改工具页必须原样展示免责标注：" + ModVersionPatcher.Disclaimer);

            window.Close();
        });
    }

    [Fact]
    public void CreatorViewPrewarmsBuiltinToolPagesSoEntryIsInstant()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new CreatorView();
            Window window = Host(view);

            NekoSideView side = view.GetVisualDescendants().OfType<NekoSideView>().First();
            // 让空闲预热（Background 优先级）把剩下的内置工具页建完。
            Dispatcher.UIThread.RunJobs();

            // 每个内置工具的导航项上都挂着已建好的页面外壳：之后进入任何一个界面都不需要现建整棵页面树。
            foreach (var item in side.Items.OfType<NekoSideViewItem>())
            {
                string id = (string)item.Tag!;
                if (CreatorToolCatalog.FindFactory(id) is not null) continue;
                Assert.NotNull(item.Content);
            }

            // 预热之后再切页：内容直接由 NekoSideView 推入，不会有新页面被现建。
            int built = side.Items.OfType<NekoSideViewItem>().Count(i => i.Content is not null);
            side.SelectedIndex = side.Items.Count - 1;
            Relayout(window);
            Assert.Equal(built, side.Items.OfType<NekoSideViewItem>().Count(i => i.Content is not null));

            window.Close();
        });
    }

    [Fact]
    public void OnlineViewSwitchesHostAndJoinTabs()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new OnlineView();
            Window window = Host(view);

            NekoTabControl? tabs = view.GetVisualDescendants().OfType<NekoTabControl>().FirstOrDefault();
            Assert.NotNull(tabs);
            Assert.Equal(2, tabs!.Items.Count);

            string headers = string.Join("|", tabs.Items.OfType<TabItem>().Select(t => t.Header?.ToString() ?? string.Empty));
            Assert.Contains("开房", headers);
            Assert.Contains("进房", headers);

            tabs.SelectedIndex = 1;
            Relayout(window);
            tabs.SelectedIndex = 0;
            Relayout(window);

            window.Close();
        });
    }

    /// <summary>
    /// 首次向导是独立窗口，之前没有任何测试覆盖；这里只验证它能构造、能布局、能关闭，
    /// 覆盖本轮在 OobeWindow 里改动的计时器登记与设置读写路径。
    /// </summary>
    [Fact]
    public void FirstRunWizardBuildsLaysOutAndCloses()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var wizard = new OobeWindow { Width = 1100, Height = 760 };
            wizard.Show();
            Dispatcher.UIThread.RunJobs();
            wizard.Measure(new Size(1100, 760));
            wizard.Arrange(new Rect(0, 0, 1100, 760));
            Dispatcher.UIThread.RunJobs();

            Assert.NotEmpty(wizard.GetVisualDescendants().OfType<Control>());
            wizard.Close();
            Dispatcher.UIThread.RunJobs();
        });
    }

    [Fact]
    public void InstancesViewShowsWorldCountLastPlayedAndPlaytime()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new InstancesView();
            Window window = Host(view);

            string text = AllText(view);
            Assert.Contains("存档数量", text);            Assert.Contains("上次游玩", text);
            Assert.Contains("游玩时间", text);

            window.Close();
        });
    }

    [Fact]
    public void InstanceIconsAreAllVectorSvg()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            string[] names =
            {
                "vanilla", "snapshot_version", "old_version", "neoforge",
                "liteloader", "forge", "fabric", "command_block",
            };

            foreach (string name in names)
            {
                Assert.NotNull(InstanceIcons.Load(InstanceIcons.AssetPath(name)));
            }

            Assert.EndsWith("fabric.svg", InstanceIcons.ForLoader("Fabric", "1.20.1", "release"));
            Assert.EndsWith("forge.svg", InstanceIcons.ForLoader("Forge", "1.20.1", "release"));
            Assert.EndsWith("neoforge.svg", InstanceIcons.ForLoader("NeoForge", "1.21.1", "release"));
            Assert.EndsWith("snapshot_version.svg", InstanceIcons.ForLoader("Vanilla", "24w14a", "snapshot"));
            Assert.EndsWith("vanilla.svg", InstanceIcons.ForLoader("Vanilla", "1.20.1", "release"));

            // 不存在的资源返回 null 而不是抛异常
            Assert.Null(InstanceIcons.Load(InstanceIcons.AssetPath("does-not-exist")));
        });
    }

    [Fact]
    public void MusicViewBuildsAndLaysOut()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new MusicView();
            Window window = Host(view);

            Assert.True(view.GetVisualDescendants().OfType<Button>().Any(), "音乐页应包含播放控制按钮");
            Assert.True(view.GetVisualDescendants().OfType<Slider>().Any(), "音乐页应包含进度或音量滑条");

            window.Close();
        });
    }
}
