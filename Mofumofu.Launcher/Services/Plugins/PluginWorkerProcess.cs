using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.IO.Pipes;
using System.Linq;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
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
    /// <summary>测试用：强制走 Portable 启动路径（在 Windows 上验证非 Windows 的启动 / 环境清理逻辑）。</summary>
    internal static bool ForcePortableWorkerForTests { get; set; }

    /// <summary>测试用：允许没有 OS 文件沙箱的纯进程隔离（仅 Windows 上强制测试 Portable 路径时使用）。</summary>
    internal static bool AllowProcessOnlyIsolationForTests { get; set; }

    public static IPluginWorkerProcess Start(
        string pluginId, string pluginDirectory, string sandboxDirectory, string workerDirectory, string pipeName)
    {
        if (OperatingSystem.IsWindows() && ForcePortableWorkerForTests == false)
        {
            // Windows：受限令牌（每插件独立限制 SID + 目录 ACL）+ Job 对象（进程树与内存上限）。
            return SandboxedPluginProcess.Start(pluginId, pluginDirectory, sandboxDirectory, workerDirectory, pipeName);
        }

        // Linux / macOS：独立工作进程 + OS 级沙箱（Linux bubblewrap / macOS sandbox-exec）；缺失时 fail-closed。
        return new PortablePluginWorkerProcess(pluginId, pluginDirectory, sandboxDirectory, workerDirectory, pipeName);
    }

    /// <summary>当前平台是否具备操作系统级文件隔离（Windows 受限令牌、Linux bubblewrap、macOS sandbox-exec）。</summary>
    public static bool HasOsFileSandbox =>
        OperatingSystem.IsWindows()
        || (OperatingSystem.IsLinux() && PortablePluginWorkerProcess.IsBubblewrapAvailable)
        || (OperatingSystem.IsMacOS() && PortablePluginWorkerProcess.IsSandboxExecAvailable);

    public static bool WorkerExists(string directory)
    {
        if (string.IsNullOrEmpty(directory) || !Directory.Exists(directory)) return false;
        if (OperatingSystem.IsWindows())
        {
            return File.Exists(Path.Combine(directory, "Mofumofu.PluginHost.exe"))
                   || File.Exists(Path.Combine(directory, "Mofumofu.PluginHost.dll"));
        }

        // Unix 上 .exe 是跨平台发布时残留的 Windows 可执行文件，不能拿它当工作进程。
        return File.Exists(Path.Combine(directory, "Mofumofu.PluginHost"))
               || File.Exists(Path.Combine(directory, "Mofumofu.PluginHost.dll"));
    }
}

/// <summary>插件工作进程环境变量白名单：宿主的环境里可能有凭据类变量（TOKEN / KEY / SECRET），一律不传给插件。</summary>
internal static class WorkerEnvironmentPolicy
{
    private static readonly string[] WindowsAllowed =
    [
        "SystemRoot", "SystemDrive", "windir", "PATH", "PATHEXT", "ComSpec",
        "NUMBER_OF_PROCESSORS", "PROCESSOR_ARCHITECTURE", "PROCESSOR_IDENTIFIER", "OS",
        "DOTNET_ROOT", "DOTNET_ROOT(x86)", "ProgramFiles", "ProgramData",
    ];

