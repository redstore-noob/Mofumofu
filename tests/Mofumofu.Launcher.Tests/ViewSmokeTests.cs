using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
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
/// 页面级冒烟：创作中心工具列表与独立工具页（含模组版本修改工具的免责标注）、联机页（开房 / 进房 NekoTabControl）、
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
    public void CreatorViewShowsToolListAndOpensEveryToolAsItsOwnPage()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new CreatorView();
            Window window = Host(view);

            var listView = view.FindControl<Grid>("ListView")!;
            var toolView = view.FindControl<Grid>("ToolView")!;
            var toolGrid = view.FindControl<ToolCatalogGrid>("ToolGrid")!;
            var toolBody = view.FindControl<ContentControl>("ToolBody")!;
            var toolTitle = view.FindControl<TextBlock>("ToolTitle")!;
            var back = view.FindControl<Button>("ToolBackButton")!;

            // 默认停在工具列表页；每个工具一张可点击的卡片，不再用侧栏宿主
            Assert.True(listView.IsVisible);
            Assert.False(toolView.IsVisible);
            Assert.Equal(CreatorToolCatalog.Tools.Count, toolGrid.Children.Count);
            Assert.DoesNotContain(view.GetVisualDescendants(), visual => visual is NekoSideView);

            for (int index = 0; index < toolGrid.Children.Count; index++)
            {
                var card = Assert.IsType<NekoCard>(toolGrid.Children[index]);
                Assert.Contains("tool-card", card.Classes);
                Assert.Equal(CreatorToolCatalog.Tools[index].Id, card.Tag);
            }

            bool sawDisclaimer = false;
            var pages = new HashSet<Control>();
            foreach (var tool in CreatorToolCatalog.Tools)
            {
                view.OpenToolById(tool.Id);
                Relayout(window);

                // 每个工具打开的是独立页面：列表隐藏、工具页显示、返回按钮可见
                Assert.False(listView.IsVisible);
                Assert.True(toolView.IsVisible);
                Assert.True(back.IsVisible, "工具页返回按钮必须始终可见");
                Assert.NotNull(toolBody.Content);
                var page = Assert.IsAssignableFrom<Control>(toolBody.Content);
                Assert.True(pages.Add(page), $"工具 {tool.Id} 应该有自己的页面对象");
                Assert.Equal(
                    Localization.Localization.T($"Creator.Tool.{tool.Id}.Title", tool.Title),
                    toolTitle.Text);

                if (AllText(view).Contains(ModVersionPatcher.Disclaimer, StringComparison.Ordinal))
                {
                    sawDisclaimer = true;
                }
            }

            Assert.True(sawDisclaimer, "模组版本修改工具页必须原样展示免责标注：" + ModVersionPatcher.Disclaimer);

            // 工具页返回按钮直接请求回到主页，不再绕回工具列表
            string? requestedPage = null;
            void OnPageRequested(string page) => requestedPage = page;
            Shell.PageRequested += OnPageRequested;
            try
            {
                back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Relayout(window);
            }
            finally
            {
                Shell.PageRequested -= OnPageRequested;
            }
            Assert.Equal("home", requestedPage);

            // 重新进入工具列表后再验证整卡可点
            view.ShowToolList();
            Relayout(window);
            Assert.True(listView.IsVisible);
            Assert.False(toolView.IsVisible);
            Assert.Null(toolBody.Content);

            // 点卡片上的「打开」按钮与点整张卡片一样进入对应工具页
            var firstTool = CreatorToolCatalog.Tools[0];
            var firstCard = Assert.IsType<NekoCard>(toolGrid.Children[0]);
            Button open = firstCard.GetVisualDescendants().OfType<Button>().First();
            open.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Relayout(window);
            Assert.False(listView.IsVisible);
            Assert.True(toolView.IsVisible);
            Assert.Equal(
                Localization.Localization.T($"Creator.Tool.{firstTool.Id}.Title", firstTool.Title),
                toolTitle.Text);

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

            // 让空闲预热（Background 优先级）把剩下的内置工具页建完。
            Dispatcher.UIThread.RunJobs();

            var pages = (Dictionary<string, Control>)typeof(CreatorView)
                .GetField("_toolPages", System.Reflection.BindingFlags.NonPublic | System.Reflection.BindingFlags.Instance)!
                .GetValue(view)!;

            // 每个内置工具页都应已建好缓存：之后打开任何一个界面都不需要现建整棵页面树。
            foreach (var tool in CreatorToolCatalog.Tools)
            {
                if (CreatorToolCatalog.FindFactory(tool.Id) is not null) continue;
                Assert.True(pages.ContainsKey(tool.Id), $"内置工具 {tool.Id} 应在空闲时预热完成");
            }

            int built = pages.Count;
            view.OpenToolById(CreatorToolCatalog.Tools[^1].Id);
            Relayout(window);
            Assert.Equal(built, pages.Count);

            window.Close();
        });
    }

    [Fact]
    public void CreatorViewRebuildsListForPluginToolsAndOpensFactoryPageOnDemand()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            var view = new CreatorView();
            Window window = Host(view);

            int factoryCalls = 0;
            var pluginPage = new Border();
            var pluginTool = new Mofumofu.Launcher.Models.CreatorTool(
                "test-plugin-" + Guid.NewGuid().ToString("N"),
                "Plugin tool",
                "Plugin tool description",
                "IconFluentPuzzle",
                "#3FC6C1");
            IDisposable registration = CreatorToolCatalog.Register(pluginTool, () =>
            {
                factoryCalls++;
                return pluginPage;
            });

            try
            {
                Dispatcher.UIThread.RunJobs();
                Dispatcher.UIThread.RunJobs();

                var toolGrid = view.FindControl<ToolCatalogGrid>("ToolGrid")!;
                Assert.Equal(CreatorToolCatalog.Tools.Count, toolGrid.Children.Count);
                Assert.Contains(toolGrid.Children.OfType<NekoCard>(), card => Equals(card.Tag, pluginTool.Id));
                // 插件工具不参与空闲预热：页面工厂只在真正打开时才调用。
                Assert.Equal(0, factoryCalls);

                view.OpenToolById(pluginTool.Id);
                Relayout(window);
                Assert.Equal(1, factoryCalls);
                Assert.Same(pluginPage, view.FindControl<ContentControl>("ToolBody")!.Content);
                Assert.True(view.FindControl<Grid>("ToolView")!.IsVisible);
            }
            finally
            {
                registration.Dispose();
            }

            Dispatcher.UIThread.RunJobs();
            Dispatcher.UIThread.RunJobs();

            // 撤销插件工具后列表重建；当前显示的工具被移除时自动回到列表页。
            var grid = view.FindControl<ToolCatalogGrid>("ToolGrid")!;
            Assert.Equal(CreatorToolCatalog.Tools.Count, grid.Children.Count);
            Assert.DoesNotContain(grid.Children.OfType<NekoCard>(), card => Equals(card.Tag, pluginTool.Id));
            Assert.True(view.FindControl<Grid>("ListView")!.IsVisible);
            Assert.False(view.FindControl<Grid>("ToolView")!.IsVisible);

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
