using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>验证实例目录重扫和内容标签切换。</summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstancesLayoutTests
{
    [Fact]
    public void EmptyDirectoryReplacesThePreviousOverviewAndKeepsDirectoryActionsAvailable()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            (InstancesView view, Window window) = OpenInstances(938, 502, "one");
            try
            {
                Assert.Equal("one", view.CurrentInstanceId);
                Button rescan = view.FindControl<WrapPanel>("HeaderActionsPanel")!.Children.OfType<Button>().First();
                Directory.Delete(Path.Combine(folders.Primary, "versions", "one"), recursive: true);
                InstanceCatalog.ClearCaches();
                Click(rescan);
                Assert.True(view.FindControl<StackPanel>("DetailEmptyState")!.IsEffectivelyVisible);
                Assert.False(view.FindControl<StackPanel>("OverviewPanel")!.IsEffectivelyVisible);
                Assert.False(view.FindControl<Button>("DetailLaunchButton")!.IsEnabled);
                Assert.True(view.FindControl<Button>("ImportButton")!.IsEffectivelyEnabled);

                MakeInstance(folders.Primary, "3D Shareware v1.34");
                InstanceCatalog.ClearCaches();
                Click(rescan);
                Arrange(window, 938, 502);
                Assert.True(view.FindControl<StackPanel>("OverviewPanel")!.IsEffectivelyVisible);
                Assert.True(view.FindControl<TextBlock>("WorldsEmptyHint")!.IsEffectivelyVisible);
                Assert.Equal("Vanilla", view.FindControl<TextBlock>("DetailSub")!.Text);
                Assert.Equal("3D Shareware v1.34", view.FindControl<TextBlock>("DetailName")!.Text);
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
    public void ContentTabSplitsModsPacksShadersAndWorldsIntoSubTabs()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            SeedRichInstance(folders.Primary, "alpha");
            MakeInstance(folders.Primary, "beta");
            InstanceCatalog.ClearCaches();

            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            try
            {
                (InstancesView view, Window window) = OpenInstances(1100, 720, "alpha");
                try
                {
                    ListBox list = view.FindControl<ListBox>("InstanceList")!;
                    list.SelectedItem = list.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "alpha");
                    TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                    tabs.SelectedIndex = 3;
                    Arrange(window, 1100, 720);

                    Border mods = view.FindControl<Border>("ModsSectionPanel")!;
                    Border packs = view.FindControl<Border>("PacksSectionPanel")!;
                    Border shaders = view.FindControl<Border>("ShadersSectionPanel")!;
                    Border worlds = view.FindControl<Border>("WorldsSectionPanel")!;
                    Button modsTab = view.FindControl<Button>("ModsSectionTab")!;
                    Button packsTab = view.FindControl<Button>("PacksSectionTab")!;
                    Button shadersTab = view.FindControl<Button>("ShadersSectionTab")!;
                    Button worldsTab = view.FindControl<Button>("WorldsSectionTab")!;

                    // 默认停在模组分段：计数徽标显示各类数量，只有模组列表展开
                    Assert.True(mods.IsVisible);
                    Assert.False(packs.IsVisible);
                    Assert.False(shaders.IsVisible);
                    Assert.False(worlds.IsVisible);
                    Assert.Contains("active", modsTab.Classes);
                    PumpUntil(() => view.FindControl<TextBlock>("ModContentCount")!.Text == "5 个", "alpha 的模组列表未加载");
                    Assert.Equal("2 个", view.FindControl<TextBlock>("PackContentCount")!.Text);
                    Assert.Equal("1 个", view.FindControl<TextBlock>("ShaderContentCount")!.Text);
                    Assert.Equal("3 个", view.FindControl<TextBlock>("WorldContentCount")!.Text);
                    string modsText = UiText.Of(mods);
                    Assert.Contains("sodium-fabric-0.6.5.jar", modsText);
                    Assert.Contains("old-optimizer.jar.disabled", modsText);
                    Assert.DoesNotContain("fresh-pack-1.2.zip", modsText);
                    Assert.Contains("检查更新", modsText);

                    // 资源包分段
                    Click(packsTab);
                    Assert.True(packs.IsVisible);
                    Assert.False(mods.IsVisible);
                    Assert.False(shaders.IsVisible);
                    Assert.False(worlds.IsVisible);
                    Assert.Contains("active", packsTab.Classes);
                    Assert.DoesNotContain("active", modsTab.Classes);
                    string packsText = UiText.Of(packs);
                    Assert.Contains("fresh-pack-1.2.zip", packsText);
                    Assert.Contains("classic-ui.zip", packsText);
                    Assert.DoesNotContain("sodium-fabric-0.6.5.jar", packsText);
                    Assert.DoesNotContain("complementary-5.3.zip", packsText);
                    Assert.Contains("添加", packsText);

                    // 光影包分段
                    Click(shadersTab);
                    Assert.True(shaders.IsVisible);
                    Assert.False(packs.IsVisible);
                    Assert.Contains("active", shadersTab.Classes);
                    Assert.DoesNotContain("active", packsTab.Classes);
                    string shadersText = UiText.Of(shaders);
                    Assert.Contains("complementary-5.3.zip", shadersText);
                    Assert.DoesNotContain("fresh-pack-1.2.zip", shadersText);

                    // 存档分段
                    Click(worldsTab);
                    Assert.True(worlds.IsVisible);
                    Assert.False(shaders.IsVisible);
                    Assert.Contains("active", worldsTab.Classes);
                    string worldsText = UiText.Of(worlds);
                    Assert.Contains("New World", worldsText);
                    Assert.Contains("Survival 1.20", worldsText);
                    Assert.Contains("Skyblock", worldsText);
                    Assert.Contains("导入存档", worldsText);

                    // 切到空实例 beta：分段保持不变，计数与空态刷新
                    InstanceInfo beta = list.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "beta");
                    list.SelectedItem = beta;
                    PumpUntil(() => view.FindControl<TextBlock>("ModContentCount")!.Text == "0 个", "切到 beta 后内容计数没有刷新");
                    Assert.Equal("0 个", view.FindControl<TextBlock>("PackContentCount")!.Text);
                    Assert.Equal("0 个", view.FindControl<TextBlock>("ShaderContentCount")!.Text);
                    Assert.True(worlds.IsVisible, "切实例后仍应停留在之前选择的存档分段");
                    Assert.False(mods.IsVisible);

                    Click(modsTab);
                    Assert.True(mods.IsVisible);
                    TextBlock modsEmpty = view.FindControl<TextBlock>("ModsEmptyHint")!;
                    Assert.True(modsEmpty.IsVisible);
                    Assert.False(view.FindControl<ItemsControl>("ModsList")!.IsVisible);
                    Assert.Contains("还没有安装模组", modsEmpty.Text);
                    Click(packsTab);
                    Assert.True(view.FindControl<TextBlock>("PacksEmptyHint")!.IsVisible);
                    Assert.False(view.FindControl<ItemsControl>("ResourcePacksList")!.IsVisible);
                    Click(shadersTab);
                    Assert.True(view.FindControl<TextBlock>("ShadersEmptyHint")!.IsVisible);
                    Assert.False(view.FindControl<ItemsControl>("ShadersList")!.IsVisible);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                UiAnimations.Enabled = oldAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────

    private static (InstancesView View, Window Window) OpenInstances(double width, double height, string selectedId)
    {
        LocalSettings.Current.InstancesActiveTab = 0;
        LocalSettings.Current.SelectedInstanceId = selectedId;
        var view = new InstancesView();
        var window = new Window { Width = width, Height = height, Content = view };
        Show(window);
        PumpUntilReady(view);
        Arrange(window, width, height);
        return (view, window);
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Arrange(Window window, double width, double height)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
    }

    private static void SeedRichInstance(string root, string id)
    {
        MakeInstance(root, id);
        string instance = Path.Combine(root, "versions", id);
        WriteFixture(Path.Combine(instance, "mods", "sodium-fabric-0.6.5.jar"), "mod");
        WriteFixture(Path.Combine(instance, "mods", "iris-fabric-1.8.0.jar"), "mod");
        WriteFixture(Path.Combine(instance, "mods", "modmenu-11.0.3.jar"), "mod");
        WriteFixture(Path.Combine(instance, "mods", "lithium-fabric-0.14.0.jar"), "mod");
        WriteFixture(Path.Combine(instance, "mods", "old-optimizer.jar.disabled"), "mod");
        WriteFixture(Path.Combine(instance, "resourcepacks", "fresh-pack-1.2.zip"), "pack");
        WriteFixture(Path.Combine(instance, "resourcepacks", "classic-ui.zip"), "pack");
        WriteFixture(Path.Combine(instance, "shaderpacks", "complementary-5.3.zip"), "shader");
        WriteFixture(Path.Combine(instance, "replays", "recording-2026-12-24.mp4"), "replay");
        WorldTestData.WriteWorld(Path.Combine(instance, "saves"), "New World", "New World");
        WorldTestData.WriteWorld(Path.Combine(instance, "saves"), "Survival 1.20", "Survival 1.20", playerGameMode: 0);
        WorldTestData.WriteWorld(Path.Combine(root, "saves"), "Skyblock", "Skyblock", playerGameMode: 0);
        File.WriteAllText(Path.Combine(instance, "options.txt"), "renderDistance:12\nmaxFps:120\n\n");
    }

    private static void WriteFixture(string path, string content)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, content);
    }
}