    public static bool IsAllowedWindowsVariable(string name)
    {
        foreach (string allowed in WindowsAllowed)
        {
            if (string.Equals(allowed, name, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    public static void ApplySafeEnvironment(ProcessStartInfo startInfo, string sandboxDirectory, string tempDirectory,
        string? dotnetExecutable = null)
    {
        startInfo.Environment.Clear();

        if (OperatingSystem.IsWindows())
        {
            foreach (string key in WindowsAllowed)
            {
                string? value = Environment.GetEnvironmentVariable(key);
                if (string.IsNullOrEmpty(value) == false) startInfo.Environment[key] = value;
            }
        }
        else
        {
            // Unix 只给最小 PATH 与运行时定位信息；宿主自己的 PATH / 令牌类环境变量全部不带。
            startInfo.Environment["PATH"] = "/usr/local/sbin:/usr/local/bin:/usr/sbin:/usr/bin:/sbin:/bin";
            string? dotnetRoot = ResolveDotnetRoot(dotnetExecutable);
            if (string.IsNullOrEmpty(dotnetRoot) == false) startInfo.Environment["DOTNET_ROOT"] = dotnetRoot;
            startInfo.Environment["LANG"] = "C.UTF-8";
            startInfo.Environment["LC_ALL"] = "C.UTF-8";
        }

        startInfo.Environment["HOME"] = sandboxDirectory;
        startInfo.Environment["TMPDIR"] = tempDirectory;
        startInfo.Environment["TEMP"] = tempDirectory;
        startInfo.Environment["TMP"] = tempDirectory;
        startInfo.Environment["XDG_CONFIG_HOME"] = Path.Combine(sandboxDirectory, "config");
        startInfo.Environment["XDG_DATA_HOME"] = Path.Combine(sandboxDirectory, "data");
        startInfo.Environment["XDG_CACHE_HOME"] = Path.Combine(sandboxDirectory, "cache");
    }

    internal static string? ResolveDotnetRoot(string? dotnetExecutable)
    {
        string? configured = Environment.GetEnvironmentVariable("DOTNET_ROOT");
        if (string.IsNullOrWhiteSpace(configured) == false && LooksLikeDotnetRoot(configured))
        {
            try { return Path.GetFullPath(configured); } catch { }
        }
        if (string.IsNullOrWhiteSpace(dotnetExecutable)) return null;
        try
        {
            string full = Path.GetFullPath(dotnetExecutable);
            string? rawDirectory = Path.GetDirectoryName(full);
            FileSystemInfo? target = File.ResolveLinkTarget(full, returnFinalTarget: true);
            string? targetDirectory = target is null ? null : Path.GetDirectoryName(target.FullName);
            if (string.IsNullOrWhiteSpace(targetDirectory) == false && LooksLikeDotnetRoot(targetDirectory)) return targetDirectory;
            if (string.IsNullOrWhiteSpace(rawDirectory) == false && LooksLikeDotnetRoot(rawDirectory)) return rawDirectory;
            // 少数布局把宿主组件直接放在可执行文件同级，没有 host/shared 子目录。
            if (string.IsNullOrWhiteSpace(rawDirectory) == false && File.Exists(Path.Combine(rawDirectory, "hostfxr.dll"))) return rawDirectory;
            return null;
        }
        catch
        {
            return null;
        }
    }

    private static bool LooksLikeDotnetRoot(string directory)
    {
        try
        {
            return Directory.Exists(Path.Combine(directory, "host")) || Directory.Exists(Path.Combine(directory, "shared"));
        }
        catch
        {
            return false;
        }
    }
}

/// <summary>
/// 非 Windows 平台的插件工作进程：独立进程 + 命名管道（.NET 在 Unix 上映射为 Unix 域套接字）。
/// Linux 上用 bubblewrap（bwrap）把用户主目录藏起来并隔离 PID / 网络命名空间，只放行工作进程目录、
/// 插件目录（只读）、沙箱目录（可写）与私有管道套接字；macOS 上用系统自带的 sandbox-exec
/// 拒绝读取用户主目录与启动器数据目录。两个平台都缺少所需沙箱工具时 fail-closed（拒绝加载插件）。
/// </summary>
internal sealed class PortablePluginWorkerProcess : IPluginWorkerProcess
{
    public static bool IsBubblewrapAvailable { get; } =
        OperatingSystem.IsLinux() && FindExecutable("bwrap") is not null;

    public static bool IsSandboxExecAvailable { get; } =
        OperatingSystem.IsMacOS() && File.Exists("/usr/bin/sandbox-exec");

    private readonly Task _connected;
    private readonly Process _process;
    private readonly NamedPipeServerStream _pipe;
    private readonly string? _ipcDirectory;
    private readonly Task? _stderrPump;
    private int _disposed;

    public PortablePluginWorkerProcess(
        string pluginId, string pluginDirectory, string sandboxDirectory, string workerDirectory, string pipeName)
    {
        Directory.CreateDirectory(sandboxDirectory);
        string tempDirectory = Path.Combine(sandboxDirectory, "temp");
        Directory.CreateDirectory(tempDirectory);

        bool isWindows = OperatingSystem.IsWindows();
        string? bubblewrap = OperatingSystem.IsLinux() ? FindExecutable("bwrap") : null;
        string? sandboxExec = OperatingSystem.IsMacOS() && File.Exists("/usr/bin/sandbox-exec") ? "/usr/bin/sandbox-exec" : null;
        bool useBubblewrap = bubblewrap is not null;
        bool useSandboxExec = sandboxExec is not null;
        bool allowUnsafe = PluginProcessSandbox.AllowProcessOnlyIsolationForTests;

        if (isWindows == false && useBubblewrap == false && useSandboxExec == false && allowUnsafe == false)
        {
            throw new InvalidOperationException(OperatingSystem.IsLinux()
                ? "Linux 上运行插件需要系统安装 bubblewrap（bwrap）：例如 sudo apt install bubblewrap。缺少 OS 级沙箱时已拒绝加载插件。"
                : "macOS 上运行插件需要系统自带的 /usr/bin/sandbox-exec；缺少它时已拒绝加载插件。");
        }
        if (isWindows && allowUnsafe == false)
        {
            throw new InvalidOperationException("Portable 插件工作进程只用于非 Windows 平台。");
        }

        // Unix 上命名管道是 Unix 域套接字：放在 /tmp 下私有的 0700 目录里（路径短，避开 104 字节 sun_path 上限），
        // 绝对路径同时交给服务端与客户端（.NET 在 Unix 上支持绝对路径 pipeName）。
        string pipeArgument = pipeName;
        string? ipcDirectory = null;
        if (isWindows == false)
        {
            string token = ShortToken(pipeName);
            // macOS 上 /tmp 是指向 /private/tmp 的符号链接；sandbox-exec 规则按规范路径匹配，直接用规范路径。
            string ipcBase = OperatingSystem.IsMacOS() ? "/private/tmp" : "/tmp";
            ipcDirectory = Path.Combine(ipcBase, "mofu-ipc-" + token);
            if (Directory.Exists(ipcDirectory)) TryDeleteDirectory(ipcDirectory);
            if (!OperatingSystem.IsWindows())
            {
                Directory.CreateDirectory(ipcDirectory,
                    UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
            }
            string socketPath = Path.Combine(ipcDirectory, "p");
            if (File.Exists(socketPath)) File.Delete(socketPath);
            pipeArgument = socketPath;
            _ipcDirectory = ipcDirectory;
        }

        try
        {
            _pipe = new NamedPipeServerStream(pipeArgument, PipeDirection.InOut, 1, PipeTransmissionMode.Byte,
                PipeOptions.Asynchronous);
        }
        catch
        {
            if (_ipcDirectory is not null) TryDeleteDirectory(_ipcDirectory);
            throw;
        }

        _connected = _pipe.WaitForConnectionAsync();

        string? hostExecutable = FindWorkerExecutable(workerDirectory, out bool isDll);
        if (hostExecutable is null)
        {
            Dispose();
            throw new FileNotFoundException("找不到插件工作进程（Mofumofu.PluginHost），请确认发布产物里包含 PluginHost 目录。");
        }

        string workerCommand;
        var workerArguments = new List<string>();
        string? dotnetExecutable = null;
        if (isDll)
        {
            dotnetExecutable = FindExecutable("dotnet") ?? FindDotnetInCommonLocations();
            if (dotnetExecutable is null)
            {
                Dispose();
                throw new FileNotFoundException("找不到 dotnet 可执行文件，无法启动框架依赖的插件工作进程。");
            }
            workerCommand = dotnetExecutable;
            workerArguments.Add(hostExecutable);
        }
        else
        {
            workerCommand = hostExecutable;
            if (isWindows == false && !OperatingSystem.IsWindows())
            {
                // 构建 / 复制产物可能丢掉可执行位（例如 MSBuild Copy 在 Unix 上）；补上，避免工作进程启动 Permission denied。
                try
                {
                    UnixFileMode mode = File.GetUnixFileMode(hostExecutable);
                    if (mode.HasFlag(UnixFileMode.UserExecute) == false)
                    {
                        File.SetUnixFileMode(hostExecutable,
                            mode | UnixFileMode.UserExecute | UnixFileMode.GroupExecute | UnixFileMode.OtherExecute);
                    }
                }
                catch
                {
                }
            }
        }

        workerArguments.Add("--pipe");
        workerArguments.Add(pipeArgument);
        workerArguments.Add("--log");
        workerArguments.Add(Path.Combine(sandboxDirectory, "worker.log"));

        // 即使工作进程是自带 apphost（不是通过 dotnet xxx.dll 启动），也把找到的 .NET 运行时目录作为提示：
        // 写进 DOTNET_ROOT 并在 bwrap / sandbox-exec 里放行，避免运行时装在用户主目录下被沙箱挡住。
        string? dotnetRuntimeHint = dotnetExecutable ?? FindExecutable("dotnet") ?? FindDotnetInCommonLocations();

        string? sandboxExecPath = sandboxExec;
        string isolation = useBubblewrap ? "bubblewrap" : useSandboxExec ? "sandbox-exec" : "process-test";

        ProcessStartInfo startInfo;
        try
        {
            if (useBubblewrap)
            {
                startInfo = new ProcessStartInfo(bubblewrap!)
                {
                    UseShellExecute = false,
                    WorkingDirectory = workerDirectory,
                };
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string? hiddenHome = string.IsNullOrEmpty(home) || Directory.Exists(home) == false ? null : home;
                List<string> extraHiddenRoots = CollectExtraPrivacyRoots(MofuCore.Config.YamlRead.DataRoot, home, requireExists: true);
                foreach (string argument in BuildBubblewrapArguments(hiddenHome, ipcDirectory, workerDirectory,
                             pluginDirectory, sandboxDirectory, workerCommand, workerArguments, dotnetRuntimeHint,
                             extraHiddenRoots))
                {
                    startInfo.ArgumentList.Add(argument);
                }
            }
            else if (useSandboxExec)
            {
                string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
                string profile = BuildMacSandboxProfile(workerDirectory, pluginDirectory, sandboxDirectory,
                    ipcDirectory, home, dotnetRuntimeHint);
                startInfo = new ProcessStartInfo(sandboxExecPath!)
                {
                    UseShellExecute = false,
                    WorkingDirectory = workerDirectory,
                };
                startInfo.ArgumentList.Add("-p");
                startInfo.ArgumentList.Add(profile);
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

            WorkerEnvironmentPolicy.ApplySafeEnvironment(startInfo, sandboxDirectory, tempDirectory, dotnetRuntimeHint);

            string launchLog = Path.Combine(sandboxDirectory, "worker-launch.log");
            try
            {
                File.WriteAllText(launchLog,
                    "isolation=" + isolation + Environment.NewLine +
                    "command=" + startInfo.FileName + Environment.NewLine +
                    "args=" + string.Join(" ", startInfo.ArgumentList) + Environment.NewLine +
                    "dotnet=" + (dotnetRuntimeHint ?? "(none)") + Environment.NewLine);
            }
            catch
            {
                // 诊断日志写不进去不影响启动。
            }

            // 捕获工作进程 stderr（sandbox-exec / bwrap 的启动错误、运行时缺失等都会写这里），
            // 持续排空管道避免子进程写满阻塞；只保留前 64KB 到沙箱日志里。
            startInfo.RedirectStandardError = true;
            _process = Process.Start(startInfo)
                       ?? throw new InvalidOperationException("无法启动插件工作进程。");
            _stderrPump = Task.Run(() => PumpStandardErrorAsync(_process, launchLog));
        }
        catch
        {
            Dispose();
            throw;
        }

        Isolation = isolation;
    }

    public Process Process => _process;

    public Stream PipeStream => _pipe;

    public string Isolation { get; }

    public Task EnsureConnectedAsync(CancellationToken cancellationToken) => _connected.WaitAsync(cancellationToken);

    private static async Task PumpStandardErrorAsync(Process process, string logFile)
    {
        try
        {
            int written = 0;
            while (true)
            {
                string? line = await process.StandardError.ReadLineAsync().ConfigureAwait(false);
                if (line is null) break;
                if (written >= 64 * 1024) continue;
                string entry = "[stderr] " + line + Environment.NewLine;
                written += entry.Length;
                try { File.AppendAllText(logFile, entry); } catch { }
            }
        }
        catch
        {
            // 进程退出或管道关闭，结束排空。
        }
    }

    public void Terminate()
    {
        try
        {
            if (OperatingSystem.IsWindows())
            {
                if (_process.HasExited == false) _process.Kill(entireProcessTree: true);
                return;
            }

            // 不用 Process.Kill(entireProcessTree: true)：.NET 在 Unix 上（尤其 macOS arm64）实测会偶发挂死
            // （dotnet/runtime#131944，两阶段 SIGSTOP 枚举后再终止的实现）。这里自己从叶子到根终止整棵进程树：
            // 先杀子孙再杀根，避免根先退出后子进程被挂到 launchd 上找不回来。
            KillUnixTree(_process.Id);
            if (_process.HasExited == false)
            {
                try { _process.Kill(); } catch { }
            }
        }
        catch
        {
        }
    }

    /// <summary>终止一棵 Unix 进程树：先杀子孙再杀根（几轮重试覆盖父进程退出前刚 fork 出来的新子进程）。</summary>
    internal static void KillUnixTree(int rootPid)
    {
        for (int round = 0; round < 4; round++)
        {
            Dictionary<int, List<int>> children;
            try
            {
                children = ReadUnixProcessChildren();
            }
            catch
            {
                children = new Dictionary<int, List<int>>();
            }

            var descendants = new List<int>();
            CollectDescendants(children, rootPid, descendants);

            // 后收集的是更深的子孙，倒序先杀叶子，最后杀根。
            for (int index = descendants.Count - 1; index >= 0; index--)
            {
                TryKillPid(descendants[index]);
            }
            TryKillPid(rootPid);

            if (descendants.Count == 0)
            {
                bool rootGone = false;
                try
                {
                    using Process root = Process.GetProcessById(rootPid);
                    rootGone = root.HasExited;
                }
                catch (ArgumentException)
                {
                    rootGone = true;
                }
                catch
                {
                }
                if (rootGone) break;
            }
        }
    }

    private static void CollectDescendants(Dictionary<int, List<int>> children, int parent, List<int> descendants)
    {
        if (children.TryGetValue(parent, out List<int>? direct) == false) return;
        foreach (int child in direct)
        {
            if (child == parent || descendants.Contains(child)) continue;
            descendants.Add(child);
            CollectDescendants(children, child, descendants);
        }
    }

    private static void TryKillPid(int pid)
    {
        if (pid <= 1 || pid == Environment.ProcessId) return;
        try
        {
            using Process process = Process.GetProcessById(pid);
            if (process.HasExited == false) process.Kill();
        }
        catch
        {
        }
    }

    private static Dictionary<int, List<int>> ReadUnixProcessChildren()
    {
        var map = new Dictionary<int, List<int>>();
        if (OperatingSystem.IsLinux())
        {
            string proc = "/proc";
            if (Directory.Exists(proc) == false) return map;
            foreach (string directory in Directory.EnumerateDirectories(proc))
            {
                string name = Path.GetFileName(directory);
                if (int.TryParse(name, out int pid) == false) continue;
                string status = Path.Combine(directory, "status");
                try
                {
                    if (File.Exists(status) == false) continue;
                    foreach (string line in File.ReadLines(status))
                    {
                        if (line.StartsWith("PPid:", StringComparison.Ordinal) == false) continue;
                        if (int.TryParse(line.AsSpan(5).Trim(), out int ppid) == false) continue;
                        AddChild(map, ppid, pid);
                        break;
                    }
                }
                catch
                {
                    // 进程可能在枚举过程中退出，忽略。
                }
            }
            return map;
        }

        // macOS / 其它 BSD：没有 /proc，用 ps 读取 pid 与 ppid。
        try
        {
            var info = new ProcessStartInfo("/bin/ps")
            {
                UseShellExecute = false,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                CreateNoWindow = true,
            };
            info.ArgumentList.Add("-ax");
            info.ArgumentList.Add("-o");
            info.ArgumentList.Add("pid=,ppid=");
            using Process? ps = Process.Start(info);
            if (ps is null) return map;
            string output = ps.StandardOutput.ReadToEnd();
            if (ps.WaitForExit(3000) == false)
            {
                try { ps.Kill(); } catch { }
            }

            foreach (string line in output.Split('\n'))
            {
                string[] parts = line.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
                if (parts.Length < 2) continue;
                if (int.TryParse(parts[0], out int pid) && int.TryParse(parts[1], out int ppid)) AddChild(map, ppid, pid);
            }
        }
        catch
        {
        }
        return map;
    }

    private static void AddChild(Dictionary<int, List<int>> map, int parent, int child)
    {
        if (map.TryGetValue(parent, out List<int>? list) == false)
        {
            list = new List<int>();
            map[parent] = list;
        }
        list.Add(child);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0) return;
        try { Terminate(); } catch { }
        try { _pipe?.Dispose(); } catch { }
        try { _process?.Dispose(); } catch { }
        if (_ipcDirectory is not null)
        {
            try { TryDeleteDirectory(_ipcDirectory); } catch { }
        }
    }

    private static string ShortToken(string pipeName)
    {
        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(pipeName ?? string.Empty));
        return Convert.ToHexString(hash, 0, 8).ToLowerInvariant();
    }

    /// <summary>构造 Linux bubblewrap 参数（拆成纯函数便于在任意平台单测隔离规则）。</summary>
    internal static List<string> BuildBubblewrapArguments(
        string? hiddenHome, string? ipcDirectory, string workerDirectory, string pluginDirectory,
        string sandboxDirectory, string workerCommand, IEnumerable<string> workerArguments, string? dotnetExecutable,
        IReadOnlyList<string>? extraHiddenRoots = null)
    {
        var hiddenPrefixes = new List<string>();
        string? normalizedHome = NormalizeRoot(hiddenHome);
        if (normalizedHome is not null) hiddenPrefixes.Add(normalizedHome);
        if (extraHiddenRoots is not null)
        {
            foreach (string root in extraHiddenRoots)
            {
                string? normalized = NormalizeRoot(root);
                if (normalized is null) continue;
                if (normalizedHome is not null && IsUnder(normalized, normalizedHome)) continue;
                if (hiddenPrefixes.Contains(normalized, StringComparer.Ordinal)) continue;
                hiddenPrefixes.Add(normalized);
            }
        }

        var args = new List<string>
        {
            "--die-with-parent",
            "--unshare-net",
            "--unshare-pid",
            "--new-session",
            "--ro-bind", "/", "/",
            "--dev", "/dev",
            "--proc", "/proc",
        };

        foreach (string prefix in hiddenPrefixes)
        {
            // 用空 tmpfs 盖住用户主目录、启动器数据目录等隐私位置（ro-bind / 之后这些位置原本可读）。
            args.Add("--tmpfs");
            args.Add(prefix);
        }

        args.Add("--tmpfs");
        args.Add("/tmp");

        // /tmp 是最后一个被隐藏的前缀，后续只放行精确需要的挂载点。
        hiddenPrefixes.Add("/tmp");

        // 如果 .NET 运行时装在被隐藏的位置（CI 的 setup-dotnet 常装在 ~/.dotnet），把它以只读重新挂回来，
        // 否则框架依赖的工作进程会找不到运行时；只挂运行时目录，其余内容仍然不可见。
        foreach (string root in CandidateDotnetRoots(dotnetExecutable))
        {
            if (IsUnderAnyPrefix(root, hiddenPrefixes) == false) continue;
            AddMountpointDirs(args, root, hiddenPrefixes);
            args.Add("--ro-bind");
            args.Add(root);
            args.Add(root);
        }

        if (string.IsNullOrEmpty(ipcDirectory) == false)
        {
            // tmpfs /tmp 之后把私有管道目录重新挂回来，工作进程才能连上宿主。
            AddMountpointDirs(args, ipcDirectory, hiddenPrefixes);
            args.Add("--bind");
            args.Add(ipcDirectory);
            args.Add(ipcDirectory);
        }

        AddMountpointDirs(args, workerDirectory, hiddenPrefixes);
        args.Add("--ro-bind");
        args.Add(workerDirectory);
        args.Add(workerDirectory);

        AddMountpointDirs(args, pluginDirectory, hiddenPrefixes);
        args.Add("--ro-bind");
        args.Add(pluginDirectory);
        args.Add(pluginDirectory);

        AddMountpointDirs(args, sandboxDirectory, hiddenPrefixes);
        args.Add("--bind");
        args.Add(sandboxDirectory);
        args.Add(sandboxDirectory);

        args.Add("--chdir");
        args.Add(workerDirectory);
        args.Add("--");
        args.Add(workerCommand);
        args.AddRange(workerArguments);
        return args;
    }

    private static string? NormalizeRoot(string? path)
    {
        if (string.IsNullOrWhiteSpace(path)) return null;
        try
        {
            string full = Path.GetFullPath(path).TrimEnd('/', '\\');
            if (full.Length == 0) return null;
            string? volumeRoot = Path.GetPathRoot(full)?.TrimEnd('/', '\\');
            if (volumeRoot is not null && string.Equals(full, volumeRoot, StringComparison.OrdinalIgnoreCase)) return null;
            return full;
        }
        catch
        {
            return null;
        }
    }

    /// <summary>启动器隐私目录：数据根（配置 / 账号令牌回退目录 / 插件与沙箱）、用户配置与缓存目录里的 Mofumofu。</summary>
    private static List<string> CollectExtraPrivacyRoots(string dataRoot, string? home, bool requireExists)
    {
        var candidates = new List<string>();
        void Add(string? path)
        {
            string? normalized = NormalizeRoot(path);
            if (normalized is null) return;
            if (requireExists && Directory.Exists(normalized) == false) return;
            candidates.Add(normalized);
        }

        Add(dataRoot);
        try
        {
            Add(Path.Combine(dataRoot, MofuCore.Config.YamlRead.DataDirectoryName));
            Add(Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData), "Mofumofu"));
            string local = Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData);
            Add(Path.Combine(local, "Mofumofu"));
            Add(Path.Combine(local, "Mofumofu.Launcher"));
            if (string.IsNullOrWhiteSpace(home) == false)
            {
                Add(Path.Combine(home, "Library", "Application Support", "Mofumofu"));
                Add(Path.Combine(home, "Library", "Caches", "Mofumofu"));
                Add(Path.Combine(home, ".config", "Mofumofu"));
                Add(Path.Combine(home, ".local", "share", "Mofumofu"));
            }
        }
        catch
        {
        }

        var result = new List<string>();
        candidates.Sort((left, right) => left.Length.CompareTo(right.Length));
        foreach (string candidate in candidates)
        {
            if (result.Exists(existing => IsUnder(candidate, existing))) continue;
            if (result.Contains(candidate, StringComparer.OrdinalIgnoreCase)) continue;
            result.Add(candidate);
        }
        return result;
    }

    private static bool IsUnderAnyPrefix(string path, List<string> prefixes) =>
        prefixes.Exists(prefix => IsUnder(path, prefix));

    private static void AddMountpointDirs(List<string> args, string path, List<string> hiddenPrefixes)
    {
        string? best = null;
        foreach (string prefix in hiddenPrefixes)
        {
            if (IsUnder(path, prefix) == false) continue;
            if (best is null || prefix.Length > best.Length) best = prefix;
        }
        if (best is not null) AddDirMounts(args, path, best);
    }

    private static bool IsUnder(string path, string root)
    {
        string normalizedPath = Path.GetFullPath(path).TrimEnd('/', '\\');
        string normalizedRoot = Path.GetFullPath(root).TrimEnd('/', '\\');
        if (normalizedPath.Length <= normalizedRoot.Length) return false;
        if (normalizedPath.StartsWith(normalizedRoot, StringComparison.Ordinal) == false) return false;
        char separator = normalizedPath[normalizedRoot.Length];
        return separator == '/' || separator == '\\';
    }

    /// <summary>bwrap 的 --dir 在指定前缀下逐级创建挂载点目录（被 tmpfs 盖住后原路径的父目录已不存在）。</summary>
    private static void AddDirMounts(List<string> args, string path, string prefix)
    {
        if (string.IsNullOrEmpty(prefix)) return;
        if (IsUnder(path, prefix) == false) return;
        string normalizedPrefix = Path.GetFullPath(prefix).TrimEnd('/', '\\');
        string normalizedPath = Path.GetFullPath(path).TrimEnd('/', '\\');
        char separator = path.Contains('\\') ? '\\' : '/';
        string current = normalizedPrefix;
        foreach (string part in normalizedPath[(normalizedPrefix.Length + 1)..]
                     .Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries))
        {
            current += separator + part;
            args.Add("--dir");
            args.Add(current);
        }
    }

