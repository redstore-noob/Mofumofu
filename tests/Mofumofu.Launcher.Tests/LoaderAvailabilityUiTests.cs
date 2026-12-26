using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using MofuCore.Download.Minecraft;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 下载页 Minecraft 安装面板：只在特定/旧版 Minecraft 生效的加载器（Cleanroom / LiteLoader / Legacy Fabric）
/// 按当前所选 MC 版本禁用；禁用项有视觉灰化 + ToolTip、点不中、代码也选不中、不会触发加载器版本请求；
/// 适用版本仍可正常选择并加载版本列表。其余加载器不误伤。
/// </summary>
[Trait("Category", "UI")]
[Trait("Gate", "Smoke")]
public sealed class LoaderAvailabilityUiTests
{
    private static readonly string[] LegacyOnlyLoaders = ["LiteLoader", "Cleanroom", "LegacyFabric"];
    private static readonly string[] AlwaysAvailableLoaders = ["Vanilla", "Fabric", "Quilt", "Forge", "NeoForge", "OptiFine"];

    [Theory]
    [InlineData("oreui", "1.21.4")]
    [InlineData("neko", "1.21.4")]
    [InlineData("oreui", "26.2")]
    [InlineData("neko", "1.20.1")]
    public void High_minecraft_version_disables_legacy_loaders_and_blocks_selection(string uiStyle, string mcVersion)
    {
        RunDownloadView(uiStyle, (view, window) =>
        {
            view.DebugOpenInstallPanelForVersion(0, mcVersion);
            RunUi(window);

            NekoImageSideView side = view.FindControl<NekoImageSideView>("MinecraftLoaderSide")!;
            Dictionary<string, NekoImageSideViewItem> items = ItemsByTag(side);
            ListBox versionCombo = view.FindControl<ListBox>("MinecraftLoaderVersionCombo")!;
            Grid versionRow = view.FindControl<Grid>("MinecraftLoaderVersionRow")!;
            TextBlock loadingText = view.FindControl<TextBlock>("MinecraftLoaderLoadingText")!;
            Button installButton = view.FindControl<Button>("MinecraftInstallButton")!;

            // 旧版专用加载器全部禁用，并有明显灰化 + 说明「当前版本不支持」「仅支持哪些版本」的 ToolTip。
            foreach (string tag in LegacyOnlyLoaders)
            {
                NekoImageSideViewItem item = items[tag];
                Assert.False(item.IsEnabled, tag + " 应在 Minecraft " + mcVersion + " 上禁用");
                string tip = ToolTip.GetTip(item) as string ?? string.Empty;
                Assert.Contains("当前 Minecraft 版本不支持", tip, StringComparison.Ordinal);
                Assert.Contains(mcVersion, tip, StringComparison.Ordinal);
                Assert.Contains("仅支持 Minecraft ", tip, StringComparison.Ordinal);
                Assert.True(ToolTip.GetShowOnDisabled(item), tag + " 禁用时也应能弹出 ToolTip");
                Assert.True(item.Opacity < 0.8, tag + " 应有明显的视觉禁用态，实际 Opacity=" + item.Opacity);
            }

            Assert.Contains("仅支持 Minecraft 1.12.2", (string)ToolTip.GetTip(items["Cleanroom"])!, StringComparison.Ordinal);
            Assert.Contains("1.5.2–1.12.2", (string)ToolTip.GetTip(items["LiteLoader"])!, StringComparison.Ordinal);
            Assert.Contains("1.3.1–1.13.2", (string)ToolTip.GetTip(items["LegacyFabric"])!, StringComparison.Ordinal);

            // 仍广泛可用的加载器保持可选，不被旧版规则误伤。
            foreach (string tag in AlwaysAvailableLoaders)
            {
                NekoImageSideViewItem item = items[tag];
                Assert.True(item.IsEnabled, tag + " 不应被禁用");
                Assert.Null(ToolTip.GetTip(item));
                Assert.True(item.Opacity > 0.95, tag + " 不应被灰化，实际 Opacity=" + item.Opacity);
            }

            // 打开面板默认选中 Vanilla；点击禁用项不能选中，也不能触发加载器版本请求。
            Assert.Equal(0, side.SelectedIndex);
            Assert.Equal("Vanilla", (side.SelectedItem as NekoSideViewItem)?.Tag);
            foreach (string tag in LegacyOnlyLoaders)
            {
                Click(window, items[tag]);
                RunUi(window);
                Assert.Equal(0, side.SelectedIndex);
                Assert.Equal("Vanilla", (side.SelectedItem as NekoSideViewItem)?.Tag);
                Assert.Null(versionCombo.ItemsSource);
                Assert.False(versionRow.IsVisible);
                Assert.False(loadingText.IsVisible);
                Assert.True(installButton.IsEnabled);
            }

            // 代码直接设置禁用项同样不能选中：回到当前可用的 Vanilla，而不是落到 Cleanroom(7) / LiteLoader(6)。
            side.SelectedIndex = 7;
            RunUi(window);
            Assert.Equal(0, side.SelectedIndex);
            side.SelectedIndex = 6;
            RunUi(window);
            Assert.Equal(0, side.SelectedIndex);
            side.SelectedIndex = 8;
            RunUi(window);
            Assert.Equal(0, side.SelectedIndex);
            Assert.Null(versionCombo.ItemsSource);
            Assert.False(versionRow.IsVisible);

            // 调试接缝：默认打开 1.21.4，试图选中 Cleanroom(7) 时也只能停在 Vanilla。
            view.DebugOpenInstallPanel(7);
            RunUi(window);
            Assert.Equal(0, side.SelectedIndex);
            Assert.Equal("Vanilla", (side.SelectedItem as NekoSideViewItem)?.Tag);
            Assert.False(ItemsByTag(side)["Cleanroom"].IsEnabled);
            Assert.False(ItemsByTag(side)["LiteLoader"].IsEnabled);
            Assert.False(ItemsByTag(side)["LegacyFabric"].IsEnabled);
        });
    }

