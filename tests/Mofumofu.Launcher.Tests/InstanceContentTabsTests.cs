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
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例详情的 Replay / 资源包与光影标签页：只展示当前选中的实例，顶栏旧入口与独立子页已移除；
/// 搜索、复制到其它实例、删除确认、空态、旧标签索引兼容与 Tab 持久化都走真实 UI。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstanceContentTabsTests
{
    private static readonly string[] ExpectedTabTags =
    {
        "overview", "launch", "java", "content", "game", "manage", "replay", "packs",
    };

    [Fact]
    public void DetailTabsOwnReplayAndPacksAndLegacyTopBarEntryPointsAreRemoved()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            InstanceCatalog.ClearCaches();
            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            LocalSettings.Current.InstancesActiveTab = 0;
            LocalSettings.Current.SelectedInstanceId = "one";
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);
                ViewSmokeTests.Relayout(window);

                TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                var items = tabs.Items.OfType<TabItem>().ToList();
                Assert.Equal(8, items.Count);
                Assert.Equal(ExpectedTabTags, items.Select(item => item.Tag as string ?? string.Empty).ToArray());

                string tabHeaders = UiText.Of(tabs);
                Assert.Contains("概览", tabHeaders);
                Assert.Contains("管理", tabHeaders);
                Assert.Contains("Replay", tabHeaders);
                Assert.Contains("资源包与光影", tabHeaders);

                Control header = view.FindControl<Control>("HeaderActionsPanel")!;
                string headerText = UiText.Of(header);
                Assert.Contains("Rewind", headerText);
                Assert.DoesNotContain("Replay 管理", headerText);
                Assert.DoesNotContain("投影文件管理", headerText);

                foreach (string removed in new[]
                         {
                             "ReplayManagerButton", "PacksManagerButton", "ContentManagerPage",
                             "ContentManagerBody", "ContentManagerBackButton", "ContentManagerTitle",
                         })
                {
                    Assert.Null(view.FindControl<Control>(removed));
                }

                // 原来的两张工具卡仍不回到创作中心工具列表。
                string[] toolIds = CreatorToolCatalog.Tools.Select(tool => tool.Id).ToArray();
                Assert.DoesNotContain("replay", toolIds);
                Assert.DoesNotContain("packs", toolIds);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = oldAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    [Fact]
    public void ReplayAndPacksTabsOnlyShowTheSelectedInstance()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            MakeInstance(folders.Primary, "alpha");
            MakeInstance(folders.Primary, "beta");

            WriteFile(folders.Primary, "versions", "alpha", "replays", "alpha-replay.mp4");
            WriteFile(folders.Primary, "versions", "beta", "replays", "beta-replay.mp4");
            WriteFile(folders.Primary, "replays", "shared-replay.mp4");
            WriteFile(folders.Extra, "versions", "two-a", "replays", "two-a-replay.mp4");
            WriteFile(folders.Primary, "versions", "alpha", "resourcepacks", "alpha-pack.zip");
            WriteFile(folders.Primary, "versions", "beta", "resourcepacks", "beta-pack.zip");
            WriteFile(folders.Primary, "resourcepacks", "shared-pack.zip");
            InstanceCatalog.ClearCaches();

            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            LocalSettings.Current.InstancesActiveTab = 0;
            LocalSettings.Current.SelectedInstanceId = "alpha";
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);
                TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                ListBox list = view.FindControl<ListBox>("InstanceList")!;
                ContentControl replay = view.FindControl<ContentControl>("ReplayPanel")!;
                ContentControl packs = view.FindControl<ContentControl>("PacksPanel")!;

                list.SelectedItem = list.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "alpha");
                tabs.SelectedIndex = 6;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);

                Assert.True(replay.IsVisible);
                Assert.False(packs.IsVisible);
                Assert.NotNull(replay.Content);
                string alphaReplayText = UiText.Of(replay);
                Assert.Contains("alpha-replay.mp4", alphaReplayText);
                Assert.DoesNotContain("beta-replay.mp4", alphaReplayText);
                Assert.DoesNotContain("shared-replay.mp4", alphaReplayText);
                Assert.DoesNotContain("two-a-replay.mp4", alphaReplayText);
                Assert.Equal("alpha", FindNamed<TextBlock>(replay, "ContentInstanceName").Text);
                string[] alphaTargets = FindNamed<ComboBox>(replay, "CopyTargetCombo").Items.Cast<string>().ToArray();
                Assert.Contains("beta", alphaTargets);
                Assert.DoesNotContain("alpha", alphaTargets);

                InstanceInfo beta = list.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "beta");
                list.SelectedItem = beta;
                ViewSmokeTests.Relayout(window);
                PumpUntil(
                    () => UiText.Of(replay).Contains("beta-replay.mp4", StringComparison.Ordinal),
                    "切到 beta 后 Replay 标签页没有刷新成 beta 的内容");

                string betaReplayText = UiText.Of(replay);
                Assert.Contains("beta-replay.mp4", betaReplayText);
                Assert.DoesNotContain("alpha-replay.mp4", betaReplayText);
                Assert.DoesNotContain("shared-replay.mp4", betaReplayText);
                Assert.DoesNotContain("two-a-replay.mp4", betaReplayText);
                Assert.Equal("beta", FindNamed<TextBlock>(replay, "ContentInstanceName").Text);
                string[] betaTargets = FindNamed<ComboBox>(replay, "CopyTargetCombo").Items.Cast<string>().ToArray();
                Assert.Contains("alpha", betaTargets);
                Assert.DoesNotContain("beta", betaTargets);

                tabs.SelectedIndex = 7;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                Assert.True(packs.IsVisible);
                Assert.False(replay.IsVisible);
                Assert.NotNull(packs.Content);
                string betaPacksText = UiText.Of(packs);
                Assert.Contains("beta-pack.zip", betaPacksText);
                Assert.DoesNotContain("alpha-pack.zip", betaPacksText);
                Assert.DoesNotContain("shared-pack.zip", betaPacksText);
                Assert.Equal("beta", FindNamed<TextBlock>(packs, "ContentInstanceName").Text);

                InstanceInfo alpha = list.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "alpha");
                list.SelectedItem = alpha;
                ViewSmokeTests.Relayout(window);
                PumpUntil(
                    () => UiText.Of(packs).Contains("alpha-pack.zip", StringComparison.Ordinal),
                    "切到 alpha 后资源包与光影标签页没有刷新成 alpha 的内容");
                string alphaPacksText = UiText.Of(packs);
                Assert.Contains("alpha-pack.zip", alphaPacksText);
                Assert.DoesNotContain("beta-pack.zip", alphaPacksText);
                Assert.DoesNotContain("shared-pack.zip", alphaPacksText);
                Assert.Equal("alpha", FindNamed<TextBlock>(packs, "ContentInstanceName").Text);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = oldAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    [Fact]
    public void PacksTabSearchesDeletesAndCopiesCurrentInstanceFilesToAnotherInstance()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            MakeInstance(folders.Primary, "alpha");
            MakeInstance(folders.Primary, "beta");

            string alphaDirectory = Path.Combine(folders.Primary, "versions", "alpha");
            string alphaPack = Path.Combine(alphaDirectory, "resourcepacks", "alpha-pack.zip");
            string alphaExtra = Path.Combine(alphaDirectory, "resourcepacks", "alpha-extra.zip");
            string alphaShader = Path.Combine(alphaDirectory, "shaderpacks", "alpha-shader.zip");
            WriteFile(alphaPack);
            WriteFile(alphaExtra);
            WriteFile(alphaShader);
            WriteFile(folders.Primary, "versions", "beta", "resourcepacks", "beta-pack.zip");
            WriteFile(folders.Primary, "resourcepacks", "shared-pack.zip");
            WriteFile(folders.Extra, "versions", "two-a", "resourcepacks", "two-a-pack.zip");
            InstanceCatalog.ClearCaches();

            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            LocalSettings.Current.InstancesActiveTab = 0;
            LocalSettings.Current.SelectedInstanceId = "alpha";
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);
                view.FindControl<TabControl>("DetailTabs")!.SelectedIndex = 7;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);

                ContentControl packs = view.FindControl<ContentControl>("PacksPanel")!;
                Assert.True(packs.IsVisible);
                Assert.NotNull(packs.Content);
                StackPanel listStack = FindNamed<StackPanel>(packs, "ContentListStack");
                Assert.Equal(3, listStack.Children.OfType<Border>().Count());
                string initialText = UiText.Of(packs);
                Assert.Contains("alpha-pack.zip", initialText);
                Assert.Contains("alpha-extra.zip", initialText);
                Assert.Contains("alpha-shader.zip", initialText);
                Assert.DoesNotContain("beta-pack.zip", initialText);
                Assert.DoesNotContain("shared-pack.zip", initialText);
                Assert.DoesNotContain("two-a-pack.zip", initialText);
                TextBlock status = FindNamed<TextBlock>(packs, "ContentStatusText");
                Assert.StartsWith("共 3 个文件", status.Text);

                ComboBox targets = FindNamed<ComboBox>(packs, "CopyTargetCombo");
                string[] labels = targets.Items.Cast<string>().ToArray();
                Assert.Contains("beta", labels);
                Assert.DoesNotContain("alpha", labels);
                Assert.True(targets.IsEnabled);

                TextBox search = FindNamed<TextBox>(packs, "ContentSearchBox");
                search.Text = "shader";
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                Assert.Single(listStack.Children.OfType<Border>());
                Assert.Contains("alpha-shader.zip", UiText.Of(listStack));
                Assert.DoesNotContain("alpha-pack.zip", UiText.Of(listStack));

                search.Text = "no-such-pack";
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                Assert.Empty(listStack.Children.OfType<Border>());
                Assert.Contains("没有找到匹配的文件。", UiText.Of(packs));

                search.Text = string.Empty;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                Assert.Equal(3, listStack.Children.OfType<Border>().Count());

                ComboBox kind = FindNamed<ComboBox>(packs, "PackKindCombo");
                kind.SelectedIndex = 2;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                Assert.Single(listStack.Children.OfType<Border>());
                Assert.Contains("alpha-shader.zip", UiText.Of(listStack));
                Assert.DoesNotContain("alpha-pack.zip", UiText.Of(listStack));

                kind.SelectedIndex = 1;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                Assert.Equal(2, listStack.Children.OfType<Border>().Count());
                Assert.DoesNotContain("alpha-shader.zip", UiText.Of(listStack));
                kind.SelectedIndex = 0;
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);

                // 复制当前实例的 alpha-pack.zip 到 beta；目标下拉不含当前实例。
                targets.SelectedIndex = Array.IndexOf(labels, "beta");
                Assert.True(targets.SelectedIndex >= 0);
                Border copyRow = RowFor(packs, "alpha-pack.zip");
                Button copy = copyRow.GetVisualDescendants().OfType<Button>()
                    .Single(button => UiText.Of(button).Trim() == "复制");
                copy.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                ViewSmokeTests.Relayout(window);
                string copiedPath = Path.Combine(folders.Primary, "versions", "beta", "resourcepacks", "alpha-pack.zip");
                Assert.True(File.Exists(copiedPath), "复制后应在 beta 实例的 resourcepacks 目录看到文件");

                // 删除必须经过确认对话框：点删除时文件还在，确认后才真删并刷新列表。
                string? dialogTitle = null;
                object? dialogContent = null;
                Action<string, object, Control?> handler = (title, content, _) =>
                {
                    dialogTitle = title;
                    dialogContent = content;
                };
                Shell.DialogRequested += handler;
                try
                {
                    Border deleteRow = RowFor(packs, "alpha-extra.zip");
                    Button delete = deleteRow.GetVisualDescendants().OfType<Button>()
                        .Single(button => UiText.Of(button).Trim() == "删除");
                    delete.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    Assert.True(File.Exists(alphaExtra), "打开确认框时不应立即删除文件");
                    Assert.Equal("删除确认", dialogTitle);
                    var dialog = Assert.IsType<StackPanel>(dialogContent);
                    string message = string.Join("\n", dialog.Children.OfType<TextBlock>().Select(block => block.Text));
                    Assert.Contains("alpha-extra.zip", message);
                    Assert.Contains("此操作不可撤销", message);
                    StackPanel footer = dialog.Children.OfType<StackPanel>().Single();
                    Button confirm = footer.Children.OfType<Button>()
                        .Single(button => button.Classes.Contains("dialog-danger"));
                    confirm.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    ViewSmokeTests.Relayout(window);
                }
                finally
                {
                    Shell.DialogRequested -= handler;
                }

                Assert.False(File.Exists(alphaExtra), "确认后应删除 alpha-extra.zip");
                string afterDelete = UiText.Of(packs);
                Assert.DoesNotContain("alpha-extra.zip", afterDelete);
                Assert.Contains("alpha-pack.zip", afterDelete);
                Assert.Equal(2, listStack.Children.OfType<Border>().Count());
                Assert.StartsWith("共 2 个文件", status.Text);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = oldAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    [Fact]
    public void ActiveTabPersistsAcrossReloadAndInvalidLegacyIndexFallsBackToOverview()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            InstanceCatalog.ClearCaches();
            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            try
            {
                // 旧版设置里的 5（管理）仍是原来的管理标签页。
                LocalSettings.Current.InstancesActiveTab = 5;
                LocalSettings.Current.SelectedInstanceId = "one";
                (InstancesView firstView, Window firstWindow) = OpenInstancesWindow();
                try
                {
                    TabControl tabs = firstView.FindControl<TabControl>("DetailTabs")!;
                    Assert.Equal(5, tabs.SelectedIndex);
                    Assert.True(firstView.FindControl<StackPanel>("ManagePanel")!.IsVisible);
                    Assert.False(firstView.FindControl<StackPanel>("OverviewPanel")!.IsVisible);
                    Grid host = firstView.FindControl<Grid>("DetailPanelHost")!;
                    Assert.Same(firstView.FindControl<StackPanel>("ManagePanel"), Assert.Single(host.Children));
                }
                finally
                {
                    firstWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                // 越界旧值不能把页面落进空白：退回概览。
                LocalSettings.Current.InstancesActiveTab = 99;
                (InstancesView secondView, Window secondWindow) = OpenInstancesWindow();
                try
                {
                    TabControl tabs = secondView.FindControl<TabControl>("DetailTabs")!;
                    Assert.Equal(0, tabs.SelectedIndex);
                    Assert.True(secondView.FindControl<StackPanel>("OverviewPanel")!.IsVisible);
                    Assert.False(secondView.FindControl<StackPanel>("ManagePanel")!.IsVisible);
                    Grid host = secondView.FindControl<Grid>("DetailPanelHost")!;
                    Assert.Same(secondView.FindControl<StackPanel>("OverviewPanel"), Assert.Single(host.Children));

                    tabs.SelectedIndex = 6;
                    Dispatcher.UIThread.RunJobs();
                    ViewSmokeTests.Relayout(secondWindow);
                    Assert.Equal(6, LocalSettings.Current.InstancesActiveTab);
                    ContentControl replay = secondView.FindControl<ContentControl>("ReplayPanel")!;
                    Assert.True(replay.IsVisible);
                    Assert.NotNull(replay.Content);
                    Assert.Same(host, replay.Parent);
                    tabs.SelectedIndex = 0;
                    tabs.SelectedIndex = 6;
                    Assert.Equal(2, host.Children.Count);
                    Assert.Same(host, replay.Parent);
                }
                finally
                {
                    secondWindow.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                // 重新打开页面后恢复 Replay 标签页，并再次按当前实例构建内容。
                (InstancesView thirdView, Window thirdWindow) = OpenInstancesWindow();
                try
                {
                    TabControl tabs = thirdView.FindControl<TabControl>("DetailTabs")!;
                    Assert.Equal(6, tabs.SelectedIndex);
                    ContentControl replay = thirdView.FindControl<ContentControl>("ReplayPanel")!;
                    Assert.True(replay.IsVisible);
                    PumpUntil(() => replay.Content is not null, "恢复 Replay 标签页后没有重新构建内容");
                    Assert.Equal("one", FindNamed<TextBlock>(replay, "ContentInstanceName").Text);
                }
                finally
                {
                    thirdWindow.Close();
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

    private static (InstancesView View, Window Window) OpenInstancesWindow()
    {
        var view = new InstancesView();
        var window = new Window { Width = 1400, Height = 900, Content = view };
        Show(window);
        PumpUntilReady(view);
        ViewSmokeTests.Relayout(window);
        return (view, window);
    }

    private static void WaitTabContent(InstancesView view, ContentControl control, string expected, string message)
    {
        try
        {
            PumpUntil(() => control.Content is not null && UiText.Of(control).Contains(expected, StringComparison.Ordinal), message);
        }
        catch (Xunit.Sdk.XunitException)
        {
            throw new Xunit.Sdk.XunitException(
                $"{message}：期望=\"{expected}\" current={view.CurrentInstanceId} 设置选中={LocalSettings.Current.SelectedInstanceId} " +
                $"当前标签={LocalSettings.Current.InstancesActiveTab} 隔离={YamlRead.DefaultVersionIsolation} " +
                $"content={(control.Content?.GetType().Name ?? "null")} text={UiText.Of(control)}");
        }
    }

    [Fact]
    public void ContentTabStartsOnNoInstanceEmptyStateWhenNoInstancesExist()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            Directory.Delete(Path.Combine(folders.Primary, "versions"), recursive: true);
            Directory.Delete(Path.Combine(folders.Extra, "versions"), recursive: true);
            InstanceCatalog.ClearCaches();
            bool oldAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            LocalSettings.Current.InstancesActiveTab = 6;
            LocalSettings.Current.SelectedInstanceId = "one";
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);
                ViewSmokeTests.Relayout(window);
                TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                Assert.Equal(6, tabs.SelectedIndex);
                ContentControl replay = view.FindControl<ContentControl>("ReplayPanel")!;
                Assert.True(replay.IsVisible);
                PumpUntil(() => replay.Content is not null, "没有实例时 Replay 标签页应是可见的空态，而不是空白");
                Assert.Contains("请先选择一个实例。", UiText.Of(replay));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = oldAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    [Fact]
    public void ContentTabRebuildsAfterReturnVersionIsolationToggleAndCurrentInstanceRemoval()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            MakeInstance(folders.Primary, "alpha");
            MakeInstance(folders.Primary, "beta");
            WriteFile(folders.Primary, "versions", "alpha", "resourcepacks", "alpha-pack.zip");
            WriteFile(folders.Primary, "versions", "alpha", "replays", "alpha-replay.mp4");
            WriteFile(folders.Primary, "versions", "beta", "resourcepacks", "beta-pack.zip");
            WriteFile(folders.Primary, "versions", "beta", "replays", "beta-replay.mp4");
            WriteFile(folders.Primary, "resourcepacks", "shared-pack.zip");
            WriteFile(folders.Primary, "replays", "shared-replay.mp4");
            InstanceCatalog.ClearCaches();

            bool oldAnimations = UiAnimations.Enabled;
            bool oldIsolation = YamlRead.DefaultVersionIsolation;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            try
            {
                Assert.True(YamlRead.SaveDefaultVersionIsolation(true));
                InstanceCatalog.ClearCaches();
                LocalSettings.Current.InstancesActiveTab = 7;
                LocalSettings.Current.SelectedInstanceId = "alpha";
                (InstancesView view, Window window) = OpenInstancesWindow();
                try
                {
                    TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                    ContentControl replay = view.FindControl<ContentControl>("ReplayPanel")!;
                    ContentControl packs = view.FindControl<ContentControl>("PacksPanel")!;
                    WaitTabContent(view, packs, "alpha-pack.zip", "进入 Packs 标签页后没有构建当前实例内容");
                    Assert.Equal(7, tabs.SelectedIndex);
                    Assert.Contains("alpha-pack.zip", UiText.Of(packs));
                    Assert.DoesNotContain("beta-pack.zip", UiText.Of(packs));
                    Assert.DoesNotContain("shared-pack.zip", UiText.Of(packs));

                    // 离开实例页会清空内容；回来后按当前实例重新构建，而不是停留在旧控件。
                    ((IRetainedPage)view).DeactivatePage();
                    Assert.Null(replay.Content);
                    Assert.Null(packs.Content);
                    ((IRetainedPage)view).ActivatePage();
                    WaitTabContent(view, packs, "alpha-pack.zip", "返回实例页后没有重建 Packs 标签页");
                    Assert.Contains("alpha-pack.zip", UiText.Of(packs));

                    // 关闭版本隔离：内容根换成共享目录（既有 CollectContentRoots 语义）。
                    ((IRetainedPage)view).DeactivatePage();
                    Assert.True(YamlRead.SaveDefaultVersionIsolation(false));
                    InstanceCatalog.ClearCaches();
                    ((IRetainedPage)view).ActivatePage();
                    WaitTabContent(view, packs, "shared-pack.zip", "切换版本隔离后没有重建 Packs 标签页");
                    string sharedText = UiText.Of(packs);
                    Assert.Contains("shared-pack.zip", sharedText);
                    Assert.DoesNotContain("alpha-pack.zip", sharedText);
                    Assert.DoesNotContain("beta-pack.zip", sharedText);

                    // 恢复隔离，再从 Replay 标签继续：仍归当前实例 alpha 所有。
                    ((IRetainedPage)view).DeactivatePage();
                    Assert.True(YamlRead.SaveDefaultVersionIsolation(true));
                    InstanceCatalog.ClearCaches();
                    ((IRetainedPage)view).ActivatePage();
                    tabs.SelectedIndex = 6;
                    Dispatcher.UIThread.RunJobs();
                    WaitTabContent(view, replay, "alpha-replay.mp4", "切换到 Replay 标签页后没有构建内容");
                    Assert.Contains("alpha-replay.mp4", UiText.Of(replay));
                    Assert.DoesNotContain("beta-replay.mp4", UiText.Of(replay));
                    Assert.DoesNotContain("shared-replay.mp4", UiText.Of(replay));

                    // 删除当前选中的 alpha 后重新扫描：自动回落到 beta，内容跟随新实例。
                    Directory.Delete(Path.Combine(folders.Primary, "versions", "alpha"), recursive: true);
                    InstanceCatalog.ClearCaches();
                    WrapPanel header = view.FindControl<WrapPanel>("HeaderActionsPanel")!;
                    Button rescan = header.Children.OfType<Button>().First();
                    rescan.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    ViewSmokeTests.Relayout(window);
                    Assert.Equal("beta", view.CurrentInstanceId);
                    tabs.SelectedIndex = 7;
                    Dispatcher.UIThread.RunJobs();
                    WaitTabContent(view, packs, "beta-pack.zip", "删除当前实例后 Packs 标签页没有跟随新的选中实例");
                    Assert.DoesNotContain("alpha-pack.zip", UiText.Of(packs));

                    // 删光实例后同一标签页显示可读空态，不保留旧列表。
                    Directory.Delete(Path.Combine(folders.Primary, "versions"), recursive: true);
                    InstanceCatalog.ClearCaches();
                    rescan.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();
                    ViewSmokeTests.Relayout(window);
                    WaitTabContent(view, packs, "请先选择一个实例。", "删除全部实例后 Packs 标签页没有显示无实例空态");
                    Assert.DoesNotContain("beta-pack.zip", UiText.Of(packs));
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
                YamlRead.SaveDefaultVersionIsolation(oldIsolation);
                InstanceCatalog.ClearCaches();
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
            }
        });
    }

    private static void WriteFile(string root, params string[] parts)
    {
        string path = Path.Combine(new[] { root }.Concat(parts).ToArray());
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
    }

    private static void WriteFile(string path)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllText(path, "fixture");
    }

    private static T FindNamed<T>(Visual root, string name) where T : Control =>
        root.GetVisualDescendants().OfType<T>().Single(control => control.Name == name);

    private static Border RowFor(ContentControl panel, string fileName)
    {
        StackPanel list = FindNamed<StackPanel>(panel, "ContentListStack");
        return list.Children.OfType<Border>().Single(row => UiText.Of(row).Contains(fileName, StringComparison.Ordinal));
    }
}
