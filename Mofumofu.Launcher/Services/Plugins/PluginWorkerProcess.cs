using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>插件工作进程的抽象：不同平台的隔离方式不同，但都提供独立进程、管道与终止能力。</summary>
internal interface IPluginWorkerProcess : IDisposable
{
    Process Process { get; }

    /// <summary>宿主持有的管道一端（另一端由插件工作进程连接）。</summary>
    Stream PipeStream { get; }

    /// <summary>当前平台使用的隔离方式说明（写进日志）。</summary>
    string Isolation { get; }

    /// <summary>部分平台（托管命名管道）必须先等服务端连接建立才能读；Windows 命名管道无需等待。</summary>
    Task EnsureConnectedAsync(CancellationToken cancellationToken);

    void Terminate();
}

/// <summary>按当前平台选择插件工作进程的隔离方式。</summary>
internal static class PluginProcessSandbox
{
    public static IPluginWorkerProcess Start(
        string pluginId, string pluginDirectory, string sandboxDirectory, string workerDirectory, string pipeName)
    {
        if (OperatingSystem.IsWindows())
        {
            // Windows：受限令牌（每插件独立限制 SID + 目录 ACL）+ Job 对象（进程树与内存上限）。
            return SandboxedPluginProcess.Start(pluginId, pluginDirectory, sandboxDirectory, workerDirectory, pipeName);
        }

        // Linux / macOS：独立工作进程；Linux 上如果系统有 bubblewrap 则再套一层挂载 / 网络命名空间隔离。
        return new PortablePluginWorkerProcess(pluginId, pluginDirectory, sandboxDirectory, workerDirectory, pipeName);
    }

    /// <summary>当前平台是否具备操作系统级文件隔离（Windows 受限令牌或 Linux bubblewrap）。</summary>
    public static bool HasOsFileSandbox =>
        OperatingSystem.IsWindows()
        || (OperatingSystem.IsLinux() && PortablePluginWorkerProcess.IsBubblewrapAvailable);

    public static bool WorkerExists(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return false;
        return File.Exists(Path.Combine(directory, "Mofumofu.PluginHost.exe"))
               || File.Exists(Path.Combine(directory, "Mofumofu.PluginHost"))
               || File.Exists(Path.Combine(directory, "Mofumofu.PluginHost.dll"));
    }
}

/// <summary>
/// 非 Windows 平台的插件工作进程：独立进程 + 命名管道（.NET 在 Unix 上映射为 Unix 域套接字）。
/// Linux 上有 bubblewrap 时用 bwrap 把用户主目录与网络藏起来，只放行工作进程目录、插件目录（只读）与沙箱目录（可写）。
/// </summary>
internal sealed class PortablePluginWorkerProcess : IPluginWorkerProcess
{
    /// <summary>Linux 上是否可用 bubblewrap（其它平台恒为 false）。</summary>
    public static bool IsBubblewrapAvailable { get; } =
        OperatingSystem.IsLinux() && FindExecutable("bwrap") is not null;

    private readonly Task _connected;
    private readonly System.Diagnostics.Process _process;
    private readonly NamedPipeServerStream _pipe;
    private int _disposed;

