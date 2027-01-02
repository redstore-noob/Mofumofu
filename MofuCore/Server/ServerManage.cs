using System.Buffers.Binary;
using System.Diagnostics;
using System.IO.Compression;
using System.Net;
using System.Net.Sockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using MofuCore.Config;
using MofuCore.Java;
using MofuCore.Worlds;

namespace MofuCore.Server;

public class ServerManage
{
    public const string CoreVanilla = "vanilla";
    public const string CorePaper = "paper";
    public const string CoreNeoForge = "neoforge";
    public const string CoreFabric = "fabric";

    public const string StatusStopped = "stopped";
    public const string StatusStarting = "starting";
    public const string StatusRunning = "running";
    public const string StatusStopping = "stopping";

    private const int ConsoleCapacity = 800;
    private const int MaxAutoRestarts = 3;
    private const int PidPollMilliseconds = 200;
    private const int ProcessExitPollMilliseconds = 50;

    private static readonly TimeSpan StopGracePeriod = TimeSpan.FromSeconds(15);
    private static readonly TimeSpan PlayerListPeriod = TimeSpan.FromSeconds(10);
    private static readonly TimeSpan AutoRestartDelay = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan AutoRestartReset = TimeSpan.FromMinutes(10);
    private static readonly TimeSpan ForceStopWait = TimeSpan.FromSeconds(3);
    private static readonly TimeSpan ExitWaitLimit = TimeSpan.FromSeconds(3);

    private static readonly Regex ListResponseRegex = new(
        @"There are (\d+) of a max of (\d+) players online", RegexOptions.Compiled);

    private static readonly Regex DigitRunRegex = new(@"\d+", RegexOptions.Compiled);

    private static readonly object RuntimesLock = new();
    private static readonly Dictionary<string, ServerRuntime> Runtimes = new();
    private static readonly object TickerLock = new();
    private static CancellationTokenSource? _lifetime;
    private static Task? _playerTicker;

    public static event Action<string, string>? ConsoleLine;

    public static string ServerRootDirectory { get; set; } = Path.Combine("Mofumofu", "mc-servers");

    public static string ServerDirectory(string id) => Path.Combine(ServerRootDirectory, id);

    internal static void ValidateId(string id)
    {
        // "." 会让 ServerDirectory(id) 指回 ServerRootDirectory 本身：DeleteServer(".") 会删掉全部服务器目录。
        // 空白 id 同样没有意义；".." 已由 Contains("..") 拦截。
        // 另外拒绝 Windows 会静默改写的名字（结尾点/空格、保留设备名、非法字符）：
        // 例如 "srv." 在 Windows 上与 "srv" 指向同一目录，DeleteServer("srv.") 会误删 "srv"。
        if (string.IsNullOrWhiteSpace(id) || id is "." or ".." || id.IndexOfAny(new[] { '/', '\\' }) >= 0 ||
            id.Contains("..", StringComparison.Ordinal) || !SafeNames.IsValidSegment(id))
        {
            throw new ArgumentException("服务器 id 非法");
        }
    }

    public static bool IsValidId(string id)
    {
        try
        {
            ValidateId(id);
            return true;
        }
        catch (ArgumentException)
        {
            return false;
        }
    }

    public static ServerConfig? LoadServerConfig(string id)
    {
        return IsValidId(id) ? LoadServerConfigFromDirectory(ServerDirectory(id)) : null;
    }

    internal static ServerConfig? LoadServerConfigFromDirectory(string directory)
    {
        string path = Path.Combine(directory, "server.json");
        if (!File.Exists(path))
        {
            return null;
        }
        try
        {
            ServerConfig? config = JsonSerializer.Deserialize<ServerConfig>(File.ReadAllText(path), ServerJson.Options);
            if (config is not null)
            {
                // server.json 里的 Id 必须与文件夹名一致：否则 GetServerInfo(id) 返回的 Id 会指向别的目录，
                // 后续按 Id 的操作（启动 / 删除 / 改配置）会落到错误的服务器上。
                string folderName = Path.GetFileName(Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory)));
                if (!string.IsNullOrEmpty(folderName))
                {
                    config.Id = folderName;
                }
            }

