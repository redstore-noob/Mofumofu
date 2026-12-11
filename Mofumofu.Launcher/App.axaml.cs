using NekoUI.Controls;
using System;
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
        LocalSettings.Load();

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

        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            if (Views.SplashWindow.TryHandleDebugArguments(desktop))
            {
                // --splash-shot：渲染完启动页自己退出，不建主窗口。
            }
            else if (LocalSettings.Current.OobeCompleted)
            {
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
        if (!Views.SplashWindow.ShouldShow())
        {
            CreateMainWindow(desktop);
            return;
        }

        var splash = new Views.SplashWindow();
        desktop.MainWindow = splash;
        splash.Show();
        splash.Play(UiAnimations.Enabled, () =>
        {
            CreateMainWindow(desktop);
            splash.Close();
        });
    }

    private static void CreateMainWindow(IClassicDesktopStyleApplicationLifetime desktop)
    {
        var window = new MainWindow();
        desktop.MainWindow = window;
        WallpaperService.AttachToMainWindow(window);
        window.Show();
        ScheduleAutoUpdateCheck();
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
