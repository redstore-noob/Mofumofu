using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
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
/// 存档删除（补 world-ui 缺失的删除能力）：
/// 服务层——必须明确确认、只删 saves 根目录下的直接子目录、伪造文件夹名不能逃逸、被占用时拒绝、解锁后可删；
/// 界面层——行上的删除按钮只打开确认弹窗、取消不删除、确认后删除并刷新列表与计数、占用时弹窗内提示并在解锁后重试成功；
/// 以及 Neko / OreUI 两种界面风格下存档分段与删除 / 编辑操作都能正常渲染。
/// </summary>
public sealed class WorldManagementDeletionServiceTests : IDisposable
{
    private readonly string _root;

    public WorldManagementDeletionServiceTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "world-delete-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string Saves(string name = "saves")
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void DeleteNeedsExplicitConfirmationAndRemovesOnlyTheTargetWorld()
    {
        string saves = Saves();
        string keep = WorldTestData.WriteWorld(saves, "KeepMe", "Keep Me");
        string target = WorldTestData.WriteWorld(saves, "DeleteMe", "Delete Me");
        WorldTestData.WriteRegion(target);
        // 残留的 session.lock（没有进程持有 OS 锁）不应阻止删除。
        WorldTestData.WriteSessionLock(target);
        string outside = Path.Combine(_root, "outside-sentinel");
        Directory.CreateDirectory(outside);
        string sentinel = Path.Combine(outside, "keep.txt");
        File.WriteAllText(sentinel, "do not delete");

        // 未确认：拒绝，任何文件都不动。
        WorldDeleteResult refused = WorldDeletion.Delete(saves, "DeleteMe", confirmed: false);
        Assert.False(refused.Success);
        Assert.Equal(WorldDeleteStatus.NotConfirmed, refused.Status);
        Assert.True(Directory.Exists(target), "未确认时不应删除存档目录");
        Assert.True(File.Exists(Path.Combine(target, "level.dat")));
        Assert.True(File.Exists(Path.Combine(target, "region", "r.0.0.mca")));

        // 明确确认：只删目标目录，兄弟存档、saves 根目录与外部哨兵文件都保留。
        WorldDeleteResult deleted = WorldDeletion.Delete(saves, "DeleteMe", confirmed: true);
        Assert.True(deleted.Success, "确认后应成功删除：" + deleted.Status + " / " + deleted.Error);
        Assert.Equal(WorldDeleteStatus.Deleted, deleted.Status);
        Assert.False(Directory.Exists(target), "目标存档目录应被完整删除");
        Assert.True(Directory.Exists(saves), "saves 根目录本身不能被删除");
        Assert.True(Directory.Exists(keep), "其它存档不应受影响");
        Assert.True(File.Exists(Path.Combine(keep, "level.dat")));
        Assert.True(File.Exists(sentinel), "saves 目录之外的哨兵文件不应被触碰");

        // 再删一次：报告 NotFound 而不是抛异常。
        Assert.Equal(WorldDeleteStatus.NotFound, WorldDeletion.Delete(saves, "DeleteMe", confirmed: true).Status);
    }