            return config;
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static void SaveServerConfigToDirectory(string directory, ServerConfig config)
    {
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "server.json"),
            JsonSerializer.Serialize(config, ServerJson.Options));
    }

    public static IReadOnlyList<ServerConfig> LoadServers()
    {
        List<ServerConfig> result = [];
        if (!Directory.Exists(ServerRootDirectory))
        {
            return result;
        }
        foreach (string directory in Directory.EnumerateDirectories(ServerRootDirectory))
        {
            ServerConfig? config = LoadServerConfigFromDirectory(directory);
            if (config is null)
            {
                continue;
            }
            if (string.IsNullOrWhiteSpace(config.Id))
            {
                config.Id = Path.GetFileName(directory);
            }
            result.Add(config);
        }
        // 目录枚举顺序依赖文件系统（ext4 等不保证稳定）；同名服务器再按 Id 排序，保证结果确定。
        result.Sort((left, right) =>
        {
            int byName = string.CompareOrdinal(left.Name, right.Name);
            return byName != 0 ? byName : string.CompareOrdinal(left.Id, right.Id);
        });
        return result;
    }

    /// <summary>在线程池上异步加载服务器列表（避免在 UI 线程同步读取全部 server.json）。</summary>
    public static Task<IReadOnlyList<ServerConfig>> LoadServersAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<ServerConfig>>(cancellationToken);
        }

        return Task.Run(LoadServers, cancellationToken);
    }

    /// <summary>在线程池上异步列举服务器信息，结果与 <see cref="ListServerInfos"/> 一致。</summary>
    public static Task<IReadOnlyList<ServerInfo>> ListServerInfosAsync(CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<IReadOnlyList<ServerInfo>>(cancellationToken);
        }

        return Task.Run(ListServerInfos, cancellationToken);
    }

    public static string WorldDirectory(string id)
    {
        ValidateId(id);
        string directory = ServerDirectory(id);
        string levelName = "world";
        try
        {
            foreach (ServerProperty property in ServerProperties.GetValuesOrEmpty(directory))
            {
                if (property.Key == "level-name" && !string.IsNullOrWhiteSpace(property.Value))
                {
                    levelName = property.Value.Trim();
                }
            }
        }
        catch
        {
        }
        return Path.Combine(directory, SanitizeLevelName(levelName));
    }

    public static IReadOnlyList<ServerInfo> ListServerInfos()
    {
        IReadOnlyList<ServerConfig> configs = LoadServers();
        List<ServerInfo> result = new(configs.Count);
        foreach (ServerConfig config in configs)
        {
            result.Add(ToServerInfo(config));
        }
        return result;
    }

    public static ServerInfo? GetServerInfo(string id)
    {
        ServerConfig? config = LoadServerConfig(id);
        return config is null ? null : ToServerInfo(config);
    }

    private static ServerInfo ToServerInfo(ServerConfig config)
    {
        ServerInfo info = new()
        {
            Id = config.Id,
            Name = config.Name,
            Core = config.Core,
            CoreVersion = config.CoreVersion,
            McVersion = config.McVersion,
            Port = config.Port,
            MaxPlayers = config.MaxPlayers,
            Status = StatusStopped,
        };
        ServerRuntime? runtime = FindRuntime(config.Id);
        if (runtime is not null)
        {
            lock (runtime.Sync)
            {
                info.Status = runtime.Status;
                info.Players = runtime.Players;
            }
        }
        return info;
    }

    public static async Task<string> CreateServerAsync(
        CreateOptions options,
        Func<string, ServerConfig, CancellationToken, Task>? installCore = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (!options.AcceptEula)
        {
            throw new InvalidOperationException("未同意 Minecraft EULA，无法创建服务器");
        }
        if (string.IsNullOrWhiteSpace(options.Name) || string.IsNullOrWhiteSpace(options.McVersion))
        {
            throw new InvalidOperationException("参数无效");
        }
        switch (options.Core)
        {
            case CoreVanilla:
            case CorePaper:
            case CoreFabric:
            case CoreNeoForge:
                break;
            default:
                throw new InvalidOperationException($"不支持的服务器核心：{options.Core}");
        }
        if (options.Port <= 0 || options.Port > 65535)
        {
            options.Port = 25565;
        }
        if (options.MaxPlayers <= 0)
        {
            options.MaxPlayers = 20;
        }

        string name = SanitizeServerName(options.Name);
        if (string.IsNullOrEmpty(name))
        {
            name = "server";
        }
        string id = UniqueServerDirectory(name);
        string directory = Path.Combine(ServerRootDirectory, id);
        Directory.CreateDirectory(directory);

        ServerConfig config = new()
        {
            Id = id,
            Name = options.Name,
            Core = options.Core,
            CoreVersion = options.CoreVersion?.Trim() ?? string.Empty,
            McVersion = options.McVersion.Trim(),
            Port = options.Port,
            MaxPlayers = options.MaxPlayers,
            JavaPath = options.JavaPath?.Trim() ?? string.Empty,
        };

        try
        {
            if (installCore is not null)
            {
                await installCore(directory, config, cancellationToken).ConfigureAwait(false);
            }
            WriteEula(directory);
            WriteInitialProperties(directory, config.Port, config.MaxPlayers, config.Name);
            try
            {
                ServerProperties.EnsureRcon(directory);
            }
            catch (Exception e)
            {
                LogWarn($"为服务器 {id} 写入 RCON 配置失败：{e.Message}（将退回 stdin 控制台路径）");
            }
            SaveServerConfigToDirectory(directory, config);
            return id;
        }
        catch
        {
            TryRemoveDirectory(directory);
            throw;
        }
    }

    public static void DeleteServer(string id)
    {
        ValidateId(id);
        if (IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止");
        }
        TryRemoveDirectory(ServerDirectory(id));
    }

    public static bool AutoRestartEnabled(string id)
    {
        ServerConfig? config = LoadServerConfig(id);
        return config is not null && config.AutoRestart;
    }

    public static void SetAutoRestart(string id, bool enabled)
    {
        ValidateId(id);
        string directory = ServerDirectory(id);
        ServerConfig config = LoadServerConfigFromDirectory(directory)
                              ?? throw new InvalidOperationException("服务器不存在");
        config.AutoRestart = enabled;
        SaveServerConfigToDirectory(directory, config);
    }

    internal static void ClearAutoRestartState(string id)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return;
        }
        lock (runtime.Sync)
        {
            runtime.RestartCount = 0;
        }
    }

    public static LaunchOptions GetLaunchOptions(string id)
    {
        ServerConfig config = LoadServerConfig(id) ?? throw new InvalidOperationException("服务器不存在");
        return new LaunchOptions
        {
            MemoryMb = config.MemoryMb,
            MemoryMinMb = config.MemoryMinMb,
            ExtraJavaArgs = [.. config.ExtraJavaArgs],
        };
    }

    public static void SaveLaunchOptions(string id, LaunchOptions options)
    {
        ArgumentNullException.ThrowIfNull(options);
        ValidateId(id);
        if (IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止再修改启动参数");
        }
        List<string> cleaned = CleanExtraArgs(options.ExtraJavaArgs);
        ValidateExtraArgs(cleaned);
        if (options.MemoryMb is < 0 or > 1048576)
        {
            throw new InvalidOperationException("最大内存取值非法（0 ~ 1048576 MB）");
        }
        if (options.MemoryMinMb is < 0 or > 1048576)
        {
            throw new InvalidOperationException("初始内存取值非法（0 ~ 1048576 MB）");
        }
        if (options.MemoryMinMb > 0 && options.MemoryMb > 0 && options.MemoryMinMb > options.MemoryMb)
        {
            throw new InvalidOperationException("初始内存不能大于最大内存");
        }

        string directory = ServerDirectory(id);
        ServerConfig config = LoadServerConfigFromDirectory(directory)
                              ?? throw new InvalidOperationException("服务器不存在");
        config.MemoryMb = options.MemoryMb;
        config.MemoryMinMb = options.MemoryMinMb;
        config.ExtraJavaArgs = cleaned;
        SaveServerConfigToDirectory(directory, config);
    }

    public static void SetJavaPath(string id, string javaPath)
    {
        ValidateId(id);
        if (IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止再修改 Java 路径");
        }

        string directory = ServerDirectory(id);
        ServerConfig config = LoadServerConfigFromDirectory(directory)
                              ?? throw new InvalidOperationException("服务器不存在");
        config.JavaPath = (javaPath ?? string.Empty).Trim();
        SaveServerConfigToDirectory(directory, config);
    }

    private static List<string> CleanExtraArgs(IEnumerable<string>? args)
    {
        List<string> result = [];
        if (args is null)
        {
            return result;
        }
        foreach (string arg in args)
        {
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }
            foreach (string field in arg.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries))
            {
                result.Add(field);
            }
        }
        return result;
    }

    private static void ValidateExtraArgs(IEnumerable<string> args)
    {
        foreach (string arg in args)
        {
            if (arg == "-jar" || arg.StartsWith('@'))
            {
                throw new InvalidOperationException($"额外参数不允许包含 \"{arg}\"（启动入口由启动器管理）");
            }
        }
    }

    public static int? RequiredJavaMajorVersion(string mcVersion)
    {
        (int major, int minor, int patch) = SplitVersionComponents(mcVersion);
        if (major < 0)
        {
            return null;
        }
        if (major == 1)
        {
            if (minor >= 21)
            {
                return 21;
            }
            if (minor == 20 && patch >= 5)
            {
                return 21;
            }
            if (minor == 20)
            {
                return 17;
            }
            if (minor >= 18)
            {
                return 17;
            }
            if (minor == 17)
            {
                return 16;
            }
            return 8;
        }
        return major >= 26 ? 25 : null;
    }

    private static (int Major, int Minor, int Patch) SplitVersionComponents(string version)
    {
        int major = -1, minor = -1, patch = -1;
        MatchCollection matches = DigitRunRegex.Matches(version ?? string.Empty);
        if (matches.Count > 0 && int.TryParse(matches[0].Value, out int value))
        {
            major = value;
        }
        if (matches.Count > 1 && int.TryParse(matches[1].Value, out value))
        {
            minor = value;
        }
        if (matches.Count > 2 && int.TryParse(matches[2].Value, out value))
        {
            patch = value;
        }
        return (major, minor, patch);
    }

    public static async Task StartAsync(string id, CancellationToken cancellationToken = default)
    {
        cancellationToken.ThrowIfCancellationRequested();
        ValidateId(id);
        string directory = ServerDirectory(id);
        ServerConfig config = LoadServerConfigFromDirectory(directory)
                              ?? throw new InvalidOperationException("读取服务器配置失败：server.json 不存在");
        RequireEulaAccepted(directory);

        ServerRuntime runtime = EnsureRuntime(id);
        TaskCompletionSource<bool>? previousExit;
        lock (runtime.Sync)
        {
            previousExit = runtime.ExitDone;
        }
        if (previousExit is not null)
        {
            await Task.WhenAny(previousExit.Task, Task.Delay(ExitWaitLimit, cancellationToken))
                .ConfigureAwait(false);
        }
        cancellationToken.ThrowIfCancellationRequested();

        CancellationTokenSource startCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        TaskCompletionSource<bool> exitSignal = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (runtime.Sync)
        {
            if (runtime.Status is StatusRunning or StatusStarting)
            {
                startCts.Dispose();
                throw new InvalidOperationException("服务器已在运行中");
            }
            if (runtime.Status is StatusStopping)
            {
                startCts.Dispose();
                throw new InvalidOperationException("服务器正在停止，请稍后再启动");
            }
            runtime.Status = StatusStarting;
            runtime.StopRequested = false;
            runtime.CancelStart = startCts;
            runtime.ExitDone = exitSignal;
        }

        Process? process = null;
        bool processStarted = false;
        try
        {
            try
            {
                RconConfiguration rcon = ServerProperties.EnsureRcon(directory);
                lock (runtime.Sync)
                {
                    runtime.Rcon = rcon;
                }
            }
            catch (Exception e)
            {
                LogWarn($"为服务器 {id} 写入 RCON 配置失败：{e.Message}（将退回 stdin 控制台路径）");
            }

            List<string> orphanNotes = OrphanCleaner.KillOrphanServerProcesses(directory);
            List<string> startupLogs = [];
            string java = await ResolveJavaAsync(config, startupLogs, startCts.Token).ConfigureAwait(false);
            List<string> arguments = BuildJavaArguments(config, directory);

            ProcessStartInfo startInfo = new()
            {
                FileName = java,
                WorkingDirectory = directory,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardInput = true,
                RedirectStandardOutput = true,
                RedirectStandardError = true,
                StandardInputEncoding = new UTF8Encoding(false),
                StandardOutputEncoding = Encoding.UTF8,
                StandardErrorEncoding = Encoding.UTF8,
            };
            foreach (string argument in arguments)
            {
                startInfo.ArgumentList.Add(argument);
            }

            process = new() { StartInfo = startInfo, EnableRaisingEvents = true };
            process.OutputDataReceived += (_, args) => OnProcessLine(id, runtime, args.Data);
            process.ErrorDataReceived += (_, args) => OnProcessLine(id, runtime, args.Data);

            lock (runtime.Sync)
            {
                // 与 StopAsync 共用临界区。停止要么取消尚未启动的任务，要么拿到已经发布的进程。
                startCts.Token.ThrowIfCancellationRequested();
                if (!process.Start())
                {
                    throw new InvalidOperationException("启动 Java 进程失败");
                }
                processStarted = true;

                long previousCursor = runtime.Cursor;
                List<string> initial = new(startupLogs.Count + orphanNotes.Count);
                initial.AddRange(startupLogs);
                initial.AddRange(orphanNotes);
                runtime.Process = process;
                runtime.Stdin = process.StandardInput;
                runtime.Pid = process.Id;
                runtime.Logs.Clear();
                runtime.Logs.AddRange(initial);
                runtime.Cursor = previousCursor + initial.Count;
                runtime.Players = 0;
                runtime.CpuPercent = 0;
                runtime.MemoryMb = 0;
                runtime.LastCpuTime = TimeSpan.Zero;
                runtime.LastCpuSampleAt = DateTime.UtcNow;
                runtime.Stdin.AutoFlush = true;
                process.BeginOutputReadLine();
                process.BeginErrorReadLine();
            }
            OrphanCleaner.WritePidFile(directory, process.Id);
            EnsurePlayerTicker();
            _ = AwaitExitAsync(id, runtime, process, exitSignal);
        }
        catch
        {
            if (processStarted)
            {
                lock (runtime.Sync)
                {
                    runtime.StopRequested = true;
                    runtime.Status = StatusStopping;
                }
                OrphanCleaner.KillProcessTree(process!);
                _ = AwaitExitAsync(id, runtime, process!, exitSignal);
            }
            else
            {
                process?.Dispose();
                lock (runtime.Sync)
                {
                    runtime.Status = StatusStopped;
                }
                exitSignal.TrySetResult(true);
            }
            throw;
        }
        finally
        {
            lock (runtime.Sync)
            {
                if (ReferenceEquals(runtime.CancelStart, startCts))
                {
                    runtime.CancelStart = null;
                }
            }
            startCts.Dispose();
        }
    }

    public static async Task StopAsync(string id, bool force = false)
    {
        if (!IsValidId(id))
        {
            return;
        }
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return;
        }

        StreamWriter? stdin;
        Process? process;
        Task? canceledStartup;
        lock (runtime.Sync)
        {
            bool active = runtime.Status is StatusRunning or StatusStarting or StatusStopping;
            if (!active)
            {
                return;
            }
            runtime.StopRequested = true;
            runtime.Status = StatusStopping;
            stdin = runtime.Stdin;
            process = runtime.Process;
            canceledStartup = null;
            if (process is null && runtime.CancelStart is { } cancelStart)
            {
                canceledStartup = runtime.ExitDone?.Task;
                cancelStart.Cancel();
            }
        }
        if (canceledStartup is not null)
        {
            await canceledStartup.ConfigureAwait(false);
            return;
        }

        if (force)
        {
            if (process is not null)
            {
                OrphanCleaner.KillProcessTree(process);
            }
            await WaitForExitAsync(runtime).ConfigureAwait(false);
            return;
        }

        if (stdin is not null)
        {
            try
            {
                await stdin.WriteAsync("stop\n").ConfigureAwait(false);
                await stdin.FlushAsync().ConfigureAwait(false);
            }
            catch (Exception)
            {
                // 管道已断说明进程正在退出，继续等状态收敛
            }
        }
        DateTime deadline = DateTime.UtcNow + StopGracePeriod;
        while (DateTime.UtcNow < deadline)
        {
            bool stopped;
            lock (runtime.Sync)
            {
                stopped = runtime.Status == StatusStopped;
                process = runtime.Process;
            }
            if (stopped)
            {
                return;
            }
            await Task.Delay(PidPollMilliseconds).ConfigureAwait(false);
        }

        if (process is not null)
        {
            OrphanCleaner.KillProcessTree(process);
        }
        await WaitForExitAsync(runtime).ConfigureAwait(false);
    }

    public static async Task RestartAsync(string id, CancellationToken cancellationToken = default)
    {
        if (!IsRunning(id))
        {
            throw new InvalidOperationException("服务器未在运行");
        }
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is not null)
        {
            lock (runtime.Sync)
            {
                runtime.StopRequested = true;
                runtime.RestartCount = 0;
            }
        }
        await StopAsync(id).ConfigureAwait(false);
        await StartAsync(id, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<string>> ShutdownAllAsync(TimeSpan timeout)
    {
        List<string> ids = [];
        lock (RuntimesLock)
        {
            foreach ((string id, ServerRuntime runtime) in Runtimes)
            {
                lock (runtime.Sync)
                {
                    if (runtime.Status is StatusRunning or StatusStarting)
                    {
                        ids.Add(id);
                    }
                }
            }
        }
        if (ids.Count == 0)
        {
            return [];
        }

        Task all = Task.WhenAll(ids.Select(id => StopAsync(id)));
        Task finished = await Task.WhenAny(all, Task.Delay(timeout)).ConfigureAwait(false);
        List<string> notes = [];
        if (finished == all)
        {
            foreach (string id in ids)
            {
                notes.Add($"已停止托管服务器 {id}");
            }
            return notes;
        }

        List<string> pending = [];
        foreach (string id in ids)
        {
            if (ServerProcessGone(id))
            {
                notes.Add($"已停止托管服务器 {id}");
                continue;
            }
            pending.Add(id);
        }
        foreach (string id in pending)
        {
            try
            {
                await StopAsync(id, true).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                LogWarn($"强杀托管服务器 {id} 失败：{e.Message}");
            }
        }

        DateTime deadline = DateTime.UtcNow + ForceStopWait;
        foreach (string id in pending)
        {
            bool gone = false;
            while (DateTime.UtcNow < deadline)
            {
                if (ServerProcessGone(id))
                {
                    gone = true;
                    break;
                }
                await Task.Delay(ProcessExitPollMilliseconds).ConfigureAwait(false);
            }
            if (gone)
            {
                notes.Add($"托管服务器 {id} 未在 {timeout.TotalSeconds:0} 秒内退出，已强制结束");
                continue;
            }
            LogError($"托管服务器 {id} 强杀后仍在运行，可能残留进程占用服务器目录，请在任务管理器里结束它");
            notes.Add($"托管服务器 {id} 强杀后仍未退出，请手动检查进程");
        }
        return notes;
    }

    private static bool ServerProcessGone(string id)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return true;
        }
        string status;
        Process? process;
        lock (runtime.Sync)
        {
            status = runtime.Status;
            process = runtime.Process;
        }
        if (status == StatusStopped)
        {
            return true;
        }
        if (process is null)
        {
            return true;
        }
        try
        {
            return process.HasExited;
        }
        catch (Exception)
        {
            return true;
        }
    }

    public static Task SendCommandAsync(string id, string command)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            throw new InvalidOperationException("服务器未运行");
        }
        // 取引用、判状态与实际写入必须同处临界区：AwaitExitAsync 会在锁内把 Stdin 置空并 Dispose，避免写到已释放的 writer 或并发写。
        lock (runtime.Sync)
        {
            SendConsoleCommandLocked(runtime, command);
        }
        return Task.CompletedTask;
    }

    internal static void SendConsoleCommandLocked(ServerRuntime runtime, string command)
    {
        StreamWriter? stdin = runtime.Stdin;
        if (stdin is null || runtime.Status is not (StatusRunning or StatusStarting))
        {
            throw new InvalidOperationException("服务器未运行");
        }
        stdin.Write(command.TrimEnd('\r', '\n') + "\n");
        stdin.Flush();
    }

    internal static async Task SendCommandAnyAsync(string id, string command)
    {
        try
        {
            await RunRconCommandAsync(id, command).ConfigureAwait(false);
        }
        catch (Exception)
        {
            await SendCommandAsync(id, command).ConfigureAwait(false);
        }
    }

    public static async Task<string> RunRconCommandAsync(string id, string command)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            throw new InvalidOperationException("服务器未在运行");
        }
        RconConfiguration rcon;
        bool running;
        lock (runtime.Sync)
        {
            rcon = runtime.Rcon;
            running = runtime.Status == StatusRunning;
        }
        if (!running)
        {
            throw new InvalidOperationException("服务器未在运行");
        }
        if (!rcon.Enabled)
        {
            throw new InvalidOperationException("该服务器未启用 RCON");
        }
        return await RconClient.ExecuteAsync(rcon.Port, rcon.Password, command).ConfigureAwait(false);
    }

    public static string GetStatus(string id)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return StatusStopped;
        }
        lock (runtime.Sync)
        {
            return runtime.Status;
        }
    }

    public static int GetPid(string id)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return 0;
        }
        lock (runtime.Sync)
        {
            return runtime.Pid;
        }
    }

    public static bool IsRunning(string id)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return false;
        }
        lock (runtime.Sync)
        {
            return runtime.Status is StatusRunning or StatusStarting or StatusStopping;
        }
    }

    public static ServerSnapshot Poll(string id, long cursor)
    {
        ServerSnapshot snapshot = new() { Status = StatusStopped, LogLines = [] };
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return snapshot;
        }

        SampleMetrics(runtime);

        lock (runtime.Sync)
        {
            snapshot.Status = runtime.Status;
            snapshot.Players = runtime.Players;
            snapshot.CpuPercent = runtime.CpuPercent;
            snapshot.MemoryMb = runtime.MemoryMb;
            if (runtime.Cursor > cursor)
            {
                int from = (int)(cursor - (runtime.Cursor - runtime.Logs.Count));
                if (from < 0)
                {
                    from = 0;
                }
                if (from < runtime.Logs.Count)
                {
                    snapshot.LogLines.AddRange(runtime.Logs.GetRange(from, runtime.Logs.Count - from));
                }
            }
            snapshot.NextCursor = runtime.Cursor;
        }
        return snapshot;
    }

    internal static void AppendConsole(string id, string line)
    {
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null)
        {
            return;
        }
        lock (runtime.Sync)
        {
            runtime.Cursor++;
            AppendLineLocked(runtime, line);
        }
    }

    internal static bool TryParsePlayerList(string response, out int players)
    {
        players = 0;
        Match match = ListResponseRegex.Match(response);
        return match.Success && int.TryParse(match.Groups[1].Value, out players);
    }

    internal static List<string> ParsePlayerListNames(string response)
    {
        List<string> names = [];
        Match match = ListResponseRegex.Match(response);
        if (!match.Success)
        {
            return names;
        }
        int index = response.IndexOf(':');
        if (index < 0)
        {
            return names;
        }
        foreach (string name in response[(index + 1)..].Split(','))
        {
            string trimmed = name.Trim();
            if (trimmed.Length > 0)
            {
                names.Add(trimmed);
            }
        }
        return names;
    }

    internal static void RequireEulaAccepted(string directory)
    {
        string path = Path.Combine(directory, "eula.txt");
        if (!File.Exists(path))
        {
            throw new InvalidOperationException(
                "服务器目录里没有 eula.txt：请到「文件」页新建该文件并写入 eula=true" +
                "（Minecraft EULA 需你本人同意，启动器不会代为确认）");
        }
        foreach (string line in File.ReadAllLines(path))
        {
            if (line.Trim().Equals("eula=true", StringComparison.OrdinalIgnoreCase))
            {
                return;
            }
        }
        throw new InvalidOperationException(
            "eula.txt 里不是 eula=true：请到「文件」页改成 eula=true 后再启动" +
            "（Minecraft EULA 需你本人同意，启动器不会代为确认）");
    }

    private static void WriteEula(string directory)
    {
        string content = $"# Accepted via Mofumofu at {DateTimeOffset.Now:yyyy-MM-ddTHH:mm:sszzz}\neula=true\n";
        File.WriteAllText(Path.Combine(directory, "eula.txt"), content);
    }

    private static void WriteInitialProperties(string directory, int port, int maxPlayers, string motd)
    {
        string content = $"server-port={port}\nmax-players={maxPlayers}\nmotd={SanitizePropertyValue(motd)}\n";
        File.WriteAllText(Path.Combine(directory, "server.properties"), content);
    }

    internal static string SanitizePropertyValue(string? value)
    {
        StringBuilder builder = new(value?.Length ?? 0);
        foreach (char character in value ?? string.Empty)
        {
            if (character is not ('\r' or '\n' or '\0'))
            {
                builder.Append(character);
            }
        }
        return builder.ToString();
    }

    /// <summary>level-name 会被直接当作世界/回滚目录，必须限制为单个合法目录名，防止越出服务器目录。</summary>
    internal static string SanitizeLevelName(string levelName)
    {
        if (string.IsNullOrWhiteSpace(levelName) || levelName == "." || levelName == ".." ||
            levelName.IndexOfAny(new[] { '/', '\\', ':' }) >= 0 ||
            levelName.Contains("..", StringComparison.Ordinal) ||
            levelName.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            return "world";
        }
        return levelName;
    }

    internal static string SanitizeServerName(string name)
    {
        StringBuilder builder = new();
        foreach (char character in (name ?? string.Empty).Trim())
        {
            builder.Append(character switch
            {
                '\\' or '/' or ':' or '*' or '?' or '"' or '<' or '>' or '|' => '_',
                _ => character,
            });
        }
        return builder.ToString().Trim(' ', '.');
    }

    private static string UniqueServerDirectory(string name)
    {
        if (!Directory.Exists(Path.Combine(ServerRootDirectory, name)))
        {
            return name;
        }
        for (int index = 1; ; index++)
        {
            string candidate = $"{name}-{index}";
            if (!Directory.Exists(Path.Combine(ServerRootDirectory, candidate)))
            {
                return candidate;
            }
        }
    }

    private static void TryRemoveDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory))
            {
                // 服务器目录（尤其是 world）里可能有用户/数据包留下的目录联接或符号链接：
                // 递归删除到联接点会中途失败并留下半删目录，这里只删链接本身，不触碰链接目标。
                SafeFileSystem.DeleteDirectoryTree(directory);
            }
        }
        catch (Exception e)
        {
            LogWarn($"删除服务器目录失败：{e.Message}");
        }
    }

    private static List<string> BuildJavaArguments(ServerConfig config, string directory)
    {
        List<string> arguments = [];
        if (config.MemoryMb > 0)
        {
            arguments.Add($"-Xmx{config.MemoryMb}M");
        }
        if (config.MemoryMinMb > 0)
        {
            arguments.Add($"-Xms{config.MemoryMinMb}M");
        }
        arguments.AddRange(config.ExtraJavaArgs);

        if (config.Core == CoreNeoForge)
        {
            if (string.IsNullOrWhiteSpace(config.CoreVersion))
            {
                throw new InvalidOperationException("缺少 NeoForge 版本信息，请重新创建服务器");
            }
            string relative = Path.Combine("libraries", "net", "neoforged", "neoforge",
                config.CoreVersion, "win_args.txt");
            if (!File.Exists(Path.Combine(directory, relative)))
            {
                relative = Path.Combine("libraries", "net", "neoforged", "neoforge",
                    config.CoreVersion, "unix_args.txt");
            }
            if (!File.Exists(Path.Combine(directory, relative)))
            {
                throw new InvalidOperationException("缺少 NeoForge 启动参数文件，请重新创建服务器");
            }
            arguments.Add("@" + relative.Replace('\\', '/'));
            return arguments;
        }

        string jar = config.Core switch
        {
            CoreVanilla => "server.jar",
            CorePaper => ResolvePaperJarName(directory),
            CoreFabric => "fabric-server.jar",
            _ => throw new InvalidOperationException($"不支持的服务器核心：{config.Core}"),
        };
        arguments.Add("-jar");
        arguments.Add(jar);
        arguments.Add("nogui");
        return arguments;
    }

    private static string ResolvePaperJarName(string directory)
    {
        string legacy = Path.Combine(directory, "paper.jar");
        if (File.Exists(legacy)) return "paper.jar";

        string? candidate = Directory.EnumerateFiles(directory, "paper*.jar")
            .OrderByDescending(path => new FileInfo(path).Length)
            .FirstOrDefault();
        return candidate is null ? "paper.jar" : Path.GetFileName(candidate);
    }

    private static async Task<string> ResolveJavaAsync(
        ServerConfig config, List<string> startupLogs, CancellationToken cancellationToken)
    {
        int? required = RequiredJavaMajorVersion(config.McVersion);
        string timestamp = DateTime.Now.ToString("HH:mm:ss");

        // 复用启动器同一套 Java 探测：已保存的 Java 列表、启动器安装的 runtime 目录、
        // 环境变量 / 注册表都会参与扫描，避免在「下载 → Java」装好运行时后服务器仍识别不到。
        string runtimeDirectory = JavaDownload.GetRuntimeDirectory(YamlRead.GameDirectory);
        string? java = await JavaPathSearch
            .FindJavaExecutableAsync(config.JavaPath, required, runtimeDirectory, cancellationToken)
            .ConfigureAwait(false);
        if (java is not null)
        {
            int? major = await JavaPathSearch.DetectMajorVersionAsync(java, cancellationToken).ConfigureAwait(false);
            startupLogs.Add($"[{timestamp}] 使用 Java {major?.ToString() ?? "?"}：{java}");
            return java;
        }

        IReadOnlyList<JavaRuntime> detected = await JavaPathSearch
            .FindAllJavaAsync(runtimeDirectory, cancellationToken)
            .ConfigureAwait(false);
        foreach (JavaRuntime runtime in detected)
        {
            startupLogs.Add(
                $"[{timestamp}] 已检测到 Java {runtime.MajorVersion?.ToString() ?? "?"}：{runtime.JavaPath}");
        }

        string available = detected.Count == 0
            ? "未检测到任何 Java"
            : "已检测到 " + string.Join("、", detected
                .Select(runtime => runtime.MajorVersion is int major ? $"Java {major}" : "未知版本")
                .Distinct());
        throw new InvalidOperationException(required is null
            ? $"没有找到可用的 Java 运行时（{available}），请到「下载 → Java」安装"
            : $"没有找到满足 Java {required} 的运行时（Minecraft {config.McVersion}，{available}）。请到「下载 → Java」安装 Java {required}");
    }

    private static void OnProcessLine(string id, ServerRuntime runtime, string? line)
    {
        if (line is null)
        {
            return;
        }
        lock (runtime.Sync)
        {
            runtime.Cursor++;
            AppendLineLocked(runtime, line);
            if (runtime.Status == StatusStarting && line.Contains("Done (", StringComparison.Ordinal))
            {
                runtime.Status = StatusRunning;
            }
            if (TryParsePlayerList(line, out int players))
            {
                runtime.Players = players;
            }
        }
        try
        {
            ConsoleLine?.Invoke(id, line);
        }
        catch (Exception)
        {
        }
    }

    private static void AppendLineLocked(ServerRuntime runtime, string line)
    {
        runtime.Logs.Add(line);
        int overflow = runtime.Logs.Count - ConsoleCapacity;
        if (overflow > 0)
        {
            runtime.Logs.RemoveRange(0, overflow);
        }
    }

    private static async Task AwaitExitAsync(
        string id, ServerRuntime runtime, Process process, TaskCompletionSource<bool> exitSignal)
    {
        int exitCode = -1;
        try
        {
            await process.WaitForExitAsync().ConfigureAwait(false);
            exitCode = process.ExitCode;
        }
        catch (Exception)
        {
        }

        bool userRequested;
        lock (runtime.Sync)
        {
            runtime.Status = StatusStopped;
            runtime.Players = 0;
            runtime.Stdin = null;
            runtime.Process = null;
            runtime.Pid = 0;
            runtime.Cursor++;
            string detail = exitCode == 0
                ? $"服务器进程已退出"
                : $"服务器进程已退出：exit code {exitCode}";
            AppendLineLocked(runtime, $"[{DateTime.Now:HH:mm:ss}] {detail}");
            userRequested = runtime.StopRequested;
            runtime.StopRequested = false;
        }
        try
        {
            process.Dispose();
        }
        catch (Exception)
        {
        }
        OrphanCleaner.RemovePidFile(ServerDirectory(id));
        exitSignal.TrySetResult(true);

        if (!userRequested)
        {
            await MaybeAutoRestartAsync(id, exitCode).ConfigureAwait(false);
        }
    }

    private static async Task MaybeAutoRestartAsync(string id, int exitCode)
    {
        ServerConfig? config = LoadServerConfigFromDirectory(ServerDirectory(id));
        ServerRuntime? runtime = FindRuntime(id);
        if (runtime is null || config is null || !config.AutoRestart)
        {
            return;
        }

        bool overLimit;
        lock (runtime.Sync)
        {
            DateTime now = DateTime.UtcNow;
            if (runtime.LastRestart < now - AutoRestartReset)
            {
                runtime.RestartCount = 0;
            }
            if (runtime.RestartCount >= MaxAutoRestarts)
            {
                runtime.Cursor++;
                AppendLineLocked(runtime,
                    $"[{DateTime.Now:HH:mm:ss}] 已达自动重启上限（{MaxAutoRestarts} 次 / {AutoRestartReset.TotalMinutes:0} 分钟），不再重启：请检查崩溃原因");
                overLimit = true;
            }
            else
            {
                runtime.RestartCount++;
                runtime.LastRestart = now;
                int attempt = runtime.RestartCount;
                runtime.Cursor++;
                AppendLineLocked(runtime,
                    $"[{DateTime.Now:HH:mm:ss}] 检测到异常退出（exit code {exitCode}），{AutoRestartDelay.TotalSeconds:0} 秒后自动重启（第 {attempt}/{MaxAutoRestarts} 次）");
                overLimit = false;
            }
        }
        if (overLimit)
        {
            return;
        }

        DateTime deadline = DateTime.UtcNow + AutoRestartDelay;
        while (DateTime.UtcNow < deadline)
        {
            TimeSpan remaining = deadline - DateTime.UtcNow;
            TimeSpan delay = remaining < TimeSpan.FromMilliseconds(250)
                ? remaining
                : TimeSpan.FromMilliseconds(250);
            await Task.Delay(delay).ConfigureAwait(false);
            lock (runtime.Sync)
            {
                if (runtime.Status != StatusStopped)
                {
                    runtime.Cursor++;
                    AppendLineLocked(runtime,
                        $"[{DateTime.Now:HH:mm:ss}] 检测到手动操作，取消本次自动重启。");
                    return;
                }
            }
        }

        try
        {
            await StartAsync(id).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            LogWarn($"自动重启 {id} 失败：{e.Message}");
            AppendConsole(id, $"[{DateTime.Now:HH:mm:ss}] 自动重启失败：{e.Message}（可手动点启动重试）");
        }
    }

    private static async Task WaitForExitAsync(ServerRuntime runtime)
    {
        TaskCompletionSource<bool>? exitSignal;
        lock (runtime.Sync)
        {
            exitSignal = runtime.ExitDone;
        }
        if (exitSignal is null)
        {
            return;
        }
        await Task.WhenAny(exitSignal.Task, Task.Delay(ExitWaitLimit)).ConfigureAwait(false);
    }

    private static void SampleMetrics(ServerRuntime runtime)
    {
        Process? process;
        lock (runtime.Sync)
        {
            process = runtime.Process;
        }
        if (process is null)
        {
            return;
        }
        try
        {
            if (process.HasExited)
            {
                return;
            }
            TimeSpan cpuTime = process.TotalProcessorTime;
            long workingSet = process.WorkingSet64;
            DateTime now = DateTime.UtcNow;
            lock (runtime.Sync)
            {
                double elapsedMs = (now - runtime.LastCpuSampleAt).TotalMilliseconds;
                double cpuMs = (cpuTime - runtime.LastCpuTime).TotalMilliseconds;
                runtime.CpuPercent = elapsedMs > 0
                    ? Math.Clamp(cpuMs / elapsedMs / Environment.ProcessorCount * 100.0, 0, 100)
                    : 0;
                runtime.LastCpuTime = cpuTime;
                runtime.LastCpuSampleAt = now;
                runtime.MemoryMb = workingSet / 1024.0 / 1024.0;
            }
        }
        catch (Exception)
        {
        }
    }

    private static void EnsurePlayerTicker()
    {
        lock (TickerLock)
        {
            if (_playerTicker is not null)
            {
                return;
            }
            _lifetime ??= new CancellationTokenSource();
            _playerTicker = Task.Run(async () =>
            {
                using PeriodicTimer timer = new(PlayerListPeriod);
                try
                {
                    while (await timer.WaitForNextTickAsync(_lifetime.Token).ConfigureAwait(false))
                    {
                        List<ServerRuntime> states;
                        lock (RuntimesLock)
                        {
                            states = [.. Runtimes.Values];
                        }
                        foreach (ServerRuntime runtime in states)
                        {
                            await RefreshPlayersAsync(runtime).ConfigureAwait(false);
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                }
            });
        }
    }

    private static async Task RefreshPlayersAsync(ServerRuntime runtime)
    {
        bool running;
        StreamWriter? stdin;
        RconConfiguration rcon;
        lock (runtime.Sync)
        {
            running = runtime.Status == StatusRunning;
            stdin = runtime.Stdin;
            rcon = runtime.Rcon;
        }
        if (!running)
        {
            return;
        }

        if (rcon.Enabled)
        {
            try
            {
                string response = await RconClient.ExecuteAsync(rcon.Port, rcon.Password, "list")
                    .ConfigureAwait(false);
                if (TryParsePlayerList(response, out int players))
                {
                    lock (runtime.Sync)
                    {
                        runtime.Players = players;
                    }
                    return;
                }
            }
            catch (Exception)
            {
                // RCON 不可用（未监听/密码被改）时静默退回 stdin
            }
        }

        if (stdin is not null)
        {
            try
            {
                // 与 SendCommandAsync / AwaitExitAsync 串行化：锁内复核 Stdin 后再同步写入，避免写已释放的 writer 或并发写。
                lock (runtime.Sync)
                {
                    StreamWriter? current = runtime.Stdin;
                    if (current is not null)
                    {
                        current.Write("list\n");
                        current.Flush();
                    }
                }
            }
            catch (Exception)
            {
            }
        }
    }

    internal static ServerRuntime EnsureRuntime(string id)
    {
        lock (RuntimesLock)
        {
            if (!Runtimes.TryGetValue(id, out ServerRuntime? runtime))
            {
                runtime = new ServerRuntime();
                Runtimes[id] = runtime;
            }
            return runtime;
        }
    }

    internal static ServerRuntime? FindRuntime(string id)
    {
        lock (RuntimesLock)
        {
            return Runtimes.TryGetValue(id, out ServerRuntime? runtime) ? runtime : null;
        }
    }

    internal static void LogWarn(string message) => Debug.WriteLine("[Server][WARN] " + message);

    internal static void LogError(string message) => Debug.WriteLine("[Server][ERROR] " + message);

    internal sealed class ServerRuntime
    {
        public readonly object Sync = new();
        public readonly SemaphoreSlim BackupGate = new(1, 1);
        public Process? Process;
        public StreamWriter? Stdin;
        public string Status = StatusStopped;
        public readonly List<string> Logs = new();
        public long Cursor;
        public int Players;
        public double CpuPercent;
        public double MemoryMb;
        public TimeSpan LastCpuTime;
        public DateTime LastCpuSampleAt = DateTime.UtcNow;
        public CancellationTokenSource? CancelStart;
        public RconConfiguration Rcon = new();
        public bool StopRequested;
        public TaskCompletionSource<bool>? ExitDone;
        public int RestartCount;
        public DateTime LastRestart;
        public int Pid;
    }
}

public class ServerConfig
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("core")] public string Core { get; set; } = string.Empty;
    [JsonPropertyName("coreVersion")] public string CoreVersion { get; set; } = string.Empty;
    [JsonPropertyName("mcVersion")] public string McVersion { get; set; } = string.Empty;
    [JsonPropertyName("port")] public int Port { get; set; }
    [JsonPropertyName("maxPlayers")] public int MaxPlayers { get; set; }
    [JsonPropertyName("javaPath")] public string JavaPath { get; set; } = string.Empty;
    [JsonPropertyName("memoryMB")] public int MemoryMb { get; set; }
    [JsonPropertyName("memoryMinMB")] public int MemoryMinMb { get; set; }
    [JsonPropertyName("extraJavaArgs")] public List<string> ExtraJavaArgs { get; set; } = [];
    [JsonPropertyName("autoRestart")] public bool AutoRestart { get; set; }
}

