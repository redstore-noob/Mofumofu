using Avalonia;
using MofuCore.Log;
using System;
using System.Diagnostics;
using System.Linq;
using System.Runtime.InteropServices;
using System.Threading;

namespace Mofumofu.Launcher;

class Program
{
    private const string SingleInstanceMutexName = "Mofumofu.Launcher.SingleInstance";

    public static string[] LaunchArguments { get; private set; } = [];

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        LaunchArguments = args;

        // 原生依赖必须在任何 Avalonia / Skia 调用之前注册好搜索路径，否则加载失败会直接崩在启动阶段。
        RegisterNativeLibraryDirectory();
        EnableHighResolutionTimer();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("Task", e.Exception);
            e.SetObserved();
        };

        // 单实例开关来自本地设置（设置页可改，重启后生效）
        string? soloVersion = Services.SoloInstallation.Initialize();
        LocalSettings.Load();
        if (soloVersion is not null && string.IsNullOrWhiteSpace(LocalSettings.Current.SelectedInstanceId))
            LocalSettings.Current.SelectedInstanceId = soloVersion;

        Mutex? mutex = null;
        if (LocalSettings.Current.SingleInstance)
        {
            string mutexName = SingleInstanceMutexName;
            if (System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "solo.json")))
                mutexName += "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToUpperInvariant())));
            mutex = new Mutex(true, mutexName, out var isFirstInstance);

            if (!isFirstInstance)
            {
                // 「重启启动器」时新实例会比旧实例先起来，等旧实例释放单实例锁（最多 10 秒）。
                if (args.Any(a => string.Equals(a, "--restart", StringComparison.OrdinalIgnoreCase)))
                {
                    mutex.Dispose();
                    isFirstInstance = false;
                    for (int attempt = 0; attempt < 100 && !isFirstInstance; attempt++)
                    {
                        Thread.Sleep(100);
                        mutex = new Mutex(true, mutexName, out isFirstInstance);
                        if (!isFirstInstance) mutex.Dispose();
                    }
                }
            }

            if (!isFirstInstance)
            {
                ActivateExistingWindow();
                mutex?.Dispose();
                return;
            }
        }

        try
        {
            // 在进入 Avalonia 消息循环前申请系统调度资源；失败只写日志，不阻塞启动。
            Services.PerformanceTuning.Apply();

            // 历史日志只保留最近一个月；当前运行中的日志文件由 CleanupOldLogs 自动跳过。
            int removedLogs = LogWrite.CleanupOldLogs();
            if (removedLogs > 0)
            {
                LogWrite.Write("INFO",
                    $"已自动清理 {removedLogs} 个超过 {LogWrite.DefaultRetentionDays} 天的日志文件");
            }

            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    /// <summary>
    /// 原生依赖（av_libglesv2 / libSkiaSharp / libHarfBuzzSharp / WebView2Loader）随 exe 一起
    /// 放在同目录的 Mofumofu 子目录下，不再依赖单文件自解压到 %TEMP%。
    /// 临时目录可能被清理、被安全软件拦截或权限受限，症状是双击完全没反应且没有任何提示。
    /// </summary>
    private static void RegisterNativeLibraryDirectory()
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            string nativeDir = System.IO.Path.Combine(AppContext.BaseDirectory, "Mofumofu");
            if (!System.IO.Directory.Exists(nativeDir)) return;

            // 系统加载器解析 DllImport 时会按 PATH 顺序查找，把原生库目录插到最前面。
            string path = Environment.GetEnvironmentVariable("PATH") ?? string.Empty;
            string[] entries = path.Split(System.IO.Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries);
            if (entries.Any(e => string.Equals(e.TrimEnd('\\'), nativeDir.TrimEnd('\\'), StringComparison.OrdinalIgnoreCase)))
                return;

            Environment.SetEnvironmentVariable("PATH", nativeDir + System.IO.Path.PathSeparator + path);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[native] register directory failed: {ex.Message}");
        }
    }

    private static void LogCrash(string source, Exception? exception)    {
        try
        {
            var path = System.IO.Path.Combine(System.IO.Path.GetTempPath(), "mofu-crash.log");
            System.IO.File.AppendAllText(path,
                $"{DateTime.Now:O} [{source}] {exception}{Environment.NewLine}");
        }
        catch
        {
        }
    }

    // Avalonia configuration, don't remove; also used by visual designer.
    public static AppBuilder BuildAvaloniaApp()
        => AppBuilder.Configure<App>()
            .UsePlatformDetect()
            // 优先使用 Windows 默认的 ANGLE/D3D 后端。WGL 的共享纹理路径在部分驱动上
            // 会在 OpenGlControlBase.BeginDraw 中建立不完整的 FBO，早于控件的渲染回调。
            .With(new Win32PlatformOptions
            {
                RenderingMode = [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software]
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// 第二实例：把已经在跑的窗口拉回前台后退出，避免同时开两个启动器。
    /// </summary>
    private static void ActivateExistingWindow()
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            var handle = FindWindow(null, "Mofumofu.Launcher");
            if (handle == nint.Zero)
            {
                handle = FindWindow(null, "Mofumofu Launcher");
            }
            if (handle == nint.Zero) return;

            ShowWindow(handle, SwRestore);
            SetForegroundWindow(handle);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[single-instance] activate failed: {ex.Message}");
        }
    }

    private const int SwRestore = 9;

    /// <summary>
    /// Windows 默认定时器精度约 15.6ms：按 16ms 走的动画定时器（DispatcherTimer / 渲染时钟）
    /// 实际要等到 31ms 才触发，动画掉到约 32 帧且忽快忽慢。进程存活期间把精度提到 1ms。
    /// </summary>
    private static void EnableHighResolutionTimer()
    {
        if (!OperatingSystem.IsWindows()) return;

        try
        {
            timeBeginPeriod(1);
            AppDomain.CurrentDomain.ProcessExit += (_, _) => timeEndPeriod(1);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[timer] timeBeginPeriod failed: {ex.Message}");
        }
    }

    [DllImport("winmm.dll")]
    private static extern uint timeBeginPeriod(uint milliseconds);

    [DllImport("winmm.dll")]
    private static extern uint timeEndPeriod(uint milliseconds);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern nint FindWindow(string? className, string? windowName);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
}