    private static void AddDirMountsUnderHome(List<string> args, string path, string home)
    {
        if (string.IsNullOrEmpty(home)) return;
        if (IsUnder(path, home) == false) return;
        AddDirMounts(args, path, home);
    }

    /// <summary>
    /// macOS Seatbelt（sandbox-exec）配置：默认放行，拒绝启动器隐私目录（数据目录里除本插件外的配置 / 令牌 / 日志 /
    /// 其它插件目录与其它沙箱，以及用户配置 / 缓存目录里的 Mofumofu），再放行本插件的工作目录、插件目录、沙箱与私有管道目录。
    /// 不整目录拒绝用户主目录或数据根：前者会让 .NET 运行时直接崩溃，后者会连带挡住本插件自己的 DLL / 沙箱。
    /// </summary>
    internal static string BuildMacSandboxProfile(
        string workerDirectory, string pluginDirectory, string sandboxDirectory, string? ipcDirectory,
        string home, string? dotnetExecutable, string? dataRootOverride = null)
    {
        var deny = new List<string>();
        try
        {
            string dataRoot = dataRootOverride ?? MofuCore.Config.YamlRead.DataRoot;
            foreach (string entry in CollectMacDenyEntries(dataRoot, home, pluginDirectory, sandboxDirectory))
            {
                if (deny.Contains(entry, StringComparer.OrdinalIgnoreCase) == false) deny.Add(entry);
            }
        }
        catch
        {
        }

        var builder = new StringBuilder();
        builder.AppendLine("(version 1)");
        builder.AppendLine("(allow default)");
        foreach (string path in deny)
        {
            builder.AppendLine($"(deny file-read* file-write* (subpath \"{EscapeProfilePath(path)}\"))");
        }

        builder.AppendLine($"(allow file-read* (subpath \"{EscapeProfilePath(workerDirectory)}\"))");
        builder.AppendLine($"(allow file-read* (subpath \"{EscapeProfilePath(pluginDirectory)}\"))");
        builder.AppendLine($"(allow file-read* file-write* (subpath \"{EscapeProfilePath(sandboxDirectory)}\"))");
        if (string.IsNullOrEmpty(ipcDirectory) == false)
        {
            builder.AppendLine($"(allow file-read* file-write* (subpath \"{EscapeProfilePath(ipcDirectory)}\"))");
        }

        foreach (string root in CandidateDotnetRoots(dotnetExecutable))
        {
            builder.AppendLine($"(allow file-read* (subpath \"{EscapeProfilePath(root)}\"))");
        }

        return builder.ToString();
    }

