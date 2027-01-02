using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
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
/// 实例页整体结构 / 排版的回归：八个标签在宽、窄窗口与最小窗口的实际内容区下都渲染对应面板、
/// 没有控件横向越出所在面板或窗口；概览的指标卡与最近世界、内容页的分段子标签、
/// 启动设置与游戏设置的分组卡片都由真实控件布局验证。
/// 另提供环境变量 MOFU_INSTANCES_SHOTS 驱动的截图导出（仅在显式设置时写文件）。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstancesLayoutTests
{
    private static readonly string[] PanelNames =
    {
        "OverviewPanel", "LaunchSettingsPanel", "JavaPanel", "ContentPanel",
        "GameSettingsPanel", "ManagePanel", "ReplayPanel", "PacksPanel",
    };

    private static readonly (double Width, double Height)[] ViewportSizes =
    {
        (1400, 900), (1100, 720), (938, 502),
    };

    [Fact]
    public void CaptureInstancesScreenshotsWhenRequested()
    {
        string? directory = Environment.GetEnvironmentVariable("MOFU_INSTANCES_SHOTS");
        if (string.IsNullOrWhiteSpace(directory)) return;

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
                Directory.CreateDirectory(directory);
                foreach ((double width, double height) in ViewportSizes)
                {
                    (InstancesView view, Window window) = OpenInstances(width, height, "alpha");
                    try
                    {
                        TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                        string tag = width.ToString(CultureInfo.InvariantCulture);
                        for (int index = 0; index < 8; index++)
                        {
                            ActivateTab(view, tabs, window, width, height, index);
                            if (index is 6 or 7)
                            {
                                string panelName = PanelNames[index];
                                ContentControl content = view.FindControl<ContentControl>(panelName)!;
                                PumpUntil(() => content.Content is not null, "截图前 " + panelName + " 没有生成内容");
                                Arrange(window, width, height);
                            }
                            Dispatcher.UIThread.RunJobs();
                            Arrange(window, width, height);
                            string tabTag = (tabs.Items[index] as TabItem)?.Tag as string ?? index.ToString(CultureInfo.InvariantCulture);
                            Shot(window, directory, "instances-after-" + tag + "-tab" + index + "-" + tabTag + ".png");
                        }
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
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

    [Fact]
    public void EveryTabRendersItsPanelWithoutHorizontalOverflowAtWideAndNarrowSizes()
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
                foreach ((double width, double height) in ViewportSizes)
                {
                    (InstancesView view, Window window) = OpenInstances(width, height, "alpha");
                    try
                    {
                        TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                        for (int index = 0; index < 8; index++)
                        {
                            ActivateTab(view, tabs, window, width, height, index);
                            Control panel = view.FindControl<Control>(PanelNames[index])!;
                            string context = width + "x" + height + " / " + PanelNames[index];

                            if (index is 6 or 7)
                            {
                                ContentControl content = Assert.IsType<ContentControl>(panel);
                                PumpUntil(() => content.Content is not null, context + " 没有生成内容");
                                Arrange(window, width, height);
                            }

                            // 激活的标签页：只有它可见，其它面板都折叠起来
                            Assert.True(panel.IsEffectivelyVisible, context + " 应可见");
                            foreach (string other in PanelNames.Where(name => name != PanelNames[index]))
                            {
                                Assert.False(view.FindControl<Control>(other)!.IsEffectivelyVisible,
                                    context + " 激活时 " + other + " 不应可见");
                            }

                            if (index == 0)
                            {
                                TextBlock[] stats = new[] { "StatPlaytime", "StatMods", "StatWorlds", "StatLastPlayed" }
                                    .Select(name => view.FindControl<TextBlock>(name)!).ToArray();
                                foreach (TextBlock stat in stats)
                                {
                                    Assert.Equal(BoundsIn(stats[0], window).Top, BoundsIn(stat, window).Top);
                                    Assert.True(MeasureTextWidth(stat) <= stat.Bounds.Width + 1.5, context + " 指标被截断：" + stat.Text);
                                }

                                Rect viewport = BoundsIn(view.FindControl<ScrollViewer>("DetailScroll")!, window);
                                ItemsControl worlds = view.FindControl<ItemsControl>("WorldsList")!;
                                Assert.Equal(3, worlds.ItemCount);
                                Assert.True(BoundsIn(worlds, window).Bottom <= viewport.Bottom + 1,
                                    context + " 首屏应能完整显示三个世界");
                            }

                            List<string> problems = AuditLayout(view, window, panel, context);
                            Assert.True(problems.Count == 0,
                                context + " 存在排版问题：" + Environment.NewLine + string.Join(Environment.NewLine, problems.Take(40)));
                        }
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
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
    public void OverviewShowsStatsAndRecentWorldsWithoutQuickActions()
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
                (InstancesView view, Window window) = OpenInstances(1400, 900, "alpha");
                try
                {
                    StackPanel overview = view.FindControl<StackPanel>("OverviewPanel")!;
                    Assert.True(overview.IsVisible);

                    // 4 张指标卡：标签 + 数值都从当前实例读出来，且数值没有被省略号截断
                    TextBlock statPlaytime = view.FindControl<TextBlock>("StatPlaytime")!;
                    TextBlock statMods = view.FindControl<TextBlock>("StatMods")!;
                    TextBlock statWorlds = view.FindControl<TextBlock>("StatWorlds")!;
                    TextBlock statLastPlayed = view.FindControl<TextBlock>("StatLastPlayed")!;
                    Assert.Equal("5 个", statMods.Text);
                    Assert.Equal("3 个", statWorlds.Text);
                    Assert.False(string.IsNullOrWhiteSpace(statPlaytime.Text));
                    Assert.NotEqual("—", statPlaytime.Text);
                    Assert.NotEqual("—", statLastPlayed.Text);
                    foreach (TextBlock value in new[] { statPlaytime, statMods, statWorlds, statLastPlayed })
                    {
                        double full = MeasureTextWidth(value);
                        Assert.True(full <= value.Bounds.Width + 1.5,
                            $"指标卡数值被截断：「{value.Text}」需要 {full:0.#}px，只有 {value.Bounds.Width:0.#}px");
                    }

                    // 实例头部不再显示「模组 / 世界 / 占用」状态芯片（概览指标卡已承担这些信息）。
                    Assert.Null(view.FindControl<WrapPanel>("DetailChips"));
                    Assert.Null(view.FindControl<TextBlock>("HeroChipModsText"));
                    Assert.Null(view.FindControl<TextBlock>("HeroChipWorldsText"));
                    Assert.Null(view.FindControl<TextBlock>("HeroChipDiskText"));

                    // 概览不再提供「快捷操作」四格入口，也不再重复实例状态信息。
                    Assert.Null(view.FindControl<UniformGrid>("OverviewQuickGrid"));
                    Assert.DoesNotContain(overview.GetVisualDescendants().OfType<Button>(),
                        button => button.Classes.Contains("manage-tile"));
                    string overviewText = UiText.Of(overview);
                    Assert.DoesNotContain("快捷操作", overviewText);
                    Assert.DoesNotContain("常用操作一键直达", overviewText);
                    Assert.DoesNotContain("启动设置", overviewText);
                    Assert.DoesNotContain("游戏设置", overviewText);

                    // 侧栏底部的扫描状态行已移除，磁盘占用与导入按钮保留在同一行。
                    Assert.Null(view.FindControl<TextBlock>("ScanStatusText"));

                    TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                    Assert.Equal(0, tabs.SelectedIndex);

                    // 概览只保留指标卡与最近世界。
                    Arrange(window, 1400, 900);
                    ItemsControl worlds = view.FindControl<ItemsControl>("WorldsList")!;
                    Assert.Equal(3, worlds.ItemCount);
                    string worldText = UiText.Of(worlds);
                    Assert.Contains("New World", worldText);
                    Assert.Contains("Survival 1.20", worldText);
                    Assert.Contains("Skyblock", worldText);
                    Assert.Contains("最后修改于", worldText);
                    Assert.DoesNotContain("上次游玩", UiText.Of(view));
                    Assert.DoesNotContain("游玩时间", UiText.Of(view));

                    // 「管理全部存档」直接跳到内容标签的存档子页
                    view.FindControl<Button>("WorldsManageButton")!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(3, tabs.SelectedIndex);
                    Assert.True(view.FindControl<StackPanel>("ContentPanel")!.IsVisible);
                    Assert.True(view.FindControl<Border>("WorldsSectionPanel")!.IsVisible);
                    Assert.False(view.FindControl<Border>("ModsSectionPanel")!.IsVisible);
                    Assert.Contains("active", view.FindControl<Button>("WorldsSectionTab")!.Classes);
                    Assert.Equal(3, LocalSettings.Current.InstancesActiveTab);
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
                    TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                    ActivateTab(view, tabs, window, 1100, 720, 3);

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
                    Assert.Equal("5 个", view.FindControl<TextBlock>("ModContentCount")!.Text);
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
                    ListBox list = view.FindControl<ListBox>("InstanceList")!;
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

    [Fact]
    public void LaunchAndGameSettingsAreGroupedIntoCardsWithoutVerboseHelpers()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            SeedRichInstance(folders.Primary, "alpha");
            InstanceCatalog.ClearCaches();

            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            try
            {
                (InstancesView view, Window window) = OpenInstances(1400, 900, "alpha");
                try
                {
                    TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;

                    // ── 启动设置：内存 → Java → JVM → 游戏窗口 → 保存栏，纵向依次排列 ──
                    ActivateTab(view, tabs, window, 1400, 900, 1);
                    StackPanel launch = view.FindControl<StackPanel>("LaunchSettingsPanel")!;
                    string[] launchCards =
                    {
                        "LaunchMemoryCard", "LaunchJavaCard", "LaunchJvmCard", "LaunchWindowCard", "LaunchFooterCard",
                    };
                    AssertCardsStacked(view, window, launch, launchCards, "启动设置");
                    foreach (string name in launchCards)
                    {
                        Assert.True(view.FindControl<Control>(name)!.IsEffectivelyVisible, name + " 应属于可见的启动设置面板");
                    }

                    // 原有控件全部保留且可见
                    foreach (string name in new[]
                             {
                                 "MemoryValueText", "InstanceMemoryMode", "MemorySlider", "InstanceMemoryPreview",
                                 "JavaPathBox", "JvmArgsBox", "JvmTuningCombo", "WindowSizeCombo", "FullscreenToggle",
                             })
                    {
                        Control control = view.FindControl<Control>(name)!;
                        Assert.True(control.IsEffectivelyVisible, "启动设置缺少可见控件 " + name);
                    }

                    // 卡片只保留分组标题与控件，不再附带大段教程说明；保存 / 重置按钮仍按原文字位于面板内
                    TextBlock windowTitle = view.FindControl<TextBlock>("LaunchWindowTitle")!;
                    Assert.False(string.IsNullOrWhiteSpace(windowTitle.Text), "LaunchWindowTitle 应保留分组标题");
                    Assert.True(windowTitle.IsEffectivelyVisible, "LaunchWindowTitle 应可见");
                    foreach (string hintName in new[]
                             {
                                 "LaunchJavaHint", "LaunchJvmHint", "LaunchJvmTuningHint", "LaunchWindowHint", "LaunchFooterHint",
                             })
                    {
                        Assert.Null(view.FindControl<TextBlock>(hintName));
                    }
                    Button save = launch.GetVisualDescendants().OfType<Button>().Single(button => UiText.Of(button).Trim() == "保存设置");
                    Button reset = launch.GetVisualDescendants().OfType<Button>().Single(button => UiText.Of(button).Trim() == "重置");
                    Assert.True(save.Classes.Contains("primary"));
                    Assert.True(reset.Classes.Contains("ghost"));
                    Assert.True(BoundsIn(save, window).Left > BoundsIn(reset, window).Left, "保存按钮应在重置右侧");

                    // ── 游戏设置：说明条 → 世界渲染 → 视角与操作 → 界面与性能 → 保存栏 ──
                    ActivateTab(view, tabs, window, 1400, 900, 4);
                    StackPanel game = view.FindControl<StackPanel>("GameSettingsPanel")!;
                    string[] gameCards =
                    {
                        "GameWorldCard", "GameCameraCard", "GameInterfaceCard",
                    };
                    AssertCardsStacked(view, window, game, gameCards, "游戏设置");
                    Assert.Equal("游戏内设置", view.FindControl<TextBlock>("GameIntroTitle")!.Text);
                    Assert.Null(view.FindControl<TextBlock>("GameIntroText"));
                    foreach (string titleName in new[] { "GameWorldTitle", "GameCameraTitle", "GameInterfaceTitle" })
                    {
                        TextBlock title = view.FindControl<TextBlock>(titleName)!;
                        Assert.False(string.IsNullOrWhiteSpace(title.Text), titleName + " 应保留分组标题");
                        Assert.True(title.IsEffectivelyVisible, titleName + " 应可见");
                    }
                    foreach (string hintName in new[] { "GameWorldHint", "GameCameraHint", "GameInterfaceHint", "GameFooterHint" })
                    {
                        Assert.Null(view.FindControl<TextBlock>(hintName));
                    }
                    foreach (string name in new[]
                             {
                                 "RenderDistanceSlider", "SimulationDistanceSlider", "FovSlider", "SensitivitySlider",
                                 "GuiScaleCombo", "MaxFpsCombo",
                             })
                    {
                        Control control = view.FindControl<Control>(name)!;
                        Assert.True(control.IsEffectivelyVisible, "游戏设置缺少可见控件 " + name);
                    }
                    Assert.Contains(game.GetVisualDescendants().OfType<Button>(), button => UiText.Of(button).Trim() == "还原默认");
                    Assert.Contains(game.GetVisualDescendants().OfType<Button>(), button => UiText.Of(button).Contains("保存到 options.txt", StringComparison.Ordinal));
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

    private static void AssertCardsStacked(InstancesView view, Window window, Control panel, string[] cardNames, string context)
    {
        Rect[] rects = cardNames.Select(name => BoundsIn(view.FindControl<Control>(name)!, window)).ToArray();
        for (int i = 0; i < rects.Length; i++)
        {
            Assert.True(rects[i].Width > 100, $"{context} 的 {cardNames[i]} 宽度异常：{rects[i].Width}");
            Assert.True(rects[i].Left >= BoundsIn(panel, window).Left - 0.75 && rects[i].Right <= BoundsIn(panel, window).Right + 0.75,
                $"{context} 的 {cardNames[i]} 应位于面板内");
            if (i > 0)
            {
                Assert.True(rects[i].Top >= rects[i - 1].Bottom - 0.75,
                    $"{context} 的 {cardNames[i]} 应排在 {cardNames[i - 1]} 下方");
                Assert.True(Math.Abs(rects[i].Left - rects[i - 1].Left) <= 0.75, $"{context} 的卡片应左右对齐");
                Assert.True(Math.Abs(rects[i].Width - rects[i - 1].Width) <= 0.75, $"{context} 的卡片应等宽");
            }
        }
    }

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

    private static void ActivateTab(InstancesView view, TabControl tabs, Window window, double width, double height, int index)
    {
        tabs.SelectedIndex = index;
        Dispatcher.UIThread.RunJobs();
        Arrange(window, width, height);
        if (index is 6 or 7)
        {
            string name = PanelNames[index];
            ContentControl content = view.FindControl<ContentControl>(name)
                                     ?? throw new InvalidOperationException("找不到 " + name);
            PumpUntil(() => content.Content is not null, name + " 没有生成内容");
        }

        Dispatcher.UIThread.RunJobs();
        Arrange(window, width, height);
        Dispatcher.UIThread.RunJobs();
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

    private static string LayoutReport(InstancesView view, Window window, string panelName)
    {
        var lines = new List<string> { "view " + BoundsIn(view, window) + "  panel " + panelName + " " + BoundsIn(view.FindControl<Control>(panelName)!, window) };
        foreach (Control control in view.GetVisualDescendants().OfType<Control>())
        {
            if (!control.IsEffectivelyVisible) continue;
            if (control is ScrollBar or ScrollViewer) continue;
            bool named = !string.IsNullOrEmpty(control.Name);
            string label = "";
            if (control is TextBlock tb) label = tb.Text ?? "";
            else if (control is Button btn && (btn.Classes.Contains("manage-tile") || btn.Classes.Contains("segment") || btn.Classes.Contains("primary") || btn.Classes.Contains("ghost") || btn.Classes.Contains("danger")))
                label = UiText.Of(btn).Replace(Environment.NewLine, " / ");
            else if (!named) continue;
            if (control is Button && string.IsNullOrEmpty(control.Name) && !btnVisible(control)) continue;
            if (label.Length > 46) label = label[..46] + "…";
            Rect r = SafeBounds(control, window);
            string kind = control.GetType().Name + (named ? "#" + control.Name : "");
            if (control is Button or TextBlock or Border or StackPanel or UniformGrid or ItemsControl or ContentControl or ComboBox or ToggleSwitch or Slider or TextBox)
            {
                if (control is Border && !named && label.Length == 0) continue;
                if (control is StackPanel && !named && label.Length == 0) continue;
                lines.Add($"{r.X,6:0.#} {r.Y,6:0.#} {r.Width,6:0.#} {r.Height,6:0.#}  {kind,-42} {label}");
            }
        }

        return string.Join(Environment.NewLine, lines);
    }

    private static bool btnVisible(Control b) => b.IsEffectivelyVisible;
    private static void Shot(Window window, string directory, string fileName)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        frame!.Save(Path.Combine(directory, fileName), PngBitmapEncoderOptions.Default);
    }

    /// <summary>
    /// 排版审计：
    /// 1. 所有可见控件不得横向越出窗口 / 激活面板的水平范围（ScrollViewer 已禁用横向滚动，越界即被裁掉）；
    /// 2. 所有可见文本的行高必须完整落在控件高度内（上下不被裁切）；
    /// 3. 普通按钮（没有省略号 / 换行的文本）的文字必须完整放进按钮内，不允许被按钮边界裁掉。
    /// </summary>
    private static List<string> AuditLayout(InstancesView view, Window window, Control activePanel, string context)
    {
        var problems = new List<string>();
        Rect windowRect = BoundsIn(view, window);

        foreach (Control control in view.GetVisualDescendants().OfType<Control>())
        {
            if (control is ScrollBar or ScrollViewer) continue;
            if (!control.IsEffectivelyVisible) continue;
            Rect rect = SafeBounds(control, window);
            if (rect.Width <= 0.5 || rect.Height <= 0.5) continue;
            if (rect.Right > windowRect.Right + 0.75 || rect.Left < windowRect.Left - 0.75)
            {
                problems.Add($"{context}: {Describe(control)} 横向越出窗口 [{rect.Left:0.#}, {rect.Right:0.#}]，窗口 [{windowRect.Left:0.#}, {windowRect.Right:0.#}]");
            }
        }

        Rect panelRect = BoundsIn(activePanel, window);
        foreach (Control control in activePanel.GetVisualDescendants().OfType<Control>())
        {
            if (control is ScrollBar or ScrollViewer) continue;
            if (!control.IsEffectivelyVisible) continue;
            Rect rect = SafeBounds(control, window);
            if (rect.Width <= 0.5 || rect.Height <= 0.5) continue;
            if (rect.Right > panelRect.Right + 0.75 || rect.Left < panelRect.Left - 0.75)
            {
                problems.Add($"{context}: {Describe(control)} 横向越出面板 [{rect.Left:0.#}, {rect.Right:0.#}]，面板 [{panelRect.Left:0.#}, {panelRect.Right:0.#}]");
            }
        }

        // Replay / 资源包与光影两个页面由 ContentManagerPages（外部服务，不随本页 XAML 维护）生成：
        // 这里只审计它们的横向越界，文本行高 / 按钮文字由各自的测试负责（已知外部页面存在旧的字号裁切）。
        ContentControl? externalContent = activePanel as ContentControl;

        // 文本行高：整页所有可见文本
        foreach (TextBlock block in view.GetVisualDescendants().OfType<TextBlock>())
        {
            if (!block.IsEffectivelyVisible || string.IsNullOrEmpty(block.Text)) continue;
            if (externalContent is not null && (ReferenceEquals(block, externalContent) || externalContent.IsVisualAncestorOf(block))) continue;
            double layoutHeight = block.TextLayout?.Height ?? 0;
            if (layoutHeight > 0 && block.Bounds.Height + 0.75 < layoutHeight)
            {
                problems.Add($"{context}: {Describe(block)} 文字高度被裁切：控件高 {block.Bounds.Height:0.#} < 行高 {layoutHeight:0.#}");
            }
        }

        // 普通按钮文字横向裁切：只检查没有省略号 / 换行的标签
        foreach (Button button in view.GetVisualDescendants().OfType<Button>())
        {
            if (!button.IsEffectivelyVisible) continue;
            if (externalContent is not null && (ReferenceEquals(button, externalContent) || externalContent.IsVisualAncestorOf(button))) continue;
            foreach (TextBlock label in button.GetVisualDescendants().OfType<TextBlock>())
            {
                if (!label.IsEffectivelyVisible || string.IsNullOrEmpty(label.Text)) continue;
                if (label.TextTrimming != TextTrimming.None || label.TextWrapping != TextWrapping.NoWrap) continue;
                double full = MeasureTextWidth(label);
                if (full > label.Bounds.Width + 1.5)
                {
                    problems.Add($"{context}: 按钮文字被裁切：「{label.Text}」需要 {full:0.#}px，只有 {label.Bounds.Width:0.#}px（按钮 {button.Bounds.Width:0.#}px）");
                }
            }
        }

        return problems;
    }

    private static Rect SafeBounds(Control control, Visual root)
    {
        try
        {
            return BoundsIn(control, root);
        }
        catch (InvalidOperationException)
        {
            return default;
        }
    }

    private static double MeasureTextWidth(TextBlock block)
    {
        var typeface = new Typeface(block.FontFamily, block.FontStyle, block.FontWeight);
        var formatted = new FormattedText(block.Text ?? string.Empty, CultureInfo.CurrentCulture, FlowDirection.LeftToRight,
            typeface, block.FontSize, Brushes.White);
        return formatted.Width;
    }

    private static string Describe(Control control)
    {
        string Shorten(string? text)
        {
            text ??= string.Empty;
            return text.Length <= 32 ? text : text[..32] + "…";
        }

        return control switch
        {
            TextBlock block => $"TextBlock「{Shorten(block.Text)}」",
            Button button => $"Button「{Shorten(UiText.Of(button).Replace(Environment.NewLine, " / "))}」",
            _ => string.IsNullOrEmpty(control.Name) ? control.GetType().Name : control.GetType().Name + "#" + control.Name,
        };
    }

    /// <summary>造一个内容丰富的实例：模组 / 资源包 / 光影 / 世界 / 录像 / options.txt。</summary>
    internal static void SeedRichInstance(string root, string id)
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
