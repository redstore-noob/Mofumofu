using NekoUI.Controls;
using System;
using System.Collections.Generic;
using System.Linq;
using System.Reflection;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Mofumofu.Launcher.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using MofuCore.Config;
using MofuCore.Download.Minecraft;
using Mofumofu.Launcher.Localization;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Wallpaper;

namespace Mofumofu.Launcher;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public override void OnFrameworkInitializationCompleted()
    {
        // Program.Main 已经读过一次磁盘；这里再解析同一份 YAML 只是白费时间。
        LocalSettings.LoadOnce();
        PerfTrace.Mark("settings-ready");

        // 整合包默认实例：Program.Main 里选过一次，没有已选实例时要把 solo.json 的 VersionId 补回来，
        // 否则自动启动会挑到别的版本目录。
        if (SoloInstallation.IsSoloPack &&
            string.IsNullOrWhiteSpace(LocalSettings.Current.SelectedInstanceId) &&
            SoloInstallation.VersionId is { Length: > 0 } soloVersion)
            LocalSettings.Current.SelectedInstanceId = soloVersion;

        // 启动器自己作为 MCP 服务器：按上次保存的设置把本机端点拉起来。
        try
        {
            Services.Agent.Mcp.LauncherMcpServer.Apply(Services.Agent.AgentSettingsStore.Load());
        }
        catch
        {
        }


        // 全局外观开关必须在创建任何 NekoWindow 前落地；Oobe / 主窗口 / 登录窗都继承这组默认值。
        UiAnimations.Enabled = LocalSettings.Current.UiAnimations;
        NekoWindow.GlobalAnimationsEnabled = LocalSettings.Current.WindowAnimations;
        NekoWindow.GlobalCustomChrome = LocalSettings.Current.CustomWindowChrome;

        try
        {
            YamlRead.EnsureGameDirectory();
        }
        catch
        {
        }

        // 下载源与并行数：启动时应用本地设置，避免重启后首次下载用默认源
        try
        {
            var downloadSettings = LocalSettings.Current;
            DownloadSourceSettings.Apply(downloadSettings);
            DownloadSettings.ParallelDownloads = Math.Clamp(downloadSettings.ParallelDownloads, 1, 128);
        }
        catch
        {
        }

        Localization.Localization.Initialize();

        ThemeManager.Apply(LocalSettings.Current.Theme, LocalSettings.Current.AccentColor);
        IconParkIcon.PaletteMode = LocalSettings.Current.IconPalette;
        PerfTrace.Mark("localization-theme");

        // 性能档位必须在建任何窗口前套用：页面缓存预算、图片缓存预算都按它算。
        PerformancePolicy.Load();

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Views.SplashWindow.TryHandleDebugArguments(desktop))
            {
                // --splash-shot：渲染完启动页自己退出，不建主窗口。
            }
            else if (LocalSettings.Current.OobeCompleted || SoloAutoStartRequested)
            {
                // 静默整合包＝即开即玩：首次向导等同于用户点「跳过」，
                // 游戏目录与随包 Java 已经由 solo.json 绑定好了。
                if (!LocalSettings.Current.OobeCompleted)
                {
                    LocalSettings.Current.OobeCompleted = true;
                    LocalSettings.Save();
                }
                StartMainWindow(desktop);
            }
            else
            {
                var oobe = new Views.OobeWindow();
                desktop.MainWindow = oobe;
                oobe.Completed += () => CreateMainWindow(desktop);
                oobe.Show();
            }
        }

        // 单实例开启时监听唤醒管道：第二实例启动后由第一实例自己把窗口拉回前台。
        Program.StartActivationServer(() => Dispatcher.UIThread.Post(() =>
        {
            if (MainWindow.TryActivateFromSecondInstance()) return;

            // 主窗口还没建出来（首次向导）时退而求其次：直接激活当前窗口。
            if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime lifetime &&
                lifetime.MainWindow is { } window)
            {
                window.Show();
                if (window.WindowState == WindowState.Minimized) window.WindowState = WindowState.Normal;
                window.Activate();
            }
        }));

        base.OnFrameworkInitializationCompleted();
    }


    private static bool _autoUpdateCheckScheduled;

    /// <summary>
    /// 启动页先上屏，播完才建主窗口：<see cref="MainWindow"/> 的构造会同步解析 XAML，
    /// 放在动画期间会把启动页卡住。动效关掉时启动页直接摆终态，不等时间线。
    /// </summary>
    private static void StartMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        // 启动页只负责播放动画：实例扫描和它并行跑，动画结束时快照通常已经好了，
        // 主窗口构造就不用再同步读游戏目录。
        _ = Services.InstanceCatalog.ScanAsync();
        var accountPreload = Services.StartBarAccountSnapshot.ReadAsync();

        if (!Views.SplashWindow.ShouldShow())
        {
            CreateMainWindow(desktop, accountPreload);
            return;
        }

        PerfTrace.Mark("splash-created");
        var splash = new Views.SplashWindow();
        desktop.MainWindow = splash;
        splash.Show();
        PerfTrace.Mark("splash-shown");
        splash.Play(UiAnimations.Enabled, () =>
        {
            CreateMainWindow(desktop, accountPreload);
            splash.Close();
        });
    }

    private static void CreateMainWindow(IClassicDesktopStyleApplicationLifetime desktop,
        Task<IReadOnlyList<string>>? accountPreload = null)
    {
        PerfTrace.Mark("splash-finished");
        var window = new MainWindow(accountPreload);
        desktop.MainWindow = window;
        WallpaperService.AttachToMainWindow(window);
        window.Show();
        PerfTrace.Mark("main-window-shown");
        ScheduleAutoUpdateCheck();
        if (SoloAutoStartRequested) ScheduleSoloAutoStart();
    }

    /// <summary>
    /// 整合包静默安装后的「即开即玩」：安装器装完带 --solo-autostart 拉起启动器。
    /// 三个条件缺一不可——是整合包安装、包声明了 silent、命令行确实带了这个参数，
    /// 玩家自己双击启动器不会自动进游戏。
    /// </summary>
    private static bool SoloAutoStartRequested =>
        SoloInstallation.IsSoloPack && SoloInstallation.Silent &&
        Program.LaunchArguments.Any(argument =>
            string.Equals(argument, "--solo-autostart", StringComparison.OrdinalIgnoreCase));

    private static bool _soloAutoStarted;

    /// <summary>主窗口就绪后自动启动一次选中的实例；失败原因由启动协调层弹窗说明。</summary>
    private static void ScheduleSoloAutoStart()
    {
        if (_soloAutoStarted) return;
        _soloAutoStarted = true;
        Dispatcher.UIThread.Post(async () =>
        {
            // 等主窗口先把界面画出来，再走和启动按钮完全相同的入口
            await Task.Delay(TimeSpan.FromSeconds(2));
            if (LaunchController.Shared.State == LaunchUiState.Idle)
                LaunchController.Shared.StartInteractive();
        }, DispatcherPriority.Background);
    }

    private static void ScheduleAutoUpdateCheck()
    {
        if (_autoUpdateCheckScheduled) return;
        _autoUpdateCheckScheduled = true;
        Dispatcher.UIThread.Post(async () =>
        {
            await Task.Delay(TimeSpan.FromSeconds(5));
            await RunAutoUpdateCheckAsync();
        }, DispatcherPriority.Background);
    }

    private static async Task RunAutoUpdateCheckAsync()
    {
        var settings = LocalSettings.Current;
        if (!settings.AutoCheckUpdates) return;

        var informational = typeof(App).Assembly
            .GetCustomAttribute<AssemblyInformationalVersionAttribute>()?.InformationalVersion;
        if (string.IsNullOrWhiteSpace(informational) ||
            informational.Contains("Snapshot", StringComparison.OrdinalIgnoreCase))
            return;

        if (DateTimeOffset.TryParse(settings.LastUpdateCheckAt, out var lastCheck) &&
            DateTimeOffset.UtcNow - lastCheck < TimeSpan.FromHours(24))
            return;

        try
        {
            var release = await GitHubUpdater
                .GetLatestAsync(UpdateChannels.Parse(settings.UpdateChannel))
                .ConfigureAwait(true);
            settings.LastUpdateCheckAt = DateTimeOffset.UtcNow.ToString("O");
            LocalSettings.Save();
            if (release is not null && GitHubUpdater.IsNewer(release.Version))
            {
                Shell.Toast(Mofumofu.Launcher.Localization.Localization.T(
                    "Settings.About.AutoCheck.Found",
                    "发现新版本 {0}，可到「设置 → 关于」下载。",
                    release.Tag.TrimStart('v', 'V')));
            }
        }
        catch
        {
            // 自动检查保持静默，失败不打扰用户
        }
    }

}
