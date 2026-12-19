using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Trait("Category", "UI")]
public sealed class NekoSideViewCollapseTests
{
    [Fact]
    public void Pane_toggle_click_collapses_and_reopens_the_sidebar()
    {
        HeadlessUi.Run(() => Run(side =>
        {
            var item = new NekoSideViewItem { Header = "Mods", IconKind = "IconParkBox" };
            var footer = new TextBlock { Text = "account" };
            side.Items.Add(item);
            side.Footer = footer;
            side.CollapseHint = "收起侧栏";
            side.ExpandHint = "展开侧栏";

            using var host = Host(side);
            var grid = RootGrid(side);
            var toggle = Toggle(side);
            var header = Header(item);

            Assert.True(side.IsPaneOpen);
            Assert.True(toggle.IsChecked);
            Assert.Equal(236d, grid.ColumnDefinitions[0].Width.Value);
            Assert.DoesNotContain("compact", item.Classes);
            Assert.True(header.IsVisible);
            Assert.Equal("收起侧栏", ToolTip.GetTip(toggle));

            Click(host.Window, toggle);
            Dispatcher.UIThread.RunJobs();

            Assert.False(side.IsPaneOpen);
            Assert.False(toggle.IsChecked);
            Assert.Equal(56d, grid.ColumnDefinitions[0].Width.Value);
            Assert.Contains("compact", item.Classes);
            Assert.False(header.IsVisible);
            Assert.False(side.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_Footer").IsVisible);
            Assert.Equal("展开侧栏", ToolTip.GetTip(toggle));

            Click(host.Window, toggle);
            Dispatcher.UIThread.RunJobs();

            Assert.True(side.IsPaneOpen);
            Assert.True(toggle.IsChecked);
            Assert.Equal(236d, grid.ColumnDefinitions[0].Width.Value);
            Assert.DoesNotContain("compact", item.Classes);
            Assert.True(header.IsVisible);
            Assert.True(side.GetVisualDescendants().OfType<ContentPresenter>().Single(p => p.Name == "PART_Footer").IsVisible);
            Assert.Equal("收起侧栏", ToolTip.GetTip(toggle));
        }));
    }

    [Fact]
    public void Side_view_can_start_collapsed_and_custom_widths_are_honoured()
    {
        HeadlessUi.Run(() => Run(side =>
        {
            side.IsPaneOpen = false;
            side.ExpandedWidth = 280;
            side.CollapsedWidth = 48;
            var item = new NekoSideViewItem { Header = "Mods", IconKind = "IconParkBox" };
            side.Items.Add(item);

            using var host = Host(side);
            var grid = RootGrid(side);

            Assert.False(side.IsPaneOpen);
            Assert.False(Toggle(side).IsChecked);
            Assert.Equal(48d, grid.ColumnDefinitions[0].Width.Value);
            Assert.Contains("compact", item.Classes);
            Assert.False(Header(item).IsVisible);

            side.IsPaneOpen = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(Toggle(side).IsChecked);
            Assert.Equal(280d, grid.ColumnDefinitions[0].Width.Value);
            Assert.DoesNotContain("compact", item.Classes);
            Assert.True(Header(item).IsVisible);
        }));
    }

    [Fact]
    public void Image_items_follow_the_same_collapse_state()
    {
        HeadlessUi.Run(() => Run(side =>
        {
            var item = new NekoImageSideViewItem { Header = "Mods" };
            side.Items.Add(item);

            using var host = Host(side);
            var grid = RootGrid(side);

            side.IsPaneOpen = false;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(56d, grid.ColumnDefinitions[0].Width.Value);
            Assert.Contains("compact", item.Classes);
            Assert.False(Header(item).IsVisible);
        }, new NekoImageSideView()));
    }

    [Fact]
    public void Hidden_content_slot_keeps_the_pane_usable()
    {
        HeadlessUi.Run(() => Run(side =>
        {
            side.ShowContent = false;
            var item = new NekoSideViewItem
            {
                Header = "Mods",
                IconKind = "IconParkBox",
                Content = new TextBlock { Text = "content" },
            };
            side.Items.Add(item);

            using var host = Host(side);
            var grid = RootGrid(side);
            var contentHost = side.GetVisualDescendants().OfType<Grid>()
                .Single(g => g.Name == "PART_ContentHost");

            Assert.Equal(0d, grid.ColumnDefinitions[1].Width.Value);
            Assert.False(contentHost.IsVisible);

            Click(host.Window, Toggle(side));
            Dispatcher.UIThread.RunJobs();

            Assert.False(side.IsPaneOpen);
            Assert.Equal(56d, grid.ColumnDefinitions[0].Width.Value);
            Assert.Equal(0d, grid.ColumnDefinitions[1].Width.Value);

            side.ShowContent = true;
            Dispatcher.UIThread.RunJobs();

            Assert.True(contentHost.IsVisible);
            Assert.Equal(GridUnitType.Star, grid.ColumnDefinitions[1].Width.GridUnitType);
            Assert.NotNull(side.GetVisualDescendants().OfType<ContentPresenter>()
                .Single(p => p.Name == "PART_SelectedContentPresenter").Content);
        }));
    }

    private static void Run(Action<NekoSideView> test, NekoSideView? side = null)
    {
        bool animations = UiAnimations.Enabled;
        UiAnimations.Enabled = false;
        try
        {
            test(side ?? new NekoSideView());
        }
        finally
        {
            UiAnimations.Enabled = animations;
        }
    }

    private static HostHandle Host(NekoSideView side)
    {
        var window = new Window { Width = 900, Height = 600, Content = side };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(900, 600));
        window.Arrange(new Rect(0, 0, 900, 600));
        Dispatcher.UIThread.RunJobs();
        return new HostHandle(window);
    }

    private static Grid RootGrid(NekoSideView side) =>
        side.GetVisualDescendants().OfType<Grid>().Single(g => g.Name == "PART_RootGrid");

    private static ToggleButton Toggle(NekoSideView side) =>
        side.GetVisualDescendants().OfType<ToggleButton>().Single(b => b.Name == "PART_PaneToggle");

    private static ContentPresenter Header(NekoSideViewItem item) =>
        item.GetVisualDescendants().OfType<ContentPresenter>().First(p => p.Name == "PART_HeaderText");

    private static void Click(Window window, Control control)
    {
        Point center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
    }

    private sealed class HostHandle(Window window) : IDisposable
    {
        public Window Window { get; } = window;

        public void Dispose()
        {
            Window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}