public class ServerInfo
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Core { get; set; } = string.Empty;
    public string CoreVersion { get; set; } = string.Empty;
    public string McVersion { get; set; } = string.Empty;
    public int Port { get; set; }
    public int MaxPlayers { get; set; }
    public string Status { get; set; } = ServerManage.StatusStopped;
    public int Players { get; set; }
}

public class CreateOptions
{
    public string Name { get; set; } = string.Empty;
    public string Core { get; set; } = ServerManage.CoreVanilla;
    public string McVersion { get; set; } = string.Empty;
    public string CoreVersion { get; set; } = string.Empty;
    public int Port { get; set; }
    public int MaxPlayers { get; set; }
    public string JavaPath { get; set; } = string.Empty;
    public bool AcceptEula { get; set; }
}

public class LaunchOptions
{
    public int MemoryMb { get; set; }
    public int MemoryMinMb { get; set; }
    public List<string> ExtraJavaArgs { get; set; } = [];
}

public class ServerProperty
{
    public string Key { get; set; } = string.Empty;
    public string Value { get; set; } = string.Empty;
}

public class ServerSnapshot
{
    public string Status { get; set; } = ServerManage.StatusStopped;
    public int Players { get; set; }
    public double CpuPercent { get; set; }
    public double MemoryMb { get; set; }
    public List<string> LogLines { get; set; } = [];
    public long NextCursor { get; set; }
}

