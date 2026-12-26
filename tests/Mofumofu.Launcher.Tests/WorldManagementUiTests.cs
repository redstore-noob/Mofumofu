using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Worlds;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Worlds;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 存档页界面用例：最近世界 / 存档列表使用真实 WorldMetadata（LevelName、版本、LastPlayed、icon.png），
/// 损坏存档保留在列表里；存档行的详情按钮打开编辑弹窗，保存后写回 level.dat、生成 *_old 备份并刷新列表；
/// 损坏存档只显示原因、被游戏占用的存档拒绝写入并在弹窗内警告。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class WorldManagementUiTests
{
    private static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static IEnumerable<Control> AllControls(Control root)
    {
        yield return root;
        switch (root)
        {
            case Panel panel:
                foreach (Control child in panel.Children)
                {
                    foreach (Control descendant in AllControls(child)) yield return descendant;
                }

                break;
            case Decorator { Child: { } child }:
                foreach (Control descendant in AllControls(child)) yield return descendant;
                break;
            case ContentControl { Content: Control content }:
                foreach (Control descendant in AllControls(content)) yield return descendant;
                break;
        }
    }

    private static string TextOf(Control root) =>
        string.Join("\n", AllControls(root).OfType<TextBlock>().Select(block => block.Text ?? string.Empty));

    private static ItemsControl SelectInstanceAndWaitForWorlds(InstancesView view, Window window, int expectedWorlds)
    {
        ListBox list = view.FindControl<ListBox>("InstanceList")!;
        InstanceInfo one = list.Items.Cast<InstanceInfo>().Single(instance => instance.Id == "one");
        list.SelectedItem = one;
        ItemsControl worldsList = view.FindControl<ItemsControl>("WorldsList")!;
        PumpUntil(() =>
        {
            if (worldsList.ItemCount != expectedWorlds) return false;
            Relayout(window);
            return worldsList.GetVisualDescendants().OfType<TextBlock>().Any();
        }, $"最近世界没有加载出 {expectedWorlds} 个存档");
        Relayout(window);
        return worldsList;
    }

    private static Border OpenWorldsSection(InstancesView view, Window window)
    {
        TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
        tabs.SelectedIndex = 3;
        Dispatcher.UIThread.RunJobs();
        Relayout(window);
        Button worldsTab = view.FindControl<Button>("WorldsSectionTab")!;
        worldsTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        Relayout(window);
        Border panel = view.FindControl<Border>("WorldsSectionPanel")!;
        Assert.True(panel.IsVisible, "存档分段面板应可见");
        return panel;
    }

    private static WorldRow? RowOf(Control control)
    {
        for (Visual? visual = control; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Control { DataContext: WorldRow row }) return row;
        }

        return null;
    }

    private static Button WaitForRowButton(Window window, Control panel, string tooltip, string folderName, string context)
    {
        Button? button = null;
        PumpUntil(() =>
        {
            Relayout(window);
            button = panel.GetVisualDescendants().OfType<Button>()
                .FirstOrDefault(candidate => Equals(ToolTip.GetTip(candidate), tooltip)
                    && RowOf(candidate) is { } row
                    && string.Equals(row.FolderName, folderName, StringComparison.OrdinalIgnoreCase));
            return button is not null;
        }, context + "：存档行没有渲染出目标操作按钮（" + folderName + "）");
        return button!;
    }

    [Fact]
    public void RecentWorldsAndContentListUseRealMetadataAndSurfaceBrokenSaves()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string isolatedSaves = Path.Combine(folders.Primary, "versions", "one", "saves");
            string sharedSaves = Path.Combine(folders.Primary, "saves");
            long oldMs = WorldTestData.UnixMs(2026, 11, 5, 12, 0);
            long newMs = WorldTestData.UnixMs(2026, 12, 21, 18, 45);
            string worldA = WorldTestData.WriteWorld(isolatedSaves, "WorldA", "§aMy Real World §l★", "1.20.1", oldMs,
                icon: WorldTestData.TinyPng);
            string worldB = WorldTestData.WriteWorld(sharedSaves, "WorldB", "Shared World", "1.21", newMs);
            string broken = WorldTestData.WriteBrokenWorld(sharedSaves, "BrokenSave");
            InstanceCatalog.ClearCaches();

            bool previousAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);
                ItemsControl worldsList = SelectInstanceAndWaitForWorlds(view, window, 3);
                ItemsControl contentList = view.FindControl<ItemsControl>("WorldsContentList")!;

                List<WorldRow> rows = worldsList.Items.Cast<WorldRow>().ToList();
                Assert.Equal(3, rows.Count);
                Assert.Equal(rows.Select(row => row.Name), contentList.Items.Cast<WorldRow>().Select(row => row.Name));

                // 有效存档按 LastPlayed 倒序：共享目录里的 Shared World 最新，其次是隔离目录里的真实 LevelName（去掉 § 格式码）。
                Assert.Equal("Shared World", rows[0].Name);
                Assert.Equal("My Real World ★", rows[1].Name);
                Assert.Equal("BrokenSave", rows[2].Name);
                Assert.False(rows[0].IsBroken);
                Assert.False(rows[1].IsBroken);
                Assert.True(rows[2].IsBroken);
                Assert.Equal(worldB, rows[0].FilePath);
                Assert.Equal(worldA, rows[1].FilePath);
                Assert.Equal(broken, rows[2].FilePath);

                // 副标题：真实版本 + 真实 LastPlayed（本地时间）；损坏存档显示原因与兜底修改时间。
                Assert.Contains("1.21", rows[0].Version);
                Assert.Contains(WorldTestData.ExpectedLocalTime(newMs), rows[0].Version);
                Assert.Contains("1.20.1", rows[1].Version);
                Assert.Contains(WorldTestData.ExpectedLocalTime(oldMs), rows[1].Version);
                Assert.Equal("1.20.1", rows[1].VersionName);
                Assert.Equal("§aMy Real World §l★", rows[1].LevelName);
                Assert.Equal(DateTimeOffset.FromUnixTimeMilliseconds(oldMs), rows[1].LastPlayedAt);
                string brokenLabel = L.T("Instances.Worlds.Broken", "存档损坏或无法读取");
                string modifiedLabel = L.T("Instances.Worlds.Modified", "最后修改于 {0}", "x").Replace("x", string.Empty);
                Assert.Contains(brokenLabel, rows[2].Version);
                Assert.Contains(modifiedLabel.Trim(), rows[2].Version);
                Assert.False(string.IsNullOrWhiteSpace(rows[2].Error));
                Assert.Equal(rows[2].Error, rows[2].ToolTipText);

                // 真实 icon.png 被识别并加载到位图；没有图标的存档不给 IconPath。
                Assert.Equal(Path.Combine(worldA, "icon.png"), rows[1].IconPath);
                Assert.True(File.Exists(rows[1].IconPath));
                Assert.Null(rows[0].IconPath);
                Assert.Null(rows[2].IconPath);
                PumpUntil(() =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return worldsList.GetVisualDescendants().OfType<Image>().Any(image => image.Source is not null);
                }, "最近世界没有加载真实 icon.png");

                // 概览列表文字：真实 LevelName、版本、最后修改时间与损坏提示都在；原始 § 格式码不出现。
                string overviewText = UiText.Of(worldsList);
                Assert.Contains("Shared World", overviewText);
                Assert.Contains("My Real World ★", overviewText);
                Assert.Contains("BrokenSave", overviewText);
                Assert.DoesNotContain("§a", overviewText);
                Assert.Contains(modifiedLabel.Trim(), overviewText);
                Assert.Contains(brokenLabel, overviewText);
                Assert.DoesNotContain("上次游玩", UiText.Of(view));
                Assert.DoesNotContain("游玩时间", UiText.Of(view));

                Assert.Equal("3 个", view.FindControl<TextBlock>("WorldContentCount")!.Text);
                Assert.Equal("3 个", view.FindControl<TextBlock>("StatWorlds")!.Text);
                Assert.Contains("3", view.FindControl<TextBlock>("WorldCountText")!.Text);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = previousAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
                InstanceCatalog.ClearCaches();
            }
        });
    }

    [Fact]
    public void WorldDetailsButtonOpensEditorSavesThroughMetadataWithBackupAndRefreshesLists()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string isolatedSaves = Path.Combine(folders.Primary, "versions", "one", "saves");
            string worldDir = WorldTestData.WriteWorld(isolatedSaves, "Editable", "Original Name", "1.20.1",
                WorldTestData.UnixMs(2026, 12, 1, 10, 0), WorldDifficulty.Normal, hardcore: false, cheats: true,
                playerGameMode: (int)WorldGameMode.Creative);
            string levelPath = Path.Combine(worldDir, "level.dat");
            byte[] originalLevel = File.ReadAllBytes(levelPath);
            InstanceCatalog.ClearCaches();

            bool previousAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            try
            {
                Show(window);
                PumpUntilReady(view);
                SelectInstanceAndWaitForWorlds(view, window, 1);

                // 切到「内容」标签的「存档」分段，点存档行的详情按钮。
                TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
                tabs.SelectedIndex = 3;
                Dispatcher.UIThread.RunJobs();
                Relayout(window);
                Button worldsTab = view.FindControl<Button>("WorldsSectionTab")!;
                worldsTab.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Relayout(window);
                Border worldsPanel = view.FindControl<Border>("WorldsSectionPanel")!;
                Assert.True(worldsPanel.IsVisible);

                string detailsTip = L.T("Instances.Worlds.Details", "世界详情与编辑");
                Button? details = null;
                PumpUntil(() =>
                {
                    Relayout(window);
                    details = worldsPanel.GetVisualDescendants().OfType<Button>()
                        .FirstOrDefault(button => Equals(ToolTip.GetTip(button), detailsTip));
                    return details is not null;
                }, "存档行没有渲染出详情 / 编辑按钮");

                string? dialogTitle = null;
                object? dialogContent = null;
                Action<string, object, Control?> dialogHandler = (title, content, _) =>
                {
                    dialogTitle = title;
                    dialogContent = content;
                };
                var toasts = new List<string>();
                Action<string> toastHandler = message => toasts.Add(message);
                Shell.DialogRequested += dialogHandler;
                Shell.ToastRequested += toastHandler;
                try
                {
                    details!.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    Assert.Equal(L.T("Instances.Worlds.Details.Title", "世界详情"), dialogTitle);
                    Control panel = Assert.IsAssignableFrom<Control>(dialogContent);

                    TextBox nameBox = Assert.Single(AllControls(panel).OfType<TextBox>());
                    List<ComboBox> combos = AllControls(panel).OfType<ComboBox>().ToList();
                    List<CheckBox> checks = AllControls(panel).OfType<CheckBox>().ToList();
                    List<Button> buttons = AllControls(panel).OfType<Button>().ToList();
                    Assert.Equal(2, combos.Count);
                    Assert.Equal(2, checks.Count);
                    ComboBox difficultyBox = combos[0];
                    ComboBox gameModeBox = combos[1];
                    CheckBox hardcoreBox = checks[0];
                    CheckBox cheatsBox = checks[1];

                    // 弹窗初值来自 level.dat 的真实元数据，且所有字段都可编辑。
                    Assert.True(nameBox.IsEnabled);
                    Assert.True(difficultyBox.IsEnabled);
                    Assert.True(hardcoreBox.IsEnabled);
                    Assert.True(cheatsBox.IsEnabled);
                    Assert.True(gameModeBox.IsEnabled);
                    Assert.Equal("Original Name", nameBox.Text);
                    Assert.Equal((int)WorldDifficulty.Normal, difficultyBox.SelectedIndex);
                    Assert.Equal((int)WorldGameMode.Creative, gameModeBox.SelectedIndex);
                    Assert.False(hardcoreBox.IsChecked == true);
                    Assert.True(cheatsBox.IsChecked == true);
                    string dialogText = TextOf(panel);
                    Assert.Contains("Editable", dialogText);
                    Assert.Contains("1.20.1", dialogText);
                    Assert.Contains(worldDir, dialogText);

                    // 改名称 / 难度 / 极限 / 作弊 / 玩家模式，然后点保存。
                    nameBox.Text = "Renamed In Dialog";
                    difficultyBox.SelectedIndex = (int)WorldDifficulty.Hard;
                    hardcoreBox.IsChecked = true;
                    cheatsBox.IsChecked = false;
                    gameModeBox.SelectedIndex = (int)WorldGameMode.Survival;
                    Button save = buttons.Single(button => MofuDialog.GetText(button) == L.T("Instances.Worlds.Details.Save", "保存修改"));
                    Assert.Contains(buttons, button => MofuDialog.GetText(button) == L.T("Common.Cancel", "取消"));
                    save.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                    Dispatcher.UIThread.RunJobs();

                    // 落盘结果：真实写回 level.dat，覆盖前原文件备份为 level.dat_old，其它字段保持不动。
                    WorldMetadata reloaded = WorldMetadata.Load(worldDir);
                    Assert.Equal("Renamed In Dialog", reloaded.LevelName);
                    Assert.Equal("Renamed In Dialog", reloaded.DisplayName);
                    Assert.Equal(WorldDifficulty.Hard, reloaded.Difficulty);
                    Assert.True(reloaded.Hardcore);
                    Assert.False(reloaded.AllowCommands);
                    Assert.Equal(WorldGameMode.Survival, reloaded.Player!.GameMode);
                    Assert.Equal("1.20.1", reloaded.VersionName);
                    Assert.Equal(8, reloaded.LevelData.GetInt("SpawnX"));
                    Assert.True(File.Exists(levelPath + "_old"), "保存前应生成 level.dat_old 备份");
                    Assert.Equal(originalLevel, File.ReadAllBytes(levelPath + "_old"));
                    Assert.NotEqual(originalLevel, File.ReadAllBytes(levelPath));

                    // onSaved 回调：toast 提示新名称，并刷新最近世界 / 存档列表。
                    Assert.Contains(toasts, toast => toast.Contains("Renamed In Dialog"));
                    ItemsControl worldsList = view.FindControl<ItemsControl>("WorldsList")!;
                    PumpUntil(() => worldsList.Items.Cast<WorldRow>().Any(row => row.Name == "Renamed In Dialog"),
                        "保存后最近世界列表没有刷新为新的世界名称");
                    WorldRow updated = worldsList.Items.Cast<WorldRow>().Single();
                    Assert.Equal("Renamed In Dialog", updated.Name);
                    Assert.Equal("1.20.1", updated.VersionName);
                    Assert.Contains("1.20.1", updated.Version);
                    Assert.Equal("Renamed In Dialog", view.FindControl<ItemsControl>("WorldsContentList")!.Items.Cast<WorldRow>().Single().Name);
                }
                finally
                {
                    Shell.DialogRequested -= dialogHandler;
                    Shell.ToastRequested -= toastHandler;
                }
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = previousAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
                InstanceCatalog.ClearCaches();
            }
        });
    }

    [Fact]
    public void DetailsDialogShowsBrokenSaveReasonAndRefusesLockedOrInvalidEdits()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            string root = Path.Combine(AppContext.BaseDirectory, "test-data", "world-dialog-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(root);
            try
            {
                // 1) 损坏存档：只显示原因与关闭按钮，没有可编辑控件，Save 不抛异常。
                string brokenDir = WorldTestData.WriteBrokenWorld(root, "Broken");
                int brokenCallbacks = 0;
                WorldDetailsDialog broken = WorldDetailsDialog.Create(brokenDir, _ => brokenCallbacks++);
                Assert.False(broken.Loaded);
                Assert.False(string.IsNullOrWhiteSpace(broken.LoadError));
                Assert.Null(broken.NameBox);
                Assert.Null(broken.DifficultyBox);
                Assert.Null(broken.HardcoreBox);
                Assert.Null(broken.CheatsBox);
                Assert.Null(broken.GameModeBox);
                Assert.Null(broken.SaveButton);
                Assert.NotNull(broken.CloseButton);
                Assert.Contains(broken.LoadError!, TextOf(broken.Panel));
                Assert.False(broken.Save());
                Assert.Equal(0, brokenCallbacks);

                // 2) 被游戏占用：拒绝保存，弹窗内显示占用警告；文件不被修改，也不产生备份。
                string lockedDir = WorldTestData.WriteWorld(root, "Locked", "Locked World", "1.20.1", WorldTestData.UnixMs(2026, 12, 1, 10, 0),
                    WorldDifficulty.Normal, hardcore: false, cheats: true);
                byte[] lockedOriginal = File.ReadAllBytes(Path.Combine(lockedDir, "level.dat"));
                int lockedCallbacks = 0;
                using (WorldLock held = WorldLock.TryAcquire(lockedDir) ?? throw new InvalidOperationException("测试应能持有存档锁"))
                {
                    WorldDetailsDialog dialog = WorldDetailsDialog.Create(lockedDir, _ => lockedCallbacks++);
                    Assert.True(dialog.Loaded);
                    Assert.NotNull(dialog.NameBox);
                    Assert.NotNull(dialog.DifficultyBox);
                    Assert.NotNull(dialog.HardcoreBox);
                    Assert.NotNull(dialog.CheatsBox);
                    Assert.NotNull(dialog.GameModeBox);
                    Assert.NotNull(dialog.SaveButton);
                    Assert.True(dialog.NameBox!.IsEnabled);
                    dialog.NameBox.Text = "Changed While Locked";
                    dialog.DifficultyBox!.SelectedIndex = (int)WorldDifficulty.Hard;
                    dialog.HardcoreBox!.IsChecked = true;
                    dialog.CheatsBox!.IsChecked = false;
                    dialog.GameModeBox!.SelectedIndex = (int)WorldGameMode.Survival;

                    Assert.False(dialog.Save());
                    Assert.Equal(0, lockedCallbacks);
                    Assert.True(dialog.StatusText.IsVisible);
                    Assert.Equal(
                        L.T("Instances.Worlds.LockedWarning", "存档「{0}」正被运行中的游戏占用，请先退出游戏后再操作。", "Locked World"),
                        dialog.StatusText.Text);
                    Assert.Equal(lockedOriginal, File.ReadAllBytes(Path.Combine(lockedDir, "level.dat")));
                    Assert.False(File.Exists(Path.Combine(lockedDir, "level.dat_old")));
                }

                // 3) 名称为空：拒绝保存并提示；4) 没有改动：不写盘、不产生备份。
                string editableDir = WorldTestData.WriteWorld(root, "Editable", "Editable World", "1.20.1", WorldTestData.UnixMs(2026, 12, 1, 10, 0),
                    WorldDifficulty.Normal, hardcore: false, cheats: true);
                string editableLevel = Path.Combine(editableDir, "level.dat");
                byte[] editableOriginal = File.ReadAllBytes(editableLevel);
                int editableCallbacks = 0;
                WorldDetailsDialog editable = WorldDetailsDialog.Create(editableDir, _ => editableCallbacks++);
                Assert.True(editable.Loaded);
                Assert.NotNull(editable.NameBox);
                Assert.Equal("Editable World", editable.NameBox!.Text);
                Assert.NotNull(editable.SaveButton);
                editable.NameBox.Text = "   ";
                Assert.False(editable.Save());
                Assert.True(editable.StatusText.IsVisible);
                Assert.Contains("不能为空", editable.StatusText.Text);
                Assert.Equal(editableOriginal, File.ReadAllBytes(editableLevel));
                Assert.False(File.Exists(editableLevel + "_old"));

                editable.NameBox.Text = "Editable World";
                Assert.False(editable.Save());
                Assert.True(editable.StatusText.IsVisible);
                Assert.Equal(L.T("Instances.Worlds.Details.NoChanges", "没有需要保存的修改。"), editable.StatusText.Text);
                Assert.Equal(0, editableCallbacks);
                Assert.Equal(editableOriginal, File.ReadAllBytes(editableLevel));
                Assert.False(File.Exists(editableLevel + "_old"));

                // 5) 只改名称：写回并生成备份，回调收到写入 / 备份文件列表。
                editable.NameBox.Text = "Only Renamed";
                Assert.True(editable.Save());
                Assert.Equal(1, editableCallbacks);
                Assert.Equal("Only Renamed", WorldMetadata.Load(editableDir).LevelName);
                Assert.True(File.Exists(editableLevel + "_old"));
                Assert.Equal(editableOriginal, File.ReadAllBytes(editableLevel + "_old"));
                Assert.True(editable.StatusText.IsVisible);
                Assert.Equal(L.T("Instances.Worlds.Details.SavedState", "已保存，原文件已备份为 *_old。"), editable.StatusText.Text);
            }
            finally
            {
                try
                {
                    if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        });
    }

    [Fact]
    public void BackupButtonCopiesDatedWorldWithoutSessionLockAndWarnsWhileLocked()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string isolatedSaves = Path.Combine(folders.Primary, "versions", "one", "saves");
            string worldDir = WorldTestData.WriteWorld(isolatedSaves, "BackupWorld", "Backup World", "1.20.1", WorldTestData.UnixMs(2026, 12, 1, 10, 0));
            WorldTestData.WriteRegion(worldDir);
            WorldTestData.WriteSessionLock(worldDir);
            InstanceCatalog.ClearCaches();

            bool previousAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            WorldLock? held = null;
            string backupTip = L.T("Instances.Worlds.Backup", "备份存档（复制一份带日期的副本）");
            string exportTip = L.T("Instances.Worlds.Export", "导出为 ZIP");
            string lockedToast = L.T("Instances.Worlds.LockedWarning", "存档「{0}」正被运行中的游戏占用，请先退出游戏后再操作。", "Backup World");
            var toasts = new List<string>();
            Action<string> toastHandler = message => toasts.Add(message);
            try
            {
                Show(window);
                PumpUntilReady(view);
                SelectInstanceAndWaitForWorlds(view, window, 1);
                Border panel = OpenWorldsSection(view, window);
                Shell.ToastRequested += toastHandler;

                // 1) 未占用：备份按钮创建带日期的兄弟副本，跳过 session.lock，并刷新最近世界 / 存档列表。
                Button backup = WaitForRowButton(window, panel, backupTip, "BackupWorld", "备份");
                backup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                string backupDir = Assert.Single(Directory.GetDirectories(isolatedSaves, "BackupWorld copy *"));
                Assert.True(File.Exists(Path.Combine(backupDir, "level.dat")));
                Assert.True(File.Exists(Path.Combine(backupDir, "region", "r.0.0.mca")));
                Assert.False(File.Exists(Path.Combine(backupDir, "session.lock")), "备份副本不应包含 session.lock");
                Assert.Contains(toasts, toast => toast.Contains(Path.GetFileName(backupDir)));
                ItemsControl recentList = view.FindControl<ItemsControl>("WorldsList")!;
                PumpUntil(() => recentList.ItemCount == 2, "备份后最近世界没有刷新出副本");
                Assert.Contains(recentList.Items.Cast<WorldRow>(), row => row.FolderName == Path.GetFileName(backupDir));

                // 2) 被游戏占用：点备份 / 导出都直接提示占用警告；不产生新副本，导出也不会走到文件选择器。
                held = WorldLock.TryAcquire(worldDir) ?? throw new InvalidOperationException("测试应能持有存档锁");
                toasts.Clear();
                backup = WaitForRowButton(window, panel, backupTip, "BackupWorld", "占用时备份");
                backup.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(lockedToast, toasts);
                Assert.Single(Directory.GetDirectories(isolatedSaves, "BackupWorld copy *"));

                toasts.Clear();
                Button export = WaitForRowButton(window, panel, exportTip, "BackupWorld", "占用时导出");
                export.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                Assert.Contains(lockedToast, toasts);
                Assert.Empty(Directory.GetFiles(isolatedSaves, "*.zip", SearchOption.AllDirectories));
                Assert.True(Directory.Exists(worldDir), "占用提示不应影响原存档");
            }
            finally
            {
                held?.Dispose();
                Shell.ToastRequested -= toastHandler;
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = previousAnimations;
                LocalSettings.Current.InstancesActiveTab = oldTab;
                LocalSettings.Current.SelectedInstanceId = oldSelected;
                InstanceCatalog.ClearCaches();
            }
        });
    }
}