    [Fact]
    public void CraftedFolderNamesCannotEscapeTheSavesDirectory()
    {
        string saves = Saves();
        string safeWorld = WorldTestData.WriteWorld(saves, "SafeWorld", "Safe World");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        string sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        string sibling = Path.Combine(_root, "SiblingWorld");
        Directory.CreateDirectory(sibling);
        string siblingSentinel = Path.Combine(sibling, "sentinel.txt");
        File.WriteAllText(siblingSentinel, "keep");

        string bs = "\\";
        string[] crafted =
        [
            "", " ", "..", ".", "../outside", ".." + bs + "outside",
            "sub/../../outside", "sub" + bs + ".." + bs + ".." + bs + "outside",
            sibling, "/etc/passwd", "C:" + bs + "Windows",
            "SiblingWorld/../SiblingWorld", "SafeWorld/..", "SafeWorld/../SiblingWorld",
            "SafeWorld ", " SafeWorld", "SafeWorld.", "SafeWorld:stream",
            ".." + bs + ".." + bs + "SiblingWorld", "a" + (char)0 + "b",
        ];

        foreach (string folderName in crafted)
        {
            WorldDeleteResult result = WorldDeletion.Delete(saves, folderName, confirmed: true);
            Assert.False(result.Success, "伪造的文件夹名不应删除任何东西：" + folderName);
            Assert.Contains(result.Status, new[]
            {
                WorldDeleteStatus.InvalidFolderName,
                WorldDeleteStatus.OutsideSavesDirectory,
                WorldDeleteStatus.NotFound,
            });
            Assert.True(Directory.Exists(outside), "saves 外目录应完好：" + folderName);
            Assert.True(File.Exists(sentinel), "saves 外哨兵文件应完好：" + folderName);
            Assert.True(Directory.Exists(sibling), "saves 外同名目录应完好：" + folderName);
            Assert.True(File.Exists(siblingSentinel), "saves 外同名目录哨兵应完好：" + folderName);
            Assert.True(Directory.Exists(safeWorld), "saves 内正常存档应完好：" + folderName);
            Assert.True(File.Exists(Path.Combine(safeWorld, "level.dat")));
        }

        // 合法单段名照常解析；规范化结果就是 saves 下的直接子目录。
        Assert.True(WorldDeletion.TryResolveWorldDirectory(saves, "SafeWorld", out string resolved, out _));
        Assert.Equal(Path.TrimEndingDirectorySeparator(Path.GetFullPath(safeWorld)), resolved);
        Assert.True(WorldDeletion.IsSafeSingleSegment("My World (2)"));
        Assert.False(WorldDeletion.IsSafeSingleSegment(".."));
        Assert.False(WorldDeletion.IsSafeSingleSegment("a" + bs + "b"));
        Assert.False(WorldDeletion.IsSafeSingleSegment("../SafeWorld"));
        Assert.False(WorldDeletion.IsSafeSingleSegment("C:relative"));
    }

    [Fact]
    public void DeleteRefusesWorldLockedByTheLauncherAndSucceedsAfterRelease()
    {
        string saves = Saves();
        string locked = WorldTestData.WriteWorld(saves, "LockedWorld", "Locked World");

        WorldLock? held = WorldLock.TryAcquire(locked);
        Assert.NotNull(held);
        try
        {
            Assert.True(WorldLock.IsLocked(locked));
            WorldDeleteResult refused = WorldDeletion.Delete(saves, "LockedWorld", confirmed: true);
            Assert.False(refused.Success);
            Assert.Equal(WorldDeleteStatus.Locked, refused.Status);
            Assert.True(Directory.Exists(locked), "存档被占用时不应删除");
            Assert.True(File.Exists(Path.Combine(locked, "level.dat")));
        }
        finally
        {
            held!.Dispose();
        }

        Assert.False(WorldLock.IsLocked(locked));
        WorldDeleteResult deleted = WorldDeletion.Delete(saves, "LockedWorld", confirmed: true);
        Assert.True(deleted.Success, "解锁后应可删除：" + deleted.Status);
        Assert.False(Directory.Exists(locked));
    }

    [Fact]
    public void DeleteRefusesWorldLockedByAnotherFileHandle()
    {
        // 只有 Windows / Linux 的 FileStream.Lock 能可靠探测到另一个句柄持有的 session.lock；macOS 上核心锁本身退化。
        if (OperatingSystem.IsMacOS()) return;

        string saves = Saves();
        string locked = WorldTestData.WriteWorld(saves, "RunningWorld", "Running World");
        string lockPath = Path.Combine(locked, WorldLock.SessionLockFileName);
        using (FileStream stream = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            stream.Lock(0, 1);
            try
            {
                WorldDeleteResult refused = WorldDeletion.Delete(saves, "RunningWorld", confirmed: true);
                Assert.False(refused.Success);
                Assert.Equal(WorldDeleteStatus.Locked, refused.Status);
                Assert.True(Directory.Exists(locked), "被其它句柄占用的存档不应删除");
                Assert.True(File.Exists(Path.Combine(locked, "level.dat")));
            }
            finally
            {
                stream.Unlock(0, 1);
            }
        }

        Assert.True(WorldDeletion.Delete(saves, "RunningWorld", confirmed: true).Success);
        Assert.False(Directory.Exists(locked));
    }

