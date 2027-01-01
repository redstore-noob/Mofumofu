using NekoUI.Controls;
using Mofumofu.Launcher.Controls;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Reflection;
using System.Threading;
using System.Threading.Tasks;
using System.Linq;
using Avalonia;
using Avalonia.Animation;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Notifications;
using Avalonia.Controls.Primitives;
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
using NekoUI.Services;

namespace Mofumofu.Launcher;

public partial class MainWindow : NekoWindow
{
    private const int ToastExitAnimationMs = 260;

    // 已声明可停用的页面用「保留挂载 + 透明度归零」隐藏：
    // 页面留在树上，布局结果继续有效，切回来不必把整棵子树重新测量一遍。
    // 未声明可停用的页面仍走物理摘挂（它们依赖 Detach 清理子控件资源）。

    /// <summary>页面切换同步耗时超过这个值才写日志：正常切页不该占日志，只有明显卡顿才留痕。</summary>
    private const double SeverePageSwitchMs = 500;
    private const int StartMenuAnimationMs = 180;
    private const int LaunchpadAnimationMs = 200;

    /// <summary>全屏启动台入口类型：普通页面、工具文件夹、文件夹里的单个工具。</summary>
    private enum LaunchpadEntryKind
    {
        Page,
        ToolFolder,
        Tool,
    }

    /// <summary>全屏启动台的一个入口：页面 id、显示名、图标；工具文件夹额外带子项。</summary>
    private sealed record LaunchpadEntry(
        string Id,
        string Label,
        string IconKey,
        LaunchpadEntryKind Kind = LaunchpadEntryKind.Page,
        IReadOnlyList<LaunchpadEntry>? Children = null,
        string? ToolId = null);

    private IReadOnlyList<LaunchpadEntry> _launchpadEntries = Array.Empty<LaunchpadEntry>();
    private string? _launchpadOpenFolderId;
    private bool _launchpadClosing;
    private bool _launchpadWebSuspended;
    private int _launchpadColumns;

    /// <summary>非全屏开始菜单里「工具」下拉框的展开状态与控件引用（菜单重建时保留展开状态）。</summary>
    private bool _toolsDropdownExpanded;
    private StackPanel? _toolsDropdownPanel;
    private IconParkIcon? _toolsDropdownChevron;

