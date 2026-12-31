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
using Avalonia.LogicalTree;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Localization;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮真实交互回归：在无头平台上真正建立主窗口、点击按钮、切换语言、打开浮层 / 弹窗，
/// 沿真实操作路径验证界面状态与本地化显示，而不是只构造视图检查控件是否存在。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class Round3UiInteractionTests
{
    // ── 环境：隔离数据目录 + 真实 MainWindow + 恢复所有全局设置 ─────────────────────
    private sealed class ShellEnv : IDisposable
    {
        private readonly string _oldLanguage;
        private readonly bool _oldFullscreen;
        private readonly string _oldStyle;
        private readonly string _oldTheme;
        private readonly string _oldCloseAction;
        private readonly bool _oldUiAnimations;
        private readonly int _oldSettingsTab;
        private readonly bool _suspended;
        private readonly bool _windowActive;
        private readonly bool _animations;
        private readonly string _oldRoot;
        private readonly DirectoryInfo _root;
        private readonly WallpaperSettings _wallpaper;
        private readonly bool _wEnabled;
        private readonly string _wMode;
        private readonly string _wCurrent;
        private readonly List<string> _wImages;
        public MainWindow Window { get; }

        public ShellEnv(string language = "zh-CN", bool fullscreen = false)
        {
            _oldLanguage = LocalSettings.Current.Language;
            _oldFullscreen = LocalSettings.Current.StartMenuFullscreen;
            _oldStyle = LocalSettings.Current.UiStyle;
            _oldTheme = LocalSettings.Current.Theme;
            _oldCloseAction = LocalSettings.Current.CloseAction;
            _oldUiAnimations = LocalSettings.Current.UiAnimations;
            _oldSettingsTab = LocalSettings.Current.SettingsActiveTab;
            _suspended = UiAnimations.Suspended;
            _windowActive = UiAnimations.WindowActive;
            _animations = UiAnimations.Enabled;
            _oldRoot = YamlRead.DataRoot;

            _wallpaper = WallpaperService.Instance.Settings;
            _wEnabled = _wallpaper.Enabled;
            _wMode = _wallpaper.Mode;
            _wCurrent = _wallpaper.Current;
            _wImages = _wallpaper.Images.ToList();

            _root = Directory.CreateDirectory(Path.Combine(
                AppContext.BaseDirectory, "test-data", "r3-ui-" + Guid.NewGuid().ToString("N")));
            YamlRead.DataRoot = _root.FullName;
            YamlRead.SetPrimaryGameDirectory(_root.CreateSubdirectory("game").FullName);

            L.Initialize();
            L.SetLanguage(language);

            UiAnimations.Suspended = false;
            _wallpaper.Enabled = false;
            _wallpaper.Mode = WallpaperModes.None;
            LocalSettings.Current.CloseAction = "exit";
            // 设置页默认记住上次分栏；固定到「通用」让搜索恢复断言与机器上既有配置无关。
            LocalSettings.Current.SettingsActiveTab = 1;
            LocalSettings.Current.StartMenuFullscreen = fullscreen;
            LocalSettings.Current.UiStyle = "oreui";
            LocalSettings.Current.Theme = "dark";
            ThemeManager.Apply("dark", "klein");

            Window = new MainWindow { AnimationsEnabled = false, Width = 1400, Height = 900 };
            Window.Show();
            Dispatcher.UIThread.RunJobs();
            Window.Measure(new Size(1400, 900));
            Window.Arrange(new Rect(0, 0, 1400, 900));
            Dispatcher.UIThread.RunJobs();
            UiAnimations.Enabled = false;
        }

        public void Pump(int rounds = 6)
        {
            for (int i = 0; i < rounds; i++)
            {
                Dispatcher.UIThread.RunJobs();
                Window.Measure(new Size(1400, 900));
                Window.Arrange(new Rect(0, 0, 1400, 900));
                Thread.Sleep(10);
            }
            Dispatcher.UIThread.RunJobs();
        }

        public void Dispose()
        {
            try { Window.Close(); }
            catch { }
            Dispatcher.UIThread.RunJobs();

            UiAnimations.WindowActive = _windowActive;
            UiAnimations.Enabled = _animations;
            UiAnimations.Suspended = _suspended;
            LocalSettings.Current.CloseAction = _oldCloseAction;
            LocalSettings.Current.StartMenuFullscreen = _oldFullscreen;
            LocalSettings.Current.UiStyle = _oldStyle;
            LocalSettings.Current.Theme = _oldTheme;
            LocalSettings.Current.UiAnimations = _oldUiAnimations;
            LocalSettings.Current.SettingsActiveTab = _oldSettingsTab;
            ThemeManager.Apply(_oldTheme, LocalSettings.Current.AccentColor);
            _wallpaper.Enabled = _wEnabled;
            _wallpaper.Mode = _wMode;
            _wallpaper.Current = _wCurrent;
            _wallpaper.Images.Clear();
            _wallpaper.Images.AddRange(_wImages);
            YamlRead.DataRoot = _oldRoot;
            L.SetLanguage(_oldLanguage);
            try { _root.Delete(recursive: true); }
            catch (IOException) { }
            catch (UnauthorizedAccessException) { }
        }
    }

    private static T Field<T>(object target, string name) =>
        (T)target.GetType().GetField(name, BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(target)!;

    private static void Click(Window window, Control control)
    {
        Point center = control.TranslatePoint(
            new Point(control.Bounds.Width / 2, control.Bounds.Height / 2), window)!.Value;
        window.MouseDown(center, MouseButton.Left);
        window.MouseUp(center, MouseButton.Left);
    }

    private static void PumpUntil(ShellEnv env, Func<bool> condition, int timeoutMs = 3000, Func<string>? diagnose = null)
    {
        System.Diagnostics.Stopwatch watch = System.Diagnostics.Stopwatch.StartNew();
        while (watch.ElapsedMilliseconds < timeoutMs)
        {
            env.Pump(1);
            if (condition()) return;
        }
        env.Pump(2);
        Assert.True(condition(), "等待界面状态超时" + (diagnose is null ? string.Empty : "：" + diagnose()));
    }

    private static IReadOnlyList<Button> ToolRowsInStartMenu(MainWindow window)
    {
        var panel = Assert.IsType<StackPanel>(Field<object>(window, "_toolsDropdownPanel"));
        return panel.Children.OfType<Button>().ToList();
    }

    private static Button ToolsHeaderInStartMenu(MainWindow window)
    {
        var menu = window.FindControl<StackPanel>("StartMenuPanel")!;
        var panel = Assert.IsType<StackPanel>(Field<object>(window, "_toolsDropdownPanel"));
        int index = menu.Children.IndexOf(panel);
        Assert.True(index > 0);
        return Assert.IsType<Button>(menu.Children[index - 1]);
    }

    // ── 1. 英文界面：开始菜单工具下拉框与启动台工具文件夹应显示本地化标题 ─────────────

    [Fact]
    public void EnglishUi_StartMenuToolsDropdown_UsesLocalizedToolTitlesAndDescriptions()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(language: "en-US", fullscreen: false);
            MainWindow window = env.Window;

            var startButton = window.FindControl<Button>("StartButton")!;
            Click(window, startButton);
            env.Pump();

            var overlay = window.FindControl<Grid>("StartMenuOverlay")!;
            Assert.True(overlay.IsVisible, "点击开始按钮后普通开始菜单应展开");
            Assert.False(Field<bool>(window, "_toolsDropdownExpanded"));

            Button header = ToolsHeaderInStartMenu(window);
            Click(window, header);
            env.Pump();
            Assert.True(Field<bool>(window, "_toolsDropdownExpanded"));

            var rows = ToolRowsInStartMenu(window);
            Assert.NotEmpty(rows);
            var labels = rows.Select(row => UiText.Of(row)).ToList();

            // 工具目录里的标题 / 简介是中文兜底，界面必须按当前语言读取 Creator.Tool.<id>.*。
            Assert.Contains("Command generator", labels);
            Assert.Contains("Mod version editor", labels);
            Assert.Contains("Seed map", labels);
            Assert.DoesNotContain(labels, label => label.Contains("命令生成器"));
            Assert.DoesNotContain(labels, label => label.Contains("模组版本修改"));

            var tipRow = rows.First(row => UiText.Of(row).Contains("Command generator", StringComparison.Ordinal));
            object? tip = ToolTip.GetTip(tipRow);
            Assert.Equal("Live-build 17 common commands: give / summon / effect… with selectors, item components and NBT.", tip);
        });
    }

    [Fact]
    public void EnglishUi_LaunchpadToolFolder_UsesLocalizedToolTitles()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(language: "en-US", fullscreen: true);
            MainWindow window = env.Window;

            Click(window, window.FindControl<Button>("StartButton")!);
            env.Pump();
            var launchpad = window.FindControl<Grid>("LaunchpadOverlay")!;
            Assert.True(launchpad.IsVisible);

            var entries = Field<IEnumerable>(window, "_launchpadEntries").Cast<object>().ToList();
            int folderIndex = entries.FindIndex(entry => entry.GetType().GetProperty("Kind")!.GetValue(entry)!.ToString() == "ToolFolder");
            Assert.True(folderIndex >= 0);
            var host = window.FindControl<Grid>("LaunchpadHost")!;
            Click(window, host.Children[folderIndex]);
            env.Pump();

            var folderTitle = window.FindControl<TextBlock>("LaunchpadFolderTitle")!;
            Assert.Equal("Tools", folderTitle.Text);
            string text = UiText.Of(host);
            Assert.Contains("Command generator", text);
            Assert.Contains("Mod version editor", text);
            Assert.DoesNotContain("命令生成器", text);

            // 搜索框按英文名也能命中：旧实现用中文标题做匹配，输入 command 只能靠 id 巧合命中。
            var search = window.FindControl<TextBox>("LaunchpadSearch")!;
            search.Text = "mod version";
            env.Pump();
            string filtered = UiText.Of(host);
            Assert.Contains("Mod version editor", filtered);
            Assert.DoesNotContain("Command generator", filtered);
        });
    }

    [Fact]
    public void SwitchingLanguageAtRuntime_ReloadsStartMenuToolNames()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(language: "zh-CN", fullscreen: false);
            MainWindow window = env.Window;

            Click(window, window.FindControl<Button>("StartButton")!);
            env.Pump();
            Click(window, ToolsHeaderInStartMenu(window));
            env.Pump();
            Assert.Contains("命令生成器", string.Join("\n", ToolRowsInStartMenu(window).Select(UiText.Of)));
            Click(window, window.FindControl<Button>("StartButton")!);
            PumpUntil(env, () => !window.FindControl<Grid>("StartMenuOverlay")!.IsVisible);

            L.SetLanguage("en-US");
            // 菜单此时是收起的：未参与布局的行按钮还没有实例化视觉子级，用逻辑树读文案。
            // 语言重载是分帧异步的：BuildStartMenu 之后还会 Navigate 重建当前页并把旧浮层收起，
            // 必须等整轮重载结束（_currentHost 已重新挂上）再操作菜单，否则会被收尾的 Navigate 关掉。
            PumpUntil(env, () =>
            {
                var panel = window.FindControl<StackPanel>("StartMenuPanel")!;
                bool toolsReady = panel.Children
                    .OfType<Button>()
                    .Any(row => row.GetLogicalDescendants().OfType<TextBlock>().Any(block => block.Text == "Tools"));
                // Navigate 执行完时 LanguageTransition 还要淡出 ~0.3s 且全程拦截指针事件；
                // 必须连过渡遮罩一起等隐藏，否则点击会被遮罩吞掉。
                bool transitionHidden = !window.FindControl<Control>("LanguageTransition")!.IsVisible;
                return toolsReady && transitionHidden && Field<object?>(window, "_currentHost") is not null;
            }, timeoutMs: 8000);
            Assert.Equal("en-US", L.CurrentLanguage);

            Click(window, window.FindControl<Button>("StartButton")!);
            env.Pump();
            Assert.True(window.FindControl<Grid>("StartMenuOverlay")!.IsVisible, "重载后点击开始按钮应展开菜单");
            // 重载会换掉菜单项：等新卡片完成布局、标题行拿到非零尺寸后再按坐标点击。
            Button toolsHeader = ToolsHeaderInStartMenu(window);
            PumpUntil(env, () => toolsHeader.Bounds.Width > 0 && toolsHeader.Bounds.Height > 0);
            Click(window, toolsHeader);
            env.Pump();
            Assert.True(Field<bool>(window, "_toolsDropdownExpanded"), "点击工具标题后下拉应展开");
            var labels = ToolRowsInStartMenu(window).Select(UiText.Of).ToList();
            Assert.Contains("Command generator", labels);
            Assert.DoesNotContain(labels, label => label.Contains("命令生成器"));
        });
    }

    [Fact]
    public void TooltipShownNearButton_DoesNotInterceptButtonClick()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(language: "zh-CN", fullscreen: false);
            MainWindow window = env.Window;
            Button start = window.FindControl<Button>("StartButton")!;
            PumpUntil(env, () => start.Bounds.Width > 0 && start.Bounds.Height > 0);
            env.Pump(40);

            // 鼠标停在按钮上不动直到悬停提示出现，随后直接点击按钮中心。
            // 悬停延迟走 DispatcherTimer，headless 下它不会随 RunJobs 推进（单独跑时永远等不到 400ms），
            // 这里把延迟归零让气泡同步弹出，测的仍是「气泡显示期间点击不被拦截」这件事。
            ToolTip.SetShowDelay(start, 0);
            Point center = start.TranslatePoint(new Point(start.Bounds.Width / 2, start.Bounds.Height / 2), window)!.Value;
            window.MouseMove(center);
            ToolTip? openTip = null;
            PumpUntil(env, () =>
            {
                openTip = window.GetVisualDescendants().OfType<ToolTip>().FirstOrDefault(t => t.IsVisible);
                return openTip is not null;
            }, timeoutMs: 4000, diagnose: () =>
                $"pointerOver={start.IsPointerOver} tip={ToolTip.GetTip(start) ?? "null"} center={center} " +
                $"hit={string.Join(">", window.GetVisualsAt(center).Select(v => v.GetType().Name + ":" + (v as Control)?.Name))} " +
                $"tipCount={window.GetVisualDescendants().OfType<ToolTip>().Count()} popups={window.GetVisualDescendants().OfType<Avalonia.Controls.Primitives.Popup>().Count()}");
            Assert.False(openTip!.IsHitTestVisible, "Tooltip 不能拦截鼠标点击");

            Click(window, start);
            env.Pump();
            Assert.True(window.FindControl<Grid>("StartMenuOverlay")!.IsVisible, "Tooltip 显示期间点击按钮仍应打开开始菜单");
        });
    }

    // ── 2. 设置页搜索：输入 / 无结果 / 清空 / 搜索中切标签 ─────────────────────────────

    [Fact]
    public void SettingsSearch_TypingNoMatchThenClearing_RestoresPanelsAndRows()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(language: "zh-CN");
            MainWindow window = env.Window;
            Click(window, Field<Dictionary<string, Button>>(window, "_navButtons")["settings"]);
            env.Pump();

            var settings = Assert.IsType<SettingsView>(Field<Dictionary<string, Control>>(window, "_pageCache")["settings"]);
            var search = settings.FindControl<TextBox>("SearchBox")!;
            // 设置页按当前风格使用两套独立设计：控件名不同，必须取当前生效的那一套。
            bool ore = ThemeManager.IsOreUI;
            var header = settings.FindControl<Control>(ore ? "OreSearchHeader" : "SearchHeader")!;
            var summary = settings.FindControl<TextBlock>(ore ? "OreSearchSummary" : "SearchSummary")!;
            var host = settings.FindControl<StackPanel>(ore ? "OreTabsHost" : "TabsHost")!;
            // 搜索摘要栏本身也是宿主里的一个 StackPanel，分栏面板断言要把它排除掉；
            // 搜索时会按需惰性创建尚未访问过的分栏，所以每次都要重新取当前宿主子项。
            List<StackPanel> TabPanels() => host.Children.OfType<StackPanel>()
                .Where(panel => !ReferenceEquals(panel, header))
                .ToList();
            Assert.NotEmpty(TabPanels());

            search.Text = "curseforge";
            env.Pump();
            Assert.True(header.IsVisible, "输入关键词后应显示搜索摘要栏");
            Assert.Contains("curseforge", summary.Text);
            Assert.Contains(TabPanels(), panel => panel.IsVisible);
            // 记下搜索命中时可见的行/分组，用来验证清空搜索后它们都被恢复。
            var matchedControls = TabPanels().SelectMany(panel => panel.GetLogicalDescendants().OfType<Control>())
                .Where(control => control.Classes.Contains("setting-row") || control.Classes.Contains("setting-group"))
                .Where(control => control.IsVisible)
                .ToList();
            Assert.NotEmpty(matchedControls);

            search.Text = "zzz-not-a-setting";
            env.Pump();
            Assert.Contains("没有找到", summary.Text);
            Assert.DoesNotContain(TabPanels(), panel => panel.IsVisible);

            search.Text = string.Empty;
            env.Pump();
            Assert.False(header.IsVisible, "清空搜索后摘要栏应收起");
            var visible = TabPanels().Where(panel => panel.IsVisible).ToList();
            var active = Assert.Single(visible);
            Assert.Equal("GeneralPanel", active.Name);
            // 搜索命中的行/分组在清空后必须全部恢复，不能永久缺项。
            // （SlideshowRow / StartBarIslandFillRow / CustomSourceRow 这类条件行由各自设置项控制隐藏，不算搜索残留。）
            var stillHidden = matchedControls.Where(control => !control.IsVisible)
                .Select(control => $"{control.Name ?? "?"}[{string.Join(",", control.Classes)}]")
                .ToList();
            Assert.True(stillHidden.Count == 0, "搜索清空后命中过的控件仍隐藏: " + string.Join("; ", stillHidden));
            // 当前生效的「通用」页内不应残留任何被搜索隐藏的行/分组。
            var activeHidden = active.GetLogicalDescendants().OfType<Control>()
                .Where(control => control.Classes.Contains("setting-row") || control.Classes.Contains("setting-group"))
                .Where(control => !control.IsVisible)
                .Select(control => control.Name ?? string.Join(",", control.Classes))
                .ToList();
            Assert.True(activeHidden.Count == 0, "通用页清空搜索后仍有隐藏控件: " + string.Join("; ", activeHidden));
        });
    }

    // ── 3. 弹窗宿主：Esc / 点遮罩关闭，并正确复位状态 ───────────────────────────────

    [Fact]
    public void ShellDialog_EscapeAndBackdrop_CloseHostAndAllowReopen()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new ShellEnv(language: "zh-CN");
            MainWindow window = env.Window;
            var dialogHost = window.FindControl<Mofumofu.Launcher.Controls.MofuDialogHost>("DialogHost")!;

            Shell.Dialog(new TextBlock { Text = "内容一" }, "标题一");
            env.Pump();
            Assert.True(dialogHost.IsOpen);

            // 焦点在弹窗宿主上，Esc 应关闭当前弹窗。
            window.KeyPress(Key.Escape, RawInputModifiers.None, PhysicalKey.Escape, null);
            env.Pump();
            Assert.False(dialogHost.IsOpen, "Esc 应关闭允许背景关闭的弹窗");

            // 重新打开后点卡片外遮罩关闭；旧弹窗的收尾不能把新弹窗一起清掉。
            Shell.Dialog(new TextBlock { Text = "内容二" }, "标题二");
            env.Pump();
            Assert.True(dialogHost.IsOpen);
            // 避开窗口四角的缩放拖拽边框，点在内容区左侧的遮罩空白处。
            window.MouseDown(new Point(160, 420), MouseButton.Left);
            window.MouseUp(new Point(160, 420), MouseButton.Left);
            env.Pump();
            Assert.False(dialogHost.IsOpen, "点击遮罩应关闭弹窗");

            Shell.Dialog(new TextBlock { Text = "内容三" }, "标题三");
            env.Pump();
            Assert.True(dialogHost.IsOpen, "关闭后应能立刻再次打开弹窗");
            Assert.Contains("内容三", UiText.Of(dialogHost));
        });
    }

    // ── 4. 分页器：点页码 / 输入跳转 / 边界钳制 ────────────────────────────────────

    [Fact]
    public void MofuPager_ClickDotsAndJumpByEnter_ClampsAndNotifies()
    {
        HeadlessUi.Run(() =>
        {
            var pager = new Mofumofu.Launcher.Controls.MofuPager();
            var window = new Window { Width = 600, Height = 200, Content = pager };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var pages = new List<int>();
                pager.PageChanged += pages.Add;
                pager.SetPageCount(5, 0);
                window.Measure(new Size(600, 200));
                window.Arrange(new Rect(0, 0, 600, 200));
                Dispatcher.UIThread.RunJobs();
                Assert.True(pager.IsVisible);

                // 点第 3 页的圆点。
                var dots = pager.GetLogicalDescendants().OfType<Button>()
                    .Where(button => button.Content is TextBlock block && block.Text == "3").ToList();
                Assert.Single(dots);
                Click(window, dots[0]);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(new[] { 2 }, pages);
                Assert.Equal(2, pager.CurrentPage);

                // 在跳转框输入 99 回车：应钳制到最后一页，并把输入框改回真实页码。
                var jump = pager.GetLogicalDescendants().OfType<TextBox>().Single();
                jump.Text = "99";
                jump.Focus();
                Dispatcher.UIThread.RunJobs();
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(4, pager.CurrentPage);
                Assert.Equal("5", jump.Text);
                Assert.Equal(new[] { 2, 4 }, pages);

                // 非数字输入不跳转但仍复位成当前页码。
                jump.Text = "abc";
                jump.Focus();
                Dispatcher.UIThread.RunJobs();
                window.KeyPress(Key.Enter, RawInputModifiers.None, PhysicalKey.Enter, null);
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(4, pager.CurrentPage);
                Assert.Equal("5", jump.Text);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
