using NekoUI.Controls;
using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Avalonia.Media.Transformation;
using Avalonia.Platform;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Log;
using Mofumofu.Launcher.Localization;

using L = Mofumofu.Launcher.Localization.Localization;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Wallpaper;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Web;

namespace Mofumofu.Launcher;

public partial class MainWindow : NekoWindow
{
    private const int ToastExitAnimationMs = 260;

    /// <summary>页面切换同步耗时超过这个值才写日志：正常切页不该占日志，只有明显卡顿才留痕。</summary>
    private const double SeverePageSwitchMs = 500;
    private const int StartMenuAnimationMs = 180;

    private static readonly (string Id, string Label, string IconKey, string Hint)[] PageRegistry =
    {
        ("account", "账户", "IconAccount", "账号、皮肤与披风"),
        ("download", "下载", "IconDownload", "版本与内容下载"),
        ("instances", "实例", "IconCube", "游戏实例与版本"),
        ("music", "音乐", "IconMusic", "本地音乐播放器"),
        ("online", "联机", "IconGlobe", "房间与公网联机"),
        ("servers", "服务器", "IconServer", "本机托管与收藏"),
        ("creator", "工具", "IconCreator", "资源包、命令、文字与皮肤工具"),
        ("plugins", "插件", "IconPlugin", "扩展与权限"),
        ("mofuagent", "MofuAgent", "IconRobot", "内置智能体 · 会操作启动器"),
        ("settings", "设置", "IconSettings", "启动器选项"),
        ("debug", "调试", "IconFluentCode", "启动器日志与 NekoUI 控件检查"),
    };

#if MOFU_CI
    private const bool IsCiBuild = true;
#else
    private const bool IsCiBuild = false;
#endif

    /// <summary>本地构建始终可用；CI 构建需要关于页 5 连点版本号解锁。</summary>
    public static bool DebugPageAvailable => !IsCiBuild || LocalSettings.Current.DebugModeEnabled;

    private static readonly Dictionary<string, (string Label, Control Icon, Func<Control> Factory, bool IsTool)> PluginPages = new();

    private static MainWindow? _mainInstance;

    private readonly Dictionary<string, Control> _pageCache = new();
    private readonly Dictionary<string, Control> _hostCache = new();
    private readonly Dictionary<string, Button> _navButtons = new();

    public MainWindow()
    {
        // 主窗口创建前先把全局开关同步给 NekoWindow；base 构造已经注册了当前窗口实例。
        UiAnimations.Enabled = LocalSettings.Current.UiAnimations;
        NekoWindow.GlobalAnimationsEnabled = LocalSettings.Current.WindowAnimations;
        NekoWindow.GlobalCustomChrome = LocalSettings.Current.CustomWindowChrome;

        InitializeComponent();

        // 窗口尺寸：先套用上次记住的大小（没有记忆值就按最小尺寸），再开始跟踪后续变化。
        ApplyRememberedWindowSize();
        SizeChanged += OnWindowSizeChanged;

        DialogHost.Manager.OnDialogShown += (_, _) => WebRegionHost.SuspendAll();
        DialogHost.Manager.OnDialogDismissed += (_, _) => WebRegionHost.ResumeAll();

        Shell.PageRequested += Navigate;
        Shell.AgentTaskRequested += OpenAgentTask;
        Shell.ToastRequested += ShowToast;
        Shell.DialogRequested += ShowDialog;
        Shell.ToolRequested += OpenCreatorTool;
        Shell.ExitRequested += ExitApplication;
        PageComposer.Changed += OnPluginContentChanged;
        GameState.Changed += SyncLaunchState;
        AccountsChanged.Changed += OnAccountsChanged;
        LaunchController.Shared.StateChanged += OnLaunchStateChanged;
        LaunchController.Shared.ProgressChanged += OnLaunchProgressChanged;
        LaunchBarRefresh.Requested += OnLaunchBarRefreshRequested;

        _mainInstance = this;

        RebuildTaskbar();

        BuildStartMenu();
        ReloadStartBarChoices();
        SyncLaunchState();
        Navigate("home");
#if !MOFU_CI
        HandleDebugLaunchArguments();
#endif
        // 插件系统启动扫描：后台优先级跑在首帧之后，不挡窗口出现
        Dispatcher.UIThread.Post(() => Services.Plugins.PluginManager.Initialize(),
            DispatcherPriority.Background);
        InitializeTrayIcon();
        ApplyAppearanceSettings();
        UpdateBetaBadge();
        Closing += OnWindowClosing;
        // 模板/视觉树要到窗口打开后才完整，壁纸开启时再补一次透明处理。
        // 某些启动方式 / 第二实例激活会把窗口留在最小化状态，首帧强制恢复，
        // 否则任务栏里只剩一条 157×25 的“棍子”。
        Opened += (_, _) =>
        {
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            ApplyWallpaperBackdrop();
        };

        ThemeManager.ThemeChanged += OnThemeChanged;
        L.LanguageChanged += OnLanguageChanged;
        Title = L.T("Shell.AppTitle", "Mofumofu Launcher");
        GlassEffects.SetEnabled(LocalSettings.Current.PanelBlur);
        NekoGlow.SetEnabled(LocalSettings.Current.ControlGlow);
        WallpaperService.Instance.Changed += OnWallpaperChanged;
        ApplyWallpaperBackdrop();

        KeyDown += OnWindowKeyDown;

        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DragLeaveEvent, OnFileDragLeave, RoutingStrategies.Bubble, true);
        Deactivated += (_, _) => HideFileDropOverlay();
    }

    private string _dropPreviewKey = string.Empty;
    private IReadOnlyList<DropImportPlan> _dropPreviewPlans = Array.Empty<DropImportPlan>();

    private void OnFileDragOver(object? sender, DragEventArgs e)
    {
        bool hasFiles;
        try
        {
            hasFiles = e.DataTransfer.Formats.Contains(DataFormat.File);
        }
        catch
        {
            hasFiles = false;
        }

        e.DragEffects = hasFiles ? DragDropEffects.Copy : DragDropEffects.None;
        e.Handled = true;
        if (!hasFiles)
        {
            HideFileDropOverlay();
            return;
        }

        // DragOver 会高频触发，按路径集合缓存识别结果，避免每次移动都去读一遍 zip
        var paths = DragImportService.ExtractPaths(e);
        string key = paths.Count == 0 ? string.Empty : string.Join('\u0001', paths);
        if (key.Length > 0 && key != _dropPreviewKey)
        {
            _dropPreviewKey = key;
            _dropPreviewPlans = DragImportService.Classify(paths);
        }
        else if (key.Length == 0)
        {
            _dropPreviewKey = string.Empty;
            _dropPreviewPlans = Array.Empty<DropImportPlan>();
        }

        string detail = _dropPreviewPlans.Count > 0
            ? L.T("Drop.Overlay.Kinds", "识别到：{0}", DragImportService.Describe(_dropPreviewPlans))
            : L.T("Drop.Overlay.Hint", "整合包 / 模组 / 资源包 / 存档… 松开后自动识别导入位置");

        if (_dropPreviewPlans.Any(plan => plan.Scope == DropImportScope.InstanceContent))
        {
            string? instanceId = ResolveDropInstance(e.Source) ?? BuildDefaultInstanceId();
            if (!string.IsNullOrWhiteSpace(instanceId))
            {
                detail += "\n" + L.T("Drop.Overlay.Instance", "目标实例：{0}", instanceId);
            }
        }

        ShowFileDropOverlay(detail);
    }

    private void OnFileDragLeave(object? sender, DragEventArgs e) => HideFileDropOverlay();

    private void OnFileDrop(object? sender, DragEventArgs e)
    {
        e.Handled = true;
        HideFileDropOverlay();
        _dropPreviewKey = string.Empty;
        _dropPreviewPlans = Array.Empty<DropImportPlan>();

        var paths = DragImportService.ExtractPaths(e);
        if (paths.Count == 0)
        {
            Shell.Toast(L.T("Drop.NoFiles", "没有读到可导入的文件"));
            return;
        }

        var plans = DragImportService.Classify(paths);
        DragImportService.ConfirmAndImport(plans, BuildDropImportContext(e.Source));
    }

    private void ShowFileDropOverlay(string detail)
    {
        FileDropDetail.Text = detail;
        FileDropOverlay.IsVisible = true;
        if (FileDropOverlay.Child is Border card)
            GlassEffects.ApplyToGlassSurface(card);
    }

    private void HideFileDropOverlay() => FileDropOverlay.IsVisible = false;

    private string? ResolveDropInstance(object? source)
        => _currentPage == "instances" ? InstancesView.ResolveDroppedInstanceId(source) : null;

    private string? BuildDefaultInstanceId()
    {
        if (_pageCache.TryGetValue("instances", out var page) && page is InstancesView view &&
            !string.IsNullOrWhiteSpace(view.CurrentInstanceId))
        {
            return view.CurrentInstanceId;
        }

        string saved = LocalSettings.Current.SelectedInstanceId;
        return string.IsNullOrWhiteSpace(saved) && GameState.HasSelectedVersion
            ? GameState.SelectedVersion
            : saved;
    }

    private DropImportContext BuildDropImportContext(object? source)
    {
        var instances = BuildVersionChoices()
            .Select(choice => new DropInstanceChoice(choice.Id, choice.DisplayName))
            .ToList();

        string? instanceId = ResolveDropInstance(source) ?? BuildDefaultInstanceId();
        return new DropImportContext(_currentPage, instanceId, instances, null);
    }

    private void UpdateBetaBadge()
    {
        var informational = typeof(MainWindow).Assembly
            .GetCustomAttribute<System.Reflection.AssemblyInformationalVersionAttribute>()
            ?.InformationalVersion ?? string.Empty;
        BetaBadge.IsVisible = informational.Contains("beta", StringComparison.OrdinalIgnoreCase);
    }

    private object? FindRes(string key) =>
        (this.TryFindResource(key, out var local) ? local : null)
        ?? (Application.Current is { } app && app.TryFindResource(key, out var global) ? global : null);