    private static readonly (string Id, string Label, string IconKey, string Hint)[] PageRegistry =
    {
        ("account", "账户", "IconAccount", "账号、皮肤与披风"),
        ("download", "下载", "IconDownload", "版本与内容下载"),
        ("instances", "实例", "IconCube", "游戏实例与版本"),
        ("music", "音乐", "IconMusic", "本地音乐播放器"),
        ("online", "联机", "IconGlobe", "房间与公网联机"),
        ("servers", "服务器", "IconServer", "本机托管与收藏"),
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

    /// <summary>页面最近使用顺序：超出缓存预算时按它做 LRU 回收。</summary>
    private readonly PageCacheLru _pageLru = new();

    private readonly Dictionary<string, Button> _navButtons = new();

    /// <summary>下载环提示文案的上一次取值：-1 保证首次刷新一定写一遍 ToolTip。</summary>
    private int _lastRingCount = -1;
    private int _lastRingPercent = -1;

    /// <summary>上一次应用主题时的界面风格（NekoUI / OreUI）：风格切换要重建内置页面，清掉代码里固化的圆角。</summary>
    private bool _lastOreUiStyle;

    /// <summary>上一次套毛玻璃 / 背景快照时用的背景不透明度；变了要作废预模糊底图。</summary>
    private int _appliedBackgroundOpacity = -1;

    /// <summary>游戏窗口就绪后是否已挂起毛玻璃并清过页面缓存（窗口就绪 / 游戏结束收尾时翻转）。</summary>
    private bool _gameWindowReady;
    private bool _styleRebuildQueued;

    public MainWindow() : this(null) { }

    internal MainWindow(Task<IReadOnlyList<string>>? accountPreload)
    {
        PerfTrace.Mark("main-window-ctor-start");
        // 主窗口创建前先把全局开关同步给 NekoWindow；base 构造已经注册了当前窗口实例。
        UiAnimations.Enabled = LocalSettings.Current.UiAnimations;
        NekoWindow.GlobalAnimationsEnabled =
            LocalSettings.Current.WindowAnimations && PerformancePolicy.AnimationsAllowed;
        NekoWindow.GlobalCustomChrome = LocalSettings.Current.CustomWindowChrome;

        // 开场动画（NekoWindow 210 ms 缩放淡入）期间先不构建预模糊快照：它是 UI 线程同步
        // 60–100 ms 的渲染 + 模糊，放在首帧后会直接截断开场动画；延后到动画结束再补建，
        // 期间卡片保持原生毛玻璃，画面等价。帧率探针沿用原时序，免得构建落进采样窗口。
        if (!FrameProbe.ProbeMode)
            PreBlurGlass.HoldBuilds();

        InitializeComponent();
        _lastOreUiStyle = ThemeManager.IsOreUI;

        // 窗口尺寸：先套用上次记住的大小（没有记忆值就按最小尺寸），再开始跟踪后续变化。
        ApplyRememberedWindowSize();
        SizeChanged += OnWindowSizeChanged;

        DialogHost.Manager.OnDialogShown += (_, _) =>
        {
            WebRegionHost.SuspendAll();
            // 浮层锚在开始栏上：开着的时候不能让栏滑走。
            UpdateStartBarVisibility();
        };
        DialogHost.Manager.OnDialogDismissed += (_, _) =>
        {
            WebRegionHost.ResumeAll();
            UpdateStartBarVisibility();
            TryShowAnnouncement();
        };

        Shell.PageRequested += Navigate;
        Shell.AgentTaskRequested += OpenAgentTask;
        Shell.ToastRequested += ShowToast;

        // 下载任务：新建任务时弹提示，开始栏圆环同步总进度。
        DownloadTaskService.Added += OnDownloadTaskAdded;
        DownloadTaskService.Changed += OnDownloadTaskChanged;
        DownloadTaskService.Removed += OnDownloadTaskRemoved;
        DownloadTaskService.FinishedCleared += UpdateDownloadRing;
        Shell.DialogRequested += ShowDialog;
        Shell.ToolRequested += OpenToolPage;
        Shell.ExitRequested += ExitApplication;
        Shell.ChristmasCardRequested += OpenChristmasCard;
        PageComposer.Changed += OnPluginContentChanged;
        GameState.Changed += SyncLaunchState;
        GameState.GameWindowReadyChanged += OnGameWindowReadyChanged;
        AccountsChanged.Changed += OnAccountsChanged;
        LaunchController.Shared.StateChanged += OnLaunchStateChanged;
        LaunchController.Shared.ProgressChanged += OnLaunchProgressChanged;
        LaunchBarRefresh.Requested += OnLaunchBarRefreshRequested;
        PerformancePolicy.Changed += OnPerformancePolicyChanged;

        _mainInstance = this;
        PerfTrace.PageCacheProbe = () => _mainInstance?._pageCache.Count ?? 0;

        RebuildTaskbar();
        AddHandler(PointerMovedEvent, OnTaskbarDragPointerMoved, RoutingStrategies.Bubble, true);
        AddHandler(PointerReleasedEvent, OnTaskbarDragPointerReleased, RoutingStrategies.Bubble, true);
        AddHandler(PointerCaptureLostEvent, OnTaskbarDragCaptureLost, RoutingStrategies.Bubble, true);

        PerfTrace.Mark("main-window-chrome");
        BuildStartMenu();
        ReloadStartBarChoices(accountPreload);
        SyncLaunchState();
        Navigate("home");
        PerfTrace.Mark("main-window-home");
#if !MOFU_CI
        HandleDebugLaunchArguments();
#endif
        // 插件系统启动扫描：解包与清单读取放线程池，激活留在 UI 线程，跑在首帧之后不挡窗口出现
        Dispatcher.UIThread.Post(() => _ = Services.Plugins.PluginManager.InitializeAsync(),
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
            PerfTrace.Mark("main-window-opened");
            if (WindowState == WindowState.Minimized)
                WindowState = WindowState.Normal;
            ApplyWallpaperBackdrop();
            Dispatcher.UIThread.Post(() =>
            {
                PerfTrace.Mark("main-window-first-frame");
                PerfTrace.ReportStartupOnce();
                RunPerformanceProbeIfRequested();
                RunFrameProbeIfRequested();
                SchedulePostOpenWarmup();
                TouchIdleReclaim();
                _ = CheckAnnouncementAsync();
            }, DispatcherPriority.Background);
        };

        ThemeManager.ThemeChanged += OnThemeChanged;
        L.LanguageChanged += OnLanguageChanged;
        CreatorToolCatalog.Changed += OnCreatorToolCatalogChanged;
        Title = L.T("Shell.AppTitle", "Mofumofu Launcher");
        GlassEffects.SetEnabled(LocalSettings.Current.PanelBlur);
        // 若窗口是在游戏窗口已就绪后重新创建的：同样按游戏会话挂起毛玻璃，避免状态不一致。
        if (GameState.IsGameWindowReady)
        {
            _gameWindowReady = true;
            GlassEffects.SetSessionSuspended(true);
            PreBlurGlass.Suspend();
        }
        NekoGlow.SetEnabled(LocalSettings.Current.ControlGlow);
        WallpaperService.Instance.Changed += OnWallpaperChanged;
        ApplyWallpaperBackdrop();

        KeyDown += OnWindowKeyDown;

        // 闲置内存回收只看键鼠是否还在动：在隧道阶段就记下活动，已被子控件处理掉的按键也算。
        AddHandler(InputElement.KeyDownEvent, (_, _) => TouchIdleReclaim(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerPressedEvent, (_, _) => TouchIdleReclaim(), RoutingStrategies.Tunnel, true);
        AddHandler(InputElement.PointerWheelChangedEvent, (_, _) => TouchIdleReclaim(), RoutingStrategies.Tunnel, true);

        // 最小化 / 收进托盘时挂起装饰动画：窗口不可见时没必要每 16ms 转一次加载圈。
        PropertyChanged += (_, e) =>
        {
            if (e.Property == WindowStateProperty && WindowState != WindowState.Minimized)
                _stateBeforeTrayHide = WindowState;
            if (e.Property == WindowStateProperty || e.Property == IsVisibleProperty)
            {
                UpdateAmbientSuspension();
                TryShowAnnouncement();
            }
        };

        // 自动隐藏：指针靠近栏所在那条边就唤出，离开就收起。
        // 「指针是否在栏上」按几何位置实时算（见 OnShellPointerMoved），不订阅栏的 PointerEntered / Exited：
        // 栏滑入 / 滑出时事件顺序不可靠，会出现「刚唤出、鼠标一放上去又缩回去」。
        PointerMoved += OnShellPointerMoved;
        PointerExited += (_, _) =>
        {
            if (!_pointerInRevealZone && !_startBarPointerOver) return;
            _pointerInRevealZone = false;
            _startBarPointerOver = false;
            UpdateStartBarVisibility();
        };
        StartBarScroll.SizeChanged += (_, _) => SyncStartBarViewportHeight();
        // 窗口尺寸变化会挪动标题栏里的开始按钮：菜单开着时也要跟着走。
        StartMenuOverlay.SizeChanged += (_, _) =>
        {
            if (!_startBarMerged && !_startBarIsland) return;
            Dispatcher.UIThread.Post(ReanchorStartMenu, DispatcherPriority.Loaded);
        };
        // 全屏启动台：窗口变宽 / 变窄会改变每行能放下的图标数，列数真的变了才重排。
        LaunchpadOverlay.SizeChanged += (_, _) =>
        {
            if (!LaunchpadOverlay.IsVisible) return;
            if (ResolveLaunchpadColumns() != _launchpadColumns) LayoutLaunchpad();
        };

        AddHandler(DragDrop.DragOverEvent, OnFileDragOver, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DropEvent, OnFileDrop, RoutingStrategies.Bubble, true);
        AddHandler(DragDrop.DragLeaveEvent, OnFileDragLeave, RoutingStrategies.Bubble, true);
        Deactivated += (_, _) =>
        {
            HideFileDropOverlay();
            // 点击任务栏 / 切到别的窗口会导致失焦：开始菜单浮层（普通菜单与全屏启动台）随手收起。
            if (LaunchpadOverlay.IsVisible) _ = CloseLaunchpadAsync();
            else if (StartMenuOverlay.IsVisible) _ = CloseStartMenuAsync();
            // 失焦时装饰性动画降帧（约 30fps）；页面 / 侧栏等交互动画不受影响。
            UiAnimations.WindowActive = false;
        };
        Activated += (_, _) =>
        {
            UiAnimations.WindowActive = true;
        };
        InstanceCatalog.Changed += OnInstanceCatalogChanged;
    }

    private void OnInstanceCatalogChanged(object? sender, EventArgs e)
    {
        // 窗口已关闭就什么都不做：关闭后的旧窗口不应该再按新的目录快照改写选中实例。
        if (_navigationClosed) return;
        ReloadInstanceChoices();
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

    private Control CreatePage(string id)
    {
        // 工具都是主窗口里的独立页面：页面 id 形如 tool:<工具 id>。
        if (ToolPages.ToolIdOf(id) is { } toolId)
        {
            return ToolPages.Create(toolId) ?? new HomeView();
        }

        return id switch
        {
            "home" => new HomeView(),
            "account" => new AccountView(),
            "download" => new DownloadView(),
            "instances" => new InstancesView(),
            "music" => new MusicView(),
            "online" => new OnlineView(),
            "servers" => new ServersView(),
            "plugins" => new PluginsView(),
            "mofuagent" => new AgentChatPage(),
            "settings" => new SettingsView(),
            "debug" => new DebugView(),
            _ => PluginPages.TryGetValue(id, out var pluginPage)
                ? pluginPage.Factory()
                : new HomeView(),
        };
    }

    private string _currentPage = "home";
    private Control? _currentHost;
    private bool _navigationClosed;
    private int _pageZIndex;

    private (int DelayMs, bool Repeat) IdleReclaimPolicy =>
        PerformancePolicy.IdleReclaimPolicy(!IsVisible || WindowState == WindowState.Minimized, _gameWindowReady);

    /// <summary>上一轮回收后若仍无操作，隔这么久再看一次，防止后台载入的页慢慢把工作集涨回去。</summary>
    private const int IdleReclaimRepeatMs = 8_000;

    /// <summary>最近一次活动（或导航）之后，计划在这里触发闲置回收的 TickCount64 时间点。</summary>
    private long _idleReclaimDueAt;
    private DispatcherTimer? _idleReclaimTimer;
    private bool _idleReclaimRunning;

    /// <summary>
    /// 已停用的页面宿主：留在视觉树上但不可见，布局结果继续有效，
    /// 切回来时不必把整棵子树重新测量。用显式集合记录，
    /// 不用 Opacity / IsVisible 判断——转场动画期间这两个值本身就在变。
    /// </summary>
    private readonly HashSet<Control> _parkedHosts = new();

    private bool OpenAgentTask(AgentTaskDraft task)
    {
        const string pageId = "mofuagent";
        if (!_pageCache.TryGetValue(pageId, out Control? page))
        {
            page = CreatePage(pageId);
            _pageCache[pageId] = page;
        }
        if (page is not AgentChatPage agent || !agent.TryPrepareTask(task)) return false;
        Navigate(pageId);
        return true;
    }

    internal void Navigate(string pageId)
    {
        if (_navigationClosed) return;
        // 旧的工具列表页已移除：每个工具都是独立页面，旧 id 一律回落到桌面。
        if (pageId == "creator") pageId = "home";

        // 旧的独立 MofuAgent 设置页已并入「设置」页：旧页面 id 一律重定向到设置页的 MofuAgent 分栏。
        if (pageId == "mofuagent-settings")
        {
            pageId = "settings";
            SettingsView.RequestAgentTab();
        }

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
        string oldPageId = _currentPage;

        _currentPage = pageId;
        _pageLru.Touch(pageId);
        if (switched)
        {
            _currentHost = host;

            // 缓存命中不一定仍在树上：首次挂载、插件页和未声明可停用的页面走真实 Attach。
            host.IsHitTestVisible = true;
            host.ZIndex = ++_pageZIndex;

            // 已停用的页面仍挂在树上：靠停用集合判断它是不是处于隐藏状态。
            bool wasParked = _parkedHosts.Remove(host);

            // 挂回视觉树与重新置为可见是两笔不同的开销：前者带样式与逻辑树附加，
            // 后者会让整棵子树重新测量。分开计时，探针才能定位到底是哪一笔在拖帧。
            double attachMs = 0;
            double showMs = 0;
            bool attached = false;
            if (!PageHost.Children.Contains(host))
            {
                long attachStart = System.Diagnostics.Stopwatch.GetTimestamp();
                PageHost.Children.Add(host);
                attachMs = System.Diagnostics.Stopwatch.GetElapsedTime(attachStart).TotalMilliseconds;
                attached = true;
                // 上一次转场结束时旧页被置为全透明，重新挂回来要恢复不透明。
                host.Opacity = 1;
            }
            else if (wasParked)
            {
                long showStart = System.Diagnostics.Stopwatch.GetTimestamp();
                host.IsVisible = true;
                host.Opacity = 1;
                host.IsHitTestVisible = true;
                Control? content = PageContentOf(host);
                if (content is not null) content.Opacity = 1;
                if (page is IRetainedPage retained) retained.ActivatePage();
                showMs = System.Diagnostics.Stopwatch.GetElapsedTime(showStart).TotalMilliseconds;
            }
            else
            {
                host.Opacity = 1;
            }

            LastNavigationTiming = new FrameProbe.NavigationTiming
            {
                AttachMs = attachMs,
                ShowMs = showMs,
                Attached = attached,
            };

            // 毛玻璃只处理新页面自己的子树。此前每次开页都全窗口扫描两遍，
            // 已有页面和侧栏会被反复设置 Background / Effect，首次打开时尤其昂贵。
            if (created)
                Dispatcher.UIThread.Post(() => GlassEffects.ApplyToPage(host), DispatcherPriority.Loaded);

            if (oldHost is not null)
            {
                oldHost.IsHitTestVisible = false;
                if (UiAnimations.Enabled)
                {
                    // MD3 fade through：旧页 90ms 淡出，新页 210ms 从 92% 放大淡入。
                    UiAnimations.FadeThrough(oldHost, host, () => FinishPageExit(oldPageId, oldHost));
                }
                else
                {
                    FinishPageExit(oldPageId, oldHost);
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
        ResetToolsDropdown();
        // 全屏启动台同理：点图标即导航，浮层立刻收起。
        HideLaunchpadImmediately();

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

        // 超出缓存预算时回收最久没打开的页面，避免访问过的页面永久占着整棵控件树。
        // 过渡动画中的旧页面还挂在 PageHost 上，TrimPageCache 会跳过它们。
        if (created) TrimPageCache();
        TouchIdleReclaim();
        TryShowAnnouncement();
    }

    /// <summary>策略切换 / 进出游戏会话 / 页面缓存预算被覆盖时，重新评估缓存与壁纸动效。</summary>
    private void OnPerformancePolicyChanged()
    {
        TrimPageCache();
        ApplyWallpaperBackdrop();
        TouchIdleReclaim();
    }

    /// <summary>
    /// 游戏窗口就绪（<see cref="LaunchProgress.WindowReady"/>）后才省内存：
    /// 挂起毛玻璃（不改写用户的 PanelBlur 设置）、释放预模糊底图位图、页面缓存压到只留当前展示页并立刻回收。
    /// 窗口就绪前启动失败 / 取消不会触发清理；游戏结束收尾时按当前设置恢复毛玻璃并延后重建预模糊快照。
    /// </summary>
    private void OnGameWindowReadyChanged()
    {
        bool ready = GameState.IsGameWindowReady;
        if (ready == _gameWindowReady) return;
        _gameWindowReady = ready;

        if (ready)
        {
            GlassEffects.SetSessionSuspended(true);
            PreBlurGlass.Suspend();
            TrimPageCache();
            TouchIdleReclaim();
            // 刚就绪：不等 2.5 秒停手窗口，立刻回收一次页面与工作集，把内存尽快让给游戏。
            TriggerIdleReclaimNow();
        }
        else
        {
            // 恢复毛玻璃时把预模糊快照重建延后一点（与启动空闲窗口同值）：
            // 期间原生 backdrop 兜底，画面等价，避免用户刚切回启动器就吃到 60–100 ms 同步构建。
            PreBlurGlass.DeferBuildFor(TimeSpan.FromMilliseconds(PostOpenWarmupDelayMs));
            GlassEffects.SetSessionSuspended(false);
            TouchIdleReclaim();
        }
    }

    /// <summary>
    /// 记下最近一次活动并安排闲置回收。顺延时沿用原计时器，到点再检查；
    /// 最小化或内存紧张导致截止时间提前时，立即改用较短的计时。
    /// 无头测试 / 设计器没有桌面生命周期，不启动任何后台回收。
    /// </summary>
    private void TouchIdleReclaim()
    {
        if (_navigationClosed) return;
        // 帧率探针只量交互期间的帧时间，不让后台 GC 插进来左右结果。
        if (FrameProbe.ProbeMode) return;
        if (Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            return;

        int quietDelayMs = IdleReclaimPolicy.DelayMs;
        long previousDueAt = _idleReclaimDueAt;
        _idleReclaimDueAt = Environment.TickCount64 + quietDelayMs;
        if (_idleReclaimRunning) return;

        DispatcherTimer timer = EnsureIdleReclaimTimer();
        if (timer.IsEnabled && _idleReclaimDueAt >= previousDueAt) return;
        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(quietDelayMs);
        timer.Start();
    }

    private DispatcherTimer EnsureIdleReclaimTimer()
    {
        if (_idleReclaimTimer is null)
        {
            _idleReclaimTimer = new DispatcherTimer();
            _idleReclaimTimer.Tick += OnIdleReclaimTick;
        }

        return _idleReclaimTimer;
    }

    /// <summary>
    /// 立刻触发一次闲置回收（进入游戏会话时）：把截止时间设为当前并马上叫醒回收计时器，
    /// 回收内容仍是闲置回收那套（TrimPageCacheTo(1) + 后台 GC + 空闲时裁工作集）。
    /// </summary>
    private void TriggerIdleReclaimNow()
    {
        if (_navigationClosed || _idleReclaimRunning) return;
        if (FrameProbe.ProbeMode) return;
        if (Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            return;

        _idleReclaimDueAt = Environment.TickCount64;
        DispatcherTimer timer = EnsureIdleReclaimTimer();
        timer.Stop();
        timer.Interval = TimeSpan.FromMilliseconds(1);
        timer.Start();
    }

    private async void OnIdleReclaimTick(object? sender, EventArgs e)
    {
        if (_idleReclaimTimer is null) return;
        _idleReclaimTimer.Stop();
        if (_navigationClosed || _idleReclaimRunning) return;

        long remaining = _idleReclaimDueAt - Environment.TickCount64;
        if (remaining > 0)
        {
            _idleReclaimTimer.Interval = TimeSpan.FromMilliseconds(remaining);
            _idleReclaimTimer.Start();
            return;
        }

        _idleReclaimRunning = true;
        try
        {
            // 用户已经停手：把不在前台的页面缓存也真正退掉，免得已关闭页面的控件树、
            // 定时器继续把工作集慢慢推高。当前页受保护，Agent 会话照常保留。
            TrimPageCacheTo(1);
            await Task.Run(MemoryReclaimer.CollectManagedGarbage);
            // 回收期间用户又动了窗口：这次不裁工作集，让顺延后的下一次回收来做。
            if (_navigationClosed) return;
            if (Environment.TickCount64 >= _idleReclaimDueAt)
                await Task.Run(MemoryReclaimer.TrimWorkingSet);
        }
        catch (Exception error)
        {
            LogWrite.Write("WARN", "闲置内存回收失败：" + error.Message);
        }
        finally
        {
            _idleReclaimRunning = false;
            // 普通闲置只回收一次。游戏、隐藏或内存紧张时继续周期回收。
            if (!_navigationClosed && _idleReclaimTimer is not null && !_idleReclaimTimer.IsEnabled)
            {
                long wait = _idleReclaimDueAt - Environment.TickCount64;
                if (wait <= 0 && IdleReclaimPolicy.Repeat)
                {
                    _idleReclaimDueAt = Environment.TickCount64 + IdleReclaimRepeatMs;
                    wait = IdleReclaimRepeatMs;
                }
                if (wait > 0)
                {
                    _idleReclaimTimer.Interval = TimeSpan.FromMilliseconds(wait);
                    _idleReclaimTimer.Start();
                }
            }
        }
    }

    /// <summary>
    /// 按 LRU 把页面缓存压回当前预算：
    /// 当前页、Agent 页面（持有进行中的会话）和仍在过渡动画里的宿主都不回收。
    /// </summary>
    private void TrimPageCache()
    {
        // 游戏窗口就绪后只留当前展示页（IsPageProtected 仍保护当前页与 MofuAgent 页）。
        int budget = _gameWindowReady
            ? 1
            : Math.Max(2, PerformancePolicy.PageCacheBudget);
        TrimPageCacheTo(budget);
    }

    /// <summary>
    /// 把页面缓存压到最多 <paramref name="budget"/> 个宿主；当前页与 Agent 页受保护。
    /// 闲置回收时用 1：已经关闭的页面不再为了「下次热一点」留在内存里。
    /// </summary>
    private void TrimPageCacheTo(int budget)
    {
        int guard = 0;
        while (_pageCache.Count > budget && guard++ < 64)
        {
            string? victim = _pageLru.SelectVictim(_pageCache.Keys, IsPageProtected);
            if (victim is null) break;
            ReleasePage(victim);
        }
    }

    /// <summary>当前页、Agent 页面（持有进行中的会话）和仍在过渡动画里的宿主都不回收。</summary>
    private bool IsPageProtected(string id)
    {
        if (string.Equals(id, _currentPage, StringComparison.Ordinal)) return true;
        if (string.Equals(id, "mofuagent", StringComparison.Ordinal)) return true;
        if (!_hostCache.TryGetValue(id, out Control? host)) return false;

        // 已停用的页面不参与保护：它留在树上只是为了保住布局，超预算时照样该淘汰。
        if (_parkedHosts.Contains(host)) return false;
        return host.IsVisible && PageHost.Children.Contains(host);
    }

    /// <summary>宿主的页面本体（宿主是一个只装页面的 Grid）。</summary>
    private static Control? PageContentOf(Control host) =>
        host is Grid { Children.Count: 1 } grid ? grid.Children[0] as Control : null;

    /// <summary>
    /// 页面被隐藏时，若焦点还在里面，键盘输入会落到看不见的控件上。
    /// 这里把焦点清掉，行为与「整个页面不可见」时一致。
    /// </summary>
    private static void ClearFocusInside(Control? content)
    {
        if (content is null) return;

        var top = TopLevel.GetTopLevel(content);
        var focused = top?.FocusManager?.GetFocusedElement();
        if (top is null || focused is null) return;

        for (Visual? node = focused as Visual; node is not null; node = node.GetVisualParent())
        {
            if (ReferenceEquals(node, content))
            {
                // 焦点落在即将隐藏的页面里：清掉焦点，
                // 键盘输入不会打到看不见的控件上。
                //（Avalonia 的 Focus(null) 语义就是「清除焦点」）
                top.FocusManager?.Focus(null, NavigationMethod.Unspecified, KeyModifiers.None);
                return;
            }
        }
    }

    /// <summary>释放单个页面的缓存与视觉树引用。</summary>
    private void ReleasePage(string pageId)
    {
        if (_hostCache.Remove(pageId, out Control? host))
        {
            _parkedHosts.Remove(host);
            if (PageHost.Children.Contains(host)) PageHost.Children.Remove(host);
        }

        if (_pageCache.Remove(pageId, out Control? page))
        {
            // 账号页的皮肤编辑器持有 WebView2 子窗口，必须显式释放。
            if (page is AccountView accountView) accountView.ReleaseWebResources();
            if (page is IDisposable disposable)
            {
                try
                {
                    disposable.Dispose();
                }
                catch
                {
                    // 页面自身的释放异常不能拖垮窗口。
                }
            }
        }

        _pageLru.Forget(pageId);
    }

    private void FinishPageExit(string id, Control host)
    {
        // FadeThrough 的出场、入场两端都可能回调；快速切回、语言重建、淘汰后不再处理。
        if (_navigationClosed || ReferenceEquals(host, _currentHost) || !host.IsVisible || !PageHost.Children.Contains(host)) return;

        ParkHost(id, host);

        // 连续切页时之前可能没有可淘汰项；过渡完成即重新检查，而非等待下次新建页面。
        TrimPageCache();
    }

    /// <summary>
    /// 把宿主置为「停用」：保留页继续挂在树上（布局结果有效），只隐藏、不接收输入；
    /// 其它页面走物理摘挂以保留控件 Detach 清理。
    /// 转场收尾与页面预热共用这一份语义。
    /// </summary>
    private void ParkHost(string id, Control host)
    {
        // PageComposer 的额外子项是插件横幅、页脚或覆盖层，仍需物理 Detach 以保留其生命周期。
        if (!id.StartsWith("ext:", StringComparison.Ordinal) &&
            host is Grid { Children.Count: 1 } grid && grid.Children[0] is IRetainedPage page)
        {
            // 保留页：页面继续挂在树上，只是不可见也不接收输入。
            // 布局结果保持有效，下次切回来不用重新测量整棵子树。
            if (_parkedHosts.Add(host))
            {
                Control? content = PageContentOf(host);
                if (content is not null) content.Opacity = 0;
                host.IsHitTestVisible = false;
                ClearFocusInside(content);
                page.DeactivatePage();
            }
        }
        else
        {
            _parkedHosts.Remove(host);
            host.IsHitTestVisible = true;
            PageHost.Children.Remove(host);
        }
    }

    /// <summary>
    /// 开场动画结束后的空闲窗口：预模糊快照（真机实测 60–100 ms 的同步渲染 + 模糊）与页面预热
    /// 都要占用 UI 线程，紧贴首帧执行会和 NekoWindow 的 210 ms 开场缩放淡入抢帧，把动画截断。
    /// 正常使用时延后到动画结束后再跑；帧率探针保持原时序（预热在采样开始前完成），
    /// 性能报告探针只延后快照、页面预热保持原时序，好让 900 ms 后的切页测量仍量到预热后的热页。
    /// </summary>
    private const int PostOpenWarmupDelayMs = 320;

    private void SchedulePostOpenWarmup()
    {
        if (FrameProbe.ProbeMode)
        {
            PreBlurGlass.Prewarm(this);
            StartPagePrewarm();
            return;
        }

        bool reportProbe = PerfTrace.ProbeMode;
        int delay = AnimationsEnabled ? PostOpenWarmupDelayMs : 60;
        // 以首帧为基准重新计时：开场动画从首帧开始播 210 ms，构建必须排到它放完之后，
        // 不能被启动耗时（构造 → 首帧）把延后窗口提前吃掉。
        PreBlurGlass.DeferBuildFor(TimeSpan.FromMilliseconds(delay));
        DispatcherTimer.RunOnce(() =>
        {
            if (_navigationClosed || !IsVisible || WindowState == WindowState.Minimized) return;
            PreBlurGlass.Prewarm(this);
            if (!reportProbe) StartPagePrewarm();
        }, TimeSpan.FromMilliseconds(delay));

        if (reportProbe) StartPagePrewarm();
    }

    /// <summary>
    /// 首帧之后利用空闲时间预热最常用的页面：创建、挂一次视觉树、立刻按停用状态收起来。
    /// 用户真正点开时走的就是保留页路径（同步耗时从数十毫秒降到 1ms 级），转场也不会被挂树卡住。
    /// 探针模式不预热，否则量不到真实的首次打开开销。
    /// </summary>
    private async void StartPagePrewarm()
    {
        // 任何一个探针在跑都不预热：否则冷打开的数据会变成「热」的，量不出真实开销。
        // 诊断时可用 MOFU_PROBE_ALLOW_PREWARM=1 显式打开，用来量预热之后的首次打开耗时。
        bool probeAllowed = Environment.GetEnvironmentVariable("MOFU_PROBE_ALLOW_PREWARM") == "1";
        if (_prewarmStarted || (!probeAllowed && (PerfTrace.ProbeMode || FrameProbe.ProbeMode))) return;
        // 无头测试 / 设计器里没有桌面生命周期：预热只会拖慢测试并干扰页面缓存断言。
        if (Application.Current?.ApplicationLifetime is not Avalonia.Controls.ApplicationLifetimes.IClassicDesktopStyleApplicationLifetime)
            return;
        // 预算太小（内存压力使预算减半）时预热没有意义：
        // 预热好的页面下一次导航就会被挤掉，白花一次挂树的时间。
        int budget = PerformancePolicy.PageCacheBudget;
        if (budget < 6) return;
        _prewarmStarted = true;

        // 顺序按打开概率排；都是已实现保留停用的页面，预热后才能真正「热」起来。
        // 音乐页不预热：它的启用会扫描本地曲库并启动播放位置计时应答，放后台做反而抢 I/O。
        string[] order = ["instances", "settings", "download"];
        foreach (string id in order)
        {
            TouchIdleReclaim();
            if (_navigationClosed) return;
            // 游戏跑起来之后不再抢 UI 线程。
            if (PerformancePolicy.GameSessionActive) return;
            if (_pageCache.ContainsKey(id) || _hostCache.ContainsKey(id)) continue;
            // 给真实导航留一个空位：预热填满预算的话，用户一开新页就会把预热好的页面挤掉。
            if (_pageCache.Count >= budget - 1) return;

            // 用户随时可能开始点击：页与页之间留出空隙，让输入和动画先走。
            await System.Threading.Tasks.Task.Delay(200);
            if (_navigationClosed || _pageCache.ContainsKey(id)) continue;

            PrewarmPage(id);
            // 挂树之后总要让出一帧，模板应用和布局落到下一帧再继续。
            await YieldFrame();
            TouchIdleReclaim();
        }
    }

    /// <summary>预热单个页面：构造 + 挂树 + 套毛玻璃，然后按停用状态收起来。</summary>
    private void PrewarmPage(string pageId)
    {
        try
        {
            Control page = CreatePage(pageId);
            Control host = PageComposer.Current.Wrap(pageId, page);
            _pageCache[pageId] = page;
            _hostCache[pageId] = host;

            // 从未显示过：直接以停用状态挂上去，不参与绘制也不接收输入。
            host.Opacity = 0;
            host.IsHitTestVisible = false;
            PageHost.Children.Add(host);
            GlassEffects.ApplyToPage(host);
            ParkHost(pageId, host);
        }
        catch (Exception error)
        {
            _hostCache.Remove(pageId);
            _pageCache.Remove(pageId);
            MofuCore.Log.LogWrite.Write("WARN", $"预热页面 {pageId} 失败：{error.Message}");
        }
    }

    private bool _prewarmStarted;

    private void OnPluginContentChanged() => Dispatcher.UIThread.Post(RefreshCurrentPageHost);

    /// <summary>当前页面缓存条目数（诊断页与性能探针用）。</summary>
    public static int PageCacheCount => _mainInstance?._pageCache.Count ?? 0;

    /// <summary>最近一次切页的同步耗时拆分（性能探针用）。</summary>
    internal static FrameProbe.NavigationTiming? LastNavigationTiming { get; private set; }

#if !MOFU_CI
    /// <summary>
    /// 性能探针（<c>--perf-report</c>）：先冷启动各页面，再按同样顺序走一遍热的，
    /// 记录同步切换耗时后写报告退出。用来对照优化前后的页面切换开销。
    /// </summary>
    private void RunPerformanceProbeIfRequested()
    {
        if (!PerfTrace.ProbeMode) return;

        DispatcherTimer.RunOnce(() =>
        {
            var measurements = new List<(string Name, double Milliseconds)>();
            string[] pages = PerfTrace.ProbePages.Length > 0
                ? PerfTrace.ProbePages
                : ["download", "instances", "music", "settings", ToolPages.PageId("command"), "home"];

            foreach (string page in pages)
                measurements.Add(("cold:" + page, MeasureSwitch(page)));
            foreach (string page in pages)
                measurements.Add(("warm:" + page, MeasureSwitch(page)));

            void Finish()
            {
                PerfTrace.WriteProbeReport(measurements);
                Environment.Exit(0);
            }

            // --perf-hold：切页后先静置一段时间再写报告，让异步加载 / 转场 / GC 落定，
            // 这样量到的是稳态内存而不是切页瞬间的峰值。
            if (PerfTrace.ProbeHoldMs > 0)
                DispatcherTimer.RunOnce(Finish, TimeSpan.FromMilliseconds(PerfTrace.ProbeHoldMs));
            else
                Finish();
        }, TimeSpan.FromMilliseconds(900));
    }

    private double MeasureSwitch(string pageId)
    {
        long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
        Navigate(pageId);
        return System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
    }

    /// <summary>
    /// 帧率探针（<c>--perf-frames</c>）：按固定脚本切页 / 滚动 / 静止，
    /// 用渲染时钟采集真实帧间隔，写完 JSON 报告与对照截图后退出。
    /// 与 <c>--perf-report</c> 互斥：前者量帧，后者量切页同步耗时。
    /// </summary>
    private async void RunFrameProbeIfRequested()
    {
        if (!FrameProbe.ProbeMode) return;

        try
        {
            // 开场画面先存一份：视觉回归对照要的是同一块屏幕的同一时刻。
            string reportPath = FrameProbe.ReportPath ?? "perf-frames.json";
            FrameProbeRunner.Capture(RootPanel, Path.Combine(
                Path.GetDirectoryName(Path.GetFullPath(reportPath)) ?? ".",
                Path.GetFileNameWithoutExtension(reportPath) + ".opening.png"));

            var results = await FrameProbeRunner.RunAsync(
                navigate: id =>
                {
                    long startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
                    Navigate(id);
                    FrameProbe.NavigationTiming timing = LastNavigationTiming ?? new FrameProbe.NavigationTiming();
                    timing.SyncMs = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds;
                    return timing;
                },
                root: RootPanel,
                top: this,
                isCached: id => _pageCache.ContainsKey(id),
                currentHost: () => _currentHost,
                only: FrameProbe.Scenarios.Length > 0 ? FrameProbe.Scenarios : null);

            string path = FrameProbe.ReportPath ?? "perf-frames.json";
            FrameProbe.WriteReport(results, path, RenderScaling);
            FrameProbeRunner.Capture(RootPanel, Path.ChangeExtension(path, ".png"));
        }
        catch (Exception error)
        {
            LogWrite.Write("ERROR", "[FrameProbe] 采集失败：" + error);
        }
        finally
        {
            Environment.Exit(0);
        }
    }
#else
    private void RunPerformanceProbeIfRequested()
    {
    }

    private void RunFrameProbeIfRequested()
    {
    }
#endif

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
            // 其余页面逐个走 ReleasePage：必须释放页面持有的资源（账号页的 WebView2 皮肤编辑器等），
            // 只清空字典会把宿主、原生窗口与后台订阅一起泄漏。
            foreach (string id in _pageCache.Keys.ToArray())
            {
                if (string.Equals(id, "mofuagent", StringComparison.Ordinal)) continue;
                ReleasePage(id);
            }

            foreach (string id in _hostCache.Keys.ToArray())
            {
                if (string.Equals(id, "mofuagent", StringComparison.Ordinal)) continue;
                ReleasePage(id);
            }

            _pageCache.TryGetValue("mofuagent", out Control? agent);
            _hostCache.TryGetValue("mofuagent", out Control? agentHost);
            _pageLru.Clear();
            if (agent is not null) _pageLru.Touch("mofuagent");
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
        bool oreUi = ThemeManager.IsOreUI;
        if (oreUi != _lastOreUiStyle)
        {
            _lastOreUiStyle = oreUi;
            RequestStylePageRebuild();
        }

        BuildStartMenu();
        ApplyStartMenuChrome();
        SyncLaunchState();
        ApplyStartBarPlacement();
        ApplyWallpaperBackdrop();
        WallpaperService.Instance.NotifyThemeChanged();
        // 启动台开着时切主题 / 风格：毛玻璃能力与深浅色都可能变了，遮罩要重新求解。
        RefreshLaunchpadBackdropIfOpen();
    }

    /// <summary>
    /// 界面风格在 NekoUI ↔ OreUI 之间切换：样式表与资源令牌是全局动态的，但用代码搭出来的控件
    /// （行卡片、分页器、色块、工具页等）在创建时已经把圆角写进了本地值。
    /// 放到 UI 线程下一轮重建内置页面，既躲开设置页点击回调本身，又保证整页外观一次性对齐新风格。
    /// </summary>
    private void RequestStylePageRebuild()
    {
        if (_styleRebuildQueued) return;
        _styleRebuildQueued = true;
        Dispatcher.UIThread.Post(() =>
        {
            _styleRebuildQueued = false;
            if (_navigationClosed) return;
            RebuildCachedPagesForStyle();
        }, DispatcherPriority.Background);
    }

    private void RebuildCachedPagesForStyle()
    {
        // 保留 Agent 页（持有进行中的会话与未发送草稿）和插件页（扩展自持状态）；
        // 其余内置页面全部释放重建，当前页重建后立即导航回来（设置页活动分栏会从本地设置恢复）。
        foreach (string id in _pageCache.Keys.ToArray())
        {
            if (string.Equals(id, "mofuagent", StringComparison.Ordinal)) continue;
            if (id.StartsWith("ext:", StringComparison.Ordinal)) continue;
            ReleasePage(id);
        }

        bool currentReleased = !_pageCache.ContainsKey(_currentPage);
        if (currentReleased)
        {
            _currentHost = null;
            Navigate(_currentPage);
        }
        else if (_currentHost is not null)
        {
            GlassEffects.ApplyToPage(_currentHost);
        }
    }

    private void OnWallpaperChanged()
    {
        ApplyWallpaperBackdrop();
        // 壁纸开关 / 类型变化会改变毛玻璃是否可采样（如视频壁纸无法采样），遮罩随之在玻璃与黑白遮罩间切换。
        RefreshLaunchpadBackdropIfOpen();
    }

    public InAppWallpaperSurface WallpaperSurface => InAppWallpaper;

    private void ApplyWallpaperBackdrop()
    {
        try
        {
            // OreUI 界面风格：官方纯色硬边底板，不显示 Neko 渐变 / 泛光 / 毛玻璃；
            // 用户启用了壁纸时把图片铺在底板之上，面板保持实色，露出背景空白处的壁纸。
            if (ThemeManager.IsOreUI)
            {
                var oreSurface = (IBrush?)FindRes("OreBackdropBrush") ?? (IBrush?)FindRes("NekoSurfaceBrush");
                var oreWallpaperOn = WallpaperService.Instance.IsEnabled;
                var oreInApp = oreWallpaperOn && WallpaperService.Instance.UsesInAppSurface;
                int oreBlur = WallpaperService.Instance.BlurPercent;
                int oreDim = WallpaperService.Instance.DimPercent;
                InAppWallpaper.IsVisible = oreInApp;
                InAppWallpaper.Opacity = 1;
                InAppWallpaper.SetBlurPercent(oreInApp ? oreBlur : 0);
                InAppWallpaper.SetAmbientPaused(oreInApp && !PerformancePolicy.AnimationsAllowed);
                WallpaperDimLayer.IsVisible = oreInApp;
                WallpaperDimLayer.Opacity = oreInApp ? WallpaperService.EffectiveDimOpacity(oreDim) : 0;
                BackdropLayer.IsVisible = false;
                BackdropLayer.Opacity = 0;
                HeroGlowLayer.IsVisible = false;
                HeroGlowLayer.Opacity = 0;
                RootPanel.Background = oreInApp ? Brushes.Transparent : oreSurface;
                Background = oreInApp ? Brushes.Transparent : oreSurface;
                TransparencyLevelHint = [WindowTransparencyLevel.None];
                GlassEffects.Refresh();
                return;
            }

            var on = WallpaperService.Instance.IsEnabled;
            var inApp = on && WallpaperService.Instance.UsesInAppSurface;
            var surface = (IBrush?)FindRes("NekoSurfaceBrush");

            // 背景不透明度：低于 100% 时背景层（渐变底 / 应用内壁纸）透出桌面，
            // 窗口本身也要转透明，DWM 才会把后面的桌面透上来；控件各画各的，不受影响
            int backgroundOpacitySetting = LocalSettings.Current.BackgroundOpacity;
            if (backgroundOpacitySetting != _appliedBackgroundOpacity)
            {
                _appliedBackgroundOpacity = backgroundOpacitySetting;
                // 背景像素变了：预模糊快照要重建，否则毛玻璃卡片还是旧的不透明度画面。
                PreBlurGlass.Invalidate();
            }

            var bgOpacity = Math.Clamp(backgroundOpacitySetting, 0, 100) / 100.0;
            // 背景不透明度只作用于「没有壁纸时的渐变底 / 透出桌面」。
            // 应用内壁纸始终以 100% 不透明显示：NekoUI / OreUI 行为一致，
            // 不会因为该值为 0 让 NekoUI 看起来像壁纸无法加载。
            var gradientSeeThrough = !on && bgOpacity < 0.999;
            var transparentBackdrop = on || gradientSeeThrough;

            InAppWallpaper.IsVisible = inApp;
            InAppWallpaper.Opacity = 1;
            int blurPercent = WallpaperService.Instance.BlurPercent;
            int dimPercent = WallpaperService.Instance.DimPercent;
            InAppWallpaper.SetBlurPercent(inApp ? blurPercent : 0);
            // 关闭 / 动态档且游戏运行中：暂停轮播换图，当前这张保持显示。
            InAppWallpaper.SetAmbientPaused(inApp && !PerformancePolicy.AnimationsAllowed);
            WallpaperDimLayer.IsVisible = on;
            WallpaperDimLayer.Opacity = on ? WallpaperService.EffectiveDimOpacity(dimPercent) : 0;
            BackdropLayer.IsVisible = !on;
            BackdropLayer.Opacity = bgOpacity;
            HeroGlowLayer.IsVisible = !on;
            HeroGlowLayer.Opacity = bgOpacity;
            RootPanel.Background = transparentBackdrop ? Brushes.Transparent : surface;

            // 窗口自身背景：开壁纸或背景可透视时透明（透出 DWM），否则用面板色兜底
            Background = transparentBackdrop ? Brushes.Transparent : surface;

            var blurOn = LocalSettings.Current.PanelBlur;
            if (inApp)
            {
                // 应用内壁纸铺满整个背景，窗口本身不需要透明合成层
                TransparencyLevelHint = [WindowTransparencyLevel.None];
            }
            else
            {
                TransparencyLevelHint = transparentBackdrop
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

        // 工具都作为独立页面：开始菜单里收成一个可展开的下拉框，展开后直接列出全部工具。
        AddToolsMenuRow(L.T("Shell.Page.Creator", "工具"), "IconCreator");

        foreach (var (pluginPageId, pluginPage) in PluginPages)
        {
            AddPluginMenuRow(pluginPageId, pluginPage.Label, pluginPage.Icon);
        }

        if (LaunchpadFolderBack is not null)
        {
            ToolTip.SetTip(LaunchpadFolderBack, L.T("Shell.Launchpad.FolderBack", "返回"));
        }

        // 全屏启动台开着时同步重建：主题 / 语言 / 插件页面变化都要反映到图标网格里。
        if (LaunchpadOverlay.IsVisible)
        {
            _launchpadEntries = BuildLaunchpadEntries();
            LayoutLaunchpad();
        }
    }

    /// <summary>菜单顶部标识：应用图标 + 名称 + 版本号。</summary>
    private void AddMenuHeader()
    {
        var iconTile = new Border
        {
            Width = 34,
            Height = 34,
            CornerRadius = UiShapes.IconContainer,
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
                MenuText(L.T("Shell.AppTitle", "Mofumofu Launcher"), 13.5, FontWeight.SemiBold),
                MenuText("v" + version, 10.5, FontWeight.Normal, "NekoMutedBrush"),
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
        var caption = MenuText(text, 10.5, FontWeight.SemiBold, "NekoMutedBrush");
        caption.Margin = new Thickness(8, 4, 0, 2);
        StartMenuPanel.Children.Add(caption);
    }

    private void AddDesktopRow()
    {
        var muted = ThemeTokens.Brush("NekoMutedBrush");
        var accent = ThemeTokens.Brush("NekoAccentBrush");

        Border Bar(double width, IBrush brush) => new()
        {
            Width = width,
            Height = 3,
            CornerRadius = UiShapes.Indicator,
            Background = brush,
            HorizontalAlignment = Avalonia.Layout.HorizontalAlignment.Left,
        };

        var thumb = new Border
        {
            Width = 34,
            Height = 26,
            CornerRadius = UiShapes.IconContainer,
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
                        MenuText(L.T("Shell.StartMenu.Desktop", "桌面"), 13, FontWeight.SemiBold),
                    },
                },
            },
        };

        var button = new Button { Classes = { "neko-row", "featured" }, Content = content };
        button.Click += (_, _) => Navigate("home");
        AttachTaskbarToggleMenu(button, "home");
        StartMenuPanel.Children.Add(button);
    }

    /// <summary>
    /// 普通开始菜单里的「工具」下拉框：点击主行展开 / 收起工具列表，
    /// 每个工具都是一个独立页面，可直接打开，也可从右键菜单挂到 / 移出任务栏。
    /// 工具由插件动态注册时由 <see cref="OnCreatorToolCatalogChanged"/> 重建。
    /// </summary>
    private void AddToolsMenuRow(string label, string iconKey)
    {
        var rowContent = BuildMenuRowContent(label, iconKey);
        var chevron = new IconParkIcon
        {
            Kind = "IconChevronDown",
            Width = 12,
            Height = 12,
            HorizontalAlignment = HorizontalAlignment.Right,
            VerticalAlignment = VerticalAlignment.Center,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
            RenderTransform = new RotateTransform(_toolsDropdownExpanded ? 180 : 0),
        };
        var rowGrid = new Grid { ColumnDefinitions = new ColumnDefinitions("*,Auto") };
        rowGrid.Children.Add(rowContent);
        Grid.SetColumn(chevron, 1);
        rowGrid.Children.Add(chevron);

        var header = new Button { Classes = { "neko-row" }, Content = rowGrid };

        var panel = new StackPanel
        {
            Margin = new Thickness(36, 2, 0, 2),
            Spacing = 2,
            IsVisible = _toolsDropdownExpanded,
        };

        foreach (Mofumofu.Launcher.Models.CreatorTool tool in CreatorToolCatalog.Tools)
        {
            string toolId = tool.Id;
            string toolPageId = ToolPages.PageId(toolId);
            var toolRow = new Button
            {
                Classes = { "neko-row" },
                Content = BuildMenuRowContent(ToolTitle(tool), new IconParkIcon { Kind = tool.IconKey }),
            };
            ToolTip.SetTip(toolRow, ToolDescription(tool));
            AttachTaskbarToggleMenu(toolRow, toolPageId);
            toolRow.Click += (_, _) =>
            {
                ResetToolsDropdown();
                Navigate(toolPageId);
            };
            panel.Children.Add(toolRow);
        }

        _toolsDropdownPanel = panel;
        _toolsDropdownChevron = chevron;
        header.Click += (_, _) =>
        {
            _toolsDropdownExpanded = !_toolsDropdownExpanded;
            ApplyToolsDropdownState();
        };

        StartMenuPanel.Children.Add(header);
        StartMenuPanel.Children.Add(panel);
    }

    private void ApplyToolsDropdownState()
    {
        if (_toolsDropdownPanel is not null) _toolsDropdownPanel.IsVisible = _toolsDropdownExpanded;
        if (_toolsDropdownChevron?.RenderTransform is RotateTransform rotate)
            rotate.Angle = _toolsDropdownExpanded ? 180 : 0;
    }

    private void ResetToolsDropdown()
    {
        if (!_toolsDropdownExpanded) return;
        _toolsDropdownExpanded = false;
        ApplyToolsDropdownState();
    }

    private void OnCreatorToolCatalogChanged()
    {
        if (Dispatcher.UIThread.CheckAccess() == false)
        {
            Dispatcher.UIThread.Post(OnCreatorToolCatalogChanged);
            return;
        }

        // 插件撤销后对应工具页不再可用：清掉缓存，正停在该页时回落到桌面。
        var staleIds = _pageCache.Keys
            .Where(id => ToolPages.ToolIdOf(id) is { } toolId && CreatorToolCatalog.Find(toolId) is null)
            .ToList();
        if (staleIds.Count > 0)
        {
            if (staleIds.Any(id => string.Equals(id, _currentPage, StringComparison.Ordinal)))
                Navigate("home");
            foreach (string staleId in staleIds) ReleasePage(staleId);
        }

        if (StartMenuOverlay.IsVisible || LaunchpadOverlay.IsVisible) BuildStartMenu();
        RebuildTaskbar();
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

    private static TextBlock MenuText(string text, double fontSize, FontWeight weight, string brushKey = "NekoTextBrush")
    {
        var block = new TextBlock { Text = text, FontSize = fontSize, FontWeight = weight };
        UiShapes.BindResource(block, TextBlock.ForegroundProperty, brushKey);
        return block;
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
            Width = 28,
            Height = 28,
            CornerRadius = UiShapes.IconContainer,
            Classes = { "menu-icon-tile" },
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
                },
            },
        };
    }

    private string? _taskbarDragId;
    private IPointer? _taskbarPointer;
    private Point _taskbarDragStart;
    private bool _taskbarDragging;
    private bool _taskbarChangingCapture;
    private bool _taskbarSuppressClick;

    private void RebuildTaskbar()
    {
        if (TaskbarNavPanel is null) return;
        ResetTaskbarDrag();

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
                Tag = id,
                Content = new IconParkIcon
                {
                    Kind = iconKey,
                    Width = 18,
                    Height = 18,
                },
            };
            ToolTip.SetTip(button, TaskbarLabel(id));
            button.Click += (_, _) =>
            {
                if (!_taskbarSuppressClick) Navigate(id);
            };
            button.AddHandler(PointerPressedEvent, (_, e) => OnTaskbarDragPressed(id, e),
                RoutingStrategies.Tunnel, true);
            button.ContextMenu = BuildTaskbarMenu(id);

            TaskbarNavPanel.Children.Add(button);
            _navButtons[id] = button;
        }

        foreach (var (id, button) in _navButtons)
        {
            button.Classes.Set("active", id == _currentPage);
        }
    }

    // Windows 任务栏式拖拽排序：按住超过阈值后跟随鼠标、越过相邻按钮中线即交换位置，松手落位并持久化到 TaskbarPages。
    private void OnTaskbarDragPressed(string id, PointerPressedEventArgs e)
    {
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonPressed) return;
        ResetTaskbarDrag();
        _taskbarDragId = id;
        _taskbarPointer = e.Pointer;
        _taskbarDragStart = e.GetPosition(TaskbarNavPanel);
        _taskbarDragging = false;
    }

    private void OnTaskbarDragPointerMoved(object? sender, PointerEventArgs e)
    {
        if (_taskbarDragId is null) return;
        Point pos = e.GetPosition(TaskbarNavPanel);

        if (!_taskbarDragging)
        {
            if (Math.Abs(pos.X - _taskbarDragStart.X) < 6 && Math.Abs(pos.Y - _taskbarDragStart.Y) < 6) return;
            if (!_navButtons.TryGetValue(_taskbarDragId, out Button? dragButton) || !TaskbarNavPanel.Children.Contains(dragButton))
            {
                ResetTaskbarDrag();
                return;
            }

            _taskbarDragging = true;
            _taskbarChangingCapture = true;
            try { _taskbarPointer?.Capture(TaskbarNavPanel); }
            finally { _taskbarChangingCapture = false; }
        }

        e.Handled = true;
        if (!_navButtons.TryGetValue(_taskbarDragId, out Button? dragged) || !TaskbarNavPanel.Children.Contains(dragged))
            return;

        bool vertical = TaskbarNavPanel.Orientation == Orientation.Vertical;
        double pointerAxis = vertical ? pos.Y : pos.X;

        // 与排除自身后的兄弟项中线比较得到目标插入位置，像 Windows 一样实时换位。
        var others = TaskbarNavPanel.Children.OfType<Button>().Where(b => !ReferenceEquals(b, dragged)).ToList();
        int insertIndex = others.Count;
        for (int i = 0; i < others.Count; i++)
        {
            if (others[i].TranslatePoint(new Point(0, 0), TaskbarNavPanel) is not { } origin) continue;
            double mid = vertical ? origin.Y + others[i].Bounds.Height / 2 : origin.X + others[i].Bounds.Width / 2;
            if (pointerAxis < mid)
            {
                insertIndex = i;
                break;
            }
        }

        int currentIndex = TaskbarNavPanel.Children.IndexOf(dragged);
        if (insertIndex != currentIndex)
        {
            TaskbarNavPanel.Children.Remove(dragged);
            TaskbarNavPanel.Children.Insert(Math.Clamp(insertIndex, 0, TaskbarNavPanel.Children.Count), dragged);
        }

        double dx = vertical ? 0 : pos.X - _taskbarDragStart.X;
        double dy = vertical ? pos.Y - _taskbarDragStart.Y : 0;
        dragged.RenderTransform = new TranslateTransform(dx, dy);
        dragged.Opacity = 0.9;
    }

    private void OnTaskbarDragPointerReleased(object? sender, PointerReleasedEventArgs e)
    {
        if (_taskbarDragId is null) return;
        if (e.GetCurrentPoint(this).Properties.PointerUpdateKind != PointerUpdateKind.LeftButtonReleased) return;

        if (_taskbarDragging)
        {
            PersistTaskbarVisualOrder();
            _taskbarSuppressClick = true;
            Dispatcher.UIThread.Post(() => _taskbarSuppressClick = false, DispatcherPriority.Input);
        }
        ResetTaskbarDrag();
    }

    private void OnTaskbarDragCaptureLost(object? sender, PointerCaptureLostEventArgs e)
    {
        if (_taskbarChangingCapture || _taskbarPointer is null) return;
        if (ReferenceEquals(e.Pointer, _taskbarPointer)) ResetTaskbarDrag();
    }

    private void ResetTaskbarDrag()
    {
        if (_taskbarDragId is not null && TaskbarNavPanel is not null)
        {
            foreach (Button b in TaskbarNavPanel.Children.OfType<Button>())
            {
                if (!Equals(b.Tag, _taskbarDragId)) continue;
                b.ClearValue(Visual.RenderTransformProperty);
                b.ClearValue(Visual.OpacityProperty);
            }
        }

        var pointer = _taskbarPointer;
        _taskbarPointer = null;
        _taskbarDragId = null;
        _taskbarDragging = false;
        if (pointer is not null)
        {
            _taskbarChangingCapture = true;
            try { pointer.Capture(null); }
            finally { _taskbarChangingCapture = false; }
        }
    }

    private void PersistTaskbarVisualOrder()
    {
        var visualOrder = TaskbarNavPanel.Children.OfType<Button>()
            .Select(b => b.Tag as string)
            .Where(id => !string.IsNullOrWhiteSpace(id))
            .Select(id => id!)
            .ToList();
        var visibleSet = new HashSet<string>(visualOrder, StringComparer.Ordinal);
        var pages = LocalSettings.Current.TaskbarPages ?? new List<string>();
        var result = new List<string>();
        int next = 0;
        foreach (string id in pages)
        {
            if (!visibleSet.Contains(id))
            {
                result.Add(id);
            }
            else if (next < visualOrder.Count)
            {
                result.Add(visualOrder[next++]);
            }
        }
        while (next < visualOrder.Count) result.Add(visualOrder[next++]);

        LocalSettings.Current.TaskbarPages = result;
        LocalSettings.Save();
    }

    private static string? TaskbarIconKey(string id)
    {
        if (id == "home") return "IconHome";
        if (ToolPages.ToolIdOf(id) is { } toolId) return CreatorToolCatalog.Find(toolId)?.IconKey;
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
        if (ToolPages.ToolIdOf(id) is { } toolId && CreatorToolCatalog.Find(toolId) is { } tool)
            return ToolTitle(tool);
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

        var staleIds = _pageCache.Keys
            .Where(id => id.StartsWith("ext:", StringComparison.Ordinal) && !PluginPages.ContainsKey(id))
            .ToList();
        if (staleIds.Count > 0)
        {
            // 正在显示被撤销的插件页时先离开它，再释放缓存与视觉树，避免停在空宿主上。
            if (staleIds.Any(id => string.Equals(id, _currentPage, StringComparison.Ordinal)))
                Navigate("home");
            foreach (string staleId in staleIds) ReleasePage(staleId);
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

    /// <summary>Shell.ToolRequested：打开对应工具的独立页面。</summary>
    private void OpenToolPage(string toolId)
    {
        if (CreatorToolCatalog.Find(toolId) is null)
        {
            Navigate("home");
            return;
        }

        Navigate(ToolPages.PageId(toolId));
    }

    private void ShowToast(string message)
    {
        var accent = ThemeTokens.Brush("NekoAccentBrush");

        var icon = new Border
        {
            Width = 26,
            Height = 26,
            CornerRadius = UiShapes.Full,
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
            CornerRadius = UiShapes.Snackbar,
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
    private long _accountRefreshGeneration;
    private IReadOnlyList<InstanceSnapshot> _instanceSnapshots = Array.Empty<InstanceSnapshot>();

    private void ReloadStartBarChoices(Task<IReadOnlyList<string>>? accountPreload = null)
    {
        // 先用共享快照把开始栏画出来（首次启动时是空列表，几毫秒内会被后台扫描结果替换），
        // 扫描在后台线程进行，UI 线程不再同步读游戏目录。
        ApplyInstanceSnapshots(InstanceCatalog.Cached());
        ReloadAccountChoices(accountPreload);
        _ = RefreshInstanceSnapshotsAsync(force: false);
    }

    /// <summary>
    /// 只刷新账号芯片：账号集合变化（新增 / 删除 / 改默认）时调用，
    /// 不再顺带触发游戏目录扫描。
    /// </summary>
    private void ReloadAccountChoices(Task<IReadOnlyList<string>>? accountPreload = null)
    {
        if (_navigationClosed) return;
        UpdateAccountChip(_selectedAccount);
        _ = RefreshAccountChoicesAsync(accountPreload ?? StartBarAccountSnapshot.ReadAsync(), ++_accountRefreshGeneration);
    }

    private async Task RefreshAccountChoicesAsync(Task<IReadOnlyList<string>> read, long generation)
    {
        IReadOnlyList<string> names;
        try { names = await read.ConfigureAwait(false); }
        catch (Exception) { return; } // 读盘失败时保留已有选择，不挡启动。

        if (Dispatcher.UIThread.CheckAccess()) ApplyAccountChoices(names, generation);
        else await Dispatcher.UIThread.InvokeAsync(() => ApplyAccountChoices(names, generation));
    }

    private void ApplyAccountChoices(IReadOnlyList<string> names, long generation)
    {
        if (_navigationClosed || generation != _accountRefreshGeneration) return;

        // 应用时读取当前选择，不让后台预读期间的快照覆盖后来选中的账号。
        string selected = GameState.SelectedAccount;
        var accounts = names.Select(name => new AccountChoice { Name = name }).ToList();

        // 快照来自凭据库：选中名不在里面说明账号已被删除，绝不能把它加回列表，
        // 否则开始栏 / 托盘会一直显示一个删不掉的幽灵账号。
        var desiredAccount = accounts.FirstOrDefault(a =>
                                 string.Equals(a.Name, selected, StringComparison.OrdinalIgnoreCase))
                             ?? accounts.FirstOrDefault();

        _accountChoices = accounts;
        _selectedAccount = desiredAccount;

        if (desiredAccount is not null)
        {
            if (!string.Equals(desiredAccount.Name, GameState.SelectedAccount, StringComparison.Ordinal))
            {
                GameState.SetAccount(desiredAccount.Name);
            }
            LocalSettings.Current.SelectedAccountName = desiredAccount.Name;
            LocalSettings.Save();
        }
        else if (GameState.HasSelectedAccount)
        {
            // 一个账号都不剩：清掉残留选择，芯片回到「未选择账号」。
            GameState.ClearAccount();
        }

        UpdateAccountChip(_selectedAccount);
        RefreshTrayMenu();
        foreach (var account in accounts) _ = Task.Run(() => FillSkinHeadAsync(account));
    }

    /// <summary>
    /// 只刷新实例芯片：实例增删 / 导入 / 下载完成后调用，
    /// 不再重读账号存储（那是三次账号文件的枚举）。
    /// </summary>
    private void ReloadInstanceChoices()
    {
        ApplyInstanceSnapshots(InstanceCatalog.Cached());
        RefreshTrayMenu();
        _ = RefreshInstanceSnapshotsAsync(force: false);
    }

    /// <summary>后台取实例列表；拿到新快照后只更新实例相关控件，不重建账号列表。</summary>
    private async System.Threading.Tasks.Task RefreshInstanceSnapshotsAsync(bool force)
    {
        try
        {
            IReadOnlyList<InstanceSnapshot> snapshots =
                await InstanceCatalog.ScanAsync(force).ConfigureAwait(true);
            if (ReferenceEquals(snapshots, _instanceSnapshots)) return;

            ApplyInstanceSnapshots(snapshots);
            RefreshTrayMenu();
        }
        catch
        {
            // 扫描失败时开始栏保留上一次的列表，不影响启动。
        }
    }

    private void ApplyInstanceSnapshots(IReadOnlyList<InstanceSnapshot> snapshots)
    {
        _instanceSnapshots = snapshots;

        var desired = FindSelectedInstance() ?? snapshots.FirstOrDefault(item =>
            string.Equals(item.GameDirectory, MofuCore.Config.YamlRead.GameDirectory, StringComparison.OrdinalIgnoreCase));
        if (desired is null)
        {
            GameState.SetVersion(string.Empty);
            LocalSettings.Current.SelectedInstanceId = string.Empty;
            LocalSettings.Save();
        }
        if (desired is not null && !string.Equals(desired.Id, GameState.SelectedVersion, StringComparison.Ordinal))
        {
            GameState.SetVersion(desired.Id);
        }

        UpdateInstanceChip(desired);
    }

    private InstanceSnapshot? FindSelectedInstance()
    {
        var selectedId = GameState.SelectedVersion;
        return _instanceSnapshots.FirstOrDefault(item =>
                   string.Equals(item.GameDirectory, MofuCore.Config.YamlRead.GameDirectory, StringComparison.OrdinalIgnoreCase) &&
                   string.Equals(item.Id, selectedId, StringComparison.OrdinalIgnoreCase))
               ?? _instanceSnapshots.FirstOrDefault(item =>
                   string.Equals(item.GameDirectory, MofuCore.Config.YamlRead.GameDirectory, StringComparison.OrdinalIgnoreCase) &&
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

    private void SelectInstance(InstanceSnapshot instance)
    {
        string id = instance.Id;
        if (string.IsNullOrWhiteSpace(id)) return;
        if (!string.IsNullOrWhiteSpace(instance.GameDirectory) &&
            !string.Equals(instance.GameDirectory, MofuCore.Config.YamlRead.GameDirectory, StringComparison.OrdinalIgnoreCase))
        {
            if (!MofuCore.Config.YamlRead.SetPrimaryGameDirectory(instance.GameDirectory)) return;
            InstanceCatalog.Invalidate();
        }
        if (!string.Equals(GameState.SelectedVersion, id, StringComparison.Ordinal))
        {
            GameState.SetVersion(id);
        }

        LocalSettings.Current.SelectedInstanceId = id;
        LocalSettings.Save();
        UpdateInstanceChip(instance);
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

    private async System.Threading.Tasks.Task FillSkinHeadAsync(AccountChoice choice)
    {
        try
        {
            var head = await SkinHeadService.LoadHeadAsync(choice.Name).ConfigureAwait(false);
            if (head is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (_navigationClosed || !_accountChoices.Contains(choice)) return;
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
        NekoWindow.GlobalAnimationsEnabled =
            LocalSettings.Current.WindowAnimations && PerformancePolicy.AnimationsAllowed;
        NekoWindow.GlobalCustomChrome = LocalSettings.Current.CustomWindowChrome;
        CustomChrome = LocalSettings.Current.CustomWindowChrome;
        // 背景不透明度统一在 ApplyWallpaperBackdrop 里套（连带窗口透明切换）
        ApplyWallpaperBackdrop();
        ApplyStartBarPlacement();

        // 设置里切换「全屏开始菜单」：已经开着的浮层按新模式收掉，下次点开始按新模式打开。
        if (LocalSettings.Current.StartMenuFullscreen)
        {
            if (StartMenuOverlay.IsVisible) _ = CloseStartMenuAsync();
        }
        else if (LaunchpadOverlay.IsVisible)
        {
            _ = CloseLaunchpadAsync();
        }
    }

    // ---------- 开始栏：位置与自动隐藏 ----------

    /// <summary>横排（底部 / 顶部）时开始栏的厚度。</summary>
    private const double StartBarHorizontalSize = 58;

    /// <summary>竖排（左侧 / 右侧）时开始栏的厚度。</summary>
    private const double StartBarVerticalSize = 68;

    /// <summary>自动隐藏时，指针离开始栏所在那条边多近才把栏唤出来（像素）。</summary>
    private const double StartBarRevealZone = 6;

    /// <summary>自动隐藏：收起是加速滑出 + 淡出 + 略缩；唤出是弹簧滑入 + 弹出缩放 + 快速淡入。</summary>
    private const int StartBarHideMs = 190;
    private const int StartBarRevealMs = 340;
    private const int StartBarRevealFadeMs = 120;

    /// <summary>自动隐藏收起时开始栏略微缩小：像是被推回屏幕边缘，而不是单纯滑走。</summary>
    private const double StartBarHiddenScale = 0.94;

    /// <summary>岛式：面板与窗口边缘的间距。</summary>
    private const double StartBarIslandInset = 10;

    /// <summary>岛式：面板圆角。</summary>
    private static readonly double StartBarIslandRadius = NekoShape.Panel.TopLeft;

    /// <summary>判定「指针在栏上」时给栏外扩的容差：贴边滑入时不必精确压到像素。</summary>
    private const double StartBarHoverSlop = 8;

    // 四组过渡各缓存一份：收起全部走加速，唤出的位移 / 缩放走弹簧（过冲后回落），淡入单独更快。
    private static readonly Transitions StartBarHideTranslateTransitions = new()
    {
        new DoubleTransition
        {
            Property = TranslateTransform.XProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarHideMs),
            Easing = new CubicEaseIn(),
        },
        new DoubleTransition
        {
            Property = TranslateTransform.YProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarHideMs),
            Easing = new CubicEaseIn(),
        },
    };

    private static readonly Transitions StartBarRevealTranslateTransitions = new()
    {
        new DoubleTransition
        {
            Property = TranslateTransform.XProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarRevealMs),
            Easing = UiAnimations.SpringEasing,
        },
        new DoubleTransition
        {
            Property = TranslateTransform.YProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarRevealMs),
            Easing = UiAnimations.SpringEasing,
        },
    };

    private static readonly Transitions StartBarHideScaleTransitions = new()
    {
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleXProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarHideMs),
            Easing = new CubicEaseIn(),
        },
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleYProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarHideMs),
            Easing = new CubicEaseIn(),
        },
    };

    private static readonly Transitions StartBarRevealScaleTransitions = new()
    {
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleXProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarRevealMs),
            Easing = UiAnimations.SpringEasing,
        },
        new DoubleTransition
        {
            Property = ScaleTransform.ScaleYProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarRevealMs),
            Easing = UiAnimations.SpringEasing,
        },
    };