public class RconConfiguration
{
    public bool Enabled { get; set; }
    public int Port { get; set; } = 25575;
    public string Password { get; set; } = string.Empty;
}

internal static class ServerJson
{
    public static readonly JsonSerializerOptions Options = new()
    {
        WriteIndented = true,
        PropertyNameCaseInsensitive = true,
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };
}

public static class ServerProperties
{
    public static IReadOnlyList<ServerProperty> Get(string id)
    {
        ServerManage.ValidateId(id);
        return GetValues(ServerManage.ServerDirectory(id));
    }

    public static void Set(string id, IEnumerable<ServerProperty> properties)
    {
        ArgumentNullException.ThrowIfNull(properties);
        ServerManage.ValidateId(id);
        string directory = ServerManage.ServerDirectory(id);
        if (ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止再修改配置");
        }
        List<PropertyLine> lines = LoadLines(directory);
        ApplyUpdates(directory, lines, [.. properties]);
    }

    internal static List<ServerProperty> GetValuesOrEmpty(string directory)
    {
        List<ServerProperty> result = [];
        List<PropertyLine> lines;
        try
        {
            lines = LoadLines(directory);
        }
        catch (Exception)
        {
            return result;
        }
        foreach (PropertyLine line in lines)
        {
            if (!string.IsNullOrEmpty(line.Key))
            {
                result.Add(new ServerProperty { Key = line.Key, Value = line.Value });
            }
        }
        return result;
    }

    internal static List<ServerProperty> GetValues(string directory)
    {
        return GetValuesOrEmpty(directory);
    }

    internal static RconConfiguration ReadRcon(string directory)
    {
        Dictionary<string, string> values;
        try
        {
            values = CollectValues(LoadLines(directory));
        }
        catch (Exception)
        {
            return new RconConfiguration();
        }
        if (!values.TryGetValue("enable-rcon", out string? enabled) ||
            !string.Equals(enabled.Trim(), "true", StringComparison.OrdinalIgnoreCase))
        {
            return new RconConfiguration();
        }
        int port = 25575;
        if (values.TryGetValue("rcon.port", out string? portText) &&
            int.TryParse(portText.Trim(), out int parsed) && parsed > 0 && parsed <= 65535)
        {
            port = parsed;
        }
        if (!values.TryGetValue("rcon.password", out string? password) ||
            string.IsNullOrWhiteSpace(password))
        {
            return new RconConfiguration();
        }
        return new RconConfiguration { Enabled = true, Port = port, Password = password.Trim() };
    }

    internal static RconConfiguration EnsureRcon(string directory)
    {
        List<PropertyLine> lines = LoadLines(directory);
        Dictionary<string, string> values = CollectValues(lines);
        string password = values.TryGetValue("rcon.password", out string? existing)
            ? existing.Trim()
            : string.Empty;
        if (password.Length == 0)
        {
            password = GenerateRconPassword();
        }
        int port = 25575;
        if (values.TryGetValue("rcon.port", out string? portText) &&
            int.TryParse(portText.Trim(), out int parsed) && parsed > 0 && parsed <= 65535)
        {
            port = parsed;
        }

        List<ServerProperty> updates =
        [
            new() { Key = "enable-rcon", Value = "true" },
            new() { Key = "rcon.port", Value = port.ToString() },
            new() { Key = "rcon.password", Value = password },
        ];
        bool changed = updates.Any(update =>
            !string.Equals(values.TryGetValue(update.Key, out string? current) ? current.Trim() : string.Empty,
                update.Value, StringComparison.Ordinal));
        if (changed)
        {
            ApplyUpdates(directory, lines, updates);
        }
        return new RconConfiguration { Enabled = true, Port = port, Password = password };
    }

    internal static void WriteUpdates(string directory, IReadOnlyList<ServerProperty> updates)
    {
        ApplyUpdates(directory, LoadLines(directory), updates);
    }

    private static Dictionary<string, string> CollectValues(IEnumerable<PropertyLine> lines)
    {
        Dictionary<string, string> values = new(StringComparer.Ordinal);
        foreach (PropertyLine line in lines)
        {
            if (!string.IsNullOrEmpty(line.Key))
            {
                values[line.Key] = line.Value;
            }
        }
        return values;
    }

    private static List<PropertyLine> LoadLines(string directory)
    {
        string path = Path.Combine(directory, "server.properties");
        if (!File.Exists(path))
        {
            throw new InvalidOperationException("server.properties 不存在（先启动一次服务器后重试）");
        }
        List<PropertyLine> lines = [];
        foreach (string raw in File.ReadAllLines(path))
        {
            string text = raw.Trim();
            if (text.Length == 0 || text.StartsWith('#'))
            {
                lines.Add(new PropertyLine { Comment = raw });
                continue;
            }
            // 用原始行而不是 Trim 后的行切分值：值末尾的空格可能有意义，重写配置时不能悄悄丢掉。
            int index = raw.IndexOf('=');
            if (index < 0)
            {
                lines.Add(new PropertyLine { Comment = raw });
                continue;
            }
            string key = raw[..index].Trim();
            if (key.Length == 0)
            {
                lines.Add(new PropertyLine { Comment = raw });
                continue;
            }
            lines.Add(new PropertyLine
            {
                Key = key,
                Value = raw[(index + 1)..],
            });
        }
        return lines;
    }

    private static void ApplyUpdates(string directory, List<PropertyLine> lines,
        IReadOnlyList<ServerProperty> updates)
    {
        Dictionary<string, string> wanted = new(StringComparer.Ordinal);
        foreach (ServerProperty property in updates)
        {
            if (string.IsNullOrEmpty(property.Key))
            {
                continue;
            }
            // 键直接写进 server.properties 的 "键=值" 行：换行 / '=' / 首尾空白都会破坏文件结构或被静默丢弃。
            if (!string.Equals(property.Key, property.Key.Trim(), StringComparison.Ordinal) ||
                property.Key.IndexOfAny(new[] { '=', '\r', '\n', '\0' }) >= 0)
            {
                throw new InvalidOperationException($"配置键不合法：\"{property.Key}\"");
            }
            wanted[property.Key] = property.Value;
        }
        HashSet<string> seen = new(StringComparer.Ordinal);
        StringBuilder builder = new();
        foreach (PropertyLine line in lines)
        {
            if (string.IsNullOrEmpty(line.Key))
            {
                builder.Append(line.Comment).Append('\n');
                continue;
            }
            seen.Add(line.Key);
            string value = wanted.TryGetValue(line.Key, out string? updated) ? updated : line.Value;
            builder.Append(line.Key).Append('=').Append(ServerManage.SanitizePropertyValue(value)).Append('\n');
        }
        foreach (ServerProperty property in updates)
        {
            if (!string.IsNullOrEmpty(property.Key) && seen.Add(property.Key))
            {
                builder.Append(property.Key).Append('=').Append(ServerManage.SanitizePropertyValue(property.Value)).Append('\n');
            }
        }
        File.WriteAllText(Path.Combine(directory, "server.properties"), builder.ToString());
    }

    private static string GenerateRconPassword()
    {
        const string alphabet = "ABCDEFGHIJKLMNOPQRSTUVWXYZabcdefghijklmnopqrstuvwxyz0123456789";
        byte[] buffer = RandomNumberGenerator.GetBytes(24);
        char[] chars = new char[buffer.Length];
        for (int index = 0; index < buffer.Length; index++)
        {
            chars[index] = alphabet[buffer[index] % alphabet.Length];
        }
        return new string(chars);
    }

    private sealed class PropertyLine
    {
        public string Comment = string.Empty;
        public string Key = string.Empty;
        public string Value = string.Empty;
    }
}

/// <summary>Source RCON：小端序 int32 长度 + 请求 id（鉴权失败回 -1）+ 类型（3=鉴权 2=指令 0=响应）。</summary>
public sealed class RconClient : IDisposable
{
    private const int TypeResponse = 0;
    private const int TypeCommand = 2;
    private const int TypeAuth = 3;
    private const int AuthFailedRequestId = -1;
    private const int PacketLimit = 4096;
    private const int MaxResponsePackets = 128;
    private const int MaxResponseLength = 1 << 20;

    private static readonly TimeSpan DialTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan CommandTimeout = TimeSpan.FromSeconds(8);

    private readonly TcpClient _client;
    private readonly NetworkStream _stream;
    private int _requestId;

    private RconClient(TcpClient client, NetworkStream stream)
    {
        _client = client;
        _stream = stream;
    }

    public static async Task<RconClient> ConnectAsync(
        string host, int port, string password, CancellationToken cancellationToken = default)
    {
        TcpClient client = new();
        try
        {
            using CancellationTokenSource dialCts = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            dialCts.CancelAfter(DialTimeout);
            await client.ConnectAsync(host, port, dialCts.Token).ConfigureAwait(false);
            NetworkStream stream = client.GetStream();
            RconClient rcon = new(client, stream);
            await rcon.AuthenticateAsync(password, cancellationToken).ConfigureAwait(false);
            return rcon;
        }
        catch (Exception)
        {
            client.Dispose();
            throw;
        }
    }

    public static async Task<string> ExecuteAsync(
        int port, string password, string command, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(password))
        {
            throw new InvalidOperationException("未配置 RCON 密码");
        }
        using RconClient client = await ConnectAsync("127.0.0.1", port, password, cancellationToken)
            .ConfigureAwait(false);
        return await client.CommandAsync(command, cancellationToken).ConfigureAwait(false);
    }

    private async Task AuthenticateAsync(string password, CancellationToken cancellationToken)
    {
        await WritePacketAsync(TypeAuth, password, cancellationToken).ConfigureAwait(false);
        (int requestId, _, _) = await ReadPacketAsync(cancellationToken).ConfigureAwait(false);
        if (requestId == AuthFailedRequestId)
        {
            throw new InvalidOperationException("RCON 密码不正确");
        }
    }

    public async Task<string> CommandAsync(string command, CancellationToken cancellationToken = default)
    {
        await WritePacketAsync(TypeCommand, command, cancellationToken).ConfigureAwait(false);
        StringBuilder builder = new();
        int packets = 0;
        while (true)
        {
            (_, int type, string body) = await ReadPacketAsync(cancellationToken).ConfigureAwait(false);
            builder.Append(body);
            if (++packets >= MaxResponsePackets || builder.Length > MaxResponseLength)
            {
                throw new InvalidOperationException("RCON 响应过长");
            }
            if (type != TypeResponse || body.Length < PacketLimit - 16)
            {
                break;
            }
        }
        return builder.ToString();
    }

    private async Task WritePacketAsync(int type, string body, CancellationToken cancellationToken)
    {
        _requestId++;
        byte[] bodyBytes = Encoding.UTF8.GetBytes(body ?? string.Empty);
        // RCON 输入长度上限：单包正文不得超过 PacketLimit，避免构造超长报文与无界分配
        if (bodyBytes.Length > PacketLimit - 16)
        {
            throw new InvalidOperationException("RCON 输入超过长度上限");
        }
        byte[] payload = new byte[12 + bodyBytes.Length + 2];
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(0, 4), bodyBytes.Length + 10);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(4, 4), _requestId);
        BinaryPrimitives.WriteInt32LittleEndian(payload.AsSpan(8, 4), type);
        bodyBytes.CopyTo(payload, 12);
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);
        await _stream.WriteAsync(payload, timeout.Token).ConfigureAwait(false);
        await _stream.FlushAsync(timeout.Token).ConfigureAwait(false);
    }

    private async Task<(int RequestId, int Type, string Body)> ReadPacketAsync(
        CancellationToken cancellationToken)
    {
        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(CommandTimeout);

        byte[] header = new byte[4];
        await _stream.ReadExactlyAsync(header, timeout.Token).ConfigureAwait(false);
        int length = BinaryPrimitives.ReadInt32LittleEndian(header);
        if (length < 10 || length > PacketLimit)
        {
            throw new InvalidOperationException($"RCON 报文长度异常：{length}");
        }
        byte[] payload = new byte[length];
        await _stream.ReadExactlyAsync(payload, timeout.Token).ConfigureAwait(false);
        int requestId = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(0, 4));
        int type = BinaryPrimitives.ReadInt32LittleEndian(payload.AsSpan(4, 4));
        string body = Encoding.UTF8.GetString(payload, 8, payload.Length - 8).TrimEnd('\0');
        return (requestId, type, body);
    }

    public void Dispose()
    {
        try
        {
            _stream.Dispose();
        }
        catch (Exception)
        {
        }
        _client.Dispose();
    }
}

public class WhitelistEntry
{
    [JsonPropertyName("uuid")] public string Uuid { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
}

public class OpEntry
{
    [JsonPropertyName("uuid")] public string Uuid { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("level")] public int Level { get; set; }
    [JsonPropertyName("bypassesPlayerLimit")] public bool BypassesPlayerLimit { get; set; }
}

public class BannedPlayerEntry
{
    [JsonPropertyName("uuid")] public string Uuid { get; set; } = string.Empty;
    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
    [JsonPropertyName("created")] public string Created { get; set; } = string.Empty;
    [JsonPropertyName("source")] public string Source { get; set; } = string.Empty;
    [JsonPropertyName("expires")] public string Expires { get; set; } = string.Empty;
    [JsonPropertyName("reason")] public string Reason { get; set; } = string.Empty;
}

public class ServerPlayerSummary
{
    public List<string> Online { get; set; } = [];
    public bool WhitelistEnabled { get; set; }
    public List<WhitelistEntry> Whitelist { get; set; } = [];
    public List<OpEntry> Ops { get; set; } = [];
    public List<BannedPlayerEntry> Banned { get; set; } = [];
    public bool Running { get; set; }
}

public static class ServerPlayers
{
    private const string WhitelistFileName = "whitelist.json";
    private const string OpsFileName = "ops.json";
    private const string BannedFileName = "banned-players.json";

    private static readonly Regex PlayerNamePattern = new(@"^[A-Za-z0-9_]{1,16}$", RegexOptions.Compiled);

    public static ServerPlayerSummary Get(string id)
    {
        if (!ServerManage.IsValidId(id))
        {
            return new ServerPlayerSummary();
        }
        string directory = ServerManage.ServerDirectory(id);
        ServerPlayerSummary result = new()
        {
            Online = OnlinePlayerNames(id),
            Whitelist = ReadPlayersFile<WhitelistEntry>(Path.Combine(directory, WhitelistFileName)),
            Ops = ReadPlayersFile<OpEntry>(Path.Combine(directory, OpsFileName)),
            Banned = ReadPlayersFile<BannedPlayerEntry>(Path.Combine(directory, BannedFileName)),
            Running = ServerManage.IsRunning(id),
        };
        foreach (ServerProperty property in ServerProperties.GetValuesOrEmpty(directory))
        {
            if (property.Key == "white-list")
            {
                result.WhitelistEnabled = string.Equals(property.Value.Trim(), "true",
                    StringComparison.OrdinalIgnoreCase);
            }
        }
        result.Online.Sort(StringComparer.Ordinal);
        return result;
    }

    public static void SaveWhitelist(string id, IEnumerable<WhitelistEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        List<WhitelistEntry> normalized = [];
        foreach (WhitelistEntry entry in entries)
        {
            string name;
            try
            {
                name = NormalizePlayerName(entry.Name);
            }
            catch (InvalidOperationException)
            {
                continue;
            }
            normalized.Add(new WhitelistEntry
            {
                Uuid = ResolveEntryUuid(entry.Uuid, name),
                Name = name,
            });
        }
        WritePlayersEntries(id, WhitelistFileName, normalized);
    }