    [Theory]
    [InlineData("1.12.2", true, true, true)]
    [InlineData("1.8.9", false, true, true)]
    [InlineData("1.7.10", false, true, true)]
    [InlineData("1.9", false, true, false)]
    [InlineData("1.12.1", false, true, false)]
    [InlineData("1.13.2", false, false, true)]
    [InlineData("1.14.4", false, false, false)]
    [InlineData("1.20.1", false, false, false)]
    [InlineData("1.21.4", false, false, false)]
    [InlineData("26.1", false, false, false)]
    public void Loader_availability_follows_minecraft_version_support(
        string mcVersion, bool cleanroom, bool liteLoader, bool legacyFabric)
    {
        RunDownloadView("oreui", (view, window) =>
        {
            view.DebugOpenInstallPanelForVersion(0, mcVersion);
            RunUi(window);

            NekoImageSideView side = view.FindControl<NekoImageSideView>("MinecraftLoaderSide")!;
            Dictionary<string, NekoImageSideViewItem> items = ItemsByTag(side);

            Assert.Equal(cleanroom, items["Cleanroom"].IsEnabled);
            Assert.Equal(liteLoader, items["LiteLoader"].IsEnabled);
            Assert.Equal(legacyFabric, items["LegacyFabric"].IsEnabled);

            // 可用时清掉禁用说明；不可用时必须有说明。
            Assert.Equal(cleanroom, ToolTip.GetTip(items["Cleanroom"]) is null);
            Assert.Equal(liteLoader, ToolTip.GetTip(items["LiteLoader"]) is null);
            Assert.Equal(legacyFabric, ToolTip.GetTip(items["LegacyFabric"]) is null);
            Assert.Equal(cleanroom, items["Cleanroom"].Opacity > 0.95);
            Assert.Equal(liteLoader, items["LiteLoader"].Opacity > 0.95);
            Assert.Equal(legacyFabric, items["LegacyFabric"].Opacity > 0.95);

            // 所有版本下都不应误伤其他加载器。
            foreach (string tag in AlwaysAvailableLoaders)
            {
                Assert.True(items[tag].IsEnabled, tag + " 在 Minecraft " + mcVersion + " 上不应被禁用");
                Assert.Null(ToolTip.GetTip(items[tag]));
            }

            Assert.Equal(0, side.SelectedIndex);
            Assert.Equal("Vanilla", (side.SelectedItem as NekoSideViewItem)?.Tag);
        });
    }