    /// <summary>为 macOS Seatbelt 生成隐私拒绝列表：遇到包含本插件目录的祖先时按子项展开，避免拒绝祖先误伤插件自身。</summary>
    private static List<string> CollectMacDenyEntries(
        string dataRoot, string? home, string pluginDirectory, string sandboxDirectory)
    {
        var entries = new List<string>();
        void Add(string path)
        {
            string? normalized = NormalizeRoot(path);
            if (normalized is null) return;
            if (entries.Contains(normalized, StringComparer.OrdinalIgnoreCase) == false) entries.Add(normalized);
        }

        string? allowedPlugin = NormalizeRoot(pluginDirectory);
        string? allowedSandbox = NormalizeRoot(sandboxDirectory);

        void AddRoot(string root)
        {
            string? normalized = NormalizeRoot(root);
            if (normalized is null) return;
            // 当前插件目录 / 沙箱目录本身及其内部：保留（不拒绝）。
            if (allowedPlugin is not null && string.Equals(normalized, allowedPlugin, StringComparison.OrdinalIgnoreCase)) return;
            if (allowedSandbox is not null && string.Equals(normalized, allowedSandbox, StringComparison.OrdinalIgnoreCase)) return;
            if (IsUnder(normalized, pluginDirectory) || IsUnder(normalized, sandboxDirectory)) return;
            bool containsAllowed = IsUnder(pluginDirectory, normalized) || IsUnder(sandboxDirectory, normalized);
            if (containsAllowed == false)
            {
                Add(normalized);
                return;
            }

            // 是允许目录的祖先（数据根、Mofumofu、plugins、plugin 等）：展开子项逐个拒绝。
            if (Directory.Exists(normalized))
            {
                try
                {
                    foreach (string child in Directory.EnumerateFileSystemEntries(normalized))
                    {
                        AddRoot(child);
                    }
                }
                catch
                {
                }
            }

            // 目录里可能还没创建的已知隐私子目录，也要预先拒绝（避免后续创建后绕过）。
            string dataDirectoryName = MofuCore.Config.YamlRead.DataDirectoryName;
            string mofuDir = NormalizeRoot(Path.Combine(dataRoot, dataDirectoryName)) ?? string.Empty;
            if (string.Equals(normalized, mofuDir, StringComparison.OrdinalIgnoreCase))
            {
                AddRoot(Path.Combine(normalized, "config"));
                AddRoot(Path.Combine(normalized, "logs"));
            }
        }

        foreach (string root in CollectExtraPrivacyRoots(dataRoot, home, requireExists: false))
        {
            AddRoot(root);
        }
        return entries;
    }