    private static readonly Transitions StartBarHideVisualTransitions = new()
    {
        new DoubleTransition
        {
            Property = Visual.OpacityProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarHideMs),
            Easing = new CubicEaseIn(),
        },
    };

    private static readonly Transitions StartBarRevealVisualTransitions = new()
    {
        new DoubleTransition
        {
            Property = Visual.OpacityProperty,
            Duration = TimeSpan.FromMilliseconds(StartBarRevealFadeMs),
            Easing = new CubicEaseOut(),
        },
    };

    private string _startBarPlacement = "bottom";
    private bool _startBarAutoHide;
    private bool _startBarCompact;
    private bool _startBarHidden;
    private bool _startBarPointerOver;
    private bool _pointerInRevealZone;
    private bool _startBarMerged;
    private bool _startBarIsland;
    private bool _startBarIconsOnly;
    private TranslateTransform? _startBarTransform;
    private ScaleTransform? _startBarScale;

    /// <summary>带名字时实例 / 账号芯片的最小宽度。</summary>
    private const double ChipWideWidth = 152;

    /// <summary>带名字时启动按钮的最小宽度。</summary>
    private const double LaunchWideWidth = 168;

    /// <summary>
    /// 按当前设置重排开始栏：二合一（并入标题栏）、位置（底部 / 左侧 / 右侧 / 顶部）与自动隐藏。
    /// 启动时经 <see cref="ApplyAppearanceSettings"/> 调一次；设置页改完选项后再调一次，立即生效。
    /// </summary>
    public void ApplyStartBarPlacement()
    {
        if (StartBar is null || PageHost is null || StartBarPrimary is null || StartBarSecondary is null) return;

        // 二合一只在自绘标题栏下成立；关掉自绘标题栏时退回顶部独立栏。
        bool wantMerged = LocalSettings.Current.StartBarMerged;
        bool merged = wantMerged && CustomChrome;
        _startBarMerged = merged;
        AttachStartBar(merged);
        StartBar.Classes.Set("merged", merged);

        string placement = merged || wantMerged
            ? "top"
            : (LocalSettings.Current.StartBarPlacement ?? "bottom").Trim().ToLowerInvariant();
        if (placement is not ("bottom" or "top" or "left" or "right")) placement = "bottom";

        bool vertical = !merged && (placement is "left" or "right");
        _startBarPlacement = placement;
        // 缩放要朝贴着的那条边收：收起时像被推回屏幕边缘，而不是整体往中间缩。
        StartBar.RenderTransformOrigin = placement switch
        {
            "top" => new RelativePoint(0.5, 0, RelativeUnit.Relative),
            "left" => new RelativePoint(0, 0.5, RelativeUnit.Relative),
            "right" => new RelativePoint(1, 0.5, RelativeUnit.Relative),
            _ => new RelativePoint(0.5, 1, RelativeUnit.Relative),
        };
        // 合并进标题栏后这一行必须留着拖窗口，自动隐藏不生效。
        _startBarAutoHide = !merged && LocalSettings.Current.StartBarAutoHide;
        _startBarCompact = vertical;
        _startBarIconsOnly = vertical;
        // 样式：陆式整条贴边；岛式是贴边悬浮的独立面板。二合一并入标题栏后只能是陆式。
        bool island = !merged && string.Equals(
            LocalSettings.Current.StartBarStyle, "island", StringComparison.OrdinalIgnoreCase);
        _startBarIsland = island;

        if (merged)
        {
            // 栏已经搬进标题栏：外壳网格里只剩页面；栏铺满标题栏中段并让出底色与边框。
            PlaceInShell(PageHost, 0, 0, 3, 3);
            PageHost.Margin = new Thickness(20, 16, 20, 12);
            StartBar.Width = double.NaN;
            StartBar.Height = double.NaN;
            StartBar.BorderThickness = new Thickness(0);
            StartBar.Padding = new Thickness(0);
        }

        if (!merged) switch (placement)
        {
            case "top":
                PlaceInShell(StartBar, 0, 0, 1, 3);
                PlaceInShell(PageHost, 1, 0, 1, 3);
                PageHost.Margin = new Thickness(20, 12, 20, 16);
                StartBar.Width = double.NaN;
                StartBar.Height = StartBarHorizontalSize;
                StartBar.BorderThickness = new Thickness(0, 0, 0, 1);
                StartBar.Padding = new Thickness(12, 0);
                break;
            case "left":
                PlaceInShell(StartBar, 0, 0, 3, 1);
                PlaceInShell(PageHost, 0, 1, 3, 1);
                PageHost.Margin = new Thickness(16, 20, 12, 20);
                StartBar.Width = StartBarVerticalSize;
                StartBar.Height = double.NaN;
                StartBar.BorderThickness = new Thickness(0, 0, 1, 0);
                StartBar.Padding = new Thickness(0, 12);
                break;
            case "right":
                PlaceInShell(StartBar, 0, 2, 3, 1);
                PlaceInShell(PageHost, 0, 1, 3, 1);
                PageHost.Margin = new Thickness(12, 20, 20, 20);
                StartBar.Width = StartBarVerticalSize;
                StartBar.Height = double.NaN;
                StartBar.BorderThickness = new Thickness(1, 0, 0, 0);
                StartBar.Padding = new Thickness(0, 12);
                break;
            default:
                PlaceInShell(StartBar, 2, 0, 1, 3);
                PlaceInShell(PageHost, 1, 0, 1, 3);
                PageHost.Margin = new Thickness(20, 16, 20, 12);
                StartBar.Width = double.NaN;
                StartBar.Height = StartBarHorizontalSize;
                StartBar.BorderThickness = new Thickness(0, 1, 0, 0);
                StartBar.Padding = new Thickness(12, 0);
                break;
        }

        if (island) ApplyIslandChrome(placement);
        else ResetIslandChrome();

        // 竖排：主区（开始按钮 + 导航）贴顶、次区（托盘 / 芯片 / 启动）贴底；横排：主区靠左、次区靠右。
        StartBarPrimary.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        StartBarSecondary.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        TaskbarNavPanel.Orientation = vertical ? Orientation.Vertical : Orientation.Horizontal;
        StartBarSeparator.Width = vertical ? 24 : 1;
        StartBarSeparator.Height = vertical ? 1 : 24;
        StartBarSeparator.Margin = vertical ? new Thickness(0, 8) : new Thickness(8, 0);

        if (vertical)
        {
            Grid.SetRow(StartBarPrimary, 0);
            Grid.SetColumn(StartBarPrimary, 1);
            StartBarPrimary.HorizontalAlignment = HorizontalAlignment.Center;
            StartBarPrimary.VerticalAlignment = VerticalAlignment.Top;

            Grid.SetRow(StartBarSecondary, 2);
            Grid.SetColumn(StartBarSecondary, 1);
            StartBarSecondary.HorizontalAlignment = HorizontalAlignment.Center;
            StartBarSecondary.VerticalAlignment = VerticalAlignment.Bottom;

            // 内容不足一屏时次区仍贴底：给布局一个不小于可视高度的最小值，超出则滚动。
            StartBarLayout.VerticalAlignment = VerticalAlignment.Stretch;
            StartBarScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Auto;
            // ScrollViewer 允许无限高，Stretch 撑不满：布局完成后再把可视高度补成最小高度。
            Dispatcher.UIThread.Post(SyncStartBarViewportHeight, DispatcherPriority.Loaded);
        }
        else
        {
            Grid.SetRow(StartBarPrimary, 1);
            Grid.SetColumn(StartBarPrimary, 0);
            StartBarPrimary.HorizontalAlignment = HorizontalAlignment.Left;
            StartBarPrimary.VerticalAlignment = VerticalAlignment.Center;

            Grid.SetRow(StartBarSecondary, 1);
            Grid.SetColumn(StartBarSecondary, 2);
            StartBarSecondary.HorizontalAlignment = HorizontalAlignment.Right;
            StartBarSecondary.VerticalAlignment = VerticalAlignment.Center;

            StartBarLayout.VerticalAlignment = VerticalAlignment.Center;
            StartBarLayout.MinHeight = 0;
            StartBarScroll.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
        }

        ApplyStartBarContentDensity();

        ApplyStartMenuAnchor(placement, vertical);
        // 布局完成后按实际可视区再校正一次：竖排撑满高度，二合一按宽度决定密度。
        Dispatcher.UIThread.Post(SyncStartBarViewportHeight, DispatcherPriority.Loaded);

        // 位置换了以后旧的收起状态作废：先贴回原位，再按自动隐藏决定要不要收。
        _pointerInRevealZone = false;
        _startBarPointerOver = false;
        UpdateStartBarVisibility(animate: false);
    }

    /// <summary>二合一：把开始栏搬进标题栏中段；否则放回外壳网格。</summary>
    private void AttachStartBar(bool merged)
    {
        if (merged)
        {
            if (StartBar.Parent is Panel host) host.Children.Remove(StartBar);
            TitleBarContent = StartBar;
            TitleBarHeight = StartBarHorizontalSize;
            // 给标题封顶：超长标题省略号收尾，不许把开始栏挤没。
            TitleBarLeadMaxWidth = 260;
            return;
        }

        if (ReferenceEquals(TitleBarContent, StartBar)) TitleBarContent = null;
        TitleBarHeight = 40;
        TitleBarLeadMaxWidth = double.PositiveInfinity;
        if (StartBar.Parent is null && !ShellGrid.Children.Contains(StartBar))
            ShellGrid.Children.Add(StartBar);
    }

    /// <summary>竖排时让布局至少占满可视高度（次区贴底）；二合一时按中段宽度决定要不要收成纯图标。</summary>
    private void SyncStartBarViewportHeight()
    {
        if (StartBarLayout is null || StartBarScroll is null) return;
        // 岛式的面板高度随内容，不撑满槽位。
        StartBarLayout.MinHeight = _startBarCompact && !_startBarIsland
            ? Math.Max(0, StartBarScroll.Viewport.Height)
            : 0;

        if (_startBarIsland && StartBarScroll.IsArrangeValid)
            Dispatcher.UIThread.Post(ReanchorStartMenu, DispatcherPriority.Loaded);

        if (!_startBarMerged || !StartBarScroll.IsArrangeValid) return;

        // 中段尺寸变了（窗口缩放 / 标题长度变化）按钮就可能挪位：菜单锚点跟着重算。
        // SizeChanged 发生在本轮布局中间，按钮位置要到本轮结束才定，所以推后到布局完成后再算。
        Dispatcher.UIThread.Post(ApplyMergedStartMenuAnchor, DispatcherPriority.Loaded);

        // 按实际所需宽度判断，而不是拍一个阈值：主区（开始按钮 + 导航）与托盘取实测宽度，
        // 芯片 / 启动按钮按带名字时的最小宽度算，放不下就整行收成纯图标（名字走悬停提示）。
        double available = StartBarScroll.Bounds.Width;
        double need = StartBarPrimary.DesiredSize.Width
                      + PluginTrayPanel.DesiredSize.Width
                      + ChipWideWidth * 2
                      + LaunchWideWidth
                      + 24;
        bool icons = available < need;
        if (icons == _startBarIconsOnly) return;
        _startBarIconsOnly = icons;
        ApplyStartBarContentDensity();
    }

    /// <summary>芯片与启动按钮的密度：纯图标（竖排 / 二合一窄宽）或带名字。</summary>
    private void ApplyStartBarContentDensity()
    {
        bool icons = _startBarIconsOnly;
        SetChipCompact(InstanceChip, InstanceChipName, InstanceChipChevron, icons);
        SetChipCompact(AccountChip, AccountChipName, AccountChipChevron, icons);
        LaunchButton.MinWidth = icons ? 42 : LaunchWideWidth;
        LaunchButton.Width = icons ? 42 : double.NaN;
        LaunchStatus.Width = icons ? 32 : 150;
        LaunchText.IsVisible = !icons;
        LaunchActivity.IsVisible = LaunchCancelHint.IsVisible = !icons;
        UpdateLaunchTip();
    }

    /// <summary>
    /// 岛式：面板脱离窗口边缘、圆角 + 阴影；四个位置都支持。
    /// 默认长度随内容（沿边居中）；「铺满边缘」打开后沿所在那条边拉满，间距与圆角保留。
    /// </summary>
    private void ApplyIslandChrome(string placement)
    {
        bool fill = LocalSettings.Current.StartBarIslandFill;

        // OreUI 的控件一律直角硬描边，岛式只保留脱离窗口边缘的排版，不带圆角与柔和投影。
        bool ore = ThemeManager.IsOreUI;
        StartBar.CornerRadius = ore ? default : new CornerRadius(StartBarIslandRadius);
        StartBar.BoxShadow = ore ? default : BoxShadows.Parse("0 10 28 0 #59000000");
        StartBar.BorderThickness = ore ? new Thickness(1) : new Thickness(0);

        switch (placement)
        {
            case "top":
                StartBar.HorizontalAlignment = fill ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
                StartBar.VerticalAlignment = VerticalAlignment.Top;
                StartBar.Margin = new Thickness(12, StartBarIslandInset, 12, 0);
                break;
            case "left":
                StartBar.HorizontalAlignment = HorizontalAlignment.Left;
                StartBar.VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Center;
                StartBar.Margin = new Thickness(0, 12, StartBarIslandInset, 12);
                break;
            case "right":
                StartBar.HorizontalAlignment = HorizontalAlignment.Right;
                StartBar.VerticalAlignment = fill ? VerticalAlignment.Stretch : VerticalAlignment.Center;
                StartBar.Margin = new Thickness(StartBarIslandInset, 12, 0, 12);
                break;
            default:
                StartBar.HorizontalAlignment = fill ? HorizontalAlignment.Stretch : HorizontalAlignment.Center;
                StartBar.VerticalAlignment = VerticalAlignment.Bottom;
                StartBar.Margin = new Thickness(12, 0, 12, StartBarIslandInset);
                break;
        }
    }

    /// <summary>陆式：整条贴边，没有圆角、阴影与外边距。</summary>
    private void ResetIslandChrome()
    {
        StartBar.CornerRadius = UiShapes.None;
        StartBar.BoxShadow = default;
        StartBar.Margin = new Thickness(0);
        StartBar.HorizontalAlignment = HorizontalAlignment.Stretch;
        StartBar.VerticalAlignment = VerticalAlignment.Stretch;
    }

    private static void PlaceInShell(Control control, int row, int column, int rowSpan, int columnSpan)
    {
        Grid.SetRow(control, row);
        Grid.SetColumn(control, column);
        Grid.SetRowSpan(control, rowSpan);
        Grid.SetColumnSpan(control, columnSpan);
    }

    private static void SetChipCompact(Button chip, TextBlock name, Control chevron, bool compact)
    {
        chip.MinWidth = compact ? 42 : ChipWideWidth;
        chip.MaxWidth = compact ? 42 : 220;
        chip.Width = compact ? 42 : double.NaN;
        chip.Padding = compact ? new Thickness(0) : new Thickness(8, 0);
        chip.HorizontalContentAlignment = compact ? HorizontalAlignment.Center : HorizontalAlignment.Left;
        name.IsVisible = !compact;
        chevron.IsVisible = !compact;
    }

    /// <summary>开始菜单卡片跟着开始栏走：菜单始终贴着栏所在的那条边展开。</summary>
    private void ApplyStartMenuAnchor(string placement, bool vertical)
    {
        if (_startBarMerged)
        {
            ApplyMergedStartMenuAnchor();
            return;
        }

        if (_startBarIsland)
        {
            ApplyIslandStartMenuAnchor(placement);
            return;
        }

        ApplyEdgeStartMenuAnchor(placement, vertical);
    }

    /// <summary>陆式：菜单贴着开始栏所在那条边展开。</summary>
    private void ApplyEdgeStartMenuAnchor(string placement, bool vertical)
    {
        double gap = (vertical ? StartBarVerticalSize : StartBarHorizontalSize) + 12;

        (HorizontalAlignment horizontal, VerticalAlignment verticalAlignment, Thickness margin, RelativePoint origin) =
            placement switch
            {
                "top" => (HorizontalAlignment.Left, VerticalAlignment.Top,
                    new Thickness(16, gap, 0, 0), new RelativePoint(0, 0, RelativeUnit.Relative)),
                "left" => (HorizontalAlignment.Left, VerticalAlignment.Bottom,
                    new Thickness(gap, 0, 0, 16), new RelativePoint(0, 1, RelativeUnit.Relative)),
                "right" => (HorizontalAlignment.Right, VerticalAlignment.Bottom,
                    new Thickness(0, 0, gap, 16), new RelativePoint(1, 1, RelativeUnit.Relative)),
                _ => (HorizontalAlignment.Left, VerticalAlignment.Bottom,
                    new Thickness(16, 0, 0, gap), new RelativePoint(0, 1, RelativeUnit.Relative)),
            };

        foreach (Control layer in new Control[] { StartMenuCard, StartMenuAura })
        {
            layer.HorizontalAlignment = horizontal;
            layer.VerticalAlignment = verticalAlignment;
            layer.Margin = margin;
        }

        StartMenuCard.RenderTransformOrigin = origin;

        // 提示条也别被开始栏盖住。
        ToastStack.VerticalAlignment = placement == "top" ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        ToastStack.Margin = placement switch
        {
            "top" => new Thickness(24, gap + 14, 0, 0),
            "left" => new Thickness(gap, 0, 0, 24),
            "right" => new Thickness(24, 0, 0, 24),
            _ => new Thickness(24, 0, 0, gap + 14),
        };
    }

    /// <summary>
    /// 二合一：菜单从开始按钮正下方展开。按钮在标题栏中段，横向位置会随标题长度、密度切换、
    /// 窗口宽度变化，所以每次布局变化和每次打开菜单都按按钮当前位置重算，并夹在窗口内。
    /// </summary>
    private void ApplyMergedStartMenuAnchor()
    {
        if (StartMenuCard is null || RootPanel is null || StartButton is null) return;

        const double edge = 8;
        const double topGap = 10;

        double cardWidth = StartMenuCard.Width > 0 ? StartMenuCard.Width : 380;
        // 浮层平时是隐藏的、没有布局尺寸：用内容根 RootPanel 量，它和浮层同一坐标系且始终已布局。
        double availableWidth = RootPanel.Bounds.Width;
        double left = StartButton.TranslatePoint(new Point(0, 0), RootPanel)?.X ?? edge;

        if (availableWidth > 0)
            left = Math.Clamp(left, edge, Math.Max(edge, availableWidth - cardWidth - edge));

        // 标题栏在内容区之外：浮层顶边已经是标题栏底边，留一条小缝即可。
        Thickness margin = new(left, topGap, 0, 0);
        foreach (Control layer in new Control[] { StartMenuCard, StartMenuAura })
        {
            layer.HorizontalAlignment = HorizontalAlignment.Left;
            layer.VerticalAlignment = VerticalAlignment.Top;
            layer.Margin = margin;
        }

        StartMenuCard.RenderTransformOrigin = new RelativePoint(0, 0, RelativeUnit.Relative);

        ToastStack.VerticalAlignment = VerticalAlignment.Top;
        ToastStack.Margin = new Thickness(24, 16, 0, 0);
    }

    private void ReanchorStartMenu() => ApplyStartMenuAnchor(_startBarPlacement, _startBarCompact);

    private static double Clamp(double value, double min, double max) =>
        Math.Clamp(value, min, Math.Max(min, max));

    /// <summary>
    /// 岛式：菜单贴着悬浮面板展开。面板长度随内容、位置随窗口变化，所以横向（竖排时纵向）
    /// 对齐开始按钮并夹在窗口内，纵向贴面板外侧留一条缝。
    /// </summary>
    private void ApplyIslandStartMenuAnchor(string placement)
    {
        if (StartMenuCard is null || RootPanel is null || StartBar is null || StartButton is null) return;

        const double edge = 8;
        const double gap = 10;

        double cardWidth = StartMenuCard.Width > 0 ? StartMenuCard.Width : 380;
        double rootWidth = RootPanel.Bounds.Width;
        double rootHeight = RootPanel.Bounds.Height;

        if (StartBar.TranslatePoint(new Point(0, 0), RootPanel) is not { } bar ||
            StartButton.TranslatePoint(new Point(0, 0), RootPanel) is not { } button ||
            rootWidth <= 0 || rootHeight <= 0)
        {
            // 还没布局好：先退回贴边锚点，布局变化后再重算。
            ApplyEdgeStartMenuAnchor(placement, placement is "left" or "right");
            return;
        }

        double barWidth = StartBar.Bounds.Width;
        double barHeight = StartBar.Bounds.Height;

        (HorizontalAlignment horizontal, VerticalAlignment verticalAlignment, Thickness margin, RelativePoint origin) =
            placement switch
            {
                "top" => (HorizontalAlignment.Left, VerticalAlignment.Top,
                    new Thickness(Clamp(button.X, edge, rootWidth - cardWidth - edge), bar.Y + barHeight + gap, 0, 0),
                    new RelativePoint(0, 0, RelativeUnit.Relative)),
                "left" => (HorizontalAlignment.Left, VerticalAlignment.Top,
                    new Thickness(bar.X + barWidth + gap, Clamp(button.Y, edge, rootHeight - 260), 0, 0),
                    new RelativePoint(0, 0, RelativeUnit.Relative)),
                "right" => (HorizontalAlignment.Right, VerticalAlignment.Top,
                    new Thickness(0, Clamp(button.Y, edge, rootHeight - 260), rootWidth - bar.X + gap, 0),
                    new RelativePoint(1, 0, RelativeUnit.Relative)),
                _ => (HorizontalAlignment.Left, VerticalAlignment.Bottom,
                    new Thickness(Clamp(button.X, edge, rootWidth - cardWidth - edge), 0, 0, rootHeight - bar.Y + gap),
                    new RelativePoint(0, 1, RelativeUnit.Relative)),
            };

        foreach (Control layer in new Control[] { StartMenuCard, StartMenuAura })
        {
            layer.HorizontalAlignment = horizontal;
            layer.VerticalAlignment = verticalAlignment;
            layer.Margin = margin;
        }

        StartMenuCard.RenderTransformOrigin = origin;

        // 提示条让开悬浮面板。
        ToastStack.VerticalAlignment = placement == "top" ? VerticalAlignment.Top : VerticalAlignment.Bottom;
        ToastStack.Margin = placement switch
        {
            "top" => new Thickness(24, bar.Y + barHeight + gap + 14, 0, 0),
            "left" => new Thickness(bar.X + barWidth + gap, 0, 0, 24),
            "right" => new Thickness(24, 0, 0, 24),
            _ => new Thickness(24, 0, 0, rootHeight - bar.Y + gap + 14),
        };
    }

    private void OnShellPointerMoved(object? sender, PointerEventArgs e)
    {
        TouchIdleReclaim();
        if (!_startBarAutoHide) return;

        Point position = e.GetPosition(this);
        bool near = _startBarPlacement switch
        {
            "top" => position.Y <= StartBarRevealZone,
            "left" => position.X <= StartBarRevealZone,
            "right" => position.X >= Bounds.Width - StartBarRevealZone,
            _ => position.Y >= Bounds.Height - StartBarRevealZone,
        };
        bool over = IsPointerOverStartBar(position);

        if (near == _pointerInRevealZone && over == _startBarPointerOver) return;
        _pointerInRevealZone = near;
        _startBarPointerOver = over;
        UpdateStartBarVisibility();
    }

    /// <summary>
    /// 指针是否落在开始栏上（外扩一点容差）。按栏「最终位置」判断而不是当前位移后的位置：
    /// 栏正在滑入时指针可能已经停在它该在的地方，不能因此判成离开而把栏收回去。
    /// </summary>
    private bool IsPointerOverStartBar(Point position)
    {
        if (StartBar is null) return false;
        // 用父级坐标系里的位置判断：栏自己的 RenderTransform（位移 + 缩放）不该影响命中区域，
        // 栏正在滑入 / 回弹时指针可能已经停在它该在的地方，不能因此判成离开而把栏收回去。
        if (StartBar.Parent is not Visual parent) return false;
        if (parent.TranslatePoint(StartBar.Bounds.Position, this) is not { } origin) return false;

        Rect target = new(origin, StartBar.Bounds.Size);
        return target.Inflate(StartBarHoverSlop).Contains(position);
    }

    /// <summary>自动隐藏打开，且指针不在唤出区 / 栏上、也没有浮层开着时才收起。</summary>
    private bool ShouldHideStartBar() =>
        _startBarAutoHide
        && !_startBarMerged
        && !_pointerInRevealZone
        && !_startBarPointerOver
        && !StartMenuOverlay.IsVisible
        && !LaunchpadOverlay.IsVisible
        && DialogHost is not { IsOpen: true };

    /// <summary>开始栏里参与错峰滑入的控件，按视觉顺序（开始按钮 → 导航 → 托盘 → 芯片 → 启动）。</summary>
    private IEnumerable<Control?> StartBarContentItems()
    {
        yield return StartButton;
        if (TaskbarNavPanel is not null)
        {
            foreach (var child in TaskbarNavPanel.Children) yield return child as Control;
        }
        if (PluginTrayPanel is not null)
        {
            foreach (var child in PluginTrayPanel.Children) yield return child as Control;
        }
        yield return InstanceChip;
        yield return AccountChip;
        yield return LaunchButton;
    }

    /// <summary>唤出时让栏内按钮错峰滑入：面板先弹到位，按钮再从它贴着的那条边依次跟上。</summary>
    private void PlayStartBarContentStagger()
    {
        (double offsetX, double offsetY) = _startBarPlacement switch
        {
            "top" => (0d, -18d),
            "left" => (-18d, 0d),
            "right" => (18d, 0d),
            _ => (0d, 18d),
        };

        UiAnimations.StaggerFromLeft(StartBarContentItems(), step: 22, milliseconds: 300,
            offsetX: offsetX, initialDelay: 70, offsetY: offsetY);
    }

    /// <summary>收起时把栏内控件姿态归位：否则下次唤出时它们会停在上一轮的错峰起始态。</summary>
    private void ResetStartBarContent()
    {
        foreach (var item in StartBarContentItems()) UiAnimations.Reset(item);
    }

    /// <summary>
    /// 按自动隐藏状态收起 / 唤出开始栏。收起：加速滑出 + 淡出 + 朝贴边一侧略缩；
    /// 唤出：弹簧滑入 + 弹出缩放 + 快速淡入，栏内按钮再错峰跟上。
    /// 栏占位始终不变，页面不会跟着抖；收起后不再响应点击。
    /// </summary>
    private void UpdateStartBarVisibility(bool animate = true)
    {
        if (StartBar is null) return;

        if (_startBarTransform is null || _startBarScale is null)
        {
            _startBarTransform = new TranslateTransform();
            _startBarScale = new ScaleTransform(1, 1);
            StartBar.RenderTransform = new TransformGroup
            {
                Children = { _startBarTransform, _startBarScale },
            };
        }

        bool hide = ShouldHideStartBar();
        double size = (_startBarCompact ? StartBarVerticalSize : StartBarHorizontalSize)
                      + (_startBarIsland ? StartBarIslandInset : 0)
                      + 2;
        double x = hide ? _startBarPlacement switch { "left" => -size, "right" => size, _ => 0 } : 0;
        double y = hide ? _startBarPlacement switch { "top" => -size, "bottom" => size, _ => 0 } : 0;
        double opacity = hide ? 0 : 1;
        double scale = hide ? StartBarHiddenScale : 1;

        bool wasHidden = _startBarHidden;
        _startBarHidden = hide;
        // 收起时无论值有没有变都要把栏内控件归位：上一轮没跑完的错峰不能继续往已经隐藏的栏上写姿态。
        if (hide) ResetStartBarContent();
        if (Math.Abs(_startBarTransform.X - x) < 0.5
            && Math.Abs(_startBarTransform.Y - y) < 0.5
            && Math.Abs(StartBar.Opacity - opacity) < 0.01
            && Math.Abs(_startBarScale.ScaleX - scale) < 0.005)
            return;

        bool run = animate && UiAnimations.Enabled;
        _startBarTransform.Transitions = run
            ? (hide ? StartBarHideTranslateTransitions : StartBarRevealTranslateTransitions)
            : null;
        _startBarScale.Transitions = run
            ? (hide ? StartBarHideScaleTransitions : StartBarRevealScaleTransitions)
            : null;
        StartBar.Transitions = run
            ? (hide ? StartBarHideVisualTransitions : StartBarRevealVisualTransitions)
            : null;

        _startBarTransform.X = x;
        _startBarTransform.Y = y;
        _startBarScale.ScaleX = scale;
        _startBarScale.ScaleY = scale;
        StartBar.Opacity = opacity;
        StartBar.IsHitTestVisible = !hide;

        // 唤出时才放一轮错峰：面板先弹到位，按钮再依次跟上。
        if (!hide && run && wasHidden) PlayStartBarContentStagger();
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

    /// <summary>窗口最小化 / 收进托盘：挂起装饰动画与壁纸轮播，恢复时按用户设置继续。</summary>
    private void UpdateAmbientSuspension()
    {
        bool idle = WindowState == WindowState.Minimized || !IsVisible;
        UiAnimations.Suspended = idle;
        WallpaperSurface.SetAmbientPaused(idle || !PerformancePolicy.AnimationsAllowed);

        // 最小化 / 托盘是回收内存的好时机：把图片缓存压回当前预算，用户看不见但立刻省内存。
        if (idle) PerformancePolicy.TrimCaches();
        TouchIdleReclaim();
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
        bool needsRestore = !IsVisible || WindowState == WindowState.Minimized;
        WindowState previousState = _stateBeforeTrayHide;
        if (!IsVisible) Show();

        if (needsRestore)
            WindowState = previousState == WindowState.Maximized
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

        if (string.Equals(action, "ask", StringComparison.OrdinalIgnoreCase) ||
            string.Equals(action, "first", StringComparison.OrdinalIgnoreCase))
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
                Text = HasTray
                    ? (string.Equals(LocalSettings.Current.CloseAction, "first", StringComparison.OrdinalIgnoreCase)
                        ? L.T("Shell.Close.FirstPrompt", "要退出启动器，还是最小化到系统托盘？将记住这次选择，可在设置中更改。")
                        : L.T("Shell.Close.Prompt", "要退出启动器，还是最小化到系统托盘？"))
                    : L.T("Shell.Close.NoTray", "系统托盘不可用，无法将启动器收进托盘。"),
                TextWrapping = TextWrapping.Wrap,
            });

            var buttons = new StackPanel
            {
                Orientation = Orientation.Horizontal,
                Spacing = 8,
                HorizontalAlignment = HorizontalAlignment.Right,
            };

            var minimize = new Button { Content = L.T("Shell.Close.Minimize", "最小化到托盘"), IsEnabled = HasTray, Classes = { "dialog-secondary", "dialog-action" } };
            minimize.WithIcon(DialogIcon.Minimize);
            minimize.Click += (_, _) =>
            {
                DialogHost.Manager?.DismissDialog();
                if (string.Equals(LocalSettings.Current.CloseAction, "first", StringComparison.OrdinalIgnoreCase))
                {
                    LocalSettings.Current.CloseAction = "tray";
                    LocalSettings.Save();
                }
                HideToTray();
            };

            var exit = new Button { Content = L.T("Shell.Close.Exit", "退出"), Classes = { "primary", "dialog-action" } };
            exit.WithIcon(DialogIcon.Logout);
            exit.Click += (_, _) =>
            {
                DialogHost.Manager?.DismissDialog();
                if (string.Equals(LocalSettings.Current.CloseAction, "first", StringComparison.OrdinalIgnoreCase))
                    LocalSettings.Current.CloseAction = "exit";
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
        if (!Dispatcher.UIThread.CheckAccess())
        {
            Dispatcher.UIThread.Post(OnLaunchBarRefreshRequested);
            return;
        }
        if (_navigationClosed) return;
        ReloadInstanceChoices();
        SyncLaunchState();
    }

    /// <summary>账号集合变了（任意入口新增 / 删除 / 改默认）：只重读账号，不碰实例目录。</summary>
    private void OnAccountsChanged() => ReloadAccountChoices();

    private void SyncLaunchState()
    {
        if (LaunchText is null) return;

        LaunchUiState state = LaunchController.Shared.State;
        bool launching = state == LaunchUiState.Launching;

        LaunchIcon.Kind = state == LaunchUiState.Idle ? "IconPlay" : "IconStop";
        bool changed = LaunchStatus.IsVisible != launching;
        LaunchAction.IsVisible = !launching;
        LaunchStatus.IsVisible = launching;
        if (launching)
        {
            LaunchProgressBar.Value = LaunchController.Shared.OverallProgress;
            LaunchPercent.Text = $"{LaunchProgressBar.Value:0}%";
            LaunchActivity.Text = LaunchController.Shared.Activity;
        }
        else
        {
            LaunchText.Text = state == LaunchUiState.Running
                ? L.T("Shell.StartBar.Stop", "停止游戏")
                : L.T("Shell.StartBar.Launch", "启动游戏");
        }
        UpdateLaunchTip();
        if (changed)
            UiAnimations.PopInSpring(launching ? LaunchStatus : LaunchAction, 0.82, 4, 380);

        SyncStartBarSelection();
        RefreshTrayMenu();
    }

    private void OnLaunchStateChanged(LaunchUiState state) => SyncLaunchState();

    private void UpdateLaunchTip() => ToolTip.SetTip(LaunchButton, LaunchStatus.IsVisible
        ? $"{LaunchActivity.Text} · {LaunchCancelText.Text}"
        : _startBarIconsOnly ? LaunchText.Text : null);

    private void OnLaunchProgressChanged(double overall, string activity)
    {
        if (LaunchController.Shared.State != LaunchUiState.Launching) return;

        LaunchProgressBar.Value = overall;
        LaunchPercent.Text = $"{overall:0}%";
        if (LaunchActivity.Text == activity) return;
        LaunchActivity.Text = activity;
        UpdateLaunchTip();
        UiAnimations.Pulse(LaunchPercent, 1.14, 240);
    }

    private bool _startMenuClosing;

    private async void OnStartButtonClick(object? sender, Avalonia.Interactivity.RoutedEventArgs e)
    {
        if (_startMenuClosing || _launchpadClosing) return;

        if (LaunchpadOverlay.IsVisible)
        {
            await CloseLaunchpadAsync();
            return;
        }

        if (StartMenuOverlay.IsVisible)
        {
            await CloseStartMenuAsync();
            return;
        }

        if (LocalSettings.Current.StartMenuFullscreen) OpenLaunchpad();
        else OpenStartMenu();
    }

    private void OpenStartMenu()
    {
        UiAnimations.Reset(StartMenuCard);
        UiAnimations.Reset(StartMenuScrim);
        UiAnimations.Reset(StartMenuAura);
        StartMenuOverlay.IsVisible = true;
        // 展开前按当前布局再算一次锚点：二合一与岛式的菜单都跟着按钮走。
        ReanchorStartMenu();
        // 开始菜单是动态显隐的浮层，显示时补一次 NekoUI 毛玻璃。
        ApplyStartMenuChrome();
        GlassEffects.ApplyToGlassSurface(StartMenuCard);
        ApplyStartMenuAura();
        StartButton.Classes.Set("active", true);

        // 卡片：弹簧过冲从左下角弹起；遮罩同步淡入；辉光先亮后落；
        // 菜单项从左往右错峰滑入，整体像"展开"而不是"出现"。
        UiAnimations.PopInSpring(StartMenuCard, 0.78, 30, 460);
        UiAnimations.FadeIn(StartMenuScrim, 220);
        UiAnimations.GlowIn(StartMenuAura, 0.42, 640);
        UiAnimations.StaggerFromLeft(StartMenuPanel.Children, 28, 320, -26);
        UpdateStartBarVisibility();
    }

    /// <summary>开始菜单卡片的外框：OreUI 用 2px 硬描边 + 无投影，NekoUI 恢复 1px 描边与柔和投影。</summary>
    private void ApplyStartMenuChrome()
    {
        bool ore = ThemeManager.IsOreUI;
        StartMenuCard.BorderThickness = new Thickness(ore ? 2 : 1);
        StartMenuCard.BorderBrush = ThemeTokens.Brush(ore ? "OreButtonBorderBrush" : "NekoBorderBrush");
        StartMenuCard.BoxShadow = ore ? default : BoxShadows.Parse("0 14 38 0 #59000000");
    }

    /// <summary>辉光层的阴影取当前强调色，主题切换后重新打开菜单即可跟随。</summary>
    private void ApplyStartMenuAura()
    {
        // OreUI 是硬边实色菜单：没有任何辉光投影，清掉 Neko 模式下可能写过的阴影。
        if (ThemeManager.IsOreUI)
        {
            StartMenuAura.BoxShadow = default;
            return;
        }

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
        ResetToolsDropdown();
        UiAnimations.Reset(StartMenuCard);
        UiAnimations.Reset(StartMenuScrim);
        UiAnimations.Reset(StartMenuAura);
        // 行内可能还有没跑完的错峰入场，一并作废，避免下次打开时残留半透明。
        foreach (var child in StartMenuPanel.Children)
        {
            UiAnimations.Reset(child);
        }

        _startMenuClosing = false;
        UpdateStartBarVisibility();
    }

    private async void OnStartMenuOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        // 菜单卡片内部的点击（菜单项、下拉框、滚动条）交给控件自己处理；
        // 卡片之外的任何命中（覆盖层本身或压暗遮罩）都收起菜单。
        if (IsInsideStartMenuCard(e.Source)) return;

        e.Handled = true;
        await CloseStartMenuAsync();
    }

    private bool IsInsideStartMenuCard(object? source)
    {
        for (Avalonia.Visual? current = source as Avalonia.Visual; current is not null; current = current.GetVisualParent())
        {
            if (ReferenceEquals(current, StartMenuCard)) return true;
            if (ReferenceEquals(current, StartMenuOverlay)) return false;
        }
        return false;
    }

    // ---------- 全屏开始菜单（Launchpad） ----------

    /// <summary>图标格子的宽度：决定一行能放下几个入口。</summary>
    private const double LaunchpadCellWidth = 132;

    /// <summary>图标底托边长：比卡片菜单的行图标大一倍，接近启动台的观感。</summary>
    private const double LaunchpadIconBox = 76;

    private void OpenLaunchpad()
    {
        if (LaunchpadOverlay.IsVisible) return;

        _launchpadEntries = BuildLaunchpadEntries();
        _launchpadColumns = 0;
        _launchpadOpenFolderId = null;
        if (LaunchpadFolderHeader is not null) LaunchpadFolderHeader.IsVisible = false;
        LaunchpadSearch.Text = string.Empty;
        LayoutLaunchpad();

        UiAnimations.Reset(LaunchpadContent);
        LaunchpadOverlay.IsVisible = true;
        // 背景遮罩默认开启：遮罩层随启动台一起淡入（关闭遮罩时整层不显示）。
        ApplyLaunchpadBackdrop(reveal: true);
        SetLaunchpadBackdrop(true);
        StartButton.Classes.Set("active", true);

        UiAnimations.FadeIn(LaunchpadContent, LaunchpadAnimationMs);
        UiAnimations.Stagger(LaunchpadHost.Children, 18, 280, 14);
        UpdateStartBarVisibility();
        Dispatcher.UIThread.Post(() => LaunchpadSearch.Focus(), DispatcherPriority.Background);
    }

    private async System.Threading.Tasks.Task CloseLaunchpadAsync()
    {
        if (!LaunchpadOverlay.IsVisible || _launchpadClosing) return;

        _launchpadClosing = true;
        UiAnimations.FadeOut(LaunchpadContent, LaunchpadAnimationMs);
        if (LaunchpadBackdrop.IsVisible) UiAnimations.FadeOut(LaunchpadBackdrop, LaunchpadAnimationMs);
        await System.Threading.Tasks.Task.Delay(LaunchpadAnimationMs + 20);

        LaunchpadOverlay.IsVisible = false;
        StartButton.Classes.Set("active", false);
        _launchpadOpenFolderId = null;
        if (LaunchpadFolderHeader is not null) LaunchpadFolderHeader.IsVisible = false;
        SetLaunchpadBackdrop(false);
        HideLaunchpadBackdrop();
        UiAnimations.Reset(LaunchpadContent);
        // 图标可能还在错峰入场：一并作废，避免下次打开时残留半透明。
        foreach (var child in LaunchpadHost.Children) UiAnimations.Reset(child);

        _launchpadClosing = false;
        UpdateStartBarVisibility();
    }

    /// <summary>导航时直接收起启动台：页面切换自己带过渡，浮层不再额外淡出。</summary>
    private void HideLaunchpadImmediately()
    {
        if (!LaunchpadOverlay.IsVisible) return;

        LaunchpadOverlay.IsVisible = false;
        _launchpadOpenFolderId = null;
        if (LaunchpadFolderHeader is not null) LaunchpadFolderHeader.IsVisible = false;
        SetLaunchpadBackdrop(false);
        HideLaunchpadBackdrop();
        UiAnimations.Reset(LaunchpadContent);
        foreach (var child in LaunchpadHost.Children) UiAnimations.Reset(child);
        UpdateStartBarVisibility();
    }

    /// <summary>
    /// 启动台打开时把页面内容整体隐去：保留挂载、只把透明度归零，布局结果继续有效，
    /// 主窗口自己的背景层（应用内壁纸 / 渐变底 / 壁纸压暗）原样透出来。
    /// 页面里的 WebView 是原生窗口层，必须同时挂起，否则会盖在启动台上面。
    /// </summary>
    private void SetLaunchpadBackdrop(bool launchpadVisible)
    {
        PageHost.Opacity = launchpadVisible ? 0 : 1;
        PageHost.IsHitTestVisible = !launchpadVisible;

        if (launchpadVisible && !_launchpadWebSuspended)
        {
            WebRegionHost.SuspendAll();
            _launchpadWebSuspended = true;
        }
        else if (!launchpadVisible && _launchpadWebSuspended)
        {
            WebRegionHost.ResumeAll();
            _launchpadWebSuspended = false;
        }
    }

    /// <summary>
    /// 按当前设置与环境刷新启动台背景遮罩：默认开启；毛玻璃可用时铺带模糊的玻璃底，
    /// 否则深色主题铺黑色、浅色主题铺白色半透明遮罩。关闭遮罩时整层隐藏，背景直接透出。
    /// 遮罩层的 Opacity 只负责淡入淡出（0 → 1），底色透明度写在画刷 alpha 上。
    /// </summary>
    private void ApplyLaunchpadBackdrop(bool reveal)
    {
        StartMenuBackdropDecision decision = StartMenuBackdrop.ResolveCurrent();
        StartMenuBackdrop.Apply(LaunchpadBackdrop, decision);

        if (decision.Mode == StartMenuBackdropMode.Disabled)
        {
            LaunchpadBackdrop.IsVisible = false;
            LaunchpadBackdrop.Opacity = 0;
            return;
        }

        LaunchpadBackdrop.IsVisible = true;
        if (reveal)
        {
            // 与内容同步淡入；动画关闭时 FadeIn 直接落到不透明。
            LaunchpadBackdrop.Opacity = 0;
            UiAnimations.FadeIn(LaunchpadBackdrop, LaunchpadAnimationMs);
        }
        else
        {
            // 打开期间环境变化（切主题 / 壁纸 / 风格）：先停掉可能还在跑的入场淡入，再直接落到不透明。
            UiAnimations.Reset(LaunchpadBackdrop);
            LaunchpadBackdrop.Opacity = 1;
        }
    }

    /// <summary>
    /// 启动台打开期间主题 / 壁纸变化：重新求解并立即套用（不重播入场动画）。
    /// 例如关掉面板毛玻璃、切到 OreUI、或启用视频壁纸时，玻璃底会即时退回深 / 浅色遮罩。
    /// </summary>
    private void RefreshLaunchpadBackdropIfOpen()
    {
        if (!LaunchpadOverlay.IsVisible || _launchpadClosing) return;
        ApplyLaunchpadBackdrop(reveal: false);
    }

    /// <summary>启动台关闭 / 被导航立即收起：停掉淡出动画、清掉模糊与底色并隐藏遮罩层。</summary>
    private void HideLaunchpadBackdrop()
    {
        UiAnimations.Reset(LaunchpadBackdrop);
        StartMenuBackdrop.Clear(LaunchpadBackdrop);
        LaunchpadBackdrop.IsVisible = false;
        LaunchpadBackdrop.Opacity = 0;
    }

    private async void OnLaunchpadOverlayPointerPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!ReferenceEquals(e.Source, LaunchpadOverlay)) return;

        e.Handled = true;
        await CloseLaunchpadAsync();
    }

    private void OnLaunchpadSearchChanged(object? sender, TextChangedEventArgs e)
    {
        if (!LaunchpadOverlay.IsVisible) return;
        LayoutLaunchpad();
    }

    /// <summary>
    /// 启动台入口与卡片菜单保持一致：桌面 + 各页面 + 插件页面；
    /// 「工具」页在启动台里表现为一个工具文件夹，里面放着全部可用工具。
    /// </summary>
    private static List<LaunchpadEntry> BuildLaunchpadEntries()
    {
        var entries = new List<LaunchpadEntry>
        {
            new("home", L.T("Shell.StartMenu.Desktop", "桌面"), "IconHome"),
        };

        foreach (var entry in PageRegistry)
        {
            if (entry.Id == "debug" && !DebugPageAvailable) continue;
            entries.Add(new LaunchpadEntry(entry.Id, PageLabel(entry.Id, entry.Label), entry.IconKey));
        }

        entries.Add(BuildToolsFolderEntry(L.T("Shell.Page.Creator", "工具"), "IconCreator"));

        // 插件页面只有一份图标控件实例，卡片菜单与启动台不能共用：这里统一用插件图标。
        foreach (var (pluginPageId, pluginPage) in PluginPages)
        {
            entries.Add(new LaunchpadEntry(pluginPageId, pluginPage.Label, "IconPlugin"));
        }

        return entries;
    }

    private static LaunchpadEntry BuildToolsFolderEntry(string label, string iconKey)
    {
        var children = CreatorToolCatalog.Tools
            .Select(tool => new LaunchpadEntry(
                "tool:" + tool.Id,
                ToolTitle(tool),
                tool.IconKey,
                LaunchpadEntryKind.Tool,
                null,
                tool.Id))
            .ToList();
        return new LaunchpadEntry("creator", label, iconKey, LaunchpadEntryKind.ToolFolder, children);
    }

    /// <summary>工具标题：目录里写的是中文兜底，界面按当前语言读取 Creator.Tool.&lt;id&gt;.Title。</summary>
    private static string ToolTitle(Mofumofu.Launcher.Models.CreatorTool tool) =>
        L.T($"Creator.Tool.{tool.Id}.Title", tool.Title);

    /// <summary>工具简介：与标题同一套本地化 key。</summary>
    private static string ToolDescription(Mofumofu.Launcher.Models.CreatorTool tool) =>
        L.T($"Creator.Tool.{tool.Id}.Desc", tool.Description);

    private static bool MatchesLaunchpad(LaunchpadEntry entry, string query) =>
        query.Length == 0
        || entry.Label.Contains(query, StringComparison.OrdinalIgnoreCase)
        || entry.Id.Contains(query, StringComparison.OrdinalIgnoreCase);

    private int ResolveLaunchpadColumns()
    {
        double width = LaunchpadOverlay.Bounds.Width > 0
            ? LaunchpadOverlay.Bounds.Width
            : RootPanel.Bounds.Width;
        if (width <= 0) return 6;

        // 左右各留 24 边距；窗口再窄也至少 3 列，最多 9 列。
        return Math.Clamp((int)Math.Floor((width - 48) / LaunchpadCellWidth), 3, 9);
    }

    /// <summary>按当前窗口宽度、搜索词与已打开的工具文件夹重排图标网格。</summary>
    private void LayoutLaunchpad(bool animate = false)
    {
        if (LaunchpadHost is null) return;

        string query = LaunchpadSearch?.Text?.Trim() ?? string.Empty;

        LaunchpadEntry? openFolder = _launchpadOpenFolderId is null
            ? null
            : _launchpadEntries.FirstOrDefault(entry =>
                entry.Kind == LaunchpadEntryKind.ToolFolder &&
                string.Equals(entry.Id, _launchpadOpenFolderId, StringComparison.Ordinal));
        if (openFolder is null) _launchpadOpenFolderId = null;

        var visible = new List<LaunchpadEntry>();
        if (openFolder is not null)
        {
            if (LaunchpadFolderHeader is not null) LaunchpadFolderHeader.IsVisible = true;
            if (LaunchpadFolderTitle is not null) LaunchpadFolderTitle.Text = openFolder.Label;
            if (openFolder.Children is not null)
            {
                visible.AddRange(openFolder.Children.Where(child => MatchesLaunchpad(child, query)));
            }
        }
        else
        {
            if (LaunchpadFolderHeader is not null) LaunchpadFolderHeader.IsVisible = false;
            foreach (LaunchpadEntry entry in _launchpadEntries)
            {
                if (entry.Kind != LaunchpadEntryKind.ToolFolder)
                {
                    if (MatchesLaunchpad(entry, query)) visible.Add(entry);
                    continue;
                }

                // 根目录：空搜索显示文件夹；搜索命中文件夹名就显示文件夹，否则把命中的工具摊平列出。
                if (query.Length == 0 || MatchesLaunchpad(entry, query))
                {
                    visible.Add(entry);
                }
                else if (entry.Children is not null)
                {
                    visible.AddRange(entry.Children.Where(child =>
                        child.Kind == LaunchpadEntryKind.Tool && MatchesLaunchpad(child, query)));
                }
            }
        }

        LaunchpadHost.Children.Clear();
        LaunchpadHost.ColumnDefinitions.Clear();
        LaunchpadHost.RowDefinitions.Clear();

        int columns = ResolveLaunchpadColumns();
        _launchpadColumns = columns;
        for (int i = 0; i < columns; i++)
        {
            LaunchpadHost.ColumnDefinitions.Add(new ColumnDefinition(new GridLength(LaunchpadCellWidth)));
        }

        int rows = (visible.Count + columns - 1) / columns;
        for (int i = 0; i < rows; i++)
        {
            LaunchpadHost.RowDefinitions.Add(new RowDefinition(GridLength.Auto));
        }

        for (int index = 0; index < visible.Count; index++)
        {
            Control tile = BuildLaunchpadTile(visible[index]);
            Grid.SetColumn(tile, index % columns);
            Grid.SetRow(tile, index / columns);
            LaunchpadHost.Children.Add(tile);
        }

        if (LaunchpadEmpty is not null) LaunchpadEmpty.IsVisible = visible.Count == 0;
        if (animate) UiAnimations.Stagger(LaunchpadHost.Children, 18, 280, 14);
    }

    private void OpenLaunchpadFolder(string folderId)
    {
        _launchpadOpenFolderId = folderId;
        if (LaunchpadSearch is { Text.Length: > 0 }) LaunchpadSearch.Text = string.Empty;
        LayoutLaunchpad(animate: true);
        LaunchpadSearch?.Focus();
    }

    private void OnLaunchpadFolderBackClick(object? sender, RoutedEventArgs e)
    {
        _launchpadOpenFolderId = null;
        if (LaunchpadSearch is { Text.Length: > 0 }) LaunchpadSearch.Text = string.Empty;
        LayoutLaunchpad(animate: true);
        LaunchpadSearch?.Focus();
    }

    /// <summary>
    /// 一个启动台图标：底托 + 图标，下方跟一行居中的名称。
    /// 工具文件夹用 2×2 的小图标预览内部工具；点击进入文件夹、工具项点击直接打开对应工具页。
    /// </summary>
    private Control BuildLaunchpadTile(LaunchpadEntry entry)
    {
        IBrush boxBrush = ThemeTokens.Brush("NekoFieldSoftBrush");
        IBrush hoverBrush = ThemeTokens.Brush("NekoFieldHoverBrush");
        bool isFolder = entry.Kind == LaunchpadEntryKind.ToolFolder;

        Control glyph;
        if (isFolder)
        {
            var mini = new Grid
            {
                RowDefinitions = new RowDefinitions("*,*"),
                ColumnDefinitions = new ColumnDefinitions("*,*"),
                RowSpacing = 4,
                ColumnSpacing = 4,
                Margin = new Thickness(17),
            };
            var folderTools = entry.Children?
                .Where(child => child.Kind == LaunchpadEntryKind.Tool)
                .Take(4)
                .ToList() ?? [];
            for (int i = 0; i < folderTools.Count; i++)
            {
                var icon = new IconParkIcon
                {
                    Kind = folderTools[i].IconKey,
                    Width = 17,
                    Height = 17,
                    HorizontalAlignment = HorizontalAlignment.Center,
                    VerticalAlignment = VerticalAlignment.Center,
                };
                Grid.SetRow(icon, i / 2);
                Grid.SetColumn(icon, i % 2);
                mini.Children.Add(icon);
            }
            glyph = mini;
        }
        else
        {
            glyph = new IconParkIcon
            {
                Kind = entry.IconKey,
                Width = 34,
                Height = 34,
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
        }

        var box = new Border
        {
            Width = LaunchpadIconBox,
            Height = LaunchpadIconBox,
            CornerRadius = UiShapes.IconContainer,
            Background = boxBrush,
            BorderBrush = ThemeTokens.Brush("NekoBorderBrush"),
            BorderThickness = new Thickness(1),
            Child = glyph,
        };

        var label = new TextBlock
        {
            Text = entry.Label,
            FontSize = 12.5,
            MaxWidth = LaunchpadCellWidth - 20,
            Margin = new Thickness(0, 9, 0, 0),
            TextAlignment = TextAlignment.Center,
            TextTrimming = TextTrimming.CharacterEllipsis,
            MaxLines = 1,
            Foreground = ThemeTokens.Brush("NekoTextBrush"),
        };

        var stack = new StackPanel
        {
            HorizontalAlignment = HorizontalAlignment.Center,
            Children = { box, label },
        };

        var scale = new ScaleTransform(1, 1);
        if (UiAnimations.Enabled)
        {
            scale.Transitions = new Transitions
            {
                new DoubleTransition
                {
                    Property = ScaleTransform.ScaleXProperty,
                    Duration = TimeSpan.FromMilliseconds(140),
                    Easing = new CubicEaseOut(),
                },
                new DoubleTransition
                {
                    Property = ScaleTransform.ScaleYProperty,
                    Duration = TimeSpan.FromMilliseconds(140),
                    Easing = new CubicEaseOut(),
                },
            };
        }

        var tile = new Border
        {
            Width = LaunchpadCellWidth,
            Margin = new Thickness(0, 0, 0, 28),
            Background = Brushes.Transparent,
            Cursor = new Cursor(StandardCursorType.Hand),
            Child = stack,
            RenderTransform = scale,
            RenderTransformOrigin = new RelativePoint(0.5, 0.5, RelativeUnit.Relative),
        };

        tile.PointerEntered += (_, _) =>
        {
            scale.ScaleX = 1.06;
            scale.ScaleY = 1.06;
            box.Background = hoverBrush;
        };
        tile.PointerExited += (_, _) =>
        {
            scale.ScaleX = 1;
            scale.ScaleY = 1;
            box.Background = boxBrush;
        };
        tile.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;

            e.Handled = true;
            if (isFolder)
            {
                OpenLaunchpadFolder(entry.Id);
                return;
            }
            if (entry.Kind == LaunchpadEntryKind.Tool && entry.ToolId is { } toolId)
            {
                Navigate(ToolPages.PageId(toolId));
                return;
            }
            // 导航会把启动台收起（见 Navigate），这里不再叠一层淡出。
            Navigate(entry.Id);
        };

        return tile;
    }

    /// <summary>新建下载任务：弹一条提示，同时刷新开始栏的总进度环。</summary>
    private void OnDownloadTaskAdded(DownloadTaskSnapshot snapshot)
    {
        UpdateDownloadRing();
        Shell.Toast(L.T("Shell.Toast.DownloadStarted", "开始下载：{0}", snapshot.Title));
    }

    private void OnDownloadTaskChanged(DownloadTaskSnapshot snapshot) => UpdateDownloadRing();

    private void OnDownloadTaskRemoved(string id) => UpdateDownloadRing();

    /// <summary>
    /// 刷新开始栏的下载总进度环。
    /// 总进度取「仍在进行中的任务」的平均值：全部下完时进度归零并把圆环收起来。
    /// </summary>
    private void UpdateDownloadRing()
    {
        if (DownloadRing is null) return;

        int count = 0;
        double sum = 0;
        foreach (DownloadTaskSnapshot item in DownloadTaskService.Snapshots)
        {
            if (item.State is not (DownloadTaskState.Downloading or DownloadTaskState.Paused)) continue;
            count++;
            sum += item.Percent;
        }

        double percent = count == 0 ? 0 : sum / count;
        DownloadRing.ActiveCount = count;
        DownloadRing.Percent = percent;
        DownloadRing.IsVisible = count > 0;

        // 进度每次上报都会走到这里：提示文案只在「任务数 / 整数百分比」真的变了才重建，
        // 否则每个下载刻度都白白格式化一次字符串并让 ToolTip 失效重绘。
        int rounded = (int)Math.Round(percent);
        if (count == _lastRingCount && rounded == _lastRingPercent) return;
        _lastRingCount = count;
        _lastRingPercent = rounded;

        if (count > 0)
        {
            string tip = L.T("Shell.Download.RingTip",
                "共 {0} 个下载任务，总进度 {1:0}%", count, percent);
            ToolTip.SetTip(DownloadRing, tip);
        }
        else
        {
            ToolTip.SetTip(DownloadRing, null);
        }
    }

    /// <summary>点开下载总进度环：列出全部当前下载任务；面板自带进度条并实时刷新。</summary>
    private void OnDownloadRingClicked(object? sender, EventArgs e)
    {
        var panel = MofuDialog.Stack(520, 10);
        panel.Children.Add(new DownloadTasksPanel());

        Button close = MofuDialog.Secondary(L.T("Common.Close", "关闭"), () => { });
        close.Click += (_, _) => MofuDialog.Close(close);
        panel.Children.Add(MofuDialog.Footer(close));

        Shell.Dialog(panel, L.T("Shell.Download.DialogTitle", "下载任务"));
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
        if (e.Key == Key.Escape && _christmasCardOpen)
        {
            CloseChristmasCard();
            e.Handled = true;
            return;
        }

        if (e.Key == Key.Escape)
        {
            if (LaunchpadOverlay.IsVisible)
            {
                _ = CloseLaunchpadAsync();
            }
            else if (StartMenuOverlay.IsVisible)
            {
                _ = CloseStartMenuAsync();
            }
        }
    }

    protected override void OnClosed(EventArgs e)
    {
        _navigationClosed = true;
        // 窗口关闭时若还有弹窗开着，同步收起并补发 dismissed，保证 WebView2 全局挂起计数归零。
        DialogHost.CloseImmediately();
        if (_launchpadWebSuspended)
        {
            WebRegionHost.ResumeAll();
            _launchpadWebSuspended = false;
        }
        _idleReclaimTimer?.Stop();
        if (ReferenceEquals(_mainInstance, this)) _mainInstance = null;
        Shell.PageRequested -= Navigate;
        Shell.AgentTaskRequested -= OpenAgentTask;
        Shell.ToastRequested -= ShowToast;
        Shell.DialogRequested -= ShowDialog;
        Shell.ToolRequested -= OpenToolPage;
        Shell.ExitRequested -= ExitApplication;
        Shell.ChristmasCardRequested -= OpenChristmasCard;
        ResetClosePrompt();
        PageComposer.Changed -= OnPluginContentChanged;
        GameState.Changed -= SyncLaunchState;
        GameState.GameWindowReadyChanged -= OnGameWindowReadyChanged;
        AccountsChanged.Changed -= OnAccountsChanged;
        LaunchController.Shared.StateChanged -= OnLaunchStateChanged;
        LaunchController.Shared.ProgressChanged -= OnLaunchProgressChanged;
        DownloadTaskService.Added -= OnDownloadTaskAdded;
        DownloadTaskService.Changed -= OnDownloadTaskChanged;
        DownloadTaskService.Removed -= OnDownloadTaskRemoved;
        DownloadTaskService.FinishedCleared -= UpdateDownloadRing;
        DownloadTaskService.Flush();
        LaunchBarRefresh.Requested -= OnLaunchBarRefreshRequested;
        PerformancePolicy.Changed -= OnPerformancePolicyChanged;
        // 窗口关闭后不会再收到游戏结束通知：这里复位挂起标志，避免同进程后续窗口一直没毛玻璃。
        if (_gameWindowReady)
        {
            _gameWindowReady = false;
            GlassEffects.SetSessionSuspended(false);
        }
        ThemeManager.ThemeChanged -= OnThemeChanged;
        L.LanguageChanged -= OnLanguageChanged;
        CreatorToolCatalog.Changed -= OnCreatorToolCatalogChanged;
        WallpaperService.Instance.Changed -= OnWallpaperChanged;
        InstanceCatalog.Changed -= OnInstanceCatalogChanged;
        _currentHost = null;
        foreach (string id in _pageCache.Keys.ToArray()) ReleasePage(id);
        PageHost.Children.Clear();
        base.OnClosed(e);
    }
}
