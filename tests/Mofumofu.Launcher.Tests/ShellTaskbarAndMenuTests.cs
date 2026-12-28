using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.LogicalTree;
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
/// 开始菜单平铺磁贴与任务栏开启页面 / 自定义顺序 / 固定取消固定回归。
/// </summary>
[Trait("Category", "UI")]
public sealed class ShellTaskbarAndMenuTests
{
    [Fact]
    public void TaskbarShowsOpenPagesSupportsOrderPinUnpinAndUniformLabels()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(s => { s.TaskbarPages = new() { "home", "download" }; s.TaskbarOrder = new(); });
            MainWindow window = env.Window;

            var navPanel = window.FindControl<StackPanel>("TaskbarNavPanel")!;
            var navButtons = Field<Dictionary<string, Button>>(window, "_navButtons");

            Assert.Contains("home", navButtons.Keys);
            Assert.Contains("download", navButtons.Keys);
            Assert.DoesNotContain("music", navButtons.Keys);
            Assert.NotNull(window.FindControl<TextBlock>("StartButtonText"));
            Assert.True(window.FindControl<TextBlock>("StartButtonText")!.IsVisible);

            foreach (Button button in navButtons.Values)
            {
                Assert.Contains(button.GetLogicalDescendants(), d => d is IconParkIcon);
                var label = Assert.Single(button.GetLogicalDescendants().OfType<TextBlock>());
                Assert.True(label.IsVisible);
                Assert.False(string.IsNullOrWhiteSpace(label.Text));
            }

            // 打开不在默认固定列表里的页面：任务栏真实新增该项；切走仍保留（已打开的页面）。
            window.Navigate("music");
            Dispatcher.UIThread.RunJobs();
            Assert.True(navButtons.ContainsKey("music"));
            Assert.Contains("open", navButtons["music"].Classes);

            window.Navigate("servers");
            Dispatcher.UIThread.RunJobs();
            Assert.Contains("music", navButtons.Keys);
            Assert.Contains("servers", navButtons.Keys);
            Assert.Contains("active", navButtons["servers"].Classes);
            Assert.DoesNotContain("active", navButtons["music"].Classes);
            Assert.Contains("open", navButtons["music"].Classes);

            // 自定义顺序：移动后 TaskbarNavPanel 子项顺序与持久化 TaskbarOrder 一致。
            window.MoveTaskbarPage("music", -2);
            List<string> panelOrder = navPanel.Children.OfType<Button>()
                .Select(b => (string)b.Tag!).ToList();
            Assert.Equal(panelOrder, LocalSettings.Current.TaskbarOrder);
            Assert.Equal("music", panelOrder[0]);
            Assert.Equal(panelOrder, OrderByRebuild(window, navPanel));

            // 打开中的页面取消固定后仍留在任务栏（open 态），显式关闭才消失并释放页面。
            InvokePrivate(window, "SetTaskbarPage", "music", true);
            InvokePrivate(window, "SetTaskbarPage", "music", false);
            Assert.True(navButtons.ContainsKey("music"));
            Assert.Contains("open", navButtons["music"].Classes);
            Assert.DoesNotContain("pinned", navButtons["music"].Classes);

            window.CloseTaskbarPage("music");
            Dispatcher.UIThread.RunJobs();
            Assert.DoesNotContain("music", navButtons.Keys);
            Assert.False(Field<Dictionary<string, Control>>(window, "_pageCache").ContainsKey("music"));