    public static void SaveOps(string id, IEnumerable<OpEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        List<OpEntry> normalized = [];
        foreach (OpEntry entry in entries)
        {
            string name = NormalizePlayerName(entry.Name);
            int level = entry.Level < 1 ? 4 : entry.Level > 4 ? 4 : entry.Level;
            normalized.Add(new OpEntry
            {
                Uuid = ResolveEntryUuid(entry.Uuid, name),
                Name = name,
                Level = level,
                BypassesPlayerLimit = entry.BypassesPlayerLimit,
            });
        }
        WritePlayersEntries(id, OpsFileName, normalized);
    }

    public static void SaveBanned(string id, IEnumerable<BannedPlayerEntry> entries)
    {
        ArgumentNullException.ThrowIfNull(entries);
        List<BannedPlayerEntry> normalized = [];
        foreach (BannedPlayerEntry entry in entries)
        {
            string name = NormalizePlayerName(entry.Name);
            normalized.Add(new BannedPlayerEntry
            {
                Name = name,
                Uuid = ResolveEntryUuid(entry.Uuid, name),
                Created = string.IsNullOrWhiteSpace(entry.Created) ? "1970-01-01 00:00:00 +0000" : entry.Created,
                Source = string.IsNullOrWhiteSpace(entry.Source) ? "Mofumofu" : entry.Source,
                Expires = string.IsNullOrWhiteSpace(entry.Expires) ? "forever" : entry.Expires,
                Reason = string.IsNullOrWhiteSpace(entry.Reason) ? "Banned by an operator." : entry.Reason,
            });
        }
        WritePlayersEntries(id, BannedFileName, normalized);
    }

    public static void SetWhitelistEnabled(string id, bool enabled)
    {
        ServerProperties.Set(id,
            [new ServerProperty { Key = "white-list", Value = enabled ? "true" : "false" }]);
    }

    public static async Task RunCommandAsync(string id, string command)
    {
        if (string.IsNullOrWhiteSpace(command))
        {
            throw new InvalidOperationException("指令为空");
        }
        if (!ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException("服务器未在运行；请先启动，或直接编辑下方的名单");
        }
        await ServerManage.SendCommandAnyAsync(id, command).ConfigureAwait(false);
    }

    private static List<string> OnlinePlayerNames(string id)
    {
        ServerManage.ServerRuntime? runtime = ServerManage.FindRuntime(id);
        if (runtime is null)
        {
            return [];
        }
        RconConfiguration rcon;
        bool running;
        lock (runtime.Sync)
        {
            running = runtime.Status == ServerManage.StatusRunning;
            rcon = runtime.Rcon;
        }
        if (!running || !rcon.Enabled)
        {
            return [];
        }
        try
        {
            string response = RconClient.ExecuteAsync(rcon.Port, rcon.Password, "list")
                .GetAwaiter().GetResult();
            return ServerManage.ParsePlayerListNames(response);
        }
        catch (Exception)
        {
            return [];
        }
    }

    private static List<T> ReadPlayersFile<T>(string path)
    {
        List<T> result = [];
        if (!File.Exists(path))
        {
            return result;
        }
        try
        {
            List<T>? entries = JsonSerializer.Deserialize<List<T>>(File.ReadAllText(path), ServerJson.Options);
            return entries ?? result;
        }
        catch (Exception)
        {
            return result;
        }
    }

    private static void WritePlayersEntries<T>(string id, string fileName, List<T> entries)
    {
        ServerManage.ValidateId(id);
        if (ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException(
                "服务器运行中：请用指令修改（启动器会自动改走 RCON / 控制台），停止后再改文件");
        }
        string payload = JsonSerializer.Serialize(entries, ServerJson.Options) + "\n";
        File.WriteAllText(Path.Combine(ServerManage.ServerDirectory(id), fileName), payload);
    }

    private static string NormalizePlayerName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (!PlayerNamePattern.IsMatch(trimmed))
        {
            throw new InvalidOperationException($"玩家名不合法：\"{name}\"（1–16 位字母、数字或下划线）");
        }
        return trimmed;
    }

    private static string ResolveEntryUuid(string uuid, string name)
    {
        string trimmed = (uuid ?? string.Empty).Trim().ToLowerInvariant();
        if (IsUuidLike(trimmed))
        {
            string compact = trimmed.Replace("-", string.Empty);
            return $"{compact[..8]}-{compact[8..12]}-{compact[12..16]}-{compact[16..20]}-{compact[20..32]}";
        }
        return OfflinePlayerUuid(name);
    }

    private static bool IsUuidLike(string value)
    {
        string compact = value.Replace("-", string.Empty);
        if (compact.Length != 32)
        {
            return false;
        }
        return compact.All(character => Uri.IsHexDigit(character));
    }

    public static string OfflinePlayerUuid(string name)
    {
        byte[] hash = MD5.HashData(Encoding.UTF8.GetBytes("OfflinePlayer:" + name));
        hash[6] = (byte)((hash[6] & 0x0f) | 0x30);
        hash[8] = (byte)((hash[8] & 0x3f) | 0x80);
        string hex = Convert.ToHexString(hash).ToLowerInvariant();
        return $"{hex[..8]}-{hex[8..12]}-{hex[12..16]}-{hex[16..20]}-{hex[20..32]}";
    }
}

public class ServerBackupInfo
{
    public string Name { get; set; } = string.Empty;
    public string Path { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public long CreatedAt { get; set; }
    public bool Hot { get; set; }
}

public class BackupSettings
{
    public bool Enabled { get; set; }
    public int IntervalHours { get; set; } = 6;
    public int KeepCount { get; set; } = 5;
    public int KeepDays { get; set; }

    internal void Normalize()
    {
        if (IntervalHours < ServerBackup.MinimumIntervalHours)
        {
            IntervalHours = ServerBackup.MinimumIntervalHours;
        }
        if (KeepCount < 0)
        {
            KeepCount = 0;
        }
        if (KeepDays < 0)
        {
            KeepDays = 0;
        }
    }
}

/// <summary>热备份靠服务端的 save-off / save-all flush 把世界刷盘并暂停写入，压缩期间不产生半写状态。</summary>
public static class ServerBackup
{
    internal const int MinimumIntervalHours = 1;

    private const string BackupsDirectoryName = "backups";
    private const string HotPrefix = "hot-";
    private const string ColdPrefix = "cold-";
    private const long MaxTotalBytes = 8L << 30;
    private const int DefaultKeepCount = 5;
    private const int DefaultIntervalHours = 6;

    private static readonly TimeSpan SaveCommandTimeout = TimeSpan.FromMinutes(2);
    private const string SavingDisabled = "Automatic saving is now disabled";
    private const string SavingAlreadyOff = "Saving is already turned off";
    private const string SavingEnabled = "Automatic saving is now enabled";
    private const string SavingAlreadyOn = "Saving is already turned on";
    private const string FlushCompleted = "Saved the game";
    private const string FlushFailed = "Unable to save the game (is there enough disk space?)";
    private static readonly object SettingsLock = new();
    private static readonly object SchedulerLock = new();
    private static BackupSettings? _cachedSettings;
    private static int _schedulerStarted;

    private static string SettingsPath => Path.Combine(ServerManage.ServerRootDirectory, "backup-settings.json");

    public static BackupSettings CurrentSettings()
    {
        lock (SettingsLock)
        {
            if (_cachedSettings is not null)
            {
                return _cachedSettings;
            }
            BackupSettings settings = new()
            {
                IntervalHours = DefaultIntervalHours,
                KeepCount = DefaultKeepCount,
            };
            try
            {
                if (File.Exists(SettingsPath))
                {
                    settings = JsonSerializer.Deserialize<BackupSettings>(
                                   File.ReadAllText(SettingsPath), ServerJson.Options) ?? settings;
                }
            }
            catch (Exception)
            {
            }
            settings.Normalize();
            _cachedSettings = settings;
            return settings;
        }
    }

    public static void SaveSettings(BackupSettings settings)
    {
        ArgumentNullException.ThrowIfNull(settings);
        settings.Normalize();
        lock (SettingsLock)
        {
            _cachedSettings = settings;
            try
            {
                Directory.CreateDirectory(ServerManage.ServerRootDirectory);
                File.WriteAllText(SettingsPath, JsonSerializer.Serialize(settings, ServerJson.Options));
            }
            catch (Exception e)
            {
                ServerManage.LogWarn($"保存备份策略失败：{e.Message}");
            }
        }
    }

    public static Task<ServerBackupInfo> CreateAsync(string id, CancellationToken cancellationToken = default) =>
        CreateBackupAsync(id, protectName: null, cancellationToken);

    private static async Task<ServerBackupInfo> CreateBackupAsync(string id, string? protectName, CancellationToken cancellationToken)
    {
        ServerManage.ValidateId(id);
        string directory = ServerManage.ServerDirectory(id);
        if (!Directory.Exists(directory))
        {
            throw new InvalidOperationException("服务器目录不存在");
        }

        ServerManage.ServerRuntime runtime = ServerManage.EnsureRuntime(id);
        await runtime.BackupGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            return await CreateBackupWithLockAsync(id, directory, protectName, runtime, cancellationToken)
                .ConfigureAwait(false);
        }
        finally
        {
            runtime.BackupGate.Release();
        }
    }

