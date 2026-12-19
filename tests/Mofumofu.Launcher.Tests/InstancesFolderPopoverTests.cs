using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Xunit;
using static Mofumofu.Launcher.Tests.InstancesPageFixture;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例页的目录入口收成一颗芯片：点开是贴着芯片的目录弹层，切换 / 新增 / 移除都在里面；
/// 不再有目录下拉框、单独的新增 / 管理按钮，也不再弹居中的管理弹窗。
/// 用例会改写进程级的游戏目录配置，所以放进串行集合。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class InstancesFolderPopoverTests
{
    [Fact]
    public void FolderChipReplacesDropdownAndListsEveryRegisteredFolder()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();

            var view = new InstancesView();
            var host = new MofuDialogHost();
            var window = new Window { Width = 1400, Height = 900, Content = new Panel { Children = { view, host } } };
            try
            {
                Show(window);
                PumpUntilReady(view);

                Assert.Null(view.FindControl<ComboBox>("GameDirCombo"));
                Button chip = view.FindControl<Button>("GameDirChip")!;
                Assert.EndsWith("primary", view.FindControl<TextBlock>("GameDirName")!.Text);
                Assert.True(SamePath(folders.Primary, ToolTip.GetTip(chip) as string));

                GameDirectoryPopover popover = OpenPopover(chip, host);

                var rows = popover.FindControl<ItemsControl>("FolderRows")!.Items!.OfType<GameDirectoryRow>().ToList();
                Assert.Equal(2, rows.Count);
                Assert.True(SamePath(folders.Primary, rows[0].Path));
                Assert.True(SamePath(folders.Extra, rows[1].Path));
                Assert.True(rows[0].IsPrimary);
                Assert.False(rows[1].IsPrimary);
                // 实例数按各自目录里的版本 JSON 现数，不是当前列表的数量
                Assert.Contains("1 个实例", rows[0].CountText);
                Assert.Contains("2 个实例", rows[1].CountText);

                Button[] rowButtons = RowButtons(popover);
                Assert.Equal(2, rowButtons.Length);
                Assert.Contains("selected", rowButtons[0].Classes);
                Assert.DoesNotContain("selected", rowButtons[1].Classes);

                // 只有主目录行带「主目录」标记（非主目录行里的标记整块折叠，按"实际可见"数）
                TextBlock[] badges = popover.GetVisualDescendants().OfType<TextBlock>()
                    .Where(block => block.IsEffectivelyVisible && block.Text == "主目录").ToArray();
                Assert.Single(badges);

                // 移除按钮只对非主目录可用
                Button[] removes = RemoveButtons(popover);
                Assert.Equal(2, removes.Length);
                Assert.False(removes[0].IsEffectivelyVisible);
                Assert.True(removes[1].IsEffectivelyVisible);

                // 新增入口在弹层底部
                Assert.Contains(popover.GetVisualDescendants().OfType<TextBlock>(),
                    block => block.IsEffectivelyVisible && block.Text == "＋ 新增文件夹目录");
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void PickingAnotherFolderSwitchesToItAndClosesThePopover()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();

            bool previousAnimations = UiAnimations.Enabled;
            UiAnimations.Enabled = false;
            var view = new InstancesView();
            var host = new MofuDialogHost();
            var window = new Window { Width = 1400, Height = 900, Content = new Panel { Children = { view, host } } };
            try
            {
                Show(window);
                PumpUntilReady(view);

                Button chip = view.FindControl<Button>("GameDirChip")!;
                GameDirectoryPopover popover = OpenPopover(chip, host);
                RowButtons(popover)[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                Assert.True(SamePath(folders.Extra, YamlRead.GameDirectory));
                Assert.False(MofuPopover.IsOpen(popover));
                PumpUntil(() => !host.IsVisible, "弹层应关闭并离开宿主");
                Assert.Empty(host.GetVisualDescendants().OfType<GameDirectoryPopover>());

                // 芯片和实例列表都换成新目录
                Assert.EndsWith("extra", view.FindControl<TextBlock>("GameDirName")!.Text);
                Assert.True(SamePath(folders.Extra, ToolTip.GetTip(chip) as string));
                Assert.Equal(2, view.FindControl<ListBox>("InstanceList")!.ItemCount);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
                UiAnimations.Enabled = previousAnimations;
            }
        });
    }

    [Fact]
    public void RemovingAnExtraFolderOnlyTouchesTheRegistryAndRefreshesRowsInPlace()
    {
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();
            using var folders = new MinecraftFolders();

            var view = new InstancesView();
            var host = new MofuDialogHost();
            var window = new Window { Width = 1400, Height = 900, Content = new Panel { Children = { view, host } } };
            try
            {
                Show(window);
                PumpUntilReady(view);

                GameDirectoryPopover popover = OpenPopover(view.FindControl<Button>("GameDirChip")!, host);
                RemoveButtons(popover)[1].RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();

                // 弹层不关，列表原地刷新成只剩主目录，可以接着操作
                Assert.True(MofuPopover.IsOpen(popover));
                Assert.Single(RowButtons(popover));
                IReadOnlyList<string> registered = InstanceCatalog.ResolveGameDirectories();
                Assert.True(registered.Count == 1 && SamePath(folders.Primary, registered[0]));
                Assert.True(SamePath(folders.Primary, YamlRead.GameDirectory));

                // 点行内「移除」不会顺带触发整行的切换
                Assert.EndsWith("primary", view.FindControl<TextBlock>("GameDirName")!.Text);

                // 只动登记表：磁盘上的文件夹原样保留
                Assert.True(Directory.Exists(folders.Extra));
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    private static GameDirectoryPopover OpenPopover(Button chip, MofuDialogHost host)
    {
        chip.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        Dispatcher.UIThread.RunJobs();
        GameDirectoryPopover popover = host.GetVisualDescendants().OfType<GameDirectoryPopover>().Single();
        Assert.True(MofuPopover.IsOpen(popover));
        return popover;
    }

    private static Button[] RowButtons(GameDirectoryPopover popover) => popover.GetVisualDescendants()
        .OfType<Button>().Where(button => button.Classes.Contains("instance-row")).ToArray();

    private static Button[] RemoveButtons(GameDirectoryPopover popover) => popover.GetVisualDescendants()
        .OfType<Button>().Where(button => button.Classes.Contains("row-action")).ToArray();
}
