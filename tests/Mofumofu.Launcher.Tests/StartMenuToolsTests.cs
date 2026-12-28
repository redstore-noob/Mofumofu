using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Localization;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 开始菜单平铺网格回归：普通开始菜单是全宽磁贴 WrapPanel（无工具下拉、无垂直行列表），
/// 全屏开始菜单同样平铺所有工具（无工具文件夹），点击具体工具磁贴直接打开对应工具页。
/// </summary>
[Trait("Category", "UI")]
public sealed class StartMenuToolsTests
{
    [Trait("Gate", "Smoke")]
    [Fact]
    public void NonFullscreenStartMenuUsesFlatTileGridAndOpensSelectedTool()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: false);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var startOverlay = window.FindControl<Grid>("StartMenuOverlay")!;
            var launchpadOverlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            Assert.True(startOverlay.IsVisible);
            Assert.False(launchpadOverlay.IsVisible);

            var menu = Assert.IsType<WrapPanel>(window.FindControl<WrapPanel>("StartMenuPanel"));
            // 所有子项都是一级磁贴按钮，没有 StackPanel 下拉容器或垂直菜单行。
            Assert.All(menu.Children, child => Assert.IsType<Button>(child));

            string toolPageId = ToolPages.PageId(CreatorToolCatalog.Tools[0].Id);
            var toolTile = Assert.IsAssignableFrom<Button>(menu.Children
                .OfType<Button>().First(b => Equals(b.Tag, toolPageId)));
            Assert.True(toolTile.Bounds.Width > 0 && toolTile.Bounds.Height > 0);
            SaveFrame(window, "oreui-startmenu-tools.png");

            toolTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.False(startOverlay.IsVisible);
            Assert.DoesNotContain("active", startButton.Classes);
            Assert.Equal(toolPageId, RawField<string>(window, "_currentPage"));
            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            Assert.True(pages.TryGetValue(toolPageId, out Control? page));
            Assert.NotNull(page);
            Assert.False(pages.ContainsKey("creator"));
        });
    }

    [Fact]
    public void NonFullscreenStartMenuReopensSameToolPageWithoutDuplicates()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: false);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            var tools = CreatorToolCatalog.Tools;
            string toolPageId = ToolPages.PageId(tools[0].Id);

            void OpenFirstTool()
            {
                startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
                var menu = window.FindControl<WrapPanel>("StartMenuPanel")!;
                var toolTile = menu.Children.OfType<Button>()
                    .First(b => Equals(b.Tag, toolPageId));
                toolTile.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
                Dispatcher.UIThread.RunJobs();
            }

            // 先通过开始菜单进入第一个工具，作为“当前已经停在工具页”的前置状态。
            OpenFirstTool();
            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            Assert.True(pages.TryGetValue(toolPageId, out Control? firstPage));
            Assert.Equal(toolPageId, RawField<string>(window, "_currentPage"));

            // 再次从开始菜单打开同一个工具：复用缓存里的页面，不会回到任何工具列表页。
            OpenFirstTool();
            Assert.Same(firstPage, pages[toolPageId]);
            Assert.Equal(toolPageId, RawField<string>(window, "_currentPage"));
            Assert.False(pages.ContainsKey("creator"));
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void FullscreenLaunchpadShowsFlatTilesWithoutFolderAndOpensSelectedTool()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: true);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var startOverlay = window.FindControl<Grid>("StartMenuOverlay")!;
            var launchpadOverlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            var host = window.FindControl<Grid>("LaunchpadHost")!;
            Assert.True(launchpadOverlay.IsVisible);
            Assert.False(startOverlay.IsVisible);
            Assert.Null(window.FindControl<Grid>("LaunchpadFolderHeader"));

            var entries = RawField<IEnumerable>(window, "_launchpadEntries").Cast<object>().ToList();
            Assert.DoesNotContain(entries, entry => EntryKind(entry) == "ToolFolder");
            Assert.Contains(entries, entry => EntryKind(entry) == "Tool");
            Assert.Equal(entries.Count, host.Children.Count);

            var tools = CreatorToolCatalog.Tools;
            string toolPageId = ToolPages.PageId(tools[0].Id);
            var toolTile = host.Children.OfType<Button>().First(b => Equals(b.Tag, toolPageId));
            Assert.True(toolTile.Bounds.Width > 0 && toolTile.Bounds.Height > 0);
            SaveFrame(window, "oreui-launchpad-flat.png");
            Click(window, toolTile);
            Dispatcher.UIThread.RunJobs();

            Assert.False(launchpadOverlay.IsVisible);
            Assert.DoesNotContain("active", startButton.Classes);
            Assert.Equal(toolPageId, RawField<string>(window, "_currentPage"));
            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            Assert.True(pages.TryGetValue(toolPageId, out Control? page));
            Assert.NotNull(page);
            Assert.False(pages.ContainsKey("creator"));

            // 再次打开仍是同一个一级网格，搜索直接过滤所有工具与页面。
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.Equal(entries.Count, host.Children.Count);
            window.FindControl<TextBox>("LaunchpadSearch")!.Text = "command";
            Dispatcher.UIThread.RunJobs();
            Assert.True(host.Children.Count > 0);
            Assert.True(host.Children.Count < entries.Count);
        });
    }

    [Fact]
    public void NonFullscreenStartMenuClosesWhenClickingOutside()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: false);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var startOverlay = window.FindControl<Grid>("StartMenuOverlay")!;
            Assert.True(startOverlay.IsVisible);
            // 压暗遮罩只做视觉，不能被 Reset 重新打开命中测试去吃掉落点。
            Assert.False(window.FindControl<Border>("StartMenuScrim")!.IsHitTestVisible);
            PumpLayout(window);

            // 点击页面区域（菜单卡片之外、覆盖层之上）：菜单应自动收起。
            window.MouseDown(new Point(900, 300), MouseButton.Left);
            window.MouseUp(new Point(900, 300), MouseButton.Left);
            PumpUntil(() => !startOverlay.IsVisible);

            Assert.False(startOverlay.IsVisible);
            Assert.DoesNotContain("active", startButton.Classes);
        });
    }

    [Fact]
    public void FullscreenLaunchpadClosesWhenWindowDeactivates()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: true);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var launchpadOverlay = window.FindControl<Grid>("LaunchpadOverlay")!;
            Assert.True(launchpadOverlay.IsVisible);

            // 点击任务栏会让主窗口失焦：触发 Deactivated 后启动台应自动关闭。
            MethodInfo? handle = typeof(WindowBase).GetMethod(
                "HandleDeactivated", BindingFlags.NonPublic | BindingFlags.Instance);
            Assert.NotNull(handle);
            handle!.Invoke(window, null);
            PumpUntil(() => !launchpadOverlay.IsVisible);

            Assert.False(launchpadOverlay.IsVisible);
            Assert.DoesNotContain("active", startButton.Classes);
        });
    }

    [Trait("Gate", "Smoke")]
    [Fact]
    public void RevokingPluginToolReleasesItsPageAndFallsBackHome()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: false);
            MainWindow window = env.Window;

            int factoryCalls = 0;
            var pluginTool = new Mofumofu.Launcher.Models.CreatorTool(
                "test-plugin-" + Guid.NewGuid().ToString("N"),
                "Plugin tool",
                "Plugin tool description",
                "IconFluentPuzzle",
                "#3FC6C1");
            IDisposable? registration = CreatorToolCatalog.Register(pluginTool, () =>
            {
                factoryCalls++;
                return new Border();
            });

            try
            {
                string toolPageId = ToolPages.PageId(pluginTool.Id);
                window.Navigate(toolPageId);
                Dispatcher.UIThread.RunJobs();

                var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
                Assert.True(pages.ContainsKey(toolPageId));
                Assert.Equal(toolPageId, RawField<string>(window, "_currentPage"));
                Assert.Equal(1, factoryCalls);

                // 插件撤销后，缓存的工具页被释放，当前停在该页时回落到桌面首页。
                registration.Dispose();
                registration = null;
                Dispatcher.UIThread.RunJobs();

                Assert.False(pages.ContainsKey(toolPageId));
                Assert.Equal("home", RawField<string>(window, "_currentPage"));
                Assert.IsType<HomeView>(pages["home"]);
            }
            finally
            {
                registration?.Dispose();
            }
        });
    }

    [Fact]
    public void ToolBackButtonReturnsDirectlyToHomeInsteadOfToolList()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: false);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            string firstToolPageId = ToolPages.PageId(CreatorToolCatalog.Tools[0].Id);
            var menu = window.FindControl<WrapPanel>("StartMenuPanel")!;
            var toolRow = menu.Children.OfType<Button>()
                .First(b => Equals(b.Tag, firstToolPageId));
            toolRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            PumpLayout(window);
            string toolPageId = ToolPages.PageId(CreatorToolCatalog.Tools[0].Id);
            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            var page = Assert.IsAssignableFrom<Control>(pages[toolPageId]);
            Button back = page.GetVisualDescendants().OfType<Button>()
                .First(button => button.Name == "ToolPageBackButton");
            back.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            PumpLayout(window);

            Assert.Equal("home", RawField<string>(window, "_currentPage"));
            Assert.True(pages.TryGetValue("home", out Control? home));
            Assert.IsType<HomeView>(home);
        });
    }

    private static void PumpLayout(Window window)
    {
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static void PumpUntil(Func<bool> condition, int timeoutMs = 2000)
    {
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            Dispatcher.UIThread.RunJobs();
            if (condition()) return;
            Thread.Sleep(20);
        }
        Dispatcher.UIThread.RunJobs();
    }

    private static string EntryKind(object entry) =>
        entry.GetType().GetProperty("Kind")!.GetValue(entry)!.ToString()!;

    private static void Click(Window window, Control control)
    {
        Point center = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
    }

    private static void SaveFrame(Window window, string fileName)
    {
        using var frame = window.CaptureRenderedFrame();
        Assert.NotNull(frame);
        string path = Path.Combine(AppContext.BaseDirectory, fileName);
        frame!.Save(path, Avalonia.Media.Imaging.PngBitmapEncoderOptions.Default);
        Assert.True(File.Exists(path));
    }

    private static T RawField<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!
            .GetValue(target)!;

    /// <summary>创建一套隔离的真实 MainWindow，并在结束时恢复所有全局设置与临时目录。</summary>
    private sealed class ShellWindowEnv : IDisposable
    {
        private readonly LocalSettings _settings;
        private readonly string _originalStyle;
        private readonly string _originalTheme;
        private readonly bool _originalFullscreen;
        private readonly string _originalCloseAction;
        private readonly bool _originalUiAnimations;
        private readonly bool _suspended;
        private readonly bool _windowActive;
        private readonly bool _animations;
        private readonly string _oldRoot;
        private readonly DirectoryInfo _root;
        private readonly WallpaperSettings _wallpaper;
        private readonly bool _wEnabled;
        private readonly string _wMode;
        private readonly string _wCurrent;
        private readonly int _wBlur;
        private readonly int _wDim;
        private readonly int _wInterval;
        private readonly int _wLast;
        private readonly bool _wShuffle;
        private readonly List<string> _wImages;
        public MainWindow Window { get; }

        public ShellWindowEnv(bool fullscreen)
        {
            _settings = LocalSettings.Current;
            _originalStyle = _settings.UiStyle;
            _originalTheme = _settings.Theme;
            _originalFullscreen = _settings.StartMenuFullscreen;
            _originalCloseAction = _settings.CloseAction;
            _originalUiAnimations = _settings.UiAnimations;
            _suspended = UiAnimations.Suspended;
            _windowActive = UiAnimations.WindowActive;
            _animations = UiAnimations.Enabled;
            _oldRoot = YamlRead.DataRoot;

            _wallpaper = WallpaperService.Instance.Settings;
            _wEnabled = _wallpaper.Enabled;
            _wMode = _wallpaper.Mode;
            _wCurrent = _wallpaper.Current;
            _wBlur = _wallpaper.BlurPercent;
            _wDim = _wallpaper.DimPercent;
            _wInterval = _wallpaper.IntervalSeconds;
            _wLast = _wallpaper.LastIndex;
            _wShuffle = _wallpaper.Shuffle;
            _wImages = _wallpaper.Images.ToList();

            _root = Directory.CreateDirectory(Path.Combine(
                AppContext.BaseDirectory, "test-data", "shell-tools-" + Guid.NewGuid().ToString("N")));
            YamlRead.DataRoot = _root.FullName;
            YamlRead.SetPrimaryGameDirectory(_root.CreateSubdirectory("game").FullName);

            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");

            UiAnimations.Suspended = false;
            // 固定成无壁纸的纯色 OreUI 底板，避免外部壁纸配置 / 异步加载影响截图与断言。
            _wallpaper.Enabled = false;
            _wallpaper.Mode = WallpaperModes.None;
            _settings.CloseAction = "exit";
            _settings.StartMenuFullscreen = fullscreen;
            _settings.UiStyle = "oreui";
            _settings.Theme = "dark";
            ThemeManager.Apply("dark", "klein");

            Window = new MainWindow { AnimationsEnabled = false, Width = 1400, Height = 900 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(1400, 900));
            Window.Arrange(new Rect(0, 0, 1400, 900));
            Dispatcher.UIThread.RunJobs();
            UiAnimations.Enabled = false;
        }

        public void Dispose()
        {
            try { Window.Close(); }
            catch { }
            Dispatcher.UIThread.RunJobs();

            UiAnimations.WindowActive = _windowActive;
            UiAnimations.Enabled = _animations;
            UiAnimations.Suspended = _suspended;

            _settings.CloseAction = _originalCloseAction;
            _settings.StartMenuFullscreen = _originalFullscreen;
            _settings.UiStyle = _originalStyle;
            _settings.Theme = _originalTheme;
            _settings.UiAnimations = _originalUiAnimations;
            ThemeManager.Apply(_originalTheme, _settings.AccentColor);
            _wallpaper.Enabled = _wEnabled;
            _wallpaper.Mode = _wMode;
            _wallpaper.Current = _wCurrent;
            _wallpaper.Images.Clear();
            _wallpaper.Images.AddRange(_wImages);
            _wallpaper.BlurPercent = _wBlur;
            _wallpaper.DimPercent = _wDim;
            _wallpaper.IntervalSeconds = _wInterval;
            _wallpaper.LastIndex = _wLast;
            _wallpaper.Shuffle = _wShuffle;
            YamlRead.DataRoot = _oldRoot;
            try { _root.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }
}