    private static async Task<ServerBackupInfo> CreateBackupWithLockAsync(string id, string directory,
        string? protectName, ServerManage.ServerRuntime runtime, CancellationToken cancellationToken)
    {
        Process? process;
        TaskCompletionSource<bool>? processExit;
        lock (runtime.Sync)
        {
            if (runtime.Status is not (ServerManage.StatusStopped or ServerManage.StatusRunning))
            {
                throw new InvalidOperationException("服务器正在启动或停止，暂时无法备份。");
            }
            process = runtime.Process;
            processExit = runtime.ExitDone;
        }

        bool running = process is not null;
        bool worldSavingDisabled = false;
        try
        {
            if (process is not null)
            {
                // 回执丢失时命令可能已经执行，退出备份前仍尝试恢复自动保存。
                worldSavingDisabled = true;
                string pauseReply = await SendSaveCommandAsync(runtime, process, "save-off", cancellationToken,
                    SavingDisabled, SavingAlreadyOff, "Turned off world auto-saving").ConfigureAwait(false);
                worldSavingDisabled = pauseReply != SavingAlreadyOff;
                string flushReply = await SendSaveCommandAsync(runtime, process, "save-all flush",
                    cancellationToken, FlushCompleted, FlushFailed, "Saved the world").ConfigureAwait(false);
                if (flushReply == FlushFailed)
                {
                    throw new IOException("服务器刷盘失败，备份已中止。");
                }
            }

            string backupsDirectory = Path.Combine(directory, BackupsDirectoryName);
            Directory.CreateDirectory(backupsDirectory);

            string prefix = running ? HotPrefix : ColdPrefix;
            string name = Path.GetFileName(UniqueBackupPath(backupsDirectory,
                $"{prefix}{DateTime.Now:yyyyMMdd-HHmmss}.zip"));
            string target = Path.Combine(backupsDirectory, name);
            string temporary = target + ".tmp";

            long written;
            try
            {
                written = await WriteArchiveAsync(directory, temporary, cancellationToken).ConfigureAwait(false);
                lock (runtime.Sync)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    if (!ReferenceEquals(runtime.Process, process) ||
                        !ReferenceEquals(runtime.ExitDone, processExit) || process?.HasExited == true ||
                        runtime.Status != (running ? ServerManage.StatusRunning : ServerManage.StatusStopped))
                    {
                        throw new InvalidOperationException("服务器状态在备份期间发生变化，备份已中止。");
                    }
                    File.Move(temporary, target);
                }
            }
            catch
            {
                TryDeleteFile(temporary);
                throw;
            }

            long size = new FileInfo(target).Length;
            try
            {
                Prune(id, protectName);
            }
            catch (Exception e)
            {
                ServerManage.LogWarn($"清理旧备份失败：{e.Message}");
            }
            return new ServerBackupInfo
            {
                Name = name,
                Path = target,
                SizeBytes = size > 0 ? size : written,
                CreatedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
                Hot = running,
            };
        }
        finally
        {
            if (worldSavingDisabled && process is not null)
            {
                try
                {
                    await SendSaveCommandAsync(runtime, process, "save-on", CancellationToken.None,
                        SavingEnabled, SavingAlreadyOn, "Turned on world auto-saving").ConfigureAwait(false);
                }
                catch (Exception e)
                {
                    string warning = $"服务器 {id} 恢复世界自动保存失败：{e.Message}";
                    ServerManage.LogWarn(warning);
                    ServerManage.AppendConsole(id, warning);
                }
            }
        }
    }

    private static async Task<string> SendSaveCommandAsync(ServerManage.ServerRuntime runtime, Process process,
        string command, CancellationToken cancellationToken, params string[] replies)
    {
        RconConfiguration rcon;
        Task processExit;
        lock (runtime.Sync)
        {
            RequireBackupProcess(runtime, process);
            rcon = runtime.Rcon;
            processExit = runtime.ExitDone!.Task;
        }

        using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(SaveCommandTimeout);
        RconClient? client = null;
        if (rcon.Enabled)
        {
            try
            {
                client = await RconClient.ConnectAsync("127.0.0.1", rcon.Port, rcon.Password, timeout.Token)
                    .ConfigureAwait(false);
            }
            catch (Exception e) when (!timeout.IsCancellationRequested &&
                                      e is IOException or SocketException or InvalidOperationException or OperationCanceledException)
            {
                // 连接或认证失败时还未发出命令，可以安全地使用 stdin。
            }
        }
        if (client is not null)
        {
            using (client)
            {
                lock (runtime.Sync)
                {
                    RequireBackupProcess(runtime, process);
                }
                string reply = (await client.CommandAsync(command, timeout.Token).ConfigureAwait(false))
                    .Trim().TrimEnd('.');
                string? confirmed = Array.Find(replies, expected => reply.EndsWith(expected, StringComparison.Ordinal));
                if (confirmed is not null) return confirmed;
                if (command == "save-all flush" && reply.Contains("Saving failed:", StringComparison.Ordinal))
                {
                    return FlushFailed;
                }
                throw new InvalidOperationException($"服务器未确认执行 {command}，备份操作已中止。");
            }
        }

        TaskCompletionSource<string> confirmation = new(TaskCreationOptions.RunContinuationsAsynchronously);
        void OnOutput(object sender, DataReceivedEventArgs args)
        {
            if (args.Data is not { } line) return;
            int logPrefixEnd = line.IndexOf("]: ", StringComparison.Ordinal);
            string message = (logPrefixEnd < 0 ? line : line[(logPrefixEnd + 3)..]).Trim().TrimEnd('.');
            if (replies.Contains(message, StringComparer.Ordinal))
            {
                confirmation.TrySetResult(message);
            }
            else if (command == "save-all flush" && message.StartsWith("Saving failed:", StringComparison.Ordinal))
            {
                confirmation.TrySetResult(FlushFailed);
            }
        }

        process.OutputDataReceived += OnOutput;
        process.ErrorDataReceived += OnOutput;
        try
        {
            lock (runtime.Sync)
            {
                timeout.Token.ThrowIfCancellationRequested();
                RequireBackupProcess(runtime, process);
                ServerManage.SendConsoleCommandLocked(runtime, command);
            }
            Task completed = await Task.WhenAny(confirmation.Task, processExit).WaitAsync(timeout.Token)
                .ConfigureAwait(false);
            if (completed == processExit)
            {
                throw new InvalidOperationException($"服务器在确认 {command} 前已退出。");
            }
            return await confirmation.Task.ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            throw new TimeoutException($"等待服务器确认 {command} 超时。");
        }
        finally
        {
            process.OutputDataReceived -= OnOutput;
            process.ErrorDataReceived -= OnOutput;
        }
    }

    private static void RequireBackupProcess(ServerManage.ServerRuntime runtime, Process process)
    {
        if (!ReferenceEquals(runtime.Process, process) || runtime.Status is not ServerManage.StatusRunning)
        {
            throw new InvalidOperationException("服务器已停止或重启，无法继续备份操作。");
        }
    }

    public static IReadOnlyList<ServerBackupInfo> List(string id)
    {
        List<ServerBackupInfo> result = [];
        if (!ServerManage.IsValidId(id))
        {
            return result;
        }
        string directory = Path.Combine(ServerManage.ServerDirectory(id), BackupsDirectoryName);
        string[] files;
        try
        {
            files = Directory.GetFiles(directory);
        }
        catch (Exception)
        {
            return result;
        }
        foreach (string file in files)
        {
            if (!file.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            FileInfo info = new(file);
            result.Add(new ServerBackupInfo
            {
                Name = info.Name,
                Path = file,
                SizeBytes = info.Length,
                CreatedAt = new DateTimeOffset(info.LastWriteTimeUtc).ToUnixTimeSeconds(),
                Hot = info.Name.StartsWith(HotPrefix, StringComparison.OrdinalIgnoreCase),
            });
        }
        // 必须按创建时间倒序：热备份前缀 hot- 字典序大于冷备份 cold-，按文件名排会把所有热备份排在更新的冷备份前面，
        // Prune 按列表下标保留最新 N 个（以及定时备份判断最新一次时间）就会误删真正最新的冷备份。
        result.Sort((left, right) =>
        {
            int byTime = right.CreatedAt.CompareTo(left.CreatedAt);
            return byTime != 0 ? byTime : string.CompareOrdinal(right.Name, left.Name);
        });
        return result;
    }

    public static void Delete(string id, string name)
    {
        ServerManage.ValidateId(id);
        string safe = SafeBackupName(name);
        string target = Path.Combine(ServerManage.ServerDirectory(id), BackupsDirectoryName, safe);
        if (!File.Exists(target))
        {
            throw new InvalidOperationException($"备份不存在：{safe}");
        }
        File.Delete(target);
    }

    public static int Prune(string id) => Prune(id, protectName: null);

    private static int Prune(string id, string? protectName)
    {
        IReadOnlyList<ServerBackupInfo> backups = List(id);
        if (backups.Count == 0)
        {
            return 0;
        }
        BackupSettings settings = CurrentSettings();
        int keepCount = settings.KeepCount;
        int keepDays = settings.KeepDays;
        DateTime deadline = DateTime.UtcNow.AddDays(-keepDays);

        int removed = 0;
        for (int index = 0; index < backups.Count; index++)
        {
            ServerBackupInfo backup = backups[index];
            bool overCount = keepCount > 0 && index >= keepCount;
            bool overAge = keepDays > 0 &&
                           DateTimeOffset.FromUnixTimeSeconds(backup.CreatedAt).UtcDateTime < deadline;
            if ((!overCount && !overAge) || index == 0)
            {
                continue;
            }
            // 恢复流程创建安全备份时会顺带清理旧备份；正在恢复的那个备份不能被清理掉，否则恢复必然失败且备份丢失。
            if (protectName is not null && string.Equals(backup.Name, protectName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            try
            {
                File.Delete(backup.Path);
                removed++;
            }
            catch (Exception)
            {
                return removed;
            }
        }
        return removed;
    }

    public static async Task RestoreAsync(string id, string name, CancellationToken cancellationToken = default)
    {
        ServerManage.ValidateId(id);
        if (ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException("请先停止服务器再恢复备份");
        }
        string safe = SafeBackupName(name);
        string directory = ServerManage.ServerDirectory(id);
        string archive = Path.Combine(directory, BackupsDirectoryName, safe);
        if (!File.Exists(archive))
        {
            throw new InvalidOperationException($"备份不存在：{safe}");
        }

        try
        {
            await CreateBackupAsync(id, protectName: safe, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"恢复前的安全备份失败（已中止）：{e.Message}", e);
        }

        try
        {
            // 先在打开 ZIP 前检查条目数，避免被替换成海量条目的恶意备份拖垮中央目录解析。
            WorldArchive.ZipPreflight.Read(archive, WorldArchive.MaxEntryCount);
            using ZipArchive zip = ZipFile.OpenRead(archive);
            if (zip.Entries.Count > WorldArchive.MaxEntryCount)
            {
                throw new InvalidOperationException($"备份条目数量过多（{zip.Entries.Count} 个），已拒绝恢复");
            }

            foreach (ZipArchiveEntry entry in zip.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                // 备份内路径统一做安全名校验（拒绝 ..、结尾点/空格、保留设备名、非法字符等别名覆盖）。
                string normalized = WorldArchive.NormalizeEntryName(entry.FullName, out bool isDirectory);
                if (WorldArchive.IsSymbolicLink(entry))
                {
                    continue;
                }

                string target = SafeArchiveTarget(directory, normalized);
                if (isDirectory)
                {
                    Directory.CreateDirectory(target);
                    continue;
                }
                if (Directory.Exists(target))
                {
                    throw new InvalidOperationException($"备份内文件与同名目录冲突：「{entry.FullName}」");
                }
                Directory.CreateDirectory(Path.GetDirectoryName(target)!);
                entry.ExtractToFile(target, true);
            }
        }
        catch (InvalidDataException e)
        {
            throw new InvalidOperationException($"打开备份失败：{e.Message}", e);
        }
    }

    public static void StartScheduler(CancellationToken cancellationToken)
    {
        if (Interlocked.Exchange(ref _schedulerStarted, 1) != 0)
        {
            return;
        }
        _ = Task.Run(async () =>
        {
            using PeriodicTimer timer = new(TimeSpan.FromMinutes(10));
            try
            {
                while (await timer.WaitForNextTickAsync(cancellationToken).ConfigureAwait(false))
                {
                    await RunScheduledBackupsAsync(cancellationToken).ConfigureAwait(false);
                }
            }
            catch (OperationCanceledException)
            {
            }
        }, cancellationToken);
    }

    public static async Task RunScheduledBackupsAsync(CancellationToken cancellationToken = default)
    {
        BackupSettings settings = CurrentSettings();
        if (!settings.Enabled)
        {
            return;
        }
        TimeSpan interval = TimeSpan.FromHours(settings.IntervalHours);
        foreach (ServerInfo server in ServerManage.ListServerInfos())
        {
            cancellationToken.ThrowIfCancellationRequested();
            IReadOnlyList<ServerBackupInfo> backups = List(server.Id);
            if (backups.Count > 0 &&
                DateTimeOffset.UtcNow - DateTimeOffset.FromUnixTimeSeconds(backups[0].CreatedAt) < interval)
            {
                continue;
            }
            try
            {
                await CreateAsync(server.Id, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e)
            {
                ServerManage.LogWarn($"自动备份 {server.Name} 失败：{e.Message}");
                ServerManage.AppendConsole(server.Id,
                    $"[{DateTime.Now:HH:mm:ss}] 自动备份失败：{e.Message}");
            }
        }
    }

    internal static string SafeBackupName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException("备份名为空");
        }
        if (trimmed != Path.GetFileName(trimmed) || trimmed.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            throw new InvalidOperationException("备份名不合法");
        }
        if (!trimmed.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("备份名不合法");
        }
        return trimmed;
    }

    internal static string SafeArchiveTarget(string root, string name)
    {
        string cleaned = ServerFiles.CleanZipPath(name);
        if (cleaned.Length == 0)
        {
            throw new InvalidOperationException($"备份内包含越界路径：{name}");
        }
        string rootFull = Path.GetFullPath(root);
        string target = Path.GetFullPath(Path.Combine(rootFull, cleaned.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"备份内包含越界路径：{name}");
        }
        return target;
    }

    private static async Task<long> WriteArchiveAsync(string directory, string target,
        CancellationToken cancellationToken)
    {
        long written = 0;
        using FileStream file = File.Create(target);
        using ZipArchive archive = new(file, ZipArchiveMode.Create);
        // 不跟随服务器目录里的联接点 / 符号链接（例如 world 里指向外部目录的 junction），
        // 避免把服务器目录之外的文件备份进归档并在恢复时写回。
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
        };
        foreach (string path in Directory.EnumerateFiles(directory, "*", options))
        {
            cancellationToken.ThrowIfCancellationRequested();
            string relative = Path.GetRelativePath(directory, path);
            string top = relative.Split(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)[0];
            if (top == BackupsDirectoryName || top == "logs")
            {
                continue;
            }
            if (path.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                path.EndsWith(".mofu-download", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }
            ZipArchiveEntry entry = archive.CreateEntry(relative.Replace('\\', '/'), CompressionLevel.Optimal);
            await using Stream entryStream = entry.Open();
            await using FileStream source = File.OpenRead(path);
            await source.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
            written += source.Length;
            if (written > MaxTotalBytes)
            {
                throw new InvalidOperationException($"备份体积超过上限（{MaxTotalBytes >> 30} GB），已中止");
            }
        }
        return written;
    }

    private static string UniqueBackupPath(string directory, string name)
    {
        string baseName = name.EndsWith(".zip", StringComparison.OrdinalIgnoreCase)
            ? name[..^4]
            : name;
        string candidate = name;
        for (int index = 1; index <= 1000; index++)
        {
            string path = Path.Combine(directory, candidate);
            if (!File.Exists(path))
            {
                return path;
            }
            candidate = $"{baseName}-{index}.zip";
        }
        return Path.Combine(directory, candidate);
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }
}

public class ServerFileEntry
{
    public string Name { get; set; } = string.Empty;
    public bool IsDir { get; set; }
    public long Size { get; set; }
    public DateTime ModTime { get; set; }
}

public static class ServerFiles
{
    private const long TextFileLimit = 2L << 20;

    public static IReadOnlyList<ServerFileEntry> List(string id, string relativePath)
    {
        string target = ResolvePath(id, relativePath);
        List<ServerFileEntry> result = [];
        foreach (FileSystemInfo entry in new DirectoryInfo(target).EnumerateFileSystemInfos())
        {
            result.Add(new ServerFileEntry
            {
                Name = entry.Name,
                IsDir = entry is DirectoryInfo,
                Size = entry is FileInfo file ? file.Length : 0,
                ModTime = entry.LastWriteTimeUtc,
            });
        }
        result.Sort((left, right) =>
        {
            if (left.IsDir != right.IsDir)
            {
                return left.IsDir ? -1 : 1;
            }
            return string.CompareOrdinal(left.Name, right.Name);
        });
        return result;
    }

    public static string ReadText(string id, string relativePath)
    {
        string target = ResolvePath(id, relativePath);
        FileInfo info = new(target);
        if (!info.Exists)
        {
            throw new InvalidOperationException("文件不存在");
        }
        if (info.Length > TextFileLimit)
        {
            throw new InvalidOperationException("文件过大（>2MB），请在服务器目录中用外部编辑器打开");
        }
        return File.ReadAllText(target);
    }

    public static void WriteText(string id, string relativePath, string content)
    {
        string target = ResolvePath(id, relativePath);
        File.WriteAllText(target, content ?? string.Empty);
    }

    public static void CreateTextFile(string id, string relativePath)
    {
        string target = ResolvePath(id, relativePath);
        string root = Path.GetFullPath(ServerManage.ServerDirectory(id));
        if (string.Equals(Path.GetFullPath(target), root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("文件名不能为空");
        }
        if (File.Exists(target) || Directory.Exists(target))
        {
            throw new InvalidOperationException("同名文件已存在");
        }
        Directory.CreateDirectory(Path.GetDirectoryName(target) ?? ServerManage.ServerDirectory(id));
        File.WriteAllText(target, string.Empty);
    }

    public static void CreateDirectory(string id, string relativePath)
    {
        string target = ResolvePath(id, relativePath);
        if (Directory.Exists(target) || File.Exists(target))
        {
            throw new InvalidOperationException("同名文件或文件夹已存在");
        }
        Directory.CreateDirectory(target);
    }

    public static string Rename(string id, string relativePath, string newName)
    {
        string source = ResolvePath(id, relativePath);
        string root = Path.GetFullPath(ServerManage.ServerDirectory(id));
        if (string.Equals(source, root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("不能重命名服务器根目录");
        }
        ValidateEntryName(newName);

        string parent = Path.GetDirectoryName(source) ?? ServerManage.ServerDirectory(id);
        string destination = Path.Combine(parent, newName.Trim());
        if (File.Exists(destination) || Directory.Exists(destination))
        {
            throw new InvalidOperationException("目标名称已存在");
        }

        if (Directory.Exists(source))
        {
            Directory.Move(source, destination);
        }
        else
        {
            File.Move(source, destination);
        }

        string parentRelative = Path.GetDirectoryName(relativePath) ?? string.Empty;
        return string.IsNullOrEmpty(parentRelative) ? newName.Trim() : Path.Combine(parentRelative, newName.Trim());
    }

    public static void Delete(string id, string relativePath)
    {
        string target = ResolvePath(id, relativePath);
        string root = Path.GetFullPath(ServerManage.ServerDirectory(id));
        if (string.Equals(Path.GetFullPath(target), root, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("不能删除服务器根目录");
        }

        if (Directory.Exists(target))
        {
            // 目录里可能有目录联接 / 符号链接：只删链接本身，避免递归删除中途失败留下半删目录或误删链接目标。
            SafeFileSystem.DeleteDirectoryTree(target);
        }
        else if (File.Exists(target))
        {
            File.Delete(target);
        }
    }

    private static void ValidateEntryName(string name)
    {
        string trimmed = name.Trim();
        if (trimmed.Length == 0 || trimmed is "." or ".." ||
            trimmed.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            trimmed.Contains('/') || trimmed.Contains('\\'))
        {
            throw new InvalidOperationException("名称不合法");
        }
    }

    public static void ImportWorld(string id, string zipPath)
    {
        if (ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止再导入存档");
        }
        ServerManage.ValidateId(id);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        string sourceZip = Path.GetFullPath(zipPath);
        if (!File.Exists(sourceZip))
        {
            throw new FileNotFoundException("要导入的存档 ZIP 不存在：" + sourceZip, sourceZip);
        }

        string serverDirectory = Path.GetFullPath(ServerManage.ServerDirectory(id));
        string worldDirectory = Path.Combine(serverDirectory, WorldDirectoryName(id));

        // 与 WorldArchive 相同的导入口径：先做 EOCD 条目数预检，再校验条目名 / 冲突 / 体积 / 压缩比 / 磁盘空间，
        // 全部通过后才在临时目录解压，校验为可读存档后用目录替换的方式换入，失败不破坏现有世界。
        WorldArchive.ZipPreflight.Read(sourceZip, WorldArchive.MaxEntryCount);
        using ZipArchive archive = OpenArchive(sourceZip);
        if (archive.Entries.Count > WorldArchive.MaxEntryCount)
        {
            throw new InvalidOperationException(
                $"ZIP 条目数量过多（{archive.Entries.Count} 个，上限 {WorldArchive.MaxEntryCount} 个），已拒绝导入（疑似压缩炸弹）");
        }

        WorldArchiveLimits limits = WorldArchiveLimits.Default;
        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> rootCandidates = new(StringComparer.OrdinalIgnoreCase);
        bool rootHasLevel = false;
        long declaredTotal = 0;
        List<(ZipArchiveEntry Entry, string Relative, bool IsDirectory)> planned = [];
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = WorldArchive.NormalizeEntryName(entry.FullName, out bool isDirectory);
            if (WorldArchive.IsSymbolicLink(entry))
            {
                continue;
            }

            if (isDirectory)
            {
                WorldArchive.RegisterDirectory(normalized, directories, files, entry.FullName);
                planned.Add((entry, normalized, true));
                continue;
            }

            WorldArchive.RegisterFile(normalized, files, directories, entry.FullName);
            WorldArchive.ValidateEntrySize(entry, limits);
            long length = entry.Length;
            if (length > limits.MaxTotalUncompressedBytes || declaredTotal > limits.MaxTotalUncompressedBytes - length)
            {
                throw new WorldArchiveException("ZIP 解压后的总大小超过上限，已拒绝导入（疑似压缩炸弹）");
            }

            declaredTotal += length;
            if (normalized is "level.dat" or "special_level.dat")
            {
                rootHasLevel = true;
            }
            else
            {
                int slash = normalized.IndexOf('/');
                if (slash > 0)
                {
                    string rest = normalized[(slash + 1)..];
                    if (rest is "level.dat" or "special_level.dat")
                    {
                        rootCandidates.Add(normalized[..slash]);
                    }
                }
            }

            planned.Add((entry, normalized, false));
        }

        if (files.Count == 0)
        {
            throw new InvalidOperationException("ZIP 内没有任何文件，不是有效的存档归档");
        }

        string prefix;
        if (rootHasLevel)
        {
            prefix = string.Empty;
        }
        else if (rootCandidates.Count == 1)
        {
            prefix = rootCandidates.First() + "/";
        }
        else if (rootCandidates.Count > 1)
        {
            throw new InvalidOperationException("ZIP 内包含多个顶层存档文件夹，无法确定要导入哪一个");
        }
        else
        {
            throw new InvalidOperationException("ZIP 内不是有效的存档（缺少 level.dat / special_level.dat）");
        }

        WorldArchive.ValidateArchiveRatio(declaredTotal, new FileInfo(sourceZip).Length, limits);
        WorldArchive.EnsureFreeSpace(serverDirectory, declaredTotal, limits.FreeSpaceReserveBytes, null);

        Directory.CreateDirectory(serverDirectory);
        string staging = Path.Combine(serverDirectory, ".mofu-world-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        string? oldWorld = null;
        try
        {
            string stagingFull = Path.GetFullPath(staging);
            long writtenTotal = 0;
            foreach ((ZipArchiveEntry entry, string normalized, bool isDirectory) in planned)
            {
                string relative = normalized;
                if (prefix.Length > 0)
                {
                    if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        continue;
                    }

                    relative = relative[prefix.Length..];
                }

                if (relative.Length == 0)
                {
                    continue;
                }

                string destination = Path.GetFullPath(Path.Combine(stagingFull, relative.Replace('/', Path.DirectorySeparatorChar)));
                string check = Path.GetRelativePath(stagingFull, destination);
                if (Path.IsPathRooted(check) || check == ".." ||
                    check.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                {
                    throw new WorldArchiveException("ZIP 内路径越出目标目录：「" + entry.FullName + "」");
                }

                if (isDirectory)
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                if (string.Equals(relative, WorldLock.SessionLockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    throw new WorldArchiveException("ZIP 内存在重复或冲突的条目：「" + entry.FullName + "」");
                }

                WorldArchive.CopyEntryWithBudget(entry, destination, limits, ref writtenTotal, CancellationToken.None);
            }

            if (!WorldMetadata.TryLoad(staging, out _, out string? error))
            {
                throw new InvalidOperationException("导入的文件不是可读取的存档：" + error);
            }

            if (Directory.Exists(worldDirectory))
            {
                oldWorld = worldDirectory + ".mofu-old-" + Guid.NewGuid().ToString("N");
                Directory.Move(worldDirectory, oldWorld);
            }

            try
            {
                Directory.Move(staging, worldDirectory);
            }
            catch
            {
                if (oldWorld is not null && !Directory.Exists(worldDirectory) && Directory.Exists(oldWorld))
                {
                    try
                    {
                        Directory.Move(oldWorld, worldDirectory);
                        oldWorld = null;
                    }
                    catch (Exception)
                    {
                    }
                }

                throw;
            }
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try
                {
                    SafeFileSystem.DeleteDirectoryTree(staging);
                }
                catch (Exception)
                {
                }
            }

            if (oldWorld is not null && Directory.Exists(oldWorld))
            {
                try
                {
                    SafeFileSystem.DeleteDirectoryTree(oldWorld);
                }
                catch (Exception)
                {
                }
            }
        }
    }

    public static void ImportMod(string id, string jarPath)
    {
        ServerConfig config = ServerManage.LoadServerConfig(id)
                              ?? throw new InvalidOperationException("服务器不存在");
        if (!CoreSupportsMods(config.Core))
        {
            throw new InvalidOperationException($"核心 {config.Core} 不支持模组（仅 Fabric/NeoForge）");
        }
        CopyIntoServerDirectory(id, jarPath, "mods");
    }

    public static void ImportPlugin(string id, string jarPath)
    {
        ServerConfig config = ServerManage.LoadServerConfig(id)
                              ?? throw new InvalidOperationException("服务器不存在");
        if (config.Core != ServerManage.CorePaper)
        {
            throw new InvalidOperationException($"核心 {config.Core} 不支持插件（仅 Paper）");
        }
        CopyIntoServerDirectory(id, jarPath, "plugins");
    }

    internal static string ResolvePath(string id, string relativePath)
    {
        ServerManage.ValidateId(id);
        string root = Path.GetFullPath(ServerManage.ServerDirectory(id));
        string combined = string.IsNullOrWhiteSpace(relativePath)
            ? root
            : Path.GetFullPath(Path.Combine(root, relativePath));
        if (!string.Equals(combined, root, StringComparison.OrdinalIgnoreCase) &&
            !combined.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("路径越出服务器目录");
        }
        return combined;
    }

    private static string WorldDirectoryName(string id)
    {
        foreach (ServerProperty property in ServerProperties.GetValuesOrEmpty(ServerManage.ServerDirectory(id)))
        {
            if (property.Key == "level-name" && !string.IsNullOrWhiteSpace(property.Value))
            {
                return ServerManage.SanitizeLevelName(property.Value.Trim());
            }
        }
        return "world";
    }

    private static bool CoreSupportsMods(string core)
    {
        return core is ServerManage.CoreFabric or ServerManage.CoreNeoForge;
    }

    private static void CopyIntoServerDirectory(string id, string sourcePath, string subdirectory)
    {
        if (ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止再导入");
        }
        ServerManage.ValidateId(id);
        string destinationDirectory = Path.Combine(ServerManage.ServerDirectory(id), subdirectory);
        Directory.CreateDirectory(destinationDirectory);
        File.Copy(sourcePath, Path.Combine(destinationDirectory, Path.GetFileName(sourcePath)), true);
    }

    internal static ZipArchive OpenArchive(string path)
    {
        try
        {
            return ZipFile.OpenRead(path);
        }
        catch (Exception e)
        {
            throw new InvalidOperationException($"不是有效的压缩包：{e.Message}", e);
        }
    }

    internal static string CleanZipPath(string name)
    {
        string normalized = (name ?? string.Empty).Trim().Replace('\\', '/');
        if (normalized.Length == 0)
        {
            return string.Empty;
        }
        if (normalized.StartsWith('/') || (normalized.Length > 1 && normalized[1] == ':'))
        {
            throw new InvalidOperationException("压缩包内路径非法");
        }
        List<string> segments = [];
        foreach (string segment in normalized.Split('/', StringSplitOptions.RemoveEmptyEntries))
        {
            if (segment == ".")
            {
                continue;
            }
            if (segment == "..")
            {
                if (segments.Count == 0)
                {
                    throw new InvalidOperationException("压缩包内路径越出目标目录");
                }
                segments.RemoveAt(segments.Count - 1);
                continue;
            }
            segments.Add(segment);
        }
        return string.Join('/', segments);
    }

    internal static void CopyZipEntry(ZipArchiveEntry entry, string destination)
    {
        using Stream source = entry.Open();
        using FileStream target = File.Create(destination);
        source.CopyTo(target);
    }
}

public class ServerContentEntry
{
    public string Name { get; set; } = string.Empty;
    public string FileName { get; set; } = string.Empty;
    public long SizeBytes { get; set; }
    public bool Enabled { get; set; }
    public string Path { get; set; } = string.Empty;
}

internal static class ServerNetworkGuard
{
    /// <summary>仅 HTTPS，主机不得解析到回环/私网/链路本地地址；需要放行本地服务时由调用方显式开例外并限制到本机。</summary>
    internal static async Task<Uri> ValidatePublicHttpUrlAsync(string url, CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) || uri is null ||
            uri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidOperationException("下载地址必须是 HTTPS 绝对地址");
        }
        if (!string.IsNullOrEmpty(uri.UserInfo) || string.IsNullOrWhiteSpace(uri.Host) ||
            uri.HostNameType == UriHostNameType.Unknown)
        {
            throw new InvalidOperationException("下载地址主机不合法");
        }
        string host = uri.Host.Trim('[', ']');
        if (host.Equals("localhost", StringComparison.OrdinalIgnoreCase) ||
            host.EndsWith(".localhost", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("下载地址不允许指向本机");
        }
        IPAddress[] addresses;
        if (IPAddress.TryParse(host, out IPAddress? literal) && literal is not null)
        {
            addresses = new[] { literal };
        }
        else
        {
            try
            {
                addresses = await Dns.GetHostAddressesAsync(host, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception e) when (e is SocketException or ArgumentException)
            {
                throw new InvalidOperationException("下载地址主机无法解析");
            }
        }
        if (addresses.Length == 0)
        {
            throw new InvalidOperationException("下载地址主机无法解析");
        }
        foreach (IPAddress address in addresses)
        {
            if (IsBlockedAddress(address))
            {
                throw new InvalidOperationException("下载地址不允许指向回环/私网/链路本地地址");
            }
        }
        return uri;
    }

    /// <summary>
    /// 保持原有逐跳 HTTPS/私网校验、重定向上限与流式体积上限，但把传输交给 FastDownloader（分片/Range/重试统一）。
    /// <paramref name="client"/> 仅为兼容调用签名保留；受保护下载统一使用 FastDownloader 的 GuardRedirects 客户端。
    /// </summary>
    internal static Task DownloadToFileAsync(HttpClient client, string url, string targetPath,
        long maxBytes, CancellationToken cancellationToken)
    {
        _ = client;
        return global::MofuCore.Download.FastDownloader.DownloadFileAsync(
            new global::MofuCore.Download.FastDownloadItem(
                url,
                targetPath,
                MaxBytes: maxBytes,
                GuardRedirects: true),
            segments: 4,
            onBytes: null,
            cancellationToken);
    }

    private static bool IsBlockedAddress(IPAddress address)
    {
        if (IPAddress.IsLoopback(address) || address.Equals(IPAddress.Any) ||
            address.Equals(IPAddress.IPv6Any))
        {
            return true;
        }
        byte[] bytes = address.GetAddressBytes();
        if (bytes.Length == 4)
        {
            if (bytes[0] == 0 || bytes[0] == 10 || bytes[0] == 127) return true;
            if (bytes[0] == 100 && bytes[1] >= 64 && bytes[1] <= 127) return true;
            if (bytes[0] == 169 && bytes[1] == 254) return true;
            if (bytes[0] == 172 && bytes[1] >= 16 && bytes[1] <= 31) return true;
            if (bytes[0] == 192 && bytes[1] == 168) return true;
            if (bytes[0] == 192 && bytes[1] == 0 && bytes[2] == 0) return true;
            if (bytes[0] == 198 && (bytes[1] == 18 || bytes[1] == 19)) return true;
            if (bytes[0] >= 224) return true;
            return false;
        }
        if (address.IsIPv6LinkLocal || address.IsIPv6SiteLocal || address.IsIPv6Multicast) return true;
        if ((bytes[0] & 0xFE) == 0xFC) return true;
        if (address.IsIPv4MappedToIPv6) return IsBlockedAddress(address.MapToIPv4());
        return false;
    }
}

public static class ServerContent
{
    public const string KindMods = "mods";
    public const string KindPlugins = "plugins";

    private const string DisabledSuffix = ".disabled";
    private const long MaxContentDownloadBytes = 512L * 1024 * 1024;
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(10) };

    public static string KindForCore(string core)
    {
        return core switch
        {
            ServerManage.CoreFabric or ServerManage.CoreNeoForge => KindMods,
            ServerManage.CorePaper => KindPlugins,
            ServerManage.CoreVanilla => throw new InvalidOperationException("原版服务端不支持模组或插件"),
            _ => throw new InvalidOperationException($"未知的服务器核心：{core}"),
        };
    }

    public static IReadOnlyList<ServerContentEntry> List(string id, string kind)
    {
        List<ServerContentEntry> result = [];
        string directory;
        try
        {
            directory = ContentDirectory(id, kind);
        }
        catch (Exception)
        {
            return result;
        }
        if (!Directory.Exists(directory))
        {
            return result;
        }
        foreach (string file in Directory.GetFiles(directory))
        {
            string fileName = Path.GetFileName(file);
            string lower = fileName.ToLowerInvariant();
            if (!lower.EndsWith(".jar", StringComparison.Ordinal) &&
                !lower.EndsWith(".jar" + DisabledSuffix, StringComparison.Ordinal))
            {
                continue;
            }
            FileInfo info = new(file);
            result.Add(new ServerContentEntry
            {
                Name = DisplayContentName(fileName),
                FileName = fileName,
                SizeBytes = info.Length,
                Enabled = !lower.EndsWith(DisabledSuffix, StringComparison.Ordinal),
                Path = file,
            });
        }
        result.Sort((left, right) =>
            string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase));
        return result;
    }

    public static void SetEnabled(string id, string kind, string fileName, bool enabled)
    {
        string directory = ContentDirectory(id, kind);
        string safe = SafeContentFileName(fileName);
        string source = Path.Combine(directory, safe);
        bool disabled = safe.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase);

        if (!File.Exists(source))
        {
            string alternate = disabled ? safe[..^DisabledSuffix.Length] : safe + DisabledSuffix;
            if (!File.Exists(Path.Combine(directory, alternate)))
            {
                throw new InvalidOperationException($"文件不存在：{safe}");
            }
            // source 不存在、文件实际在 alternate 上：此时「当前是否启用」等于 disabled（safe 以 .disabled 结尾说明真实文件是启用态）。
            if (enabled == disabled)
            {
                return;
            }
            File.Move(Path.Combine(directory, alternate), source);
            return;
        }

        if (enabled && disabled)
        {
            string target = safe[..^DisabledSuffix.Length];
            if (File.Exists(Path.Combine(directory, target)))
            {
                throw new InvalidOperationException($"同名文件已存在：{target}");
            }
            File.Move(source, Path.Combine(directory, target));
            return;
        }
        if (!enabled && !disabled)
        {
            string target = source + DisabledSuffix;
            if (File.Exists(target))
            {
                throw new InvalidOperationException($"同名文件已存在：{Path.GetFileName(target)}");
            }
            File.Move(source, target);
        }
    }

    public static void Delete(string id, string kind, string fileName)
    {
        string directory = ContentDirectory(id, kind);
        string safe = SafeContentFileName(fileName);
        string target = Path.Combine(directory, safe);
        if (!File.Exists(target))
        {
            throw new InvalidOperationException($"文件不存在：{safe}");
        }
        File.Delete(target);
    }

    /// <summary><paramref name="expectedSha256"/> 提供时强校验，未提供时至少记录警告；同名不覆盖。</summary>
    public static async Task<string> InstallFromUrlAsync(string id, string kind, string downloadUrl,
        string fileName, CancellationToken cancellationToken = default, string? expectedSha256 = null)
    {
        string directory = ContentDirectory(id, kind);
        if (string.IsNullOrWhiteSpace(downloadUrl))
        {
            throw new InvalidOperationException("下载地址为空");
        }
        string safe = SafeContentFileName(fileName);
        if (!safe.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"只支持安装 .jar 文件（收到 {safe}）");
        }
        Directory.CreateDirectory(directory);
        string target = UniqueContentPath(directory, safe);
        string temporary = target + ".part";
        try
        {
            // 逐跳校验 URL（scheme/主机/私网）并限制下载体积，避免 SSRF 与无上限写盘
            await ServerNetworkGuard.DownloadToFileAsync(Http, downloadUrl, temporary, MaxContentDownloadBytes, cancellationToken)
                .ConfigureAwait(false);

            // 服务端内容 jar 的完整性校验：提供 SHA256 时强校验；未提供时至少记录警告。
            // 上面的地址校验已强制 HTTPS，缺少哈希的明文 http 来源会在校验阶段被直接拒绝。
            if (!string.IsNullOrWhiteSpace(expectedSha256))
            {
                await using FileStream stream = new(temporary, FileMode.Open, FileAccess.Read, FileShare.Read);
                byte[] hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
                if (!string.Equals(Convert.ToHexString(hash), expectedSha256.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    throw new InvalidOperationException($"服务端内容 jar 的 SHA256 校验失败：{safe}");
                }
            }
            else
            {
                ServerManage.LogWarn($"服务端内容 jar 未提供 SHA256，仅依赖 HTTPS 来源校验：{safe}");
            }

            File.Move(temporary, target);
        }
        catch
        {
            try
            {
                if (File.Exists(temporary))
                {
                    File.Delete(temporary);
                }
            }
            catch (Exception)
            {
            }
            throw;
        }
        return Path.GetFileName(target);
    }

    internal static string ContentDirectory(string id, string kind)
    {
        ServerManage.ValidateId(id);
        if (kind != KindMods && kind != KindPlugins)
        {
            throw new InvalidOperationException($"未知的内容类型：{kind}");
        }
        return Path.Combine(ServerManage.ServerDirectory(id), kind);
    }

    private static string DisplayContentName(string fileName)
    {
        string name = fileName;
        if (name.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^DisabledSuffix.Length];
        }
        if (name.EndsWith(".jar", StringComparison.OrdinalIgnoreCase))
        {
            name = name[..^4];
        }
        return name;
    }

    private static string SafeContentFileName(string fileName)
    {
        string trimmed = (fileName ?? string.Empty).Trim();
        if (trimmed.Length == 0)
        {
            throw new InvalidOperationException("文件名为空");
        }
        if (trimmed != Path.GetFileName(trimmed) || trimmed.IndexOfAny(new[] { '/', '\\' }) >= 0)
        {
            throw new InvalidOperationException("文件名不合法");
        }
        return trimmed;
    }

    private static string UniqueContentPath(string directory, string fileName)
    {
        string extension = Path.GetExtension(fileName);
        string baseName = fileName[..^extension.Length];
        string candidate = fileName;
        for (int index = 1; index <= 1000; index++)
        {
            string path = Path.Combine(directory, candidate);
            if (!File.Exists(path))
            {
                return path;
            }
            candidate = $"{baseName}-{index}{extension}";
        }
        return Path.Combine(directory, candidate);
    }
}