    [Fact]
    public void DeleteRefusesReparsePointThatRedirectsOutsideSaves()
    {
        string saves = Saves();
        string outside = Path.Combine(_root, "outside-target");
        Directory.CreateDirectory(outside);
        string sentinel = Path.Combine(outside, "sentinel.txt");
        File.WriteAllText(sentinel, "keep");
        string link = Path.Combine(saves, "LinkedWorld");
        try
        {
            Directory.CreateSymbolicLink(link, outside);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or PlatformNotSupportedException)
        {
            // 环境不允许创建符号链接（如 Windows 未开启开发者模式）：跳过链接场景。
            return;
        }

        try
        {
            WorldDeleteResult result = WorldDeletion.Delete(saves, "LinkedWorld", confirmed: true);
            Assert.False(result.Success, "指向 saves 外部的符号链接不应被当作存档删除");
            Assert.True(result.Status is WorldDeleteStatus.OutsideSavesDirectory or WorldDeleteStatus.InvalidFolderName,
                "意外状态：" + result.Status);
            Assert.True(File.Exists(sentinel), "链接指向的外部目录内容不应被删除");
            Assert.True(Directory.Exists(outside));
        }
        finally
        {
            try
            {
                if (Directory.Exists(link)) Directory.Delete(link);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public void DeleteMissingWorldOrMissingSavesRootReportsNotFound()
    {
        string saves = Saves();
        Assert.Equal(WorldDeleteStatus.NotFound, WorldDeletion.Delete(saves, "GhostWorld", confirmed: true).Status);
        string missingRoot = Path.Combine(_root, "not-here");
        Assert.Equal(WorldDeleteStatus.NotFound, WorldDeletion.Delete(missingRoot, "GhostWorld", confirmed: true).Status);
        Assert.False(Directory.Exists(missingRoot), "解析/删除失败不应顺手创建目录");
    }

    [Fact]
    public void WorldRowsListGameModeDifficultyAndHardcoreInTheSubtitle()
    {
        string saves = Saves();
        WorldTestData.WriteWorld(saves, "CreativeWorld", "Creative World",
            difficulty: WorldDifficulty.Normal, hardcore: false, cheats: true, playerGameMode: (int)WorldGameMode.Creative);
        WorldTestData.WriteWorld(saves, "HardcoreWorld", "Hardcore World",
            difficulty: WorldDifficulty.Hard, hardcore: true, cheats: false, playerGameMode: (int)WorldGameMode.Survival);
        WorldTestData.WriteWorld(saves, "NoPlayerWorld", "No Player World",
            difficulty: WorldDifficulty.Easy, hardcore: false, playerGameMode: 0, withPlayer: false);

        List<WorldRow> rows = WorldRowFactory.Create(WorldManagement.Scan(saves));
        Assert.Equal(3, rows.Count);

        string survival = L.T("Instances.Worlds.GameMode.Survival", "生存");
        string creative = L.T("Instances.Worlds.GameMode.Creative", "创造");
        string easy = L.T("Instances.Worlds.Difficulty.Easy", "简单");
        string normal = L.T("Instances.Worlds.Difficulty.Normal", "普通");
        string hard = L.T("Instances.Worlds.Difficulty.Hard", "困难");
        string hardcoreLabel = L.T("Instances.Worlds.Details.Hardcore", "极限模式");

        WorldRow creativeRow = rows.Single(row => row.FolderName == "CreativeWorld");
        Assert.Equal(WorldGameMode.Creative, creativeRow.GameMode);
        Assert.Equal(WorldDifficulty.Normal, creativeRow.Difficulty);
        Assert.False(creativeRow.IsHardcore);
        Assert.Contains("1.20.1", creativeRow.Version);
        Assert.Contains(creative, creativeRow.Version);
        Assert.Contains(normal, creativeRow.Version);
        Assert.DoesNotContain(hardcoreLabel, creativeRow.Version);
        Assert.Contains(L.T("Instances.Worlds.Modified", "最后修改于 {0}", "x").Replace("x", string.Empty).Trim(), creativeRow.Version);

        WorldRow hardcoreRow = rows.Single(row => row.FolderName == "HardcoreWorld");
        Assert.Equal(WorldGameMode.Survival, hardcoreRow.GameMode);
        Assert.Equal(WorldDifficulty.Hard, hardcoreRow.Difficulty);
        Assert.True(hardcoreRow.IsHardcore);
        Assert.Contains(survival, hardcoreRow.Version);
        Assert.Contains(hard, hardcoreRow.Version);
        Assert.Contains(hardcoreLabel, hardcoreRow.Version);

        // 没有可识别玩家档案的存档不猜游戏模式，但难度仍照常显示。
        WorldRow noPlayerRow = rows.Single(row => row.FolderName == "NoPlayerWorld");
        Assert.Null(noPlayerRow.GameMode);
        Assert.Equal(WorldDifficulty.Easy, noPlayerRow.Difficulty);
        Assert.DoesNotContain(survival, noPlayerRow.Version);
        Assert.DoesNotContain(creative, noPlayerRow.Version);
        Assert.Contains(easy, noPlayerRow.Version);
        Assert.DoesNotContain(hardcoreLabel, noPlayerRow.Version);
    }
}

[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class WorldManagementDeleteUiTests
{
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

    private static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Button button)
    {
        button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
    }

    private static WorldRow? RowOf(Control control)
    {
        for (Visual? visual = control; visual is not null; visual = visual.GetVisualParent())
        {
            if (visual is Control { DataContext: WorldRow row }) return row;
        }

        return null;
    }

    private static Button? FindRowButton(Control root, string tooltip, string folderName)
    {
        foreach (Button button in root.GetVisualDescendants().OfType<Button>())
        {
            if (!Equals(ToolTip.GetTip(button), tooltip)) continue;
            WorldRow? row = RowOf(button);
            if (row is not null && string.Equals(row.FolderName, folderName, StringComparison.OrdinalIgnoreCase)) return button;
        }

        return null;
    }

    private static List<Button> ButtonsOf(Control root) => AllControls(root).OfType<Button>().ToList();

    private static ItemsControl SelectOneInstance(InstancesView view, Window window, int expectedWorlds, string label = "")
    {
        ListBox list = view.FindControl<ListBox>("InstanceList")!;
        List<InstanceInfo> instances = list.Items.Cast<InstanceInfo>().ToList();
        InstanceInfo one = instances.Single(instance => instance.Id == "one");
        list.SelectedItem = one;
        ItemsControl worldsList = view.FindControl<ItemsControl>("WorldsList")!;
        PumpUntil(() =>
        {
            if (worldsList.ItemCount != expectedWorlds) return false;
            Relayout(window);
            return worldsList.GetVisualDescendants().OfType<TextBlock>().Any();
        }, label + " 最近世界没有加载出 " + expectedWorlds + " 个存档（实际 " + worldsList.ItemCount + " 个，当前实例 "
            + (view.CurrentInstanceId ?? "null") + "，选中 " + (list.SelectedItem as InstanceInfo)?.Id + "，实例数 " + instances.Count + "）");
        Relayout(window);
        return worldsList;
    }

    private static Border OpenWorldsSection(InstancesView view, Window window)
    {
        TabControl tabs = view.FindControl<TabControl>("DetailTabs")!;
        tabs.SelectedIndex = 3;
        Dispatcher.UIThread.RunJobs();
        Relayout(window);
        Click(view.FindControl<Button>("WorldsSectionTab")!);
        Relayout(window);
        Border panel = view.FindControl<Border>("WorldsSectionPanel")!;
        Assert.True(panel.IsVisible, "存档分段面板应可见");
        return panel;
    }

    private static Button WaitForRowButton(Window window, Border panel, string tooltip, string folderName, string context)
    {
        Button? button = null;
        PumpUntil(() =>
        {
            Relayout(window);
            button = FindRowButton(panel, tooltip, folderName);
            return button is not null;
        }, context + "：存档行没有渲染出目标操作按钮（" + folderName + "）");
        return button!;
    }

    [Fact]
    public void DeleteRowButtonOpensConfirmationCancelsSafelyAndDeletesOnlyAfterConfirm()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string isolatedSaves = Path.Combine(folders.Primary, "versions", "one", "saves");
            string keepDir = WorldTestData.WriteWorld(isolatedSaves, "KeepMe", "Keep Me");
            string cancelDir = WorldTestData.WriteWorld(isolatedSaves, "CancelMe", "Cancel Me");
            string deleteDir = WorldTestData.WriteWorld(isolatedSaves, "DeleteMe", "Delete Me");
            WorldTestData.WriteRegion(deleteDir);
            InstanceCatalog.ClearCaches();

            bool previousAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };

            string deleteTip = L.T("World.Delete.Title", "删除存档");
            string confirmText = L.T("World.Delete.Confirm", "删除存档");
            string cancelText = L.T("World.Delete.Cancel", "取消");

            string? dialogTitle = null;
            object? dialogContent = null;
            Action<string, object, Control?> dialogHandler = (title, content, _) =>
            {
                dialogTitle = title;
                dialogContent = content;
            };
            var toasts = new List<string>();
            Action<string> toastHandler = message => toasts.Add(message);

            try
            {
                Show(window);
                PumpUntilReady(view);
                SelectOneInstance(view, window, 3);
                Border panel = OpenWorldsSection(view, window);

                // 三个存档行都应渲染删除按钮（与详情 / 回退 / 备份 / 导出 / 打开文件夹并列）。
                PumpUntil(() =>
                {
                    Relayout(window);
                    return panel.GetVisualDescendants().OfType<Button>()
                        .Count(button => Equals(ToolTip.GetTip(button), deleteTip)) == 3;
                }, "三个存档行没有各自渲染删除按钮");

                Shell.DialogRequested += dialogHandler;
                Shell.ToastRequested += toastHandler;

                // 1) 点行上的删除按钮：只弹出确认框，不删除任何文件。
                Click(WaitForRowButton(window, panel, deleteTip, "CancelMe", "取消分支"));
                Assert.Equal(deleteTip, dialogTitle);
                StackPanel cancelPanel = Assert.IsType<StackPanel>(dialogContent);
                string cancelDialogText = TextOf(cancelPanel);
                Assert.Contains("Cancel Me", cancelDialogText);
                Assert.Contains("CancelMe", cancelDialogText);
                Assert.Contains(cancelDir, cancelDialogText);
                Assert.Contains(L.T("World.Delete.Hint", "hint"), cancelDialogText);
                Assert.True(Directory.Exists(cancelDir), "只点行上的删除按钮不应直接删除存档");

                // 2) 点取消：不删除、不弹成功提示。
                Button cancel = ButtonsOf(cancelPanel).Single(button => MofuDialog.GetText(button) == cancelText);
                Assert.Contains(ButtonsOf(cancelPanel), button => MofuDialog.GetText(button) == confirmText);
                Click(cancel);
                Assert.True(Directory.Exists(cancelDir), "取消确认后不应删除存档");
                Assert.Empty(toasts);

                // 3) 再点删除并点确认：删除目标存档、刷新列表与计数，其它存档与根目录保留。
                dialogTitle = null;
                dialogContent = null;
                Click(WaitForRowButton(window, panel, deleteTip, "DeleteMe", "确认分支"));
                Assert.Equal(deleteTip, dialogTitle);
                StackPanel confirmPanel = Assert.IsType<StackPanel>(dialogContent);
                string confirmDialogText = TextOf(confirmPanel);
                Assert.Contains("Delete Me", confirmDialogText);
                Assert.Contains("DeleteMe", confirmDialogText);
                Assert.Contains(deleteDir, confirmDialogText);
                Assert.True(Directory.Exists(deleteDir), "确认之前不应删除存档");

                Button confirm = ButtonsOf(confirmPanel).Single(button => MofuDialog.GetText(button) == confirmText);
                Click(confirm);

                Assert.False(Directory.Exists(deleteDir), "确认后应删除目标存档目录");
                Assert.True(Directory.Exists(keepDir), "其它存档不应受影响");
                Assert.True(Directory.Exists(cancelDir), "取消过删除的存档不应受影响");
                Assert.True(File.Exists(Path.Combine(keepDir, "level.dat")));
                Assert.True(File.Exists(Path.Combine(cancelDir, "level.dat")));
                Assert.Contains(toasts, toast => toast.Contains("Delete Me"));
                Assert.DoesNotContain(toasts, toast => toast.Contains("Cancel Me"));

                ItemsControl contentList = view.FindControl<ItemsControl>("WorldsContentList")!;
                ItemsControl recentList = view.FindControl<ItemsControl>("WorldsList")!;
                PumpUntil(() =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return contentList.Items.Cast<WorldRow>().Count() == 2 && recentList.ItemCount == 2;
                }, "删除后存档列表 / 最近世界没有刷新");
                Assert.DoesNotContain(contentList.Items.Cast<WorldRow>(), row => row.FolderName == "DeleteMe");
                Assert.Contains(contentList.Items.Cast<WorldRow>(), row => row.FolderName == "KeepMe");
                Assert.Contains(contentList.Items.Cast<WorldRow>(), row => row.FolderName == "CancelMe");
                Assert.Equal("2 个", view.FindControl<TextBlock>("WorldContentCount")!.Text);
            }
            finally
            {
                Shell.DialogRequested -= dialogHandler;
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

    [Fact]
    public void DeleteDialogRefusesLockedWorldThenSucceedsAfterTheGameReleasesIt()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string isolatedSaves = Path.Combine(folders.Primary, "versions", "one", "saves");
            string lockedDir = WorldTestData.WriteWorld(isolatedSaves, "LockedWorld", "Locked World");
            string freeDir = WorldTestData.WriteWorld(isolatedSaves, "FreeWorld", "Free World");
            InstanceCatalog.ClearCaches();

            bool previousAnimations = UiAnimations.Enabled;
            int oldTab = LocalSettings.Current.InstancesActiveTab;
            string oldSelected = LocalSettings.Current.SelectedInstanceId;
            UiAnimations.Enabled = false;
            var view = new InstancesView();
            var window = new Window { Width = 1400, Height = 900, Content = view };
            WorldLock? held = null;

            string deleteTip = L.T("World.Delete.Title", "删除存档");
            string confirmText = L.T("World.Delete.Confirm", "删除存档");
            string lockedInline = L.T("World.Delete.LockedInline", "这个存档当前正被运行中的游戏占用，请先退出游戏后再删除。");
            string lockedMessage = L.T("World.Delete.Locked", "存档「{0}」正被运行中的游戏占用，请先退出游戏后再删除。", "Locked World");

            string? dialogTitle = null;
            object? dialogContent = null;
            Action<string, object, Control?> dialogHandler = (title, content, _) =>
            {
                dialogTitle = title;
                dialogContent = content;
            };
            var toasts = new List<string>();
            Action<string> toastHandler = message => toasts.Add(message);

            try
            {
                held = WorldLock.TryAcquire(lockedDir);
                Assert.NotNull(held);

                Show(window);
                PumpUntilReady(view);
                SelectOneInstance(view, window, 2);
                Border panel = OpenWorldsSection(view, window);

                // 占用状态在扫描时就能看出来：存档行带「游戏运行中」标记。
                List<WorldRow> rows = view.FindControl<ItemsControl>("WorldsContentList")!.Items.Cast<WorldRow>().ToList();
                Assert.True(rows.Single(row => row.FolderName == "LockedWorld").IsLocked);
                Assert.False(rows.Single(row => row.FolderName == "FreeWorld").IsLocked);

                Shell.DialogRequested += dialogHandler;
                Shell.ToastRequested += toastHandler;

                Click(WaitForRowButton(window, panel, deleteTip, "LockedWorld", "占用存档"));
                Assert.Equal(deleteTip, dialogTitle);
                StackPanel dialogPanel = Assert.IsType<StackPanel>(dialogContent);
                Assert.Contains(lockedInline, TextOf(dialogPanel));
                Button confirm = ButtonsOf(dialogPanel).Single(button => MofuDialog.GetText(button) == confirmText);

                // 1) 游戏仍占用：点确认也必须拒绝，目录与文件完好，弹窗保持打开并显示原因。
                Click(confirm);
                Assert.True(Directory.Exists(lockedDir), "存档被游戏占用时不应删除");
                Assert.True(File.Exists(Path.Combine(lockedDir, "level.dat")));
                Assert.Contains(lockedMessage, TextOf(dialogPanel));
                Assert.Empty(toasts);
                Assert.Equal(2, view.FindControl<ItemsControl>("WorldsContentList")!.ItemCount);

                // 2) 退出游戏（释放锁）后再次点确认：同一个弹窗里重试成功。
                held.Dispose();
                held = null;
                Assert.False(WorldLock.IsLocked(lockedDir));
                Click(confirm);

                Assert.False(Directory.Exists(lockedDir), "解锁后确认应删除存档");
                Assert.True(Directory.Exists(freeDir), "其它存档不应受影响");
                Assert.True(File.Exists(Path.Combine(freeDir, "level.dat")));
                Assert.Contains(toasts, toast => toast.Contains("Locked World"));
                PumpUntil(() =>
                {
                    Dispatcher.UIThread.RunJobs();
                    return view.FindControl<ItemsControl>("WorldsContentList")!.Items.Cast<WorldRow>().Count() == 1;
                }, "解锁删除后存档列表没有刷新");
                Assert.Equal("1 个", view.FindControl<TextBlock>("WorldContentCount")!.Text);
            }
            finally
            {
                held?.Dispose();
                Shell.DialogRequested -= dialogHandler;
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

    [Fact]
    public void WorldsSectionAndDeleteActionRenderInBothNekoAndOreUiStyles()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();
            string isolatedSaves = Path.Combine(folders.Primary, "versions", "one", "saves");
            WorldTestData.WriteWorld(isolatedSaves, "StyledWorld", "Styled World");
            InstanceCatalog.ClearCaches();

            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            int oldTab = settings.InstancesActiveTab;
            string oldSelected = settings.SelectedInstanceId;
            bool previousAnimations = UiAnimations.Enabled;
            UiAnimations.Enabled = false;
            string deleteTip = L.T("World.Delete.Title", "删除存档");
            string detailsTip = L.T("Instances.Worlds.Details", "世界详情与编辑");

            try
            {
                foreach (string uiStyle in new[] { "neko", "oreui" })
                {
                    settings.UiStyle = uiStyle;
                    settings.Theme = "dark";
                    // 上一轮切到内容标签后会记住标签页；新一轮从头开始，概览里的最近世界才会真正参与布局。
                    settings.InstancesActiveTab = 0;
                    settings.SelectedInstanceId = string.Empty;
                    ThemeManager.Apply("dark", settings.AccentColor);

                    var view = new InstancesView();
                    var window = new Window { Width = 1400, Height = 900, Content = view };
                    try
                    {
                        Show(window);
                        PumpUntilReady(view);
                        SelectOneInstance(view, window, 1, uiStyle);
                        Border panel = OpenWorldsSection(view, window);

                        Assert.NotNull(WaitForRowButton(window, panel, deleteTip, "StyledWorld", uiStyle));
                        Assert.NotNull(WaitForRowButton(window, panel, detailsTip, "StyledWorld", uiStyle));
                        Assert.Contains("Styled World", UiText.Of(panel));
                        Assert.True(Directory.Exists(Path.Combine(isolatedSaves, "StyledWorld")),
                            uiStyle + "：仅渲染不应删除存档");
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
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                settings.InstancesActiveTab = oldTab;
                settings.SelectedInstanceId = oldSelected;
                UiAnimations.Enabled = previousAnimations;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
                InstanceCatalog.ClearCaches();
            }
        });
    }
}