            // 竖排开始栏收成纯图标 + ToolTip，横排恢复图标+文字。
            LocalSettings.Current.StartBarPlacement = "left";
            window.ApplyStartBarPlacement();
            Assert.False(window.FindControl<TextBlock>("StartButtonText")!.IsVisible);
            Assert.All(navButtons.Values, b => Assert.False(b.GetLogicalDescendants().OfType<TextBlock>().Single().IsVisible));
            LocalSettings.Current.StartBarPlacement = "bottom";
            window.ApplyStartBarPlacement();
            Assert.True(window.FindControl<TextBlock>("StartButtonText")!.IsVisible);
        });
    }

    [Fact]
    public void BothStartMenusUseFlatIconTextTilesWithoutSubmenus()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(s => s.TaskbarPages = new() { "home" });
            MainWindow window = env.Window;

            ClickButton(window.FindControl<Button>("StartButton")!);
            var overlay = window.FindControl<Grid>("StartMenuOverlay")!;
            Assert.True(overlay.IsVisible);

            var menu = Assert.IsType<WrapPanel>(window.FindControl<WrapPanel>("StartMenuPanel"));
            Assert.NotEmpty(menu.Children);
            Assert.All(menu.Children, child =>
            {
                var button = Assert.IsType<Button>(child);
                Assert.Contains("start-tile", button.Classes);
                Assert.Single(button.GetLogicalDescendants().OfType<IconParkIcon>());
                Assert.NotEmpty(button.GetLogicalDescendants().OfType<TextBlock>().Where(t => !string.IsNullOrWhiteSpace(t.Text)));
            });

            // 分类筛选不展开二级菜单，直接平铺过滤。
            ClickButton(window.FindControl<Button>("StartMenuFilterTools")!);
            var toolTiles = menu.Children.OfType<Button>().ToList();
            Assert.Equal(CreatorToolCatalog.Tools.Count, toolTiles.Count);
            Assert.All(toolTiles, b => Assert.StartsWith("tool:", (string)b.Tag!));
            ClickButton(window.FindControl<Button>("StartMenuFilterAll")!);
            Assert.True(menu.Children.Count > toolTiles.Count);

            window.Close();
        });
    }

    private static List<string> OrderByRebuild(MainWindow window, StackPanel navPanel)
    {
        InvokePrivate(window, "RebuildTaskbar");
        return navPanel.Children.OfType<Button>().Select(b => (string)b.Tag!).ToList();
    }

    private static void ClickButton(Button button) =>
        button.RaiseEvent(new Avalonia.Interactivity.RoutedEventArgs(Button.ClickEvent));

    private static void InvokePrivate(object target, string name, params object[] args) =>
        target.GetType().GetMethod(name, BindingFlags.NonPublic | BindingFlags.Instance)!.Invoke(target, args);

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private sealed class ShellEnv : IDisposable
    {
        private readonly string _oldRoot = YamlRead.DataRoot;
        private readonly string _oldLang = L.CurrentLanguage;
        private readonly LocalSettings _s = LocalSettings.Current;
        private readonly string _style, _theme, _accent, _placement, _closeAction;
        private readonly bool _merged, _autoHide, _fullscreen, _uiAnimations, _wEnabled;
        private readonly List<string> _taskbarPages;
        private readonly List<string> _taskbarOrder;
        private readonly WallpaperSettings _wp = WallpaperService.Instance.Settings;
        private readonly DirectoryInfo _dir;

        public MainWindow Window { get; }

        public ShellEnv(Action<LocalSettings> configure)
        {
            _style = _s.UiStyle; _theme = _s.Theme; _accent = _s.AccentColor;
            _placement = _s.StartBarPlacement; _closeAction = _s.CloseAction;
            _merged = _s.StartBarMerged; _autoHide = _s.StartBarAutoHide;
            _fullscreen = _s.StartMenuFullscreen; _uiAnimations = _s.UiAnimations;
            _taskbarPages = _s.TaskbarPages.ToList(); _taskbarOrder = (_s.TaskbarOrder ?? new()).ToList();
            _wEnabled = _wp.Enabled;

            _dir = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, "test-data", "shell-taskbar-" + Guid.NewGuid().ToString("N")));
            YamlRead.DataRoot = _dir.FullName;
            Localization.Localization.Initialize();
            L.SetLanguage("zh-CN");

            _s.UiStyle = "neko"; _s.Theme = "dark"; _s.AccentColor = "klein";
            _s.StartBarPlacement = "bottom"; _s.StartBarMerged = false; _s.StartBarAutoHide = false;
            _s.StartBarStyle = "land"; _s.StartMenuFullscreen = false; _s.CloseAction = "exit";
            _s.UiAnimations = false;
            _wp.Enabled = false;
            configure(_s);
            ThemeManager.Apply("dark", "klein");

            Window = new MainWindow { AnimationsEnabled = false, Width = 1280, Height = 800 };
            Window.Show();
            Relayout(Window);
            UiAnimations.Enabled = false;
        }

        public void Dispose()
        {
            try { Window.Close(); } catch { }
            Dispatcher.UIThread.RunJobs();
            _s.UiStyle = _style; _s.Theme = _theme; _s.AccentColor = _accent;
            _s.StartBarPlacement = _placement; _s.CloseAction = _closeAction;
            _s.StartBarMerged = _merged; _s.StartBarAutoHide = _autoHide;
            _s.StartMenuFullscreen = _fullscreen; _s.UiAnimations = _uiAnimations;
            _s.TaskbarPages = _taskbarPages; _s.TaskbarOrder = _taskbarOrder;
            _wp.Enabled = _wEnabled;
            UiAnimations.Enabled = _uiAnimations;
            ThemeManager.Apply(_theme, _accent);
            L.SetLanguage(_oldLang);
            YamlRead.DataRoot = _oldRoot;
            try { _dir.Delete(true); } catch (IOException) { } catch (UnauthorizedAccessException) { }
        }

        private static void Relayout(Window window)
        {
            window.Measure(new Size(window.Width, window.Height));
            window.Arrange(new Rect(0, 0, window.Width, window.Height));
            Dispatcher.UIThread.RunJobs();
        }
    }
}