public class ServerTransferProgress
{
    [JsonPropertyName("serverId")] public string ServerId { get; set; } = string.Empty;
    [JsonPropertyName("phase")] public string Phase { get; set; } = string.Empty;
    [JsonPropertyName("done")] public long Done { get; set; }
    [JsonPropertyName("total")] public long Total { get; set; }
}

public static class ServerPackage
{
    public static async Task ExportAsync(string id, string destinationZip,
        IProgress<ServerTransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ServerManage.ValidateId(id);
        if (ServerManage.IsRunning(id))
        {
            throw new InvalidOperationException("服务器运行中，请先停止");
        }
        string root = ServerManage.ServerDirectory(id);
        if (ServerManage.LoadServerConfig(id) is null)
        {
            throw new InvalidOperationException("服务器不存在");
        }
        string destinationFull = Path.GetFullPath(destinationZip);
        string? destinationDirectory = Path.GetDirectoryName(destinationFull);
        if (!string.IsNullOrEmpty(destinationDirectory))
        {
            Directory.CreateDirectory(destinationDirectory);
        }

        List<(string Path, string Relative, long Size)> tasks = [];
        long totalBytes = 0;
        // 不跟随服务器目录里的联接点 / 符号链接；排除导出目标自身（位于服务器目录内时，上一次导出的旧包不能被打进新包）。
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
        };
        foreach (string path in Directory.EnumerateFiles(root, "*", options))
        {
            if (WorldArchive.PathsEqual(Path.GetFullPath(path), destinationFull))
            {
                continue;
            }
            FileInfo info = new(path);
            string relative = Path.GetRelativePath(root, path);
            tasks.Add((path, relative, info.Length));
            totalBytes += info.Length;
        }