    private static IEnumerable<string> CandidateDotnetRoots(string? dotnetExecutable)
    {
        var roots = new HashSet<string>(StringComparer.Ordinal);
        void Add(string? path)
        {
            if (string.IsNullOrWhiteSpace(path)) return;
            try
            {
                string full = Path.GetFullPath(path);
                if (Directory.Exists(full)) roots.Add(full);
            }
            catch
            {
            }
        }

        Add(WorkerEnvironmentPolicy.ResolveDotnetRoot(dotnetExecutable));
        if (string.IsNullOrWhiteSpace(dotnetExecutable) == false)
        {
            try
            {
                string? directory = Path.GetDirectoryName(Path.GetFullPath(dotnetExecutable));
                Add(directory);
                FileSystemInfo? target = File.ResolveLinkTarget(dotnetExecutable, returnFinalTarget: true);
                if (target is not null) Add(Path.GetDirectoryName(target.FullName));
            }
            catch
            {
            }
        }
        Add("/usr/local/share/dotnet");
        Add("/usr/share/dotnet");
        Add("/opt/homebrew/share/dotnet");
        return roots;
    }

    private static string EscapeProfilePath(string path) =>
        Path.GetFullPath(path).Replace("\\", "\\\\").Replace("\"", "\\\"");

    private static string? FindWorkerExecutable(string workerDirectory, out bool isDll)
    {
        isDll = false;
        if (OperatingSystem.IsWindows())
        {
            string exe = Path.Combine(workerDirectory, "Mofumofu.PluginHost.exe");
            if (File.Exists(exe)) return exe;
        }
        else
        {
            string apphost = Path.Combine(workerDirectory, "Mofumofu.PluginHost");
            if (File.Exists(apphost)) return apphost;
        }

        string dll = Path.Combine(workerDirectory, "Mofumofu.PluginHost.dll");
        if (File.Exists(dll))
        {
            isDll = true;
            return dll;
        }
        return null;
    }

    private static string? FindDotnetInCommonLocations()
    {
        string[] candidates = OperatingSystem.IsWindows()
            ? ["C:\\Program Files\\dotnet\\dotnet.exe", "C:\\Program Files (x86)\\dotnet\\dotnet.exe"]
            : ["/usr/bin/dotnet", "/usr/local/bin/dotnet", "/usr/share/dotnet/dotnet", "/usr/local/share/dotnet/dotnet", "/opt/homebrew/bin/dotnet"];
        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate)) return candidate;
        }
        return null;
    }

    private static string? FindExecutable(string name)
    {
        try
        {
            string? path = Environment.GetEnvironmentVariable("PATH");
            if (string.IsNullOrEmpty(path) == false)
            {
                foreach (string directory in path.Split(Path.PathSeparator, StringSplitOptions.RemoveEmptyEntries))
                {
                    string candidate = Path.Combine(directory.Trim(), name);
                    if (File.Exists(candidate)) return candidate;
                }
            }
        }
        catch
        {
        }
        return null;
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch
        {
        }
    }
}