    public PortablePluginWorkerProcess(
        string pluginId, string pluginDirectory, string sandboxDirectory, string workerDirectory, string pipeName)
    {
        Directory.CreateDirectory(sandboxDirectory);
        string tempDirectory = Path.Combine(sandboxDirectory, "temp");
        Directory.CreateDirectory(tempDirectory);

        _pipe = new NamedPipeServerStream(pipeName, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
            PipeOptions.Asynchronous);
        _connected = _pipe.WaitForConnectionAsync();

        string? bubblewrap = OperatingSystem.IsLinux() ? FindExecutable("bwrap") : null;
        bool useBubblewrap = bubblewrap is not null;
        Isolation = useBubblewrap ? "bubblewrap" : "process";

        ProcessStartInfo startInfo;
        string? hostExecutable = FindWorkerExecutable(workerDirectory);
        if (hostExecutable is null)
        {
            _pipe.Dispose();
            throw new FileNotFoundException("找不到插件工作进程（Mofumofu.PluginHost），请确认发布产物里包含 PluginHost 目录。");
        }

        string workerCommand = hostExecutable;
        var workerArguments = new List<string>();
        if (RuntimeInformation.IsOSPlatform(OSPlatform.Windows) == false
            && string.Equals(Path.GetFileName(hostExecutable), "Mofumofu.PluginHost", StringComparison.Ordinal) == false)
        {
            // 没有原生 apphost 时退回 dotnet 运行 dll。
            workerCommand = "dotnet";
            workerArguments.Add(Path.Combine(workerDirectory, "Mofumofu.PluginHost.dll"));
        }

        workerArguments.Add("--pipe");
        workerArguments.Add(pipeName);
        workerArguments.Add("--log");
        workerArguments.Add(Path.Combine(sandboxDirectory, "worker.log"));

        if (useBubblewrap)
        {
            startInfo = new ProcessStartInfo(bubblewrap!)
            {
                UseShellExecute = false,
                WorkingDirectory = workerDirectory,
            };
            string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
            startInfo.ArgumentList.Add("--die-with-parent");
            startInfo.ArgumentList.Add("--unshare-net");
            startInfo.ArgumentList.Add("--unshare-pid");
            startInfo.ArgumentList.Add("--new-session");
            startInfo.ArgumentList.Add("--ro-bind");
            startInfo.ArgumentList.Add("/");
            startInfo.ArgumentList.Add("/");
            if (!string.IsNullOrEmpty(home) && Directory.Exists(home))
            {
                // 用空 tmpfs 盖住用户主目录：启动器配置、账号令牌等都在这里，工作进程看不见。
                startInfo.ArgumentList.Add("--tmpfs");
                startInfo.ArgumentList.Add(home);
            }
            startInfo.ArgumentList.Add("--tmpfs");
            startInfo.ArgumentList.Add("/tmp");
            AddRoBind(startInfo, workerDirectory);
            AddRoBind(startInfo, pluginDirectory);
            AddBind(startInfo, sandboxDirectory);
            startInfo.ArgumentList.Add("--");
            startInfo.ArgumentList.Add(workerCommand);
            foreach (string argument in workerArguments) startInfo.ArgumentList.Add(argument);
        }
        else
        {
            startInfo = new ProcessStartInfo(workerCommand)
            {
                UseShellExecute = false,
                WorkingDirectory = workerDirectory,
            };
            foreach (string argument in workerArguments) startInfo.ArgumentList.Add(argument);
        }

        // 把“家目录”相关环境变量指向沙箱目录，避免运行时 / 依赖库尝试写宿主目录。
        startInfo.Environment["HOME"] = sandboxDirectory;
        startInfo.Environment["TMPDIR"] = tempDirectory;
        startInfo.Environment["TEMP"] = tempDirectory;
        startInfo.Environment["TMP"] = tempDirectory;
        startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(sandboxDirectory, "config");
        startInfo.Environment["XDG_DATA_HOME"] = Path.Combine(sandboxDirectory, "data");
        startInfo.Environment["XDG_CACHE_HOME"] = Path.Combine(sandboxDirectory, "cache");

        try
        {
            _process = System.Diagnostics.Process.Start(startInfo)
                       ?? throw new InvalidOperationException("无法启动插件工作进程。");
        }
        catch
        {
            _pipe.Dispose();
            throw;
        }
    }

    public System.Diagnostics.Process Process => _process;

    public Stream PipeStream => _pipe;

    public string Isolation { get; }

    public Task EnsureConnectedAsync(CancellationToken cancellationToken) => _connected.WaitAsync(cancellationToken);

    public void Terminate()
    {
        try
        {
            if (_process.HasExited == false) _process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        Terminate();
        try { _pipe.Dispose(); } catch { }
        try { _process.Dispose(); } catch { }
    }

    private static void AddRoBind(ProcessStartInfo info, string path)
    {
        info.ArgumentList.Add("--ro-bind");
        info.ArgumentList.Add(path);
        info.ArgumentList.Add(path);
    }

    private static void AddBind(ProcessStartInfo info, string path)
    {
        info.ArgumentList.Add("--bind");
        info.ArgumentList.Add(path);
        info.ArgumentList.Add(path);
    }

    private static string? FindWorkerExecutable(string workerDirectory)
    {
        string apphost = Path.Combine(workerDirectory, "Mofumofu.PluginHost");
        if (File.Exists(apphost)) return apphost;
        string windowsExe = Path.Combine(workerDirectory, "Mofumofu.PluginHost.exe");
        if (File.Exists(windowsExe)) return windowsExe;
        string dll = Path.Combine(workerDirectory, "Mofumofu.PluginHost.dll");
        if (File.Exists(dll) && FindExecutable("dotnet") is not null) return dll;
        return null;
    }

    private static string? FindExecutable(string name)
    {
        try
        {
            string? path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path)) return null;
            foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
            {
                string candidate = Path.Combine(directory.Trim(), name);
                if (File.Exists(candidate)) return candidate;
            }
        }
        catch
        {
        }
        return null;
    }
}