#if !MOFU_CI
    /// <summary>
    /// 本地调试入口：
    /// <c>--page debug</c> 直接打开某页；<c>--screenshot &lt;file&gt;</c> 渲染当前界面，
    /// 配合 <c>--shot-delay 1500</c> / <c>--shot-exit</c> 可在无人工操作时检查布局。
    /// CI 构建会被 MOFU_CI 整段编译剔除。
    /// </summary>
    private void HandleDebugLaunchArguments()
    {
        string? theme = DebugArgument("--theme");
        if (string.Equals(theme, "dark", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(theme, "light", StringComparison.OrdinalIgnoreCase))
        {
            ThemeManager.Apply(theme!, LocalSettings.Current.AccentColor);
        }

        string? blur = DebugArgument("--blur");
        if (string.Equals(blur, "off", StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.PanelBlur = false;
            GlassEffects.SetEnabled(false);
        }
        else if (string.Equals(blur, "on", StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.PanelBlur = true;
            GlassEffects.SetEnabled(true);
        }

        string? performance = DebugArgument("--performance");
        if (string.Equals(performance, "off", StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.PerformanceMode = false;
            PerformanceTuning.Disable();
        }
        else if (string.Equals(performance, "on", StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.PerformanceMode = true;
            PerformanceTuning.Apply();
        }

        string? page = DebugArgument("--page");
        if (!string.IsNullOrWhiteSpace(page)) Navigate(page);

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--settings-about", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("settings");
            if (_pageCache.TryGetValue("settings", out Control? settings) && settings is SettingsView view)
                view.ShowAboutTab();
        }

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--settings-general", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("settings");
            if (_pageCache.TryGetValue("settings", out Control? settings) && settings is SettingsView view)
                view.ShowGeneralTab();
        }

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--settings-appearance", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("settings");
            if (_pageCache.TryGetValue("settings", out Control? settings) && settings is SettingsView view)
                view.ShowAppearanceTab();
        }

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--about-taps", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("settings");
            if (_pageCache.TryGetValue("settings", out Control? settings) && settings is SettingsView view)
            {
                for (var i = 0; i < 5; i++)
                    view.SimulateAboutVersionTapForDebug();
            }
        }



        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--debug-logs", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("debug");
            if (_pageCache.TryGetValue("debug", out Control? debugPage) && debugPage is DebugView debugView)
                debugView.ShowLogsTab();
        }

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--debug-bottom", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("debug");
            if (_pageCache.TryGetValue("debug", out Control? debugPage) && debugPage is DebugView debugView)
                debugView.ScrollGalleryToEnd();
        }

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--debug-window", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("debug");
            if (_pageCache.TryGetValue("debug", out Control? debugPage) && debugPage is DebugView debugView)
                debugView.OpenNekoWindowSample();
        }

        if (Program.LaunchArguments.Any(arg =>
                string.Equals(arg, "--debug-fps", StringComparison.OrdinalIgnoreCase)))
        {
            Navigate("debug");
            if (_pageCache.TryGetValue("debug", out Control? debugPage) && debugPage is DebugView debugView)
                debugView.EnableFpsOverlay();
        }

        // TEMP-VERIFY: 打开下载页的 Minecraft 安装面板并选中指定加载器
        string? verifyLoader = DebugArgument("--verify-install-loader");
        if (!string.IsNullOrWhiteSpace(verifyLoader))
        {
            Navigate("download");
            DispatcherTimer.RunOnce(() =>
            {
                if (_pageCache.TryGetValue("download", out Control? page) && page is DownloadView download)
                    download.DebugOpenInstallPanel(int.Parse(verifyLoader));
            }, TimeSpan.FromMilliseconds(1500));
        }

        string? screenshot = DebugArgument("--screenshot");
        if (string.IsNullOrWhiteSpace(screenshot)) return;

        int delay = int.TryParse(DebugArgument("--shot-delay"), out int parsedDelay)
            ? Math.Clamp(parsedDelay, 200, 15000)
            : 1600;
        bool exitAfter = Program.LaunchArguments.Any(arg =>
            string.Equals(arg, "--shot-exit", StringComparison.OrdinalIgnoreCase));

        DispatcherTimer.RunOnce(() =>
        {
            try
            {
                int width = Math.Max(1, (int)Math.Ceiling(RootPanel.Bounds.Width));
                int height = Math.Max(1, (int)Math.Ceiling(RootPanel.Bounds.Height));
                using var bitmap = new RenderTargetBitmap(new PixelSize(width, height), new Vector(96, 96));
                bitmap.Render(RootPanel);

                string fullPath = Path.GetFullPath(screenshot);
                string? directory = Path.GetDirectoryName(fullPath);
                if (!string.IsNullOrWhiteSpace(directory)) Directory.CreateDirectory(directory);
                bitmap.Save(fullPath, PngBitmapEncoderOptions.Default);
            }
            catch (Exception error)
            {
                LogWrite.Write("ERROR", "调试截图失败：" + error);
            }
            finally
            {
                if (exitAfter)
                    Environment.Exit(0);
            }
        }, TimeSpan.FromMilliseconds(delay));
    }

    private static string? DebugArgument(string name)
    {
        string[] args = Program.LaunchArguments;
        for (int i = 0; i < args.Length; i++)
        {
            if (!string.Equals(args[i], name, StringComparison.OrdinalIgnoreCase)) continue;
            return i + 1 < args.Length ? args[i + 1] : string.Empty;
        }

        return null;
    }
