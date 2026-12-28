using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 开始菜单与任务栏回归：开始菜单回到原版垂直行与启动台布局；任务栏只显示固定页（纯图标 + 悬停提示），
/// 顺序调整使用 Windows 式拖拽（拖过相邻项中线换位，松手写入 TaskbarPages，不触发点击导航）。
/// </summary>
[Trait("Category", "UI")]
public sealed class TaskbarDragOrderTests
{
    [Fact]
    public void StartMenuAndTaskbarUseOriginalStructure()
    {
        RunWithShell(s => s.TaskbarPages = new List<string> { "home", "download" }, window =>
        {
            var menuPanel = window.FindControl<StackPanel>("StartMenuPanel");
            Assert.NotNull(menuPanel);
            Assert.Equal(380d, window.FindControl<Border>("StartMenuCard")!.Width);
            Assert.NotNull(window.FindControl<Grid>("LaunchpadFolderHeader"));
            Assert.NotNull(window.FindControl<Button>("LaunchpadFolderBack"));

            var panel = window.FindControl<StackPanel>("TaskbarNavPanel")!;
            Assert.Equal(2, panel.Children.Count);
            Assert.All(panel.Children.OfType<Button>(), b => Assert.IsType<IconParkIcon>(b.Content));

            // 原版任务栏只显示固定项：打开未固定的页面不会自动加入任务栏。
            window.Navigate("music");
            PumpJobs(window);
            Assert.Equal(2, panel.Children.Count);
            Assert.Equal(new List<string> { "home", "download" }, LocalSettings.Current.TaskbarPages);

            // 右键菜单只有原版「从任务栏移除」，不前移 / 后移 / 关闭页面菜单项。
            var firstBtn = panel.Children.OfType<Button>().First();
            var menu = Assert.IsType<ContextMenu>(firstBtn.ContextMenu);
            var items = menu.Items.OfType<MenuItem>().ToList();
            Assert.Single(items);
            string header = items[0].Header?.ToString() ?? "";
            Assert.Contains("移除", header);
        });
    }

    [Fact]
    public void DraggingTaskbarItemReordersTaskbarPagesWithoutNavigating()
    {
        RunWithShell(s =>
        {
            s.TaskbarPages = new List<string> { "home", "download", "instances", "settings" };
            s.StartBarPlacement = "bottom";
            s.StartBarMerged = false;
        }, window =>
        {
            window.Navigate("music");
            PumpJobs(window);
            string pageBeforeDrag = CurrentPage(window);

            var panel = window.FindControl<StackPanel>("TaskbarNavPanel")!;
            var buttons = panel.Children.OfType<Button>().ToList();
            Button source = buttons.Single(b => Equals(b.Tag, "instances"));
            Button home = buttons.Single(b => Equals(b.Tag, "home"));

            Point sourceCenter = CenterInWindow(source, window);
            Point homeTopLeft = home.TranslatePoint(new Point(0, 0), window) ?? default;
            Point target = new(homeTopLeft.X + 3, sourceCenter.Y);

            window.MouseDown(sourceCenter, MouseButton.Left);
            PumpJobs(window);
            // 先移动过阈值，再移动到目标中线左侧，中间分多步模拟真实拖动。
            Point mid = new((sourceCenter.X + target.X) / 2, sourceCenter.Y);
            window.MouseMove(mid);
            PumpJobs(window);
            Assert.True(Field<bool>(window, "_taskbarDragging"), "拖动距离超过阈值后应进入任务栏拖拽状态");
            window.MouseMove(target);
            PumpJobs(window);
            window.Measure(new Size(window.Width, window.Height));
            window.Arrange(new Rect(0, 0, window.Width, window.Height));
            window.MouseUp(target, MouseButton.Left);
            PumpJobs(window);

            var visualOrder = panel.Children.OfType<Button>().Select(b => (string)b.Tag!).ToList();
            Assert.Equal(new List<string> { "instances", "home", "download", "settings" }, visualOrder);
            Assert.Equal(visualOrder, LocalSettings.Current.TaskbarPages);
            Assert.Equal(pageBeforeDrag, CurrentPage(window));

            // 重新读取设置文件后顺序仍在。
            LocalSettings.Load();
            Assert.Equal(visualOrder, LocalSettings.Current.TaskbarPages);
        });
    }

    private static void RunWithShell(Action<LocalSettings> configure, Action<MainWindow> body)
    {
        HeadlessUi.Run(() =>
        {
            string oldRoot = YamlRead.DataRoot;
            string oldLang = L.CurrentLanguage;
            var s = LocalSettings.Current;
            var oldPages = s.TaskbarPages.ToList();
            string oldStyle = s.UiStyle, oldTheme = s.Theme, oldAccent = s.AccentColor, oldPlacement = s.StartBarPlacement;
            bool oldMerged = s.StartBarMerged, oldFull = s.StartMenuFullscreen, oldUiAnim = UiAnimations.Enabled;
            bool oldWp = WallpaperService.Instance.Settings.Enabled;

            string dir = Path.Combine(AppContext.BaseDirectory, "test-data", "taskbar-drag-" + Guid.NewGuid().ToString("N"));
            Directory.CreateDirectory(dir);
            MainWindow? window = null;
            try
            {
                YamlRead.DataRoot = dir;
                Localization.Localization.Initialize();
                L.SetLanguage("zh-CN");
                s.UiStyle = "neko"; s.Theme = "dark"; s.AccentColor = "klein";
                s.StartBarPlacement = "bottom"; s.StartBarMerged = false; s.StartBarAutoHide = false;
                s.StartMenuFullscreen = false; s.UiAnimations = false; s.CloseAction = "exit";
                s.DesktopWidgets = new List<DesktopWidgetPlacement>();
                WallpaperService.Instance.Settings.Enabled = false;
                configure(s);
                ThemeManager.Apply("dark", "klein");
                UiAnimations.Enabled = false;

                window = new MainWindow { AnimationsEnabled = false, Width = 1400, Height = 900 };
                window.Show();
                PumpJobs(window);
                window.Measure(new Size(1400, 900));
                window.Arrange(new Rect(0, 0, 1400, 900));
                PumpJobs(window);

                body(window);
            }
            finally
            {
                if (window is not null) { try { window.Close(); } catch { } }
                s.TaskbarPages = oldPages;
                s.UiStyle = oldStyle; s.Theme = oldTheme; s.AccentColor = oldAccent; s.StartBarPlacement = oldPlacement;
                s.StartBarMerged = oldMerged; s.StartMenuFullscreen = oldFull;
                WallpaperService.Instance.Settings.Enabled = oldWp;
                UiAnimations.Enabled = oldUiAnim;
                L.SetLanguage(oldLang);
                YamlRead.DataRoot = oldRoot;
                try { Directory.Delete(dir, true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static string CurrentPage(MainWindow window) =>
        (string)typeof(MainWindow).GetField("_currentPage", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(window)!;

    private static Point CenterInWindow(Control c, Window w) =>
        c.TranslatePoint(new Point(c.Bounds.Width / 2, c.Bounds.Height / 2), w) ?? default;

    private static void PumpJobs(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(window.Width, window.Height));
        window.Arrange(new Rect(0, 0, window.Width, window.Height));
        Dispatcher.UIThread.RunJobs();
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;
}
