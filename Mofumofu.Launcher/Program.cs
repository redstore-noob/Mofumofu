using Avalonia;
using MofuCore.Log;
using Mofumofu.Launcher.Services;
using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Text;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher;

class Program
{
    private const string SingleInstanceMutexName = "Mofumofu.Launcher.SingleInstance";

    /// <summary>第二实例唤醒第一实例用的命名管道名；单实例关闭时为 null。</summary>
    private static string? _activationPipeName;

    public static string[] LaunchArguments { get; private set; } = [];

    // Initialization code. Don't use any Avalonia, third-party APIs or any
    // SynchronizationContext-reliant code before AppMain is called: things aren't initialized
    // yet and stuff might break.
    [STAThread]
    public static void Main(string[] args)
    {
        PerfTrace.Mark("main-enter");

        // 外部工具把启动器当 MCP 服务器拉起来：不起界面、不抢单实例锁，只做 stdio 转发。
        if (args.Any(a => string.Equals(a, "--mcp", StringComparison.OrdinalIgnoreCase)))
        {
            Environment.ExitCode = Services.Agent.Mcp.McpBridge.Run();
            return;
        }

        // 性能探针：跳过单实例锁（否则会去激活已有窗口）、不写设置，测完写报告退出。
        bool probe = PerfTrace.ParseProbeArguments(args);
        // 帧率探针：同样是探针模式（不抢单实例、不写设置），跑完写帧报告退出。
        bool frameProbe = FrameProbe.ParseArguments(args);
        if (probe || frameProbe) LocalSettings.SuppressPersistence = true;

        LaunchArguments = args;
        EnableHighResolutionTimer();
        AppDomain.CurrentDomain.UnhandledException += (_, e) => LogCrash("AppDomain", e.ExceptionObject as Exception);
        System.Threading.Tasks.TaskScheduler.UnobservedTaskException += (_, e) =>
        {
            LogCrash("Task", e.Exception);
            e.SetObserved();
        };

        // 单实例开关来自本地设置（设置页可改，重启后生效）
        string? soloVersion = Services.SoloInstallation.Initialize();
        PerfTrace.Mark("solo-installation");
        LocalSettings.LoadOnce();
        PerfTrace.Mark("settings-loaded");
        if (soloVersion is not null && string.IsNullOrWhiteSpace(LocalSettings.Current.SelectedInstanceId))
            LocalSettings.Current.SelectedInstanceId = soloVersion;

        Mutex? mutex = null;
        if (!probe && !frameProbe && LocalSettings.Current.SingleInstance)
        {
            string mutexName = SingleInstanceMutexName;
            if (System.IO.File.Exists(System.IO.Path.Combine(AppContext.BaseDirectory, "solo.json")))
                mutexName += "." + Convert.ToHexString(System.Security.Cryptography.SHA256.HashData(
                    System.Text.Encoding.UTF8.GetBytes(AppContext.BaseDirectory.ToUpperInvariant())));
            // 第二实例也要知道管道名才能通知第一实例；监听端只在真正成为第一实例后由 App 启动。
            _activationPipeName = mutexName + ".activate";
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

            // 走到这里说明本进程是唯一实例，后续由 App 起唤醒管道，让新的第二实例能把自己叫回前台。
        }

        try
        {
            // 历史日志清理纯属维护工作：放到后台线程，别占启动路径上的同步 IO。
            if (!probe)
            {
                _ = Task.Run(() =>
                {
                    int removedLogs = LogWrite.CleanupOldLogs();
                    if (removedLogs > 0)
                    {
                        LogWrite.Write("INFO",
                            $"已自动清理 {removedLogs} 个超过 {LogWrite.DefaultRetentionDays} 天的日志文件");
                    }
                });
            }

            PerfTrace.Mark("avalonia-start");
            BuildAvaloniaApp().StartWithClassicDesktopLifetime(args);
        }
        finally
        {
            mutex?.Dispose();
        }
    }

    private static void LogCrash(string source, Exception? exception)
    {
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
                RenderingMode = ResolveRenderingModes(LocalSettings.Current.SoftwareRendering)
            })
#if DEBUG
            .WithDeveloperTools()