    [Theory]
    [InlineData("oreui")]
    [InlineData("neko")]
    public void Supported_version_keeps_legacy_loaders_selectable_and_loads_builtin_versions(string uiStyle)
    {
        RunDownloadView(uiStyle, (view, window) =>
        {
            view.DebugOpenInstallPanelForVersion(0, "1.12.2");
            RunUi(window);

            NekoImageSideView side = view.FindControl<NekoImageSideView>("MinecraftLoaderSide")!;
            Dictionary<string, NekoImageSideViewItem> items = ItemsByTag(side);

            // 1.12.2 是 Cleanroom / LiteLoader / Legacy Fabric 共同支持的唯一版本：三项都应可选。
            foreach (string tag in LegacyOnlyLoaders)
            {
                Assert.True(items[tag].IsEnabled, tag + " 在 Minecraft 1.12.2 上应可用");
                Assert.Null(ToolTip.GetTip(items[tag]));
                Assert.True(items[tag].Opacity > 0.95, tag + " 可用时不应灰化，实际 Opacity=" + items[tag].Opacity);
            }

            // 点击 LiteLoader：应能选中，并用内置版本表加载出 LiteLoader 版本（本地数据，不依赖网络）。
            Click(window, items["LiteLoader"]);
            for (int i = 0; i < 3; i++) Dispatcher.UIThread.RunJobs();

            Assert.Equal(6, side.SelectedIndex);
            Assert.Equal("LiteLoader", (side.SelectedItem as NekoSideViewItem)?.Tag);

            ListBox versionCombo = view.FindControl<ListBox>("MinecraftLoaderVersionCombo")!;
            Grid versionRow = view.FindControl<Grid>("MinecraftLoaderVersionRow")!;
            TextBlock loadingText = view.FindControl<TextBlock>("MinecraftLoaderLoadingText")!;
            Button installButton = view.FindControl<Button>("MinecraftInstallButton")!;
            TextBlock status = view.FindControl<TextBlock>("MinecraftInstallStatus")!;

            Assert.True(versionRow.IsVisible);
            Assert.False(loadingText.IsVisible);
            Assert.NotNull(versionCombo.ItemsSource);
            string onlyVersion = Assert.Single(versionCombo.ItemsSource!.Cast<string>());
            Assert.Contains("LiteLoader 20171128.144431-4", onlyVersion, StringComparison.Ordinal);
            Assert.Equal(0, versionCombo.SelectedIndex);
            Assert.True(installButton.IsEnabled, "有可用版本时安装按钮应可点击；状态：" + status.Text);
        });
    }

    private static Dictionary<string, NekoImageSideViewItem> ItemsByTag(NekoImageSideView side) =>
        side.Items.OfType<NekoImageSideViewItem>()
            .ToDictionary(item => (string)item.Tag!, StringComparer.Ordinal);

    private static void RunUi(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Window window, Control control)
    {
        Point center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void RunDownloadView(string uiStyle, Action<DownloadView, Window> test)
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalTab = settings.DownloadActiveTab;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            bool animations = UiAnimations.Enabled;
            DownloadView? view = null;
            try
            {
                UiAnimations.Enabled = false;
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");
                settings.DownloadActiveTab = "minecraft";
                settings.UiStyle = uiStyle;
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");

                view = new DownloadView();
                var window = new Window { Width = 1400, Height = 900, Content = view };
                window.Show();
                try
                {
                    RunUi(window);
                    test(view, window);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                view?.DeactivatePage();
                UiAnimations.Enabled = animations;
                settings.DownloadActiveTab = originalTab;
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }
}