        TransferReporter reporter = new(id, "export", totalBytes, progress);
        try
        {
            using FileStream output = File.Create(destinationZip);
            using ZipArchive archive = new(output, ZipArchiveMode.Create);
            long written = 0;
            foreach ((string path, string relative, long size) in tasks)
            {
                cancellationToken.ThrowIfCancellationRequested();
                ZipArchiveEntry entry = archive.CreateEntry(relative.Replace('\\', '/'),
                    CompressionLevel.Optimal);
                await using Stream entryStream = entry.Open();
                await using FileStream source = File.OpenRead(path);
                await source.CopyToAsync(entryStream, cancellationToken).ConfigureAwait(false);
                written += size;
                reporter.Report(written);
            }
            reporter.Report(written, true);
        }
        catch
        {
            try
            {
                if (File.Exists(destinationZip))
                {
                    File.Delete(destinationZip);
                }
            }
            catch (Exception)
            {
            }
            throw;
        }
    }

    public static async Task<string> ImportAsync(string zipPath,
        IProgress<ServerTransferProgress>? progress = null, CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        string archivePath = Path.GetFullPath(zipPath);
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("要导入的服务器包不存在：" + archivePath, archivePath);
        }

        // 打开 ZIP 前先检查 EOCD 声明条目数；随后按与 WorldArchive 相同的安全名校验、冲突检测、
        // 体积 / 压缩比上限与磁盘空间预检拦下恶意或损坏的服务器包，预检全部通过才创建目标目录。
        WorldArchive.ZipPreflight.Read(archivePath, WorldArchive.MaxEntryCount);
        WorldArchiveLimits limits = WorldArchiveLimits.Default;
        Dictionary<string, ZipArchiveEntry> entries = new(StringComparer.Ordinal);
        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
        ServerConfig? config = null;
        long totalBytes = 0;
        using (ZipArchive archive = ServerFiles.OpenArchive(archivePath))
        {
            if (archive.Entries.Count > WorldArchive.MaxEntryCount)
            {
                throw new InvalidOperationException(
                    $"服务器包条目数量过多（{archive.Entries.Count} 个，上限 {WorldArchive.MaxEntryCount} 个），已拒绝导入（疑似压缩炸弹）");
            }

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string normalized = WorldArchive.NormalizeEntryName(entry.FullName, out bool isDirectory);
                if (WorldArchive.IsSymbolicLink(entry))
                {
                    continue;
                }

                if (isDirectory)
                {
                    WorldArchive.RegisterDirectory(normalized, directories, files, entry.FullName);
                    continue;
                }

                WorldArchive.RegisterFile(normalized, files, directories, entry.FullName);
                WorldArchive.ValidateEntrySize(entry, limits);
                if (entry.Length > limits.MaxTotalUncompressedBytes ||
                    totalBytes > limits.MaxTotalUncompressedBytes - entry.Length)
                {
                    throw new WorldArchiveException("服务器包解压后的总大小超过上限，已拒绝导入（疑似压缩炸弹）");
                }

                totalBytes += entry.Length;
                entries[normalized] = entry;
                if (normalized == "server.json")
                {
                    try
                    {
                        await using Stream stream = entry.Open();
                        config = await JsonSerializer
                            .DeserializeAsync<ServerConfig>(stream, ServerJson.Options, cancellationToken)
                            .ConfigureAwait(false);
                    }
                    catch (JsonException e)
                    {
                        throw new InvalidOperationException("服务器包里的 server.json 不是合法 JSON：" + e.Message, e);
                    }
                }
            }

            if (config is null)
            {
                throw new InvalidOperationException("不是有效的 .mofuser 服务器包（缺少 server.json）");
            }

            WorldArchive.ValidateArchiveRatio(totalBytes, new FileInfo(archivePath).Length, limits);
            WorldArchive.EnsureFreeSpace(ServerManage.ServerRootDirectory, totalBytes, limits.FreeSpaceReserveBytes, null);

            string name = ServerManage.SanitizeServerName(config.Name);
            if (string.IsNullOrEmpty(name))
            {
                name = "server";
            }
            string id = UniqueDirectory(name);
            string directory = Path.Combine(ServerManage.ServerRootDirectory, id);
            Directory.CreateDirectory(directory);

            try
            {
                string directoryFull = Path.GetFullPath(directory);
                TransferReporter reporter = new(id, "import", totalBytes, progress);
                long written = 0;
                foreach ((string relative, ZipArchiveEntry entry) in entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string destination = Path.GetFullPath(Path.Combine(directoryFull,
                        relative.Replace('/', Path.DirectorySeparatorChar)));
                    string check = Path.GetRelativePath(directoryFull, destination);
                    if (Path.IsPathRooted(check) || check == ".." ||
                        check.StartsWith(".." + Path.DirectorySeparatorChar, StringComparison.Ordinal))
                    {
                        throw new WorldArchiveException("服务器包内路径越出目标目录：「" + entry.FullName + "」");
                    }

                    Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                    ServerFiles.CopyZipEntry(entry, destination);
                    written += entry.Length;
                    reporter.Report(written);
                }
                reporter.Report(written, true);

                config.Id = id;
                ServerManage.SaveServerConfigToDirectory(directory, config);
                return id;
            }
            catch
            {
                try
                {
                    if (Directory.Exists(directory))
                    {
                        SafeFileSystem.DeleteDirectoryTree(directory);
                    }
                }
                catch (Exception)
                {
                }
                throw;
            }
        }
    }

    private static string UniqueDirectory(string name)
    {
        if (!Directory.Exists(Path.Combine(ServerManage.ServerRootDirectory, name)))
        {
            return name;
        }
        for (int index = 1; ; index++)
        {
            string candidate = $"{name}-{index}";
            if (!Directory.Exists(Path.Combine(ServerManage.ServerRootDirectory, candidate)))
            {
                return candidate;
            }
        }
    }

    private sealed class TransferReporter(
        string serverId, string phase, long total, IProgress<ServerTransferProgress>? progress)
    {
        private int _lastPercent = -1;

        public void Report(long done, bool final = false)
        {
            if (progress is null || total <= 0)
            {
                return;
            }
            int percent = (int)(done * 100 / total);
            if (percent == _lastPercent && !final)
            {
                return;
            }
            _lastPercent = percent;
            progress.Report(new ServerTransferProgress
            {
                ServerId = serverId,
                Phase = phase,
                Done = done,
                Total = total,
            });
        }
    }
}

public static class OrphanCleaner
{
    private const string PidFileName = ".mofu-pid";

    public static List<string> KillOrphanServerProcesses(string directory)
    {
        List<string> notes = [];
        string absolute;
        try
        {
            absolute = Path.GetFullPath(directory);
        }
        catch (Exception)
        {
            return notes;
        }

        int pid = ReadPidFile(absolute);
        if (pid > 0)
        {
            // 只结束看起来是 Java 的进程：PID 文件可能来自重启前的旧会话，PID 被系统复用给任意进程时
            // 不能凭一个过期数字就把无关进程（例如浏览器或资源管理器）整棵进程树杀掉。
            if (ProcessAlive(pid) && IsJavaProcess(pid))
            {
                if (KillProcessTree(pid))
                {
                    notes.Add($"已结束残留的服务器进程 (PID {pid})，它仍在占用服务器目录");
                }
                else
                {
                    notes.Add($"检测到占用服务器目录的残留进程 (PID {pid}) 结束失败");
                }
            }
            RemovePidFile(absolute);
        }

        DateTime deadline = DateTime.UtcNow.AddSeconds(5);
        while (DateTime.UtcNow < deadline && ServerFilesLocked(absolute))
        {
            Thread.Sleep(200);
        }
        return notes;
    }

    public static void WritePidFile(string directory, int pid)
    {
        try
        {
            Directory.CreateDirectory(directory);
            File.WriteAllText(Path.Combine(directory, PidFileName), pid.ToString());
        }
        catch (Exception e)
        {
            ServerManage.LogWarn($"写入 pid 文件失败：{e.Message}");
        }
    }

    public static void RemovePidFile(string directory)
    {
        try
        {
            string path = Path.Combine(directory, PidFileName);
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception)
        {
        }
    }

    public static bool ProcessAlive(int pid)
    {
        if (pid <= 0)
        {
            return false;
        }
        try
        {
            using Process process = Process.GetProcessById(pid);
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static bool KillProcessTree(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            process.Kill(entireProcessTree: true);
            process.WaitForExit(5000);
            return true;
        }
        catch (Exception)
        {
        }
        try
        {
            ProcessStartInfo startInfo = new()
            {
                FileName = "taskkill",
                UseShellExecute = false,
                CreateNoWindow = true,
            };
            startInfo.ArgumentList.Add("/PID");
            startInfo.ArgumentList.Add(pid.ToString());
            startInfo.ArgumentList.Add("/T");
            startInfo.ArgumentList.Add("/F");
            using Process? taskkill = Process.Start(startInfo);
            if (taskkill is null)
            {
                return false;
            }
            taskkill.WaitForExit(5000);
            return taskkill.HasExited && taskkill.ExitCode == 0;
        }
        catch (Exception)
        {
            return false;
        }
    }

    public static void KillProcessTree(Process process)
    {
        try
        {
            process.Kill(entireProcessTree: true);
        }
        catch (Exception)
        {
            try
            {
                process.Kill();
            }
            catch (Exception)
            {
            }
        }
    }

    private static int ReadPidFile(string directory)
    {
        try
        {
            string path = Path.Combine(directory, PidFileName);
            if (!File.Exists(path))
            {
                return 0;
            }
            return int.TryParse(File.ReadAllText(path).Trim(), out int pid) ? pid : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static bool ServerFilesLocked(string directory)
    {
        string path = Path.Combine(directory, "logs", "latest.log");
        if (!File.Exists(path))
        {
            // 不存在就不可能被占用；不要用 FileMode.Append 探测，否则会顺手创建空的 latest.log。
            return false;
        }

        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Write, FileShare.None);
            return false;
        }
        catch (Exception)
        {
            return true;
        }
    }

    private static bool IsJavaProcess(int pid)
    {
        try
        {
            using Process process = Process.GetProcessById(pid);
            if (process.HasExited)
            {
                return false;
            }

            string name = process.ProcessName;
            return name.Equals("java", StringComparison.OrdinalIgnoreCase) ||
                   name.Equals("javaw", StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }
}
