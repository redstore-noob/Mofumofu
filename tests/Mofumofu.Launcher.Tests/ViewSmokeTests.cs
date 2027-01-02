using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Threading;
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
/// 实例页（概览统计卡 + 全 SVG 示例图标）都在无头平台上真正构造、切换并布局一遍。
/// </summary>
[Trait("Category", "UI")]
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

    [Trait("Gate", "Smoke")]
    [Fact]
    public void EveryToolBuildsItsOwnIndependentPageWithBackButton()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            Assert.Equal("tool:gradient", ToolPages.PageId("gradient"));
            Assert.Equal("gradient", ToolPages.ToolIdOf("tool:gradient"));
            Assert.Null(ToolPages.ToolIdOf("home"));
            Assert.Null(ToolPages.Create("no-such-tool"));

            bool sawDisclaimer = false;
            var pages = new HashSet<Control>();
            foreach (var tool in CreatorToolCatalog.Tools)
            {
                Control page = ToolPages.Create(tool.Id)
                    ?? throw new InvalidOperationException($"工具 {tool.Id} 应该有自己的独立页面");
                Assert.True(pages.Add(page), $"工具 {tool.Id} 应该有自己的页面对象");

                Window window = Host(page);
                try
                {
                    Relayout(window);

                    // 返回按钮由每个工具页自己的布局提供。
                    Button? backButton = page.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(button => button.Name == "ToolPageBackButton");
                    Assert.NotNull(backButton);
                    Assert.True(backButton!.IsVisible, $"工具 {tool.Id} 页面内返回按钮必须可见");

                    if (AllText(page).Contains(ModVersionPatcher.Disclaimer, StringComparison.Ordinal))
                    {
                        sawDisclaimer = true;
                    }
                }
                finally
                {
                    window.Close();
                }
            }

            Assert.True(sawDisclaimer, "模组版本修改工具页必须原样展示免责标注：" + ModVersionPatcher.Disclaimer);

            // 工具页页面内的返回按钮直接请求回到主页。
            Control gradient = ToolPages.Create("gradient")!;
            Window host = Host(gradient);
            try
            {
                Relayout(host);
                Button openBack = gradient.GetVisualDescendants().OfType<Button>()
                    .First(button => button.Name == "ToolPageBackButton");
                string? requestedPage = null;
                void OnPageRequested(string page) => requestedPage = page;
                Shell.PageRequested += OnPageRequested;
                try
                {
                    openBack.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Relayout(host);
                }
                finally
                {
                    Shell.PageRequested -= OnPageRequested;
                }
                Assert.Equal("home", requestedPage);
            }
            finally
            {
                host.Close();
            }
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void PluginToolPageFactoryIsOnlyCalledWhenPageIsActuallyBuilt()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();

            int factoryCalls = 0;
            var pluginPage = new Border();
            var pluginTool = new Mofumofu.Launcher.Models.CreatorTool(
                "test-plugin-" + Guid.NewGuid().ToString("N"),
                "Plugin tool",
                "Plugin tool description",
                "IconFluentPuzzle",
                "#3FC6C1");
            using IDisposable registration = CreatorToolCatalog.Register(pluginTool, () =>
            {
                factoryCalls++;
                return pluginPage;
            });

            // 注册工具不会提前建页；真正按 id 创建工具页时才调用工厂。
            Assert.Equal(0, factoryCalls);
            Control page = ToolPages.Create(pluginTool.Id)!;
            Assert.Equal(1, factoryCalls);
            Assert.Equal(pluginTool.Id, ToolPages.ToolIdOf(ToolPages.PageId(pluginTool.Id)));

            Window window = Host(page);
            try
            {
                Relayout(window);
                Assert.Contains(pluginPage, page.GetVisualDescendants());
                Assert.Contains(page.GetVisualDescendants().OfType<Button>(), button => button.Name == "ToolPageBackButton");
            }
            finally
            {
                window.Close();
            }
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
    [Trait("Gate", "Smoke")]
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

            // NekoWindow 默认开启退出动画：Close() 会先被 OnClosing 取消，约 180ms 后才由异步续体真正关闭窗口。
            // 旧用例只泵一次 Dispatcher 就结束，向导仍处于关闭动画中，关闭续体会在后续用例（例如紧跟着的
            // CodeEditor 聚焦断言）执行期间落地，抢走焦点/活动窗口造成顺序相关的偶发失败。
            // 这里泵 Dispatcher 直到窗口真正关掉，既让「能关闭」的断言名副其实，也不把异步收尾泄漏给下一个用例。
            var closeWatch = Stopwatch.StartNew();
            while (wizard.IsVisible && closeWatch.ElapsedMilliseconds < 5000)
            {
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(15);
            }
            Assert.False(wizard.IsVisible, "首次向导应在退出动画结束后真正关闭");
            Dispatcher.UIThread.RunJobs();
        });
    }

    [Fact]
    public void InstancesViewOverviewShowsPlaytimeWorldCountAndLastLaunch()
    {
        HeadlessUi.Run(() =>
        {
            Prepare();
            using var folders = new InstancesPageFixture.MinecraftFolders();
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            LocalSettings.Current.InstancesActiveTab = 0;
            var view = new InstancesView();
            Window window = Host(view);
            try
            {
                InstancesPageFixture.PumpUntilReady(view);
                Assert.True(view.FindControl<StackPanel>("OverviewPanel")!.IsEffectivelyVisible);
                string text = AllText(view);
                Assert.Contains("游玩时长", text);
                Assert.Contains("世界数量", text);
                Assert.Contains("最近启动", text);
                Assert.DoesNotContain("存档数量", text);
                Assert.DoesNotContain("上次游玩", text);
                Assert.DoesNotContain("游玩时间", text);
            }
            finally
            {
                window.Close();
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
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

}