#endif
            .WithInterFont()
            .LogToTrace();

    /// <summary>
    /// 渲染后端按「省内存渲染」开关选择：默认 ANGLE → WGL → Software（保持现状）；
    /// 打开后只用 CPU 的 Software 后端，省掉 ANGLE/D3D 的纹理与暂存内存，但可能不如 GPU 顺滑。
    /// 该选择只在启动时做一次，所以设置页的开关需要重启才生效。
    /// </summary>
    internal static Win32RenderingMode[] ResolveRenderingModes(bool softwareRendering)
        => softwareRendering
            ? [Win32RenderingMode.Software]
            : [Win32RenderingMode.AngleEgl, Win32RenderingMode.Wgl, Win32RenderingMode.Software];

    /// <summary>
    /// 第二实例：把已经在跑的窗口拉回前台后退出，避免同时开两个启动器。
    /// </summary>
    private static void ActivateExistingWindow()
    {
        // 首选：走命名管道让第一实例自己把窗口拉回前台——收在托盘里也能正确还原。
        // 命名管道在 Windows / Linux / macOS 上都可用；只有下面找窗口的兜底依赖 Win32。
        if (TrySignalRunningInstance()) return;
        if (!OperatingSystem.IsWindows()) return;

        // 兜底：管道还没起来或连不上时按进程找窗口，不再依赖本地化后的窗口标题。
        try
        {
            nint target = FindLauncherWindow();
            if (target == nint.Zero) return;

            ShowWindow(target, SwRestore);
            SetForegroundWindow(target);
        }
        catch (Exception ex)
        {
            Debug.WriteLine($"[single-instance] activate failed: {ex.Message}");
        }
    }

    private static bool TrySignalRunningInstance()
    {
        if (_activationPipeName is not { Length: > 0 } pipeName) return false;
        return TrySignalActivationPipe(pipeName);
    }

    /// <summary>
    /// 向 <paramref name="pipeName"/> 写入一行激活指令。第一实例可能还在启动，管道没起来时重试几次再放弃。
    /// </summary>
    internal static bool TrySignalActivationPipe(string pipeName, int attempts = 5, int connectTimeoutMs = 300, int retryDelayMs = 150)
    {
        for (int attempt = 0; attempt < attempts; attempt++)
        {
            try
            {
                using var client = new NamedPipeClientStream(".", pipeName, PipeDirection.Out);
                client.Connect(connectTimeoutMs);
                byte[] payload = Encoding.UTF8.GetBytes("activate\n");
                client.Write(payload, 0, payload.Length);
                client.Flush();
                return true;
            }
            catch (TimeoutException)
            {
            }
            catch (Exception ex)
            {
                Debug.WriteLine($"[single-instance] pipe signal failed: {ex.Message}");
                return false;
            }

            if (attempt < attempts - 1) Thread.Sleep(retryDelayMs);
        }

        return false;
    }

    private static nint FindLauncherWindow()
    {
        int self = Environment.ProcessId;
        nint found = nint.Zero;

        EnumWindows((hwnd, _) =>
        {
            if (hwnd == nint.Zero) return true;
            if (found != nint.Zero) return false;
            if (GetWindowThreadProcessId(hwnd, out uint pid) == 0) return true;
            if (pid == (uint)self || !IsLauncherProcess(pid)) return true;
            // 只要顶层窗口；隐藏到托盘的窗口也要能找出来，所以不检查 IsWindowVisible。
            if (GetWindow(hwnd, GwOwner) != nint.Zero) return true;

            found = hwnd;
            return false;
        }, nint.Zero);

        return found;
    }

    private static bool IsLauncherProcess(uint pid)
    {
        try
        {
            using var process = Process.GetProcessById((int)pid);
            return process.ProcessName.StartsWith("Mofumofu", StringComparison.OrdinalIgnoreCase);
        }
        catch
        {
            return false;
        }
    }

    /// <summary>第一实例监听唤醒管道：收到信号就在 UI 线程把窗口拉回前台。</summary>
    public static void StartActivationServer(Action onActivate)
    {
        if (_activationPipeName is not { Length: > 0 } pipeName) return;

        _ = Task.Run(async () =>
        {
            while (true)
            {
                try
                {
                    using var server = new NamedPipeServerStream(
                        pipeName, PipeDirection.In, 4, PipeTransmissionMode.Byte, PipeOptions.Asynchronous);
                    await server.WaitForConnectionAsync().ConfigureAwait(false);

                    byte[] buffer = new byte[64];
                    await server.ReadAsync(buffer).ConfigureAwait(false);
                    onActivate();
                }
                catch (Exception ex)
                {
                    LogWrite.Write("WARN", "[single-instance] 唤醒管道监听异常：" + ex.Message);
                    await Task.Delay(500).ConfigureAwait(false);
                }
            }
        });
    }

    private const int SwRestore = 9;
    private const uint GwOwner = 4;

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

    private delegate bool EnumWindowsProc(nint hWnd, nint lParam);

    [DllImport("user32.dll")]
    private static extern bool EnumWindows(EnumWindowsProc lpEnumFunc, nint lParam);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("user32.dll")]
    private static extern nint GetWindow(nint hWnd, uint uCmd);

    [DllImport("user32.dll")]
    private static extern bool ShowWindow(nint hWnd, int cmdShow);

    [DllImport("user32.dll")]
    private static extern bool SetForegroundWindow(nint hWnd);
}
