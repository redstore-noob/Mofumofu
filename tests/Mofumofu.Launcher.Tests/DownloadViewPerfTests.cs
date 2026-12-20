using System.Linq;
using Avalonia.Controls;
using Avalonia.LogicalTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class DownloadViewPerfTests
{
    /// <summary>下载任务是进程级全局状态：每个用例都从空列表开始，免得被别的用例留下的任务影响断言。</summary>
    public DownloadViewPerfTests() => DownloadTaskService.ResetForTests();

    [Fact]
    public void Resource_tabs_create_one_tree_per_visit_and_preserve_search_state()
    {
        HeadlessUi.Run(() =>
        {
            string saved = LocalSettings.Current.DownloadActiveTab;
            try
            {
                LocalSettings.Current.DownloadActiveTab = "minecraft";
                var view = new DownloadView();
                var side = view.FindControl<NekoSideView>("SideTabs")!;
                var panels = new[] { "Mod", "Modpack", "Shader", "ResourcePack" };
                Assert.All(panels, name => Assert.Empty(view.FindControl<Grid>(name + "Panel")!.Children));
                int CountControls() => panels.Sum(name => view.FindControl<Grid>(name + "Panel")!.GetLogicalDescendants().Count());
                Assert.Equal(0, CountControls());
                foreach (var name in panels)
                {
                    // 不挂接窗口，不发网络请求；预设目标标签以免把测试值保存到磁盘。
                    LocalSettings.Current.DownloadActiveTab = name.ToLowerInvariant();
                    side.SelectedItem = view.FindControl<NekoSideViewItem>("Tab" + name);
                    var host = view.FindControl<Grid>(name + "Panel")!;
                    var root = Assert.Single(host.Children);
                    string key = "L.Download.Resource.Search" + name;
                    host.Resources[key] = name + " placeholder";
                    Assert.Equal(name + " placeholder", root.FindControl<TextBox>("Search")!.PlaceholderText);
                    root.FindControl<TextBox>("Search")!.Text = name;
                    Assert.NotNull(root.FindControl<ItemsControl>("ResourceList")!.ItemTemplate);
                    Assert.NotNull(root.FindControl<MofuPager>("Pager"));
                    Assert.True(root.FindControl<TextBlock>("OfflineHint")!.IsVisible);
                }
                Assert.True(CountControls() >= panels.Length * 10);
                foreach (var name in panels)
                {
                    var root = Assert.Single(view.FindControl<Grid>(name + "Panel")!.Children);
                    Assert.Equal(name, root.FindControl<TextBox>("Search")!.Text);
                    Assert.NotNull(root.FindControl<ItemsControl>("ResourceList")!.ItemTemplate!.Build(null));
                }
                LocalSettings.Current.DownloadActiveTab = "mod";
                side.SelectedItem = view.FindControl<NekoSideViewItem>("TabMod");
                var first = Assert.Single(view.FindControl<Grid>("ModPanel")!.Children);
                Assert.Equal("Mod", first.FindControl<TextBox>("Search")!.Text);
            }
            finally { LocalSettings.Current.DownloadActiveTab = saved; }
        });
    }

    [Fact]
    public void Restoring_a_resource_tab_only_builds_the_selected_panel()
    {
        HeadlessUi.Run(() =>
        {
            string saved = LocalSettings.Current.DownloadActiveTab;
            try
            {
                LocalSettings.Current.DownloadActiveTab = "shader";
                var view = new DownloadView();
                var panel = view.FindControl<Grid>("ShaderPanel")!;
                Assert.True(panel.IsVisible);
                Assert.Single(panel.Children);
                Assert.Empty(view.FindControl<Grid>("ModPanel")!.Children);
                Assert.Empty(view.FindControl<Grid>("ModpackPanel")!.Children);
                Assert.Empty(view.FindControl<Grid>("ResourcePackPanel")!.Children);
            }
            finally { LocalSettings.Current.DownloadActiveTab = saved; }
        });
    }

    [Fact]
    public void Panels_are_hosted_by_the_side_view_items()
    {
        HeadlessUi.Run(() =>
        {
            string saved = LocalSettings.Current.DownloadActiveTab;
            bool animations = UiAnimations.Enabled;
            try
            {
                // 关掉动画：侧栏宽度的过渡在无头环境里不会推进，断言要读确定值。
                UiAnimations.Enabled = false;
                LocalSettings.Current.DownloadActiveTab = "minecraft";
                var view = new DownloadView();
                var side = view.FindControl<NekoSideView>("SideTabs")!;

                // 内容区由 NekoSideView 自己承载：面板挂在导航项的 Content 上，切换动画由控件统一负责。
                Assert.True(side.ShowContent);
                Assert.Same(view.FindControl<Grid>("MinecraftPanel"), view.FindControl<NekoSideViewItem>("TabMinecraft")!.Content);
                Assert.Same(view.FindControl<Grid>("ModPanel"), view.FindControl<NekoSideViewItem>("TabMod")!.Content);

                // 面板自己不再靠 IsVisible 切换：可见性交给内容区，否则被选中的面板会一直是隐藏的。
                Assert.True(view.FindControl<Grid>("ModPanel")!.IsVisible);

                // 详情浮层的左边界跟着侧栏宽度走：绑定失效会让浮层盖住侧栏。
                var spacer = view.FindControl<Border>("PaneSpacer")!;
                Assert.Equal(236d, spacer.Width);
                side.IsPaneOpen = false;
                Assert.Equal(56d, spacer.Width);
                side.IsPaneOpen = true;
                Assert.Equal(236d, spacer.Width);

                // 打开详情浮层时内容区收起，回到列表时再接回来。
                side.ShowContent = false;
                Assert.False(side.ShowContent);
                side.ShowContent = true;
                Assert.True(side.ShowContent);
            }
            finally
            {
                UiAnimations.Enabled = animations;
                LocalSettings.Current.DownloadActiveTab = saved;
            }
        });
    }

    [Fact]
    public void Task_subscriptions_are_idempotent_and_reconcile_missed_removals()
    {
        HeadlessUi.Run(() =>
        {
            string saved = LocalSettings.Current.DownloadActiveTab;
            DownloadView? view = null;
            try
            {
                LocalSettings.Current.DownloadActiveTab = "tasks";
                view = new DownloadView();
                var list = view.FindControl<StackPanel>("DownloadTaskList")!;
                Assert.Empty(list.Children);
                view.ActivatePage();
                view.ActivatePage();
                var added = Assert.Single(DownloadTaskService.Added!.GetInvocationList(), d => d.Target == view);
                Assert.Equal(DownloadTaskService.Snapshots.Count, list.Children.Count);
                // 仅向本页发送临时快照，不修改真实服务。恢复时此 ID 已不在服务里，必须摘掉。
                ((System.Action<DownloadTaskSnapshot>)added)(new DownloadTaskSnapshot(
                    "test-transient", "0", "test", "test", 0, "", "", DownloadTaskState.Downloading, true, false));
                Assert.Equal(DownloadTaskService.Snapshots.Count + 1, list.Children.Count);
                view.DeactivatePage();
                view.DeactivatePage();
                foreach (var handler in new System.Delegate?[] { DownloadTaskService.Added, DownloadTaskService.Changed,
                             DownloadTaskService.Removed, DownloadTaskService.FinishedCleared })
                    Assert.DoesNotContain(handler?.GetInvocationList() ?? [], d => d.Target == view);
                view.ActivatePage();
                Assert.Equal(DownloadTaskService.Snapshots.Count, list.Children.Count);
            }
            finally
            {
                view?.DeactivatePage();
                LocalSettings.Current.DownloadActiveTab = saved;
            }
        });
    }
}
