using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoSideView / NekoImageSideView 的禁用项行为：禁用项不能通过指针、键盘或代码选中，选中项被禁用时自动回退。
/// 下载安装面板的加载器禁用态依赖这些通用能力，其他页面只有显式设置 IsEnabled=false 时才受影响。
/// </summary>
[Trait("Category", "UI")]
public sealed class NekoSideViewDisabledItemTests
{
    [Fact]
    public void Disabled_items_are_not_selected_by_pointer_or_code()
    {
        Run(() =>
        {
            var side = new NekoImageSideView { ShowContent = false };
            NekoImageSideViewItem[] items =
            [
                Item("Vanilla", "Vanilla"),
                Item("LiteLoader", "LiteLoader", enabled: false),
                Item("Cleanroom", "Cleanroom", enabled: false),
                Item("LegacyFabric", "LegacyFabric", enabled: false),
                Item("Fabric", "Fabric"),
            ];
            foreach (NekoImageSideViewItem item in items) side.Items.Add(item);
            side.SelectedIndex = 0;

            using HostHandle host = Host(side);
            Assert.Equal(0, side.SelectedIndex);

            // 三个禁用项点击后选中保持原版。
            foreach (int index in new[] { 1, 2, 3 })
            {
                Click(host.Window, items[index]);
                Assert.Equal(0, side.SelectedIndex);
                Assert.Same(items[0], side.SelectedItem);
            }

            // 可用项（排在一串禁用项之后）仍可正常点击选中。
            Click(host.Window, items[4]);
            Assert.Equal(4, side.SelectedIndex);
            Assert.Same(items[4], side.SelectedItem);

            // 代码直接设置禁用项也必须被拒绝，并退回上一个可用项。
            side.SelectedIndex = 2;
            Assert.Equal(4, side.SelectedIndex);
            side.SelectedIndex = 0;
            side.SelectedIndex = 1;
            Assert.Equal(0, side.SelectedIndex);
        });
    }

    [Fact]
    public void Disabling_the_selected_item_falls_back_to_first_enabled_item()
    {
        Run(() =>
        {
            var side = new NekoImageSideView { ShowContent = false };
            NekoImageSideViewItem[] items =
            [
                Item("A", "A"),
                Item("B", "B"),
                Item("C", "C"),
                Item("D", "D"),
            ];
            foreach (NekoImageSideViewItem item in items) side.Items.Add(item);
            side.SelectedIndex = 2;

            using HostHandle host = Host(side);
            Assert.Equal(2, side.SelectedIndex);

            items[2].IsEnabled = false;
            Dispatcher.UIThread.RunJobs();

            Assert.Equal(0, side.SelectedIndex);
            Assert.Same(items[0], side.SelectedItem);

            // 第一个可用项被禁用后，回退到下一个仍可用的项。
            items[0].IsEnabled = false;
            side.SelectedIndex = 3;
            items[3].IsEnabled = false;
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(1, side.SelectedIndex);
            Assert.Same(items[1], side.SelectedItem);
        });
    }

    [Fact]
    public void Keyboard_navigation_skips_disabled_items()
    {
        Run(() =>
        {
            var side = new NekoImageSideView { ShowContent = false };
            NekoImageSideViewItem[] items =
            [
                Item("A", "A"),
                Item("B", "B", enabled: false),
                Item("C", "C", enabled: false),
                Item("D", "D"),
                Item("E", "E"),
                Item("F", "F", enabled: false),
            ];
            foreach (NekoImageSideViewItem item in items) side.Items.Add(item);
            side.SelectedIndex = 0;

            using HostHandle host = Host(side);
            Assert.True(items[0].Focus());
            Dispatcher.UIThread.RunJobs();
            Assert.True(side.IsKeyboardFocusWithin);

            PressKey(host.Window, Key.Down);
            Assert.Equal(3, side.SelectedIndex);
            Assert.Same(items[3], side.SelectedItem);

            PressKey(host.Window, Key.Down);
            Assert.Equal(4, side.SelectedIndex);

            // 末尾的 F 被禁用：继续向下应停在 E，而不是选中 F。
            PressKey(host.Window, Key.Down);
            Assert.Equal(4, side.SelectedIndex);

            PressKey(host.Window, Key.Up);
            Assert.Equal(3, side.SelectedIndex);

            PressKey(host.Window, Key.Home);
            Assert.Equal(0, side.SelectedIndex);

            PressKey(host.Window, Key.End);
            Assert.Equal(4, side.SelectedIndex);

            // 右方向键也从 E 停在原地（跳过禁用项）。
            PressKey(host.Window, Key.Right);
            Assert.Equal(4, side.SelectedIndex);
        });
    }

    [Fact]
    public void Disabled_item_is_dimmed_and_keeps_tooltip_available()
    {
        Run(() =>
        {
            var side = new NekoImageSideView { ShowContent = false };
            NekoImageSideViewItem enabled = Item("Vanilla", "Vanilla");
            NekoImageSideViewItem disabled = Item("Cleanroom", "Cleanroom", enabled: false);
            ToolTip.SetTip(disabled, "当前 Minecraft 版本不支持 Cleanroom（1.21.4）：仅支持 Minecraft 1.12.2。");
            side.Items.Add(enabled);
            side.Items.Add(disabled);
            side.SelectedIndex = 0;

            using HostHandle host = Host(side);

            Assert.True(enabled.Opacity > 0.95, "可用项不应被灰化：" + enabled.Opacity);
            Assert.True(disabled.Opacity < 0.6, "禁用项应有明显的视觉禁用态（降低不透明度）：" + disabled.Opacity);
            Assert.True(ToolTip.GetShowOnDisabled(disabled), "禁用项应允许弹出 ToolTip 说明");
            Assert.Equal(
                "当前 Minecraft 版本不支持 Cleanroom（1.21.4）：仅支持 Minecraft 1.12.2。",
                ToolTip.GetTip(disabled));
        });
    }

    private static NekoImageSideViewItem Item(string header, string tag, bool enabled = true) => new()
    {
        Header = header,
        Tag = tag,
        IsEnabled = enabled,
    };

    private static void Run(Action test)
    {
        HeadlessUi.Run(() =>
        {
            bool animations = UiAnimations.Enabled;
            UiAnimations.Enabled = false;
            try
            {
                test();
            }
            finally
            {
                UiAnimations.Enabled = animations;
            }
        });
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

    private static void Click(Window window, Control control)
    {
        Point center = control.TranslatePoint(new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
        Dispatcher.UIThread.RunJobs();
    }

    private static void PressKey(Window window, Key key)
    {
        window.KeyPress(key, RawInputModifiers.None, PhysicalKey.None, null);
        Dispatcher.UIThread.RunJobs();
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
