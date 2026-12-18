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
/// 工具页入口重写的真实窗口回归：
/// 普通开始菜单里「工具」是可展开 / 收起的下拉框，全屏开始菜单（启动台）里「工具」是一个文件夹，
/// 两种入口点击具体工具后都直接打开工具页并选中对应工具。
/// </summary>
public sealed class StartMenuToolsTests
{
    [Fact]
    public void NonFullscreenStartMenuUsesToolsDropdownAndOpensSelectedTool()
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

            var panel = Assert.IsType<StackPanel>(RawField<object>(window, "_toolsDropdownPanel"));
            var tools = CreatorToolCatalog.Tools;
            Assert.False(RawField<bool>(window, "_toolsDropdownExpanded"));
            Assert.False(panel.IsVisible);
            // 下拉框里是全部工具 + 末尾的「打开工具页」入口。
            Assert.Equal(tools.Count + 1, panel.Children.Count);

            var menu = window.FindControl<StackPanel>("StartMenuPanel")!;
            int index = menu.Children.IndexOf(panel);
            Assert.True(index > 0, "工具下拉面板应紧跟在它的标题行之后");
            var header = Assert.IsType<Button>(menu.Children[index - 1]);

            // 点标题行展开下拉框。
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            Assert.True(RawField<bool>(window, "_toolsDropdownExpanded"));
            Assert.True(panel.IsVisible);
            SaveFrame(window, "oreui-startmenu-tools.png");