#endif

    private Control CreatePage(string id) => id switch
    {
        "home" => new HomeView(),
        "account" => new AccountView(),
        "download" => new DownloadView(),
        "instances" => new InstancesView(),
        "music" => new MusicView(),
        "online" => new OnlineView(),
        "servers" => new ServersView(),
        "plugins" => new PluginsView(),
        "mofuagent" => new MofuAgentView(),
        "mofuagent-settings" => new MofuAgentSettingsView(),
        "creator" => new CreatorView(),
        "settings" => new SettingsView(),
        "debug" => new DebugView(),
        _ => PluginPages.TryGetValue(id, out var pluginPage)
            ? pluginPage.Factory()
            : new HomeView(),
    };

    private string _currentPage = "home";
    private Control? _currentHost;
    private int _pageZIndex;

    private bool OpenAgentTask(AgentTaskDraft task)
    {
        const string pageId = "mofuagent";
        if (!_pageCache.TryGetValue(pageId, out Control? page))
        {
            page = CreatePage(pageId);
            _pageCache[pageId] = page;
        }
        if (page is not MofuAgentView agent || !agent.TryPrepareTask(task)) return false;
        Navigate(pageId);
        return true;
    }

    private void Navigate(string pageId)
    {
        // CI 构建里调试页默认不可达；关于页 5 连点把 DebugModeEnabled 置 true 后才能导航。
        if (pageId == "debug" && !DebugPageAvailable) return;

        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();

        bool created = false;
        if (!_pageCache.TryGetValue(pageId, out var page))
        {
            page = CreatePage(pageId);
            _pageCache[pageId] = page;
            created = true;
        }

        if (!_hostCache.TryGetValue(pageId, out var host))
        {
            host = PageComposer.Current.Wrap(pageId, page);
            _hostCache[pageId] = host;
            created = true;
        }

        // 点当前页自己的按钮时不要重设内容：那会走一遍摘挂载，页面的
        // AttachedToVisualTree / Loaded 全部重跑，看起来就是"点一下卡一下"。
        bool switched = !ReferenceEquals(_currentHost, host);
        var oldHost = _currentHost;

        _currentPage = pageId;
        if (switched)
        {
            _currentHost = host;

            // 新旧页面都留在同一个 Panel 里做交叉淡入淡出：不把旧页面挪到另一个宿主，
            // 避免整棵子树摘挂载、Loaded/Attached 重跑（设置页会重新扫描 Java，
            // Agent 页会重读设置）。之前那次重挂载才是切页动画卡顿的主要来源。
            host.IsHitTestVisible = true;
            host.Opacity = 1;
            host.ZIndex = ++_pageZIndex;
            if (!PageHost.Children.Contains(host)) PageHost.Children.Add(host);

            // 毛玻璃只要在新页面第一次挂上来时套一次；缓存页面切回来效果没变，
            // 每次都全窗口扫一遍可视树纯属浪费。扫描推迟到本次渲染之后，
            // 避免页面切换的入场动画还没开始就先卡一整段同步工作。
            if (created)
                Dispatcher.UIThread.Post(GlassEffects.Refresh, DispatcherPriority.Background);

            if (oldHost is not null)
            {
                oldHost.IsHitTestVisible = false;
                if (UiAnimations.Enabled)
                {
                    // MD3 fade through：旧页 90ms 淡出，新页 210ms 从 92% 放大淡入。
                    UiAnimations.FadeThrough(oldHost, host, () => RemoveTransitionHost(oldHost));
                }
                else
                {
                    RemoveTransitionHost(oldHost);
                    UiAnimations.FadeThroughIn(host);
                }
            }
            else
            {
                UiAnimations.FadeThroughIn(host);
            }
        }

        StartMenuOverlay.IsVisible = false;
        StartButton.Classes.Set("active", false);

        foreach (var (id, button) in _navButtons)
        {
            button.Classes.Set("active", id == pageId);
        }

        // 正常切页不写日志：只有卡到明显能感知的程度（半秒以上）才留一条，便于定位是哪个页面。
        double elapsedMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
        if (elapsedMs > SeverePageSwitchMs)
        {
            MofuCore.Log.LogWrite.Write("WARN",
                $"页面切换 {pageId} 同步耗时 {elapsedMs:F1} ms（新建页面={created}）");
        }
    }

    /// <summary>交叉淡出结束后把旧页面从 PageHost 里摘掉；如果它又被导航回来则保留。</summary>
    private void RemoveTransitionHost(Control host)
    {
        host.IsHitTestVisible = true;
        if (!ReferenceEquals(host, _currentHost) && PageHost.Children.Contains(host))
        {
            PageHost.Children.Remove(host);
        }
    }

    private void OnPluginContentChanged() => Dispatcher.UIThread.Post(RefreshCurrentPageHost);

    private void RefreshCurrentPageHost()
    {
        if (!_hostCache.ContainsKey(_currentPage)) return;
        if (!_pageCache.TryGetValue(_currentPage, out var page)) return;

        // 页面本体要从旧宿主的视觉树里摘出来，否则新宿主会拒绝这个已有父级的控件
        if (page.Parent is Panel previousHost) previousHost.Children.Remove(page);

        var host = PageComposer.Current.Wrap(_currentPage, page);
        _hostCache[_currentPage] = host;

        if (_currentHost is { } oldHost) PageHost.Children.Remove(oldHost);
        PageHost.Children.Add(host);
        _currentHost = host;
        host.Opacity = 1;
        host.ZIndex = ++_pageZIndex;
        GlassEffects.Refresh();
    }

    private static string PageLabel(string id, string fallback)
    {
        var key = "Shell.Page." + (id.Length == 0 ? id : char.ToUpperInvariant(id[0]) + id[1..]);
        return L.T(key, fallback);
    }

    private void OnLanguageChanged()
    {
        RefreshTrayMenu();

        // 过渡遮罩负责合并连续触发（Play 内部去重），并在罩住后启动分段异步重建，
        // 重建段间让出 UI 线程，遮罩动画才能持续画帧、不被同步卡死。
        LanguageTransition.Play(() => _ = ReloadForLanguageAsync());
    }

    private async System.Threading.Tasks.Task ReloadForLanguageAsync()
    {
        try
        {
            // The Agent page owns the active run and unsent task drafts; don't replace it on reload.
            _pageCache.TryGetValue("mofuagent", out Control? agent);
            _hostCache.TryGetValue("mofuagent", out Control? agentHost);
            _pageCache.Clear();
            if (agent is not null) _pageCache.Add("mofuagent", agent);
            _hostCache.Clear();
            if (agentHost is not null) _hostCache.Add("mofuagent", agentHost);
            PageHost.Children.Clear();
            _currentHost = null;
            await YieldFrame();

            BuildStartMenu();
            await YieldFrame();

            Navigate(_currentPage);
            await YieldFrame();

            ReloadStartBarChoices();
            Title = L.T("Shell.AppTitle", "Mofumofu Launcher");
        }
        finally
        {
            LanguageTransition.ReportDone();
        }
    }

    // 让出一帧：Background 低于渲染/动画优先级，保证遮罩先画再干重活。
    private static async System.Threading.Tasks.Task YieldFrame()
        => await Dispatcher.UIThread.InvokeAsync(() => { }, DispatcherPriority.Background);
    private void OnThemeChanged()
    {
        BuildStartMenu();
        SyncLaunchState();
        ApplyWallpaperBackdrop();
        WallpaperService.Instance.NotifyThemeChanged();
    }

    private void OnWallpaperChanged() => ApplyWallpaperBackdrop();

    public InAppWallpaperSurface WallpaperSurface => InAppWallpaper;

    private void ApplyWallpaperBackdrop()
    {
        try
        {
            var on = WallpaperService.Instance.IsEnabled;
            var inApp = on && WallpaperService.Instance.UsesInAppSurface;
            var surface = (IBrush?)FindRes("NekoSurfaceBrush");

            // 背景不透明度：低于 100% 时背景层（渐变底 / 应用内壁纸）透出桌面，
            // 窗口本身也要转透明，DWM 才会把后面的桌面透上来；控件各画各的，不受影响
            var bgOpacity = Math.Clamp(LocalSettings.Current.BackgroundOpacity, 0, 100) / 100.0;
            var seeThrough = bgOpacity < 0.999;

            InAppWallpaper.IsVisible = inApp;
            InAppWallpaper.Opacity = bgOpacity;
            int blurPercent = WallpaperService.Instance.BlurPercent;
            int dimPercent = WallpaperService.Instance.DimPercent;
            InAppWallpaper.SetBlurPercent(inApp ? blurPercent : 0);
            WallpaperDimLayer.IsVisible = on && dimPercent > 0;
            WallpaperDimLayer.Opacity = Math.Clamp(dimPercent, 0, 100) / 100.0;
            BackdropLayer.IsVisible = !on;
            BackdropLayer.Opacity = bgOpacity;
            HeroGlowLayer.IsVisible = !on;
            HeroGlowLayer.Opacity = bgOpacity;
            RootPanel.Background = (on || seeThrough) ? Brushes.Transparent : surface;

            // 窗口自身背景：开壁纸或背景可透视时透明（透出 DWM），否则用面板色兜底
            Background = (on || seeThrough) ? Brushes.Transparent : surface;

            var blurOn = LocalSettings.Current.PanelBlur;
            if (inApp && !seeThrough)
            {
                TransparencyLevelHint = [WindowTransparencyLevel.None];
            }
            else
            {
                TransparencyLevelHint = (on || seeThrough)
                    ? [WindowTransparencyLevel.Transparent]
                    : blurOn
                        ? [WindowTransparencyLevel.AcrylicBlur, WindowTransparencyLevel.None]
                        : [WindowTransparencyLevel.None];
            }

            GlassEffects.Refresh();
        }
        catch
        {
            InAppWallpaper.IsVisible = false;
            BackdropLayer.IsVisible = true;
            HeroGlowLayer.IsVisible = true;
            RootPanel.Background = (IBrush?)FindRes("NekoSurfaceBrush");
        }
    }

    /// <summary>解锁调试页后刷新开始菜单入口。</summary>
    public void RefreshStartMenu() => BuildStartMenu();

    private void BuildStartMenu()
    {
        StartMenuPanel.Children.Clear();

        AddMenuHeader();
        AddDesktopRow();

        AddSectionCaption(L.T("Shell.StartMenu.Pages", "页面"));
        foreach (var entry in PageRegistry)
        {
            if (entry.Id == "debug" && !DebugPageAvailable) continue;
            AddMenuRow(entry.Id, PageLabel(entry.Id, entry.Label), entry.IconKey);
        }

        foreach (var (pluginPageId, pluginPage) in PluginPages)
        {
            AddPluginMenuRow(pluginPageId, pluginPage.Label, pluginPage.Icon);
        }
    }

    /// <summary>菜单顶部标识：应用图标 + 名称 + 版本号。</summary>
    private void AddMenuHeader()
    {
        var iconTile = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = new CornerRadius(9),
            Background = (IBrush)FindRes("NekoAccentSoftBrush")!,
            Child = new IconParkIcon
            {
                Kind = "IconCube",
                Width = 18,
                Height = 18,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };

        var version = typeof(MainWindow).Assembly.GetName().Version?.ToString(3) ?? "1.0.0";
        var titles = new StackPanel
        {
            Spacing = 1,
            Margin = new Thickness(10, 0, 0, 0),
            VerticalAlignment = VerticalAlignment.Center,
            Children =
            {
                new TextBlock
                {
                    Text = L.T("Shell.AppTitle", "Mofumofu Launcher"),
                    FontSize = 13.5,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = (IBrush)FindRes("NekoTextBrush")!,
                },
                new TextBlock
                {
                    Text = "v" + version,
                    FontSize = 10.5,
                    Foreground = (IBrush)FindRes("NekoDimBrush")!,
                },
            },
        };

        var header = new Grid
        {
            ColumnDefinitions = new ColumnDefinitions("Auto,*"),
            Margin = new Thickness(4, 0, 4, 8),
        };
        header.Children.Add(iconTile);
        Grid.SetColumn(titles, 1);
        header.Children.Add(titles);
        StartMenuPanel.Children.Add(header);
    }

    private void AddSectionCaption(string text)
    {
        StartMenuPanel.Children.Add(new TextBlock
        {
            Text = text,
            FontSize = 10.5,
            FontWeight = FontWeight.SemiBold,
            Foreground = (IBrush)FindRes("NekoDimBrush")!,
            Margin = new Thickness(8, 4, 0, 2),
        });
    }

    private void AddDesktopRow()
    {
        var muted = ThemeTokens.Brush("NekoMutedBrush");
        var accent = ThemeTokens.Brush("NekoAccentBrush");

        Border Bar(double width, IBrush brush) => new()
        {
            Width = width,
            Height = 3,
            CornerRadius = new CornerRadius(1.5),
            Background = brush,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        };

        var thumb = new Border
        {
            Width = 34,
            Height = 26,
            CornerRadius = new CornerRadius(4),
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Padding = new Thickness(4, 3),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Child = new StackPanel
            {
                Spacing = 3,
                Children =
                {
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 2,
                        Children = { Bar(14, muted), Bar(8, accent) },
                    },
                    new StackPanel
                    {
                        Orientation = Avalonia.Layout.Orientation.Horizontal,
                        Spacing = 2,
                        Children = { Bar(9, muted), Bar(9, muted) },
                    },
                },
            },
        };

        var content = new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children =
            {
                thumb,
                new StackPanel
                {
                    Spacing = 1,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Children =
                    {
                        new TextBlock
                        {
                            Text = L.T("Shell.StartMenu.Desktop", "桌面"),
                            FontSize = 13,
                            FontWeight = FontWeight.SemiBold,
                            Foreground = (IBrush)FindRes("NekoTextBrush")!,
                        },
                    },
                },
            },
        };

        var button = new Button { Classes = { "neko-row", "featured" }, Content = content };
        button.Click += (_, _) => Navigate("home");
        AttachTaskbarToggleMenu(button, "home");
        StartMenuPanel.Children.Add(button);
    }

    private void AddMenuRow(string id, string label, string iconKey)
    {
        var button = new Button
        {
            Classes = { "neko-row" },
            Content = BuildMenuRowContent(label, iconKey),
        };

        button.Click += (_, _) => Navigate(id);

        AttachTaskbarToggleMenu(button, id);
        StartMenuPanel.Children.Add(button);
    }

    private Control BuildMenuRowContent(string label, string iconKey) =>
        BuildMenuRowContent(label, new IconParkIcon { Kind = iconKey });

    /// <summary>菜单行内容：图标放在小圆角底托里，文字跟随主题色。</summary>
    private Control BuildMenuRowContent(string label, Control icon)
    {
        icon.Width = 14;
        icon.Height = 14;
        icon.HorizontalAlignment = HorizontalAlignment.Center;
        icon.VerticalAlignment = VerticalAlignment.Center;

        var tile = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(7),
            Background = (IBrush)FindRes("NekoFieldSoftBrush")!,
            Child = icon,
        };

        return new StackPanel
        {
            Orientation = Avalonia.Layout.Orientation.Horizontal,
            Spacing = 10,
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            Children =
            {
                tile,
                new TextBlock
                {
                    Text = label,
                    FontSize = 13,
                    VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                    Foreground = (IBrush)FindRes("NekoTextBrush")!,
                },
            },
        };
    }

    private void RebuildTaskbar()
    {
        if (TaskbarNavPanel is null) return;

        TaskbarNavPanel.Children.Clear();
        _navButtons.Clear();

        foreach (var id in LocalSettings.Current.TaskbarPages.ToList())
        {
            if (id == "debug" && !DebugPageAvailable) continue;
            var iconKey = TaskbarIconKey(id);
            if (iconKey is null) continue;

            var button = new Button
            {
                Classes = { "nav" },
                Content = new IconParkIcon
                {
                    Kind = iconKey,
                    Width = 18,
                    Height = 18,
                },
            };
            ToolTip.SetTip(button, TaskbarLabel(id));
            button.Click += (_, _) => Navigate(id);
            button.ContextMenu = BuildTaskbarMenu(id);

            TaskbarNavPanel.Children.Add(button);
            _navButtons[id] = button;
        }

        foreach (var (id, button) in _navButtons)
        {
            button.Classes.Set("active", id == _currentPage);
        }

    }

    private static string? TaskbarIconKey(string id)
    {
        if (id == "home") return "IconHome";
        if (PluginPages.ContainsKey(id)) return "IconPlugin";

        foreach (var entry in PageRegistry)
        {
            if (entry.Id == id) return entry.IconKey;
        }

        return null;
    }

    private static string TaskbarLabel(string id)
    {
        if (id == "home") return PageLabel(id, "桌面");
        if (PluginPages.TryGetValue(id, out var pluginPage)) return pluginPage.Label;

        foreach (var entry in PageRegistry)
        {
            if (entry.Id == id) return PageLabel(id, entry.Label);
        }

        return id;
    }

    /// <summary>
    /// 注册一个插件页面（IPageRegister 的宿主侧入口）；返回撤销句柄。
    /// 线程安全：非 UI 线程调用会自动调度。
    /// </summary>
    public static IDisposable RegisterPluginPage(
        string pageId,
        string label,
        Control icon,
        Func<Control> factory,
        bool isTool = false)
    {
        PluginPages[pageId] = (label, icon, factory, isTool);
        _mainInstance?.RefreshPluginPages();
        return new PluginPageToken(pageId);
    }

    public static IDisposable AppendPluginTrayWidget(string id, Control icon, Action click)
    {
        _mainInstance?.AddTrayWidget(id, icon, click);
        return new TrayWidgetToken(id);
    }

    public static void NavigateFromPlugin(string pageId) =>
        Avalonia.Threading.Dispatcher.UIThread.Post(() => _mainInstance?.Navigate(pageId));

    private sealed class TrayWidgetToken(string id) : IDisposable
    {
        public void Dispose() => _mainInstance?.RemoveTrayWidget(id);
    }

    private readonly Dictionary<string, Button> _pluginTrayButtons = new();

    private void AddTrayWidget(string id, Control icon, Action click)
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(() => AddTrayWidget(id, icon, click));
            return;
        }

        if (_pluginTrayButtons.ContainsKey(id))
        {
            RemoveTrayWidget(id);
        }

        icon.Width = 18;
        icon.Height = 18;
        var button = new Button { Classes = { "nav" }, Content = icon };
        ToolTip.SetTip(button, id);
        button.Click += (_, _) =>
        {
            try
            {
                click();
            }
            catch (Exception error)
            {
                Services.Plugins.PluginLog.Host($"托盘组件 {id} 点击回调异常：{error.Message}");
            }
        };
        PluginTrayPanel.Children.Add(button);
        _pluginTrayButtons[id] = button;
    }

    private void RemoveTrayWidget(string id)
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(() => RemoveTrayWidget(id));
            return;
        }

        if (_pluginTrayButtons.Remove(id, out var button))
        {
            PluginTrayPanel.Children.Remove(button);
        }
    }

    public static IDisposable TakeOverWallpaper(Control content)
    {
        _mainInstance?.ApplyPluginWallpaper(content);
        return new WallpaperTakeOverToken();
    }

    private sealed class PluginPageToken(string pageId) : IDisposable
    {
        public void Dispose()
        {
            PluginPages.Remove(pageId);
            _mainInstance?.RefreshPluginPages();
        }
    }

    private sealed class WallpaperTakeOverToken : IDisposable
    {
        public void Dispose() => _mainInstance?.ClearPluginWallpaper();
    }

    private void RefreshPluginPages()
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(RefreshPluginPages);
            return;
        }

        foreach (string staleId in _pageCache.Keys.Where(id => id.StartsWith("ext:", StringComparison.Ordinal))
                     .ToList())
        {
            if (PluginPages.ContainsKey(staleId)) continue;
            _pageCache.Remove(staleId);
            _hostCache.Remove(staleId);
        }

        BuildStartMenu();
        RebuildTaskbar();
    }

    private void ApplyPluginWallpaper(Control content)
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(() => ApplyPluginWallpaper(content));
            return;
        }

        WallpaperSurface.StopSlideshow();
        WallpaperSurface.IsVisible = false;
        PluginWallpaperLayer.Child = content;
        PluginWallpaperLayer.IsVisible = true;
    }

    private void ClearPluginWallpaper()
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(ClearPluginWallpaper);
            return;
        }

        PluginWallpaperLayer.Child = null;
        PluginWallpaperLayer.IsVisible = false;
        Services.Wallpaper.WallpaperService.Instance.Refresh();
    }

    private void AddPluginMenuRow(string id, string label, Control icon)
    {
        var button = new Button { Classes = { "neko-row" }, Content = BuildMenuRowContent(label, icon) };
        button.Click += (_, _) => Navigate(id);
        AttachTaskbarToggleMenu(button, id);
        StartMenuPanel.Children.Add(button);
    }

    private ContextMenu BuildTaskbarMenu(string id)
    {
        var item = new MenuItem { Header = L.T("Shell.Taskbar.Remove", "从任务栏移除") };
        item.Click += (_, _) => SetTaskbarPage(id, false);

        var menu = new ContextMenu();
        menu.Items.Add(item);
        return menu;
    }

    private void AttachTaskbarToggleMenu(Button button, string id)
    {
        if (TaskbarIconKey(id) is null) return;

        var toggle = new MenuItem();
        var menu = new ContextMenu();
        menu.Opening += (_, _) =>
        {
            toggle.Header = LocalSettings.Current.TaskbarPages.Contains(id)
                ? L.T("Shell.Taskbar.Remove", "从任务栏移除")
                : L.T("Shell.Taskbar.Add", "添加到任务栏");
        };
        toggle.Click += (_, _) =>
            SetTaskbarPage(id, !LocalSettings.Current.TaskbarPages.Contains(id));
        menu.Items.Add(toggle);
        button.ContextMenu = menu;
    }

    private void SetTaskbarPage(string id, bool visible)
    {
        var pages = LocalSettings.Current.TaskbarPages;

        if (visible)
        {
            if (!pages.Contains(id)) pages.Add(id);
        }
        else
        {
            pages.RemoveAll(page => page == id);
        }

        LocalSettings.Save();
        RebuildTaskbar();
        if (StartMenuOverlay.IsVisible) BuildStartMenu();

        var label = TaskbarLabel(id);
        Shell.Toast(visible
            ? L.T("Shell.Taskbar.Added", "已添加「{0}」到任务栏", label)
            : L.T("Shell.Taskbar.Removed", "已从任务栏移除「{0}」", label));
    }

    private void OpenCreatorTool(string toolId)
    {
        Navigate("creator");
        if (_pageCache.TryGetValue("creator", out var page) && page is CreatorView creator)
        {
            creator.OpenToolById(toolId);
        }
    }

    private void ShowToast(string message)
    {
        var accent = ThemeTokens.Brush("NekoAccentBrush");

        var icon = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = new CornerRadius(13),
            Background = ThemeTokens.WithAlpha("NekoAccentBrush", 0.15),
            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Top,
            Child = new IconParkIcon
            {
                Kind = "IconFluentInfo",
                Width = 14,
                Height = 14,
                HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Center,
                VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
            },
        };

        var text = new StackPanel
        {
            Spacing = 2,
            Margin = new Thickness(10, 0, 0, 0),
            Children =
            {
                new TextBlock
                {
                    Text = "Mofumofu Launcher",
                    FontSize = 11,
                    FontWeight = FontWeight.SemiBold,
                    Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                },
                new TextBlock
                {
                    Text = message,
                    FontSize = 12.5,
                    Foreground = ThemeTokens.Brush("NekoTextBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
            },
        };

        var content = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*") };
        content.Children.Add(icon);
        Grid.SetColumn(text, 1);
        content.Children.Add(text);

        var toast = new Border
        {
            Width = 340,
            CornerRadius = new CornerRadius(10),
            Padding = new Thickness(12, 10),
            Background = ThemeTokens.Brush("NekoDialogBrush"),
            BorderBrush = ThemeTokens.Brush("NekoAccentBrush"),
            BorderThickness = new Thickness(1),
            Opacity = 0,
            RenderTransform = TransformOperations.Parse("translateX(-80px)"),
            Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = Visual.OpacityProperty,
                    Duration = TimeSpan.FromMilliseconds(180),
                },
                new TransformOperationsTransition
                {
                    Property = Visual.RenderTransformProperty,
                    Duration = TimeSpan.FromMilliseconds(240),
                    Easing = new CubicEaseOut(),
                },
            },
            Child = content,
        };

        while (ToastStack.Children.Count >= 4)
        {
            ToastStack.Children.RemoveAt(0);
        }

        ToastStack.Children.Add(toast);
        Dispatcher.UIThread.Post(() =>
        {
            toast.Opacity = 1;
            toast.RenderTransform = TransformOperations.Parse("translateX(0px)");
        }, DispatcherPriority.Render);

        _ = DismissToastAsync(toast);
    }

    private async System.Threading.Tasks.Task DismissToastAsync(Border toast)
    {
        await System.Threading.Tasks.Task.Delay(TimeSpan.FromSeconds(2.6));

        if (!ToastStack.Children.Contains(toast)) return;

        toast.Opacity = 0;
        toast.RenderTransform = TransformOperations.Parse("translateX(-150px)");
        await System.Threading.Tasks.Task.Delay(ToastExitAnimationMs);
        ToastStack.Children.Remove(toast);
    }

    private void ShowDialog(string title, object content, Control? anchor)
    {
        if (DialogHost.Manager is null) return;

        // Rewind 之类的自定义弹窗内容自带标题与不透明底板：不要再让弹窗宿主画半透明标题带，
        // 否则标题条会透出下层页面、和内容叠在一起。
        var selfTitled = title is "Rewind" or "快照";

        DialogHost.Manager.CreateDialog()
            .WithTitle(selfTitled ? string.Empty : title)
            .WithContent(content)
            .From(anchor)
            .Dismiss()
            .ByClickingBackground()
            .TryShow();
    }

    private List<AccountChoice> _accountChoices = [];
    private AccountChoice? _selectedAccount;
    private IReadOnlyList<InstanceSnapshot> _instanceSnapshots = Array.Empty<InstanceSnapshot>();

    private void ReloadStartBarChoices()
    {
        _instanceSnapshots = InstanceCatalog.Scan();

        var desired = FindSelectedInstance() ?? _instanceSnapshots.FirstOrDefault();
        if (desired is not null && !string.Equals(desired.Id, GameState.SelectedVersion, StringComparison.Ordinal))
        {
            GameState.SetVersion(desired.Id);
        }

        UpdateInstanceChip(desired);

        var accounts = BuildAccountChoices();
        var desiredAccount = accounts.FirstOrDefault(a => a.Name == GameState.SelectedAccount)
                             ?? accounts.FirstOrDefault();

        _accountChoices = accounts;
        _selectedAccount = desiredAccount;

        if (desiredAccount is not null && desiredAccount.Name != GameState.SelectedAccount)
        {
            GameState.SetAccount(desiredAccount.Name);
        }

        UpdateAccountChip(_selectedAccount);
        RefreshTrayMenu();
    }

    private InstanceSnapshot? FindSelectedInstance()
    {
        var selectedId = GameState.SelectedVersion;
        return _instanceSnapshots.FirstOrDefault(item =>
                   string.Equals(item.Id, selectedId, StringComparison.OrdinalIgnoreCase))
               ?? _instanceSnapshots.FirstOrDefault(item =>
                   string.Equals(item.Name, selectedId, StringComparison.OrdinalIgnoreCase));
    }

    private void SyncStartBarSelection()
    {
        var match = _accountChoices.FirstOrDefault(a => a.Name == GameState.SelectedAccount);
        if (match is not null) _selectedAccount = match;

        UpdateAccountChip(_selectedAccount);
        UpdateInstanceChip(FindSelectedInstance());
    }

    private void UpdateInstanceChip(InstanceSnapshot? instance)
    {
        if (InstanceChipName is null) return;

        var hasInstance = instance is not null;
        InstanceChipName.Text = hasInstance
            ? instance!.Name
            : L.T("Shell.StartBar.SelectInstance", "选择实例");
        InstanceChipName.Foreground = ThemeTokens.Brush(
            hasInstance ? "NekoTextBrush" : "NekoMutedBrush");

        var hasIcon = instance?.Icon is not null;
        InstanceChipIcon.Source = instance?.Icon;
        InstanceChipIconBox.IsVisible = hasIcon;
        InstanceChipFallback.IsVisible = !hasIcon;

        InstanceChip.IsEnabled = !GameState.IsRunning;
        ToolTip.SetTip(InstanceChip, L.T(
            GameState.IsRunning ? "Shell.StartBar.InstanceBusy" : "Shell.StartBar.InstanceTip",
            GameState.IsRunning ? "游戏运行中，无法切换实例" : "切换游戏实例"));
    }

    private void OnInstanceChipClick(object? sender, RoutedEventArgs e)
    {
        if (GameState.IsRunning) return;

        var picker = new InstancePickerPopover(
            _instanceSnapshots,
            FindSelectedInstance()?.Id,
            GameState.IsRunning ? GameState.SelectedVersion : null,
            SelectInstance,
            () => Shell.Go("instances"),
            () => Shell.Go("download"));

        MofuPopover.Show(InstanceChip, picker, true);
    }

    private void SelectInstance(string id)
    {
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!string.Equals(GameState.SelectedVersion, id, StringComparison.Ordinal))
        {
            GameState.SetVersion(id);
        }

        LocalSettings.Current.SelectedInstanceId = id;
        LocalSettings.Save();
        UpdateInstanceChip(_instanceSnapshots.FirstOrDefault(item =>
            string.Equals(item.Id, id, StringComparison.OrdinalIgnoreCase)));
        RefreshTrayMenu();
    }

    private void OnAccountChipClick(object? sender, RoutedEventArgs e)
    {
        var picker = new AccountPickerPopover(
            _accountChoices,
            _selectedAccount,
            SelectAccount,
            () => Shell.Go("account"),
            ShowAddAccountDialog);

        MofuPopover.Show(AccountChip, picker, true);
    }

    /// <summary>开始栏浮层里的「添加账号」：与账户页共用同一个三标签面板。</summary>
    private void ShowAddAccountDialog()
    {
        var panel = new AddAccountPanel();
        panel.AccountAdded += name =>
        {
            MofuDialog.Close(panel);
            Shell.Toast(L.T("Account.Toast.Added", "已添加账号「{0}」", name));
        };

        Shell.Dialog(panel, L.T("Account.Add.Title", "添加账号"), AccountChip);
    }

    private void SelectAccount(AccountChoice choice)
    {
        GameState.SetAccount(choice.Name);
        LocalSettings.Current.SelectedAccountName = choice.Name;
        LocalSettings.Save();
        _selectedAccount = choice;
        UpdateAccountChip(choice);
    }

    private void UpdateAccountChip(AccountChoice? account)
    {
        if (AccountChipName is null) return;

        var hasAccount = account is not null;
        AccountChipName.Text = hasAccount
            ? account!.DisplayName
            : L.T("Shell.StartBar.NoAccount", "未选择账号");
        AccountChipName.Foreground = ThemeTokens.Brush(
            hasAccount ? "NekoTextBrush" : "NekoMutedBrush");

        var hasHead = account?.Head is not null;
        AccountChipIcon.Source = account?.Head;
        AccountChipIconBox.IsVisible = hasHead;
        AccountChipFallback.IsVisible = !hasHead;
    }

    private static List<VersionChoice> BuildVersionChoices()
    {
        return InstanceCatalog.Scan()
            .Select(item => new VersionChoice { Id = item.Id, DisplayName = item.Name, Icon = item.Icon })
            .ToList();
    }

    private List<AccountChoice> BuildAccountChoices()
    {
        var names = new List<string>();

        try
        {
            var handle = new MofuCore.Account.MinecraftTokenHandle();
            foreach (var account in handle.LoadMicrosoftAccounts())
            {
                if (!string.IsNullOrWhiteSpace(account.Username)) names.Add(account.Username);
            }

            foreach (var credential in handle.LoadAuthlibCredentials())
            {
                var name = string.IsNullOrWhiteSpace(credential.ProfileName)
                    ? credential.Username
                    : credential.ProfileName;
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }

            foreach (var name in handle.LoadOfflineAccounts())
            {
                if (!string.IsNullOrWhiteSpace(name)) names.Add(name);
            }
        }
        catch
        {
        }

        // 没选账号时 GameState.SelectedAccount 返回的是「未选择账号」占位文案，不能当成账号名并进列表
        if (GameState.HasSelectedAccount) names.Add(GameState.SelectedAccount);

        var choices = new List<AccountChoice>();
        foreach (var name in names.Distinct(StringComparer.OrdinalIgnoreCase))
        {
            var choice = new AccountChoice { Name = name };
            choices.Add(choice);
            _ = FillSkinHeadAsync(choice);
        }

        return choices;
    }

    private async System.Threading.Tasks.Task FillSkinHeadAsync(AccountChoice choice)
    {
        try
        {
            var head = await SkinHeadService.LoadHeadAsync(choice.Name).ConfigureAwait(false);
            if (head is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                choice.Head = head;
                if (ReferenceEquals(choice, _selectedAccount)) UpdateAccountChip(choice);
            });
        }
        catch
        {
        }
    }

    private static string ProfileSkinRoot() => Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Mofumofu.Launcher",
        "skins");

    private TrayIcon? _trayIcon;
    private bool _forceClose;
    private bool _closePromptOpen;

    /// <summary>托盘菜单固定项；插件项插在 <see cref="_trayPluginAnchor"/> 之前、退出项之上。</summary>
    private NativeMenuItem? _trayShowItem;
    private NativeMenuItem? _trayLaunchItem;
    private NativeMenuItemBase? _trayPluginAnchor;
    private NativeMenuItem? _trayExitItem;
    private readonly Dictionary<string, NativeMenuItem> _pluginTrayItems = new();

    /// <summary>托盘提示默认文案；插件通知临时占用后要还原。</summary>
    private const string DefaultTrayToolTip = "Mofumofu Launcher";

    /// <summary>收进托盘前的窗口状态：还原时最大化窗口不该被打回普通大小。</summary>
    private WindowState _stateBeforeTrayHide = WindowState.Normal;

    public void ApplyAppearanceSettings()
    {
        UiAnimations.Enabled = LocalSettings.Current.UiAnimations;
        NekoWindow.GlobalAnimationsEnabled = LocalSettings.Current.WindowAnimations;
        NekoWindow.GlobalCustomChrome = LocalSettings.Current.CustomWindowChrome;
        CustomChrome = LocalSettings.Current.CustomWindowChrome;
        // 背景不透明度统一在 ApplyWallpaperBackdrop 里套（连带窗口透明切换）
        ApplyWallpaperBackdrop();
    }

    private void InitializeTrayIcon()
    {
        try
        {
            using var stream = AssetLoader.Open(new Uri("avares://Mofumofu.Launcher/Assets/appicon.png"));
            var icon = new WindowIcon(stream);

            _trayShowItem = new NativeMenuItem { Header = L.T("Shell.Tray.Show", "显示主窗口") };
            _trayShowItem.Click += (_, _) => RestoreFromTray();

            _trayLaunchItem = new NativeMenuItem { Header = L.T("Shell.Tray.LaunchNone", "启动（未选择实例）") };
            _trayLaunchItem.Click += (_, _) => LaunchFromTray();

            _trayPluginAnchor = new NativeMenuItemSeparator();

            _trayExitItem = new NativeMenuItem { Header = L.T("Shell.Tray.Exit", "退出启动器") };
            _trayExitItem.Click += (_, _) => ExitApplication();

            _trayIcon = new TrayIcon
            {
                Icon = icon,
                ToolTipText = DefaultTrayToolTip,
                IsVisible = true,
                Menu = new NativeMenu
                {
                    Items =
                    {
                        _trayShowItem,
                        new NativeMenuItemSeparator(),
                        _trayLaunchItem,
                        _trayPluginAnchor,
                        _trayExitItem,
                    },
                },
            };

            // TrayIcon 必须挂在 Application.TrayIcons 上才会真正显示到系统托盘区，
            // 独立 new 出来的实例不会出现（表现为最小化到托盘后程序“消失”）。
            TrayIcon.SetIcons(Application.Current!, new TrayIcons { _trayIcon });

            // 左键点击只负责把窗口拉回来；按约定只有「关闭」才会收进托盘。
            _trayIcon.Clicked += (_, _) => RestoreFromTray();

            RefreshTrayMenu();
        }
        catch (Exception error)
        {
            // 托盘建不起来不再静默：写日志，关闭按钮会退化成最小化到任务栏。
            _trayIcon = null;
            _trayShowItem = null;
            _trayLaunchItem = null;
            _trayPluginAnchor = null;
            _trayExitItem = null;
            LogWrite.Write("WARN", "托盘图标初始化失败，「最小化到托盘」将退化为最小化到任务栏：" + error.Message);
        }
    }

    private bool HasTray => _trayIcon is not null;

    /// <summary>刷新托盘菜单文案与可用状态：语言、当前实例、启动状态任一变化都要重算。</summary>
    private void RefreshTrayMenu()
    {
        if (_trayIcon is null) return;
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(RefreshTrayMenu);
            return;
        }

        if (_trayShowItem is not null) _trayShowItem.Header = L.T("Shell.Tray.Show", "显示主窗口");
        if (_trayExitItem is not null) _trayExitItem.Header = L.T("Shell.Tray.Exit", "退出启动器");
        if (_trayLaunchItem is null) return;

        var instance = FindSelectedInstance();
        _trayLaunchItem.Header = instance is null
            ? L.T("Shell.Tray.LaunchNone", "启动（未选择实例）")
            : L.T("Shell.Tray.Launch", "启动 - {0}", instance.Name);
        // 只在空闲时可用：游戏运行中点它会变成「停止游戏」，与菜单文案不符。
        _trayLaunchItem.IsEnabled = instance is not null
                                     && LaunchController.Shared.State == LaunchUiState.Idle
                                     && !GameState.IsRunning;
    }

    private void LaunchFromTray()
    {
        if (LaunchController.Shared.State != LaunchUiState.Idle || GameState.IsRunning) return;

        if (!GameState.HasSelectedVersion)
        {
            // 提示要在窗口里才看得见，先把窗口拉回来。
            RestoreFromTray();
            Shell.Toast(L.T("Shell.Toast.NoVersion", "请先在下载页下载或选择一个游戏版本"));
            return;
        }

        LaunchController.Shared.Toggle();
    }

    public static IDisposable AppendPluginTrayMenuItem(string id, string label, Action click)
    {
        _mainInstance?.AddTrayMenuItem(id, label, click);
        return new PluginTrayToken(id);
    }

    public static void ShowPluginTrayNotification(string title, string message)
    {
        if (_mainInstance?._trayIcon is { } tray)
        {
            // Avalonia 12 的 TrayIcon 没有统一气泡 API：用托盘提示临时承载标题，5 秒后还原默认提示。
            tray.ToolTipText = title;
            DispatcherTimer.RunOnce(() =>
            {
                if (_mainInstance?._trayIcon is { } current) current.ToolTipText = DefaultTrayToolTip;
            }, TimeSpan.FromSeconds(5));
        }
        Shell.Toast($"[{title}] {message}");
    }

    private sealed class PluginTrayToken(string id) : IDisposable
    {
        public void Dispose() => _mainInstance?.RemoveTrayMenuItem(id);
    }

    private void AddTrayMenuItem(string id, string label, Action click)
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(() => AddTrayMenuItem(id, label, click));
            return;
        }

        if (_trayIcon?.Menu is not { } menu) return;
        RemoveTrayMenuItem(id);

        var item = new NativeMenuItem { Header = label };
        item.Click += (_, _) =>
        {
            try
            {
                click();
            }
            catch (Exception error)
            {
                Services.Plugins.PluginLog.Host($"托盘菜单 {id} 点击异常：{error.Message}");
            }
        };
        _pluginTrayItems[id] = item;

        // 插件项插在「启动」之后、退出之上的分隔线之前。
        int insertAt = _trayPluginAnchor is { } anchor && menu.Items.Contains(anchor)
            ? menu.Items.IndexOf(anchor)
            : (_trayExitItem is { } exitItem ? menu.Items.IndexOf(exitItem) : menu.Items.Count);
        if (insertAt < 0) insertAt = menu.Items.Count;
        menu.Items.Insert(insertAt, item);
    }

    private void RemoveTrayMenuItem(string id)
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(() => RemoveTrayMenuItem(id));
            return;
        }

        if (_pluginTrayItems.Remove(id, out var item))
        {
            _trayIcon?.Menu?.Items.Remove(item);
        }
    }

    private void HideToTray()
    {
        if (!HasTray)
        {
            WindowState = WindowState.Minimized;
            return;
        }

        // 记住隐藏前的状态：还原时最大化窗口不该被打回普通大小。
        if (WindowState != WindowState.Minimized) _stateBeforeTrayHide = WindowState;
        Hide();
    }

    public void RestoreFromTray()
    {
        if (!IsVisible) Show();

        WindowState = _stateBeforeTrayHide == WindowState.Maximized
            ? WindowState.Maximized
            : WindowState.Normal;
        Activate();
    }

    /// <summary>第二实例通过命名管道唤醒本实例时调用：把窗口（可能收在托盘里）拉回前台。</summary>
    public static bool TryActivateFromSecondInstance()
    {
        var window = _mainInstance;
        if (window is null) return false;

        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(() => window.RestoreFromTray());
            return true;
        }

        window.RestoreFromTray();
        return true;
    }

    private void ExitApplication()
    {
        _forceClose = true;
        if (_trayIcon is { } icon)
        {
            TrayIcon.GetIcons(Application.Current!)?.Remove(icon);
            icon.Dispose();
        }
        _trayIcon = null;
        Close();
    }

    /// <summary>上一次处于普通状态时的窗口尺寸；最大化 / 最小化期间不更新，避免把满屏尺寸记成下次启动大小。</summary>
    private double _normalWidth;
    private double _normalHeight;

    /// <summary>
    /// 启动时套用上次记住的窗口尺寸；没有记忆值（或值非法）就按 XAML 里的最小尺寸启动。
    /// 记忆值可能来自更大的屏幕，所以再夹到当前屏幕工作区，避免窗口比屏幕还大。
    /// </summary>
    private void ApplyRememberedWindowSize()
    {
        var settings = LocalSettings.Current;
        double width = settings.WindowWidth;
        double height = settings.WindowHeight;

        if (!IsUsableSize(width, height))
        {
            width = MinWidth;
            height = MinHeight;
        }

        if (TryGetWorkAreaInDips(out double maxWidth, out double maxHeight))
        {
            width = Math.Min(width, maxWidth);
            height = Math.Min(height, maxHeight);
        }

        // MinWidth / MinHeight 由 XAML 兜底：屏幕比最小尺寸还小时宁可溢出也不违反最小尺寸。
        Width = Math.Max(width, MinWidth);
        Height = Math.Max(height, MinHeight);
        _normalWidth = Width;
        _normalHeight = Height;
    }

    private void OnWindowSizeChanged(object? sender, SizeChangedEventArgs e)
    {
        // 只记普通状态下的尺寸：最大化 / 最小化以及开窗动画的中间帧都不该成为下次启动大小。
        if (WindowState != WindowState.Normal) return;
        if (!IsUsableSize(e.NewSize.Width, e.NewSize.Height)) return;
        if (e.NewSize.Width < MinWidth || e.NewSize.Height < MinHeight) return;

        _normalWidth = e.NewSize.Width;
        _normalHeight = e.NewSize.Height;
    }

    /// <summary>关闭 / 收进托盘前把普通状态下的尺寸写回设置，随后由 OnWindowClosing 里的 Save 落盘。</summary>
    private void RememberWindowSize()
    {
        if (!IsUsableSize(_normalWidth, _normalHeight)) return;

        LocalSettings.Current.WindowWidth = _normalWidth;
        LocalSettings.Current.WindowHeight = _normalHeight;
    }

    private static bool IsUsableSize(double width, double height) =>
        double.IsFinite(width) && double.IsFinite(height) && width > 0 && height > 0;

    /// <summary>当前主屏幕工作区（换算成设备无关像素），拿不到时返回 false 交给 MinWidth / MinHeight 兜底。</summary>
    private bool TryGetWorkAreaInDips(out double width, out double height)
    {
        width = 0;
        height = 0;
        try
        {
            Screen? screen = Screens.Primary ?? Screens.All.FirstOrDefault();
            if (screen is null) return false;

            double scaling = screen.Scaling > 0 ? screen.Scaling : 1;
            width = screen.WorkingArea.Width / scaling;
            height = screen.WorkingArea.Height / scaling;
            return IsUsableSize(width, height);
        }
        catch
        {
            return false;
        }
    }

    private void OnWindowClosing(object? sender, WindowClosingEventArgs e)
    {
        RememberWindowSize();
        LocalSettings.Save();

        if (_forceClose) return;

        var action = LocalSettings.Current.CloseAction;
        if (string.Equals(action, "tray", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            HideToTray();
            return;
        }

        if (string.Equals(action, "ask", StringComparison.OrdinalIgnoreCase))
        {
            e.Cancel = true;
            ShowClosePrompt();
        }
    }

    private void ShowClosePrompt()
    {
        // 弹窗已经开着时再点关闭：什么都不做（原来会静默收进托盘）。
        if (_closePromptOpen) return;

        if (DialogHost.Manager is null)
        {
            // 没有对话框宿主就问不了：有托盘收托盘，没有才退出。
            if (HasTray) HideToTray();
            else ExitApplication();
            return;
        }

        _closePromptOpen = true;
        // 状态由弹窗关闭事件复位（点背景关掉也算），不再用 30 秒计时器兜底。
        DialogHost.Manager.OnDialogDismissed += OnClosePromptDismissed;

        try
        {
            var panel = new StackPanel { Spacing = 14, Width = 340 };
            panel.Children.Add(new TextBlock
            {
                Text = L.T("Shell.Close.Prompt", "要退出启动器，还是最小化到系统托盘？"),
                TextWrapping = TextWrapping.Wrap,
            });

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            var minimize = new Button { Content = L.T("Shell.Close.Minimize", "最小化到托盘") };
            minimize.Classes.Add("ghost");
            minimize.Click += (_, _) =>
            {
                DialogHost.Manager?.DismissDialog();
                HideToTray();
            };

            var exit = new Button { Content = L.T("Shell.Close.Exit", "退出") };
            exit.Classes.Add("primary");
            exit.Click += (_, _) =>
            {
                DialogHost.Manager?.DismissDialog();
                ExitApplication();
            };

            buttons.Children.Add(minimize);
            buttons.Children.Add(exit);
            panel.Children.Add(buttons);

            DialogHost.Manager.CreateDialog()
                .WithTitle(L.T("Shell.Close.Title", "关闭启动器"))
                .WithContent(panel)
                .Dismiss()
                .ByClickingBackground()
                .TryShow();
        }
        catch (Exception error)
        {
            ResetClosePrompt();
            LogWrite.Write("WARN", "关闭确认弹窗创建失败：" + error.Message);
        }
    }

    private void OnClosePromptDismissed(object? sender, EventArgs e) => ResetClosePrompt();

    private void ResetClosePrompt()
    {
        if (!_closePromptOpen) return;

        _closePromptOpen = false;
        if (DialogHost.Manager is { } manager) manager.OnDialogDismissed -= OnClosePromptDismissed;
    }

    private void OnLaunchBarRefreshRequested()
    {
        ReloadStartBarChoices();
        SyncLaunchState();
    }

    /// <summary>账号集合变了（任意入口新增 / 删除 / 改默认）：开始栏重读存储，列表不再停留在旧快照。</summary>
    private void OnAccountsChanged() => ReloadStartBarChoices();

    private void SyncLaunchState()
    {
        if (LaunchText is null) return;

        LaunchUiState state = LaunchController.Shared.State;
        bool launching = state == LaunchUiState.Launching;

        LaunchIcon.Kind = state == LaunchUiState.Idle ? "IconPlay" : "IconStop";
        LaunchIcon.IsVisible = !launching;
        LaunchSpinner.IsVisible = launching;
        LaunchProgressBar.IsVisible = launching;
        LaunchCancelHint.IsVisible = launching;

        LaunchText.Text = state switch
        {
            LaunchUiState.Launching => LaunchController.Shared.Activity,
            LaunchUiState.Running => L.T("Shell.StartBar.Stop", "停止游戏"),
            _ => L.T("Shell.StartBar.Launch", "启动游戏"),
        };

        if (launching) LaunchProgressBar.Value = LaunchController.Shared.OverallProgress;

        SyncStartBarSelection();
        RefreshTrayMenu();
    }

    private void OnLaunchStateChanged(LaunchUiState state) => SyncLaunchState();

    private void OnLaunchProgressChanged(double overall, string activity)
    {
        if (LaunchController.Shared.State != LaunchUiState.Launching) return;

        LaunchProgressBar.Value = overall;
        LaunchText.Text = activity;
    }

    private bool _startMenuClosing;

    private async void OnStartButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_startMenuClosing) return;

        if (StartMenuOverlay.IsVisible)
        {
            await CloseStartMenuAsync();
            return;
        }

        OpenStartMenu();
    }

    private void OpenStartMenu()
    {
        UiAnimations.Reset(StartMenuCard);
        UiAnimations.Reset(StartMenuScrim);
        UiAnimations.Reset(StartMenuAura);
        StartMenuOverlay.IsVisible = true;
        // 开始菜单是动态显隐的浮层，显示时补一次 NekoUI 毛玻璃。
        GlassEffects.ApplyToGlassSurface(StartMenuCard);
        ApplyStartMenuAura();
        StartButton.Classes.Set("active", true);

        // 卡片：弹簧过冲从左下角弹起；遮罩同步淡入；辉光先亮后落；
        // 菜单项从左往右错峰滑入，整体像"展开"而不是"出现"。
        UiAnimations.PopInSpring(StartMenuCard, 0.78, 30, 460);
        UiAnimations.FadeIn(StartMenuScrim, 220);
        UiAnimations.GlowIn(StartMenuAura, 0.42, 640);
        UiAnimations.StaggerFromLeft(StartMenuPanel.Children, 28, 320, -26);
    }

    /// <summary>辉光层的阴影取当前强调色，主题切换后重新打开菜单即可跟随。</summary>
    private void ApplyStartMenuAura()
    {
        Color accent = ThemeTokens.Color("NekoAccentBrush");
        if (accent.A == 0) return;

        StartMenuAura.BoxShadow = BoxShadows.Parse(
            $"0 0 46 2 #{(byte)0x7A:X2}{accent.R:X2}{accent.G:X2}{accent.B:X2}");
    }

    private async System.Threading.Tasks.Task CloseStartMenuAsync()
    {
        if (!StartMenuOverlay.IsVisible || _startMenuClosing) return;

        _startMenuClosing = true;
        UiAnimations.PopOut(StartMenuCard, 0.9, 18, StartMenuAnimationMs);
        UiAnimations.FadeOut(StartMenuScrim, StartMenuAnimationMs);
        UiAnimations.FadeOut(StartMenuAura, StartMenuAnimationMs);
        await System.Threading.Tasks.Task.Delay(StartMenuAnimationMs + 20);

        StartMenuOverlay.IsVisible = false;
        StartButton.Classes.Set("active", false);
        UiAnimations.Reset(StartMenuCard);
        UiAnimations.Reset(StartMenuScrim);
        UiAnimations.Reset(StartMenuAura);
        // 行内可能还有没跑完的错峰入场，一并作废，避免下次打开时残留半透明。
        foreach (var child in StartMenuPanel.Children)
        {
            UiAnimations.Reset(child);
        }

        _startMenuClosing = false;
    }

    private async void OnStartMenuOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, StartMenuOverlay)) return;

        e.Handled = true;
        await CloseStartMenuAsync();
    }

    private void OnLaunchButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (LaunchController.Shared.State == LaunchUiState.Idle && !GameState.HasSelectedVersion)
        {
            Shell.Toast(L.T("Shell.Toast.NoVersion", "请先在下载页下载或选择一个游戏版本"));
            return;
        }

        LaunchController.Shared.Toggle();
    }

    private void OnWindowKeyDown(object? sender, KeyEventArgs e)
    {
        if (e.Key == Key.Escape)
        {
            if (StartMenuOverlay.IsVisible)
            {
                _ = CloseStartMenuAsync();
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        Shell.PageRequested -= Navigate;
        Shell.AgentTaskRequested -= OpenAgentTask;
        Shell.ToastRequested -= ShowToast;
        Shell.DialogRequested -= ShowDialog;
        Shell.ToolRequested -= OpenCreatorTool;
        Shell.ExitRequested -= ExitApplication;
        ResetClosePrompt();
        PageComposer.Changed -= OnPluginContentChanged;
        GameState.Changed -= SyncLaunchState;
        AccountsChanged.Changed -= OnAccountsChanged;
        LaunchController.Shared.StateChanged -= OnLaunchStateChanged;
        LaunchController.Shared.ProgressChanged -= OnLaunchProgressChanged;
        DownloadTaskService.Flush();
        LaunchBarRefresh.Requested -= OnLaunchBarRefreshRequested;
        ThemeManager.ThemeChanged -= OnThemeChanged;
        L.LanguageChanged -= OnLanguageChanged;
        WallpaperService.Instance.Changed -= OnWallpaperChanged;
        base.OnClosed(e);
    }
}