            // 点第一个工具：下拉收起、开始菜单关闭、直接进入工具页对应工具。
            var firstTool = tools[0];
            var toolRow = Assert.IsType<Button>(panel.Children[0]);
            toolRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.False(RawField<bool>(window, "_toolsDropdownExpanded"));
            Assert.False(panel.IsVisible);
            Assert.False(startOverlay.IsVisible);
            Assert.DoesNotContain("active", startButton.Classes);

            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            Assert.True(pages.TryGetValue("creator", out Control? page));
            var creator = Assert.IsType<CreatorView>(page);
            Assert.Equal(firstTool.Id, RawField<string>(creator, "_currentToolId"));
            Assert.True(creator.FindControl<Grid>("ToolView")!.IsVisible);
            Assert.False(creator.FindControl<Grid>("ListView")!.IsVisible);
        });
    }

    [Fact]
    public void NonFullscreenStartMenuOpenPageReturnsToToolListWhenToolIsAlreadyOpen()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellWindowEnv(fullscreen: false);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            var tools = CreatorToolCatalog.Tools;

            // 先通过开始菜单进入第一个工具，作为“当前已经停在工具页”的前置状态。
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var panel = Assert.IsType<StackPanel>(RawField<object>(window, "_toolsDropdownPanel"));
            var menu = window.FindControl<StackPanel>("StartMenuPanel")!;
            int index = menu.Children.IndexOf(panel);
            var header = Assert.IsType<Button>(menu.Children[index - 1]);
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var toolRow = Assert.IsType<Button>(panel.Children[0]);
            toolRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            var creator = Assert.IsType<CreatorView>(pages["creator"]);
            Assert.Equal(tools[0].Id, RawField<string>(creator, "_currentToolId"));
            Assert.True(creator.FindControl<Grid>("ToolView")!.IsVisible);

            // 再打开开始菜单，点下拉框末尾的「打开工具页」：必须回到工具列表页而不是保留上一个工具。
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            menu = window.FindControl<StackPanel>("StartMenuPanel")!;
            index = menu.Children.IndexOf(panel);
            header = Assert.IsType<Button>(menu.Children[index - 1]);
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var openPageRow = Assert.IsType<Button>(panel.Children[^1]);
            openPageRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.True(creator.FindControl<Grid>("ListView")!.IsVisible);
            Assert.False(creator.FindControl<Grid>("ToolView")!.IsVisible);
            Assert.Null(RawField<string?>(creator, "_currentToolId"));
            Assert.Same(creator, pages["creator"]);
        });
    }

    [Fact]
    public void FullscreenLaunchpadShowsToolsAsFolderAndOpensSelectedTool()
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
            var folderHeader = window.FindControl<Grid>("LaunchpadFolderHeader")!;
            Assert.True(launchpadOverlay.IsVisible);
            Assert.False(startOverlay.IsVisible);
            Assert.False(folderHeader.IsVisible);

            var entries = RawField<IEnumerable>(window, "_launchpadEntries").Cast<object>().ToList();
            int folderIndex = entries.FindIndex(entry => EntryKind(entry) == "ToolFolder");
            Assert.True(folderIndex >= 0, "启动台顶层应该有一个工具文件夹入口");
            // 顶级入口里工具只以文件夹形式出现，不会直接把工具摊平在顶层。
            Assert.DoesNotContain(entries, entry => EntryKind(entry) == "Tool");
            Assert.Equal(entries.Count, host.Children.Count);

            // 点击文件夹图标 → 进入工具文件夹。
            Control folderTile = host.Children[folderIndex];
            Assert.True(folderTile.Bounds.Width > 0 && folderTile.Bounds.Height > 0);
            Click(window, folderTile);
            Dispatcher.UIThread.RunJobs();

            Assert.True(folderHeader.IsVisible);
            Assert.Equal("creator", RawField<string?>(window, "_launchpadOpenFolderId"));
            var tools = CreatorToolCatalog.Tools;
            Assert.Equal(tools.Count, host.Children.Count);
            SaveFrame(window, "oreui-launchpad-folder.png");

            // 点文件夹里的第一个工具 → 关闭启动台并直接打开工具页对应工具。
            Control toolTile = host.Children[0];
            Assert.True(toolTile.Bounds.Width > 0 && toolTile.Bounds.Height > 0);
            Click(window, toolTile);
            Dispatcher.UIThread.RunJobs();

            Assert.False(launchpadOverlay.IsVisible);
            Assert.False(folderHeader.IsVisible);
            Assert.Null(RawField<string?>(window, "_launchpadOpenFolderId"));
            Assert.DoesNotContain("active", startButton.Classes);

            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            Assert.True(pages.TryGetValue("creator", out Control? page));
            var creator = Assert.IsType<CreatorView>(page);
            Assert.Equal(tools[0].Id, RawField<string>(creator, "_currentToolId"));
            Assert.True(creator.FindControl<Grid>("ToolView")!.IsVisible);
            Assert.False(creator.FindControl<Grid>("ListView")!.IsVisible);

            // 再打开启动台并进入工具文件夹，点文件夹标题栏的「打开工具页」应回到工具列表。
            startButton.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            entries = RawField<IEnumerable>(window, "_launchpadEntries").Cast<object>().ToList();
            folderIndex = entries.FindIndex(entry => EntryKind(entry) == "ToolFolder");
            Assert.True(folderIndex >= 0);
            Click(window, host.Children[folderIndex]);
            Dispatcher.UIThread.RunJobs();
            var folderOpenPage = window.FindControl<Button>("LaunchpadFolderOpenPage")!;
            folderOpenPage.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            Assert.False(launchpadOverlay.IsVisible);
            Assert.True(creator.FindControl<Grid>("ListView")!.IsVisible);
            Assert.False(creator.FindControl<Grid>("ToolView")!.IsVisible);
            Assert.Null(RawField<string?>(creator, "_currentToolId"));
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
            var panel = Assert.IsType<StackPanel>(RawField<object>(window, "_toolsDropdownPanel"));
            var menu = window.FindControl<StackPanel>("StartMenuPanel")!;
            int index = menu.Children.IndexOf(panel);
            var header = Assert.IsType<Button>(menu.Children[index - 1]);
            header.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();
            var toolRow = Assert.IsType<Button>(panel.Children[0]);
            toolRow.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
            Dispatcher.UIThread.RunJobs();

            var pages = RawField<Dictionary<string, Control>>(window, "_pageCache");
            var creator = Assert.IsType<CreatorView>(pages["creator"]);
            Button back = creator.FindControl<Button>("ToolBackButton")!;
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
        frame!.Save(path);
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
