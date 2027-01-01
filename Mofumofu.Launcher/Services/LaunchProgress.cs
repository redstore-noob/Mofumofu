using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Threading;
using MofuCore.Config;
using MofuCore.Java;
using MofuCore.Launch;
using MofuCore.Log;
using MofuCore.Tools;
using Mofumofu.Launcher.Mock;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Views;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

public enum LaunchStageState
{
    Pending,
    Running,
    Succeeded,
    Failed,
    Skipped,
}

public enum LaunchLogLevel
{
    Info,
    Success,
    Warning,
    Error,
}

/// <summary>一次启动流程里写入的最近日志（供全局启动浮层 / 日志弹窗读取）。</summary>
public sealed class LaunchLogEntry
{
    public DateTimeOffset Timestamp { get; init; }

    public TimeSpan Elapsed { get; init; }

    public LaunchLogLevel Level { get; init; }

    public string Text { get; init; } = string.Empty;
}

public sealed class LaunchStage
{
    private string? _detailOverride;

    public string Id { get; init; } = string.Empty;

    public string TitleFallback { get; init; } = string.Empty;

    public string DetailFallback { get; init; } = string.Empty;

    public double Progress { get; set; }

    public LaunchStageState State { get; set; } = LaunchStageState.Pending;

    public TimeSpan? Duration { get; set; }

    /// <summary>进入 Running 的 UTC 时间，用于显示当前阶段的实时耗时。</summary>
    public DateTimeOffset? StartedAtUtc { get; set; }

    /// <summary>进入终态（成功 / 失败 / 跳过）的 UTC 时间。</summary>
    public DateTimeOffset? EndedAtUtc { get; set; }

    public int Index { get; init; }

    public string TitleKey => "Launch.Stage." + Id + ".Title";

    public string DetailKey => "Launch.Stage." + Id + ".Detail";

    public string Title => L.T(TitleKey, TitleFallback);

    public string Detail
    {
        get => _detailOverride ?? L.T(DetailKey, DetailFallback);
        set => _detailOverride = value;
    }

    public void ResetDetail() => _detailOverride = null;
}

public sealed class LaunchStageChangedEventArgs : EventArgs
{
    public required LaunchStage Stage { get; init; }
    public required double OverallProgress { get; init; }
    public required string Activity { get; init; }
}

public sealed class LaunchCompletedEventArgs : EventArgs
{
    public bool Success { get; init; }
    public bool Cancelled { get; init; }
    public int? ExitCode { get; init; }
    public string Message { get; init; } = string.Empty;
    public TimeSpan Duration { get; init; }
}

public sealed class LaunchProgress
{
    public static string DefaultInstanceName => L.T("Launch.DefaultInstance", "Minecraft 1.21.4 · Fabric");
    private const int MaxLogTailChars = 16 * 1024;

    private static readonly (string Id, string Title, string Detail)[] StageDefinitions =
    [
        ("verify", "校验游戏文件", "版本 JSON / 客户端 JAR / 依赖库完整性检查"),
        ("download", "补全缺失资源", "assets 与 libraries 断点续传与并行下载"),
        ("natives", "解压 natives", "按 rules 解压 natives 到版本目录"),
        ("java", "准备 Java 运行时", "定位 Mojang 运行时并核对 Java 版本"),
        ("arguments", "拼接启动参数", "classpath / JVM / 游戏参数装配"),
        ("process", "启动游戏进程", "java.exe 进程启动与握手"),
        ("window", "等待游戏窗口", "等待 Minecraft 窗口就绪"),
    ];

    private static readonly string[] WindowReadyHints =
    [
        "Backend library", "OpenGL", "LWJGL", "Setting user", "Render thread",
        "Created:", "GLFW", "Reloading ResourceManager", "Sound engine started",
    ];

    public static LaunchProgress Shared { get; } = new();

    private readonly object _sync = new();
    private readonly List<LaunchStage> _stages = [];
    private readonly List<LaunchLogEntry> _logEntries = [];
    private readonly StringBuilder _logTail = new();
    private readonly Stopwatch _stopwatch = new();
    private CancellationTokenSource? _cts;
    private MinecraftLaunchResult? _launchResult;
    private bool _running;
    private bool _windowReady;
    private TimeSpan _lastDuration;
    private DateTimeOffset _runStartedAtUtc;
    private string _rescueDirectory = string.Empty;
    private RewindSnapshot? _rescueSnapshot;
    private string _gameDirectory = string.Empty;
    private LaunchCompletedEventArgs? _lastCompleted;
    private long _runGeneration;

    private const int MaxLogEntries = 200;

    public LaunchProgress()
    {
        for (var index = 0; index < StageDefinitions.Length; index++)
        {
            _stages.Add(new LaunchStage
            {
                Id = StageDefinitions[index].Id,
                TitleFallback = StageDefinitions[index].Title,
                DetailFallback = StageDefinitions[index].Detail,
                Index = index,
            });
        }
    }

    public IReadOnlyList<LaunchStage> Stages => _stages;

    public string InstanceName { get; private set; } = DefaultInstanceName;

    public string VersionLabel { get; private set; } = string.Empty;

    public string VersionId { get; private set; } = string.Empty;

    /// <summary>本次启动的游戏目录（用于「打开游戏目录」；准备阶段解析完成前可能为空）。</summary>
    public string GameDirectory
    {
        get { lock (_sync) return _gameDirectory; }
    }

    /// <summary>游戏窗口是否已就绪（渲染线程输出已被检测到）。</summary>
    public bool IsWindowReady
    {
        get { lock (_sync) return _windowReady; }
    }

    /// <summary>本次启动已用时；运行中实时取表，结束后取最终耗时。</summary>
    public TimeSpan Elapsed
    {
        get { lock (_sync) return _running ? _stopwatch.Elapsed : _lastDuration; }
    }

    /// <summary>最近日志（最多 200 条），按时间顺序。</summary>
    public IReadOnlyList<LaunchLogEntry> LogEntries
    {
        get { lock (_sync) return _logEntries.ToArray(); }
    }

    /// <summary>最近一次运行的结果；新一轮启动开始时清空。</summary>
    public LaunchCompletedEventArgs? LastCompleted
    {
        get { lock (_sync) return _lastCompleted; }
    }

    public bool IsRunning
    {
        get { lock (_sync) return _running; }
    }

    /// <summary>
    /// 当前（或最近一次）启动运行的代号：每次 <see cref="ResetForRun"/> 自增。
    /// 上一轮迟到的异步续体（例如被停止进程的 WaitForExit 回调）据此识别自己已过期，不再改写新一轮的状态。
    /// </summary>
    internal long RunGeneration
    {
        get { lock (_sync) return _runGeneration; }
    }

    public CancellationToken CancellationToken
    {
        get { lock (_sync) return _cts?.Token ?? CancellationToken.None; }
    }

    public event EventHandler? Started;

    public event EventHandler<LaunchStageChangedEventArgs>? StageChanged;

    public event EventHandler<LaunchCompletedEventArgs>? Completed;

    /// <summary>每写入一条启动日志就触发一次（可能在后台线程触发，订阅方负责切 UI 线程）。</summary>
    public event Action<LaunchLogEntry>? LogAppended;

    public event Action<int>? ProcessStarted;

    /// <summary>游戏窗口已就绪（检测到渲染线程输出）。</summary>
    public event Action? WindowReady;

    /// <summary>
    /// 自动启动：有可用的游戏目录 / 版本 / Java 时走真实 <c>GameLaunch</c>，
    /// 否则把失败原因落到阶段上（不会假装启动成功）。已在运行时直接返回。
    /// </summary>
    public void StartAuto()
    {
        if (IsRunning) return;
        if (LaunchRequestResolver.TryResolve(out MinecraftLaunchOptions options, out string displayName,
                out string versionLabel, out string reason))
        {
            StartReal(options, displayName, versionLabel);
            return;
        }

        ResetForRun(LaunchRequestResolver.FallbackDisplayName, null);
        FailStage("verify", reason);
    }

    public bool StartReal(MinecraftLaunchOptions options, string? displayName = null, string? versionLabel = null)
    {
        ArgumentNullException.ThrowIfNull(options);
        if (IsRunning) return false;

        string versionId = options.VersionId ?? string.Empty;
        string name = string.IsNullOrWhiteSpace(displayName)
            ? (versionId.Length > 0 ? "Minecraft " + versionId : DefaultInstanceName)
            : displayName;
        ResetForRun(name, versionLabel ?? versionId);
        VersionId = versionId;
        lock (_sync)
        {
            _gameDirectory = (string.IsNullOrWhiteSpace(options.GameDirectory)
                ? options.MinecraftDirectory
                : options.GameDirectory) ?? string.Empty;
        }

        CancellationToken token;
        long runGeneration;
        lock (_sync)
        {
            token = _cts?.Token ?? CancellationToken.None;
            runGeneration = _runGeneration;
        }

        // 回调绑定到本轮运行代号：上一轮被停止的进程 / 启动流程残留的日志与输出，
        // 绝不能写进新一轮的日志尾部（会影响崩溃诊断）或被当作新一轮的窗口就绪信号。
        options.LogCallback = message =>
        {
            if (IsCurrentRun(runGeneration)) WriteLog(LaunchLogLevel.Info, "[launch] " + message);
        };
        options.JavaInstallProgressCallback = value =>
        {
            if (!IsCurrentRun(runGeneration)) return;
            AdvanceStage("java", 0);
            string detail = value.TotalBytes > 0
                ? $"{value.Phase} · {value.Percent:0}% · {value.CompletedBytes / 1048576d:0.0} / {value.TotalBytes / 1048576d:0.0} MiB"
                : value.Phase;
            ReportStage("java", value.TotalBytes > 0 ? value.Percent / 100 : 0, detail);
        };
        options.GameOutputCallback = (line, isError) => HandleGameOutput(line, isError, runGeneration);

        WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Real.Start", "[launcher] 游戏目录：{0}", options.MinecraftDirectory));
        WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Real.Version", "[launcher] 目标版本：{0} · Java：{1}", versionId, options.JavaExecutable));
        SetStage("verify", 0, LaunchStageState.Running,
            L.T("Launch.Detail.PreVerifying", "MofuCore：解析版本 / 继承链 / 依赖库 / natives / Java"));

        // 即发即忘但观察异常：RunRealAsync 内部已兜底，这里再挂 continuation 读取 Exception，
        // 避免任何漏出的异常（例如非取消型 OperationCanceledException）变成未观察异常。
        _ = RunRealAsync(options, token, runGeneration).ContinueWith(
            static t => { _ = t.Exception; }, TaskScheduler.Default);
        return true;
    }

    public bool Cancel()
    {
        CancellationTokenSource? cts;
        lock (_sync)
        {
            if (!_running) return false;
            cts = _cts;
        }

        cts?.Cancel();

        MinecraftLaunchResult? launching;
        lock (_sync) launching = _launchResult;
        if (launching is not null)
        {
            try
            {
                if (launching.IsRunning) launching.Kill();
            }
            catch (Exception)
            {
            }
        }

        GameLaunch.Shared.TryStopGame();
        // 进程还在退出途中时 ExitCode 仍是 int.MinValue 占位值：必须按「没有退出码」上报，
        // 否则插件会话会收到 -2147483648 而不是约定的 -1，日志/分享里也会出现这个假退出码。
        int? exitCode = launching is not null && launching.HasExited ? launching.ExitCode : null;
        FinishRun(false, true, exitCode, L.T("Launch.Status.Cancelled", "已取消"), TimeSpan.Zero);
        return true;
    }

    public void Complete(int? exitCode = null, string? message = null)
        => CompleteCore(exitCode, message, null);

    private void CompleteCore(int? exitCode, string? message, long? runGeneration)
    {
        if (!IsCurrentRun(runGeneration)) return;
        foreach (LaunchStage stage in _stages)
        {
            if (stage.State is LaunchStageState.Pending or LaunchStageState.Running)
            {
                SetStage(stage.Id, 1, LaunchStageState.Succeeded, stage.Detail);
            }
        }
        FinishRun(true, false, exitCode, message ?? L.T("Launch.Phase.Finished", "启动已结束"), _stopwatch.Elapsed, runGeneration);
    }

    public void Fail(string message)
    {
        LaunchStage? running = _stages.FirstOrDefault(stage => stage.State == LaunchStageState.Running);
        FailStage(running?.Id ?? "verify", message);
    }

    /// <summary>
    /// 标记阶段失败并结束本次运行。游戏进程已启动后再失败的场景（如异常退出）应传入
    /// <paramref name="exitCode"/>，这样 LaunchController 只展示崩溃分析弹窗，不再叠加通用失败弹窗。
    /// </summary>
    public void FailStage(string stageId, string message, int? exitCode = null)
        => FailStageCore(stageId, message, exitCode, null);

    private void FailStageCore(string stageId, string message, int? exitCode, long? runGeneration)
    {
        if (!IsCurrentRun(runGeneration)) return;
        LaunchStage? stage = _stages.FirstOrDefault(item => string.Equals(item.Id, stageId, StringComparison.OrdinalIgnoreCase));
        if (stage is not null)
        {
            SetStage(stage.Id, Math.Max(stage.Progress, 0.01), LaunchStageState.Failed, message);
            foreach (LaunchStage pending in _stages.Where(item => item.State == LaunchStageState.Pending))
            {
                SetStage(pending.Id, 0, LaunchStageState.Skipped, L.T("Launch.Detail.Skipped", "跳过"));
            }
        }
        WriteLog(LaunchLogLevel.Error, L.T("Launch.Log.Real.Failed", "[launcher] 启动失败：{0}", message));
        FinishRun(false, false, exitCode, message, _stopwatch.Elapsed, runGeneration);
    }

    /// <summary>测试接缝：模拟上一轮运行迟到的收尾，必须以运行代号校验后安全丢弃。</summary>
    internal void CompleteForRun(long runGeneration, int? exitCode = null, string? message = null)
        => CompleteCore(exitCode, message, runGeneration);

    /// <summary>测试接缝：模拟上一轮运行迟到的失败上报。</summary>
    internal void FailStageForRun(long runGeneration, string stageId, string message, int? exitCode = null)
        => FailStageCore(stageId, message, exitCode, runGeneration);

    internal void ReportStage(string stageId, double progress, string? detail = null, LaunchStageState state = LaunchStageState.Running)
        => SetStage(stageId, Math.Clamp(progress, 0, 1), state, detail);

    public void MarkStage(string stageId, string? detail = null)
        => SetStage(stageId, 1, LaunchStageState.Succeeded, detail);

    internal void SkipStage(string stageId, string? detail = null)
        => SetStage(stageId, 0, LaunchStageState.Skipped, detail ?? L.T("Launch.Detail.Skipped", "跳过"));

    /// <summary>写入日志尾部、最近日志历史，并触发 <see cref="LogAppended"/>。</summary>
    private void WriteLog(LaunchLogLevel level, string text)
    {
        LaunchLogEntry entry;
        lock (_sync)
        {
            AppendLogTail(text);
            entry = new LaunchLogEntry
            {
                Timestamp = DateTimeOffset.UtcNow,
                Elapsed = _running ? _stopwatch.Elapsed : _lastDuration,
                Level = level,
                Text = text,
            };
            _logEntries.Add(entry);
            if (_logEntries.Count > MaxLogEntries)
            {
                _logEntries.RemoveRange(0, _logEntries.Count - MaxLogEntries);
            }
        }

        ApplyStageHintFromLog(level, text);
        LogAppended?.Invoke(entry);
    }

    /// <summary>
    /// 从 MofuCore 的 <c>[launch]</c> 日志推断当前阶段：在真正耗时的步骤之间平滑推进 7 步列表，
    /// 而不是等 GameLaunch 一次性返回后所有阶段才齐刷刷变绿。游戏自身输出（不带 [launch] 前缀）不参与推断。
    /// </summary>
    private void ApplyStageHintFromLog(LaunchLogLevel level, string text)
    {
        if (level == LaunchLogLevel.Error || !IsRunning) return;
        if (!text.StartsWith("[launch] ", StringComparison.Ordinal)) return;

        string body = text["[launch] ".Length..];
        if (body.Length == 0) return;

        if (body.Contains("正在解析版本", StringComparison.Ordinal))
        {
            AdvanceStage("verify", 0.35);
            return;
        }

        if ((body.Contains("版本配置", StringComparison.Ordinal) && (body.Contains("重建", StringComparison.Ordinal) || body.Contains("损坏", StringComparison.Ordinal) || body.Contains("补回", StringComparison.Ordinal)))
            || body.Contains("已从官方元数据重建", StringComparison.Ordinal))
        {
            AdvanceStage("verify", 0.55);
            return;
        }

        if (body.Contains("正在补全", StringComparison.Ordinal)
            || body.Contains("已补全", StringComparison.Ordinal)
            || (body.Contains("发现 ", StringComparison.Ordinal) && body.Contains("缺失", StringComparison.Ordinal)))
        {
            AdvanceStage("download", 0.35);
            return;
        }

        if (body.Contains("未检测到 Java", StringComparison.Ordinal)
            || body.Contains("下载 Java", StringComparison.Ordinal)
            || body.Contains("已安装：", StringComparison.Ordinal)
            || body.Contains("回退到现有 Java", StringComparison.Ordinal)
            || body.Contains("Java 版本", StringComparison.Ordinal))
        {
            AdvanceStage("java", 0.35);
            return;
        }

        if (body.Contains("authlib", StringComparison.OrdinalIgnoreCase)
            || body.Contains("外置登录", StringComparison.Ordinal))
        {
            AdvanceStage("arguments", 0.45);
            return;
        }

        if (body.Contains("启动命令", StringComparison.Ordinal))
        {
            AdvanceStage("arguments", 0.8);
        }
    }

    /// <summary>把目标阶段之前仍未完成的阶段标记为完成，并把目标阶段推进到 Running。</summary>
    private void AdvanceStage(string stageId, double progress)
    {
        LaunchStage? target = _stages.FirstOrDefault(stage =>
            string.Equals(stage.Id, stageId, StringComparison.OrdinalIgnoreCase));
        if (target is null) return;

        foreach (LaunchStage stage in _stages)
        {
            if (ReferenceEquals(stage, target)) break;
            if (stage.State is LaunchStageState.Pending or LaunchStageState.Running)
            {
                MarkStage(stage.Id);
            }
        }

        if (target.State is LaunchStageState.Succeeded or LaunchStageState.Skipped or LaunchStageState.Failed) return;
        if (target.State == LaunchStageState.Running && target.Progress >= progress) return;
        SetStage(stageId, Math.Clamp(progress, 0, 1), LaunchStageState.Running, null);
    }

    private async Task RunRealAsync(MinecraftLaunchOptions options, CancellationToken token, long runGeneration)
    {
        try
        {
            WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Real.CallingGameLaunch", "[launcher] 调用 MofuCore.GameLaunch 开始启动…"));
            (bool hooksProceed, string? hookReason) = await Services.Plugins.PluginManager
                .RunLaunchHooks(options, VersionId).ConfigureAwait(false);
            // 取消 / 停止或新一轮启动可能发生在上面的 await 期间：旧运行直接退出，不再碰当前状态。
            if (!IsCurrentRun(runGeneration)) return;
            if (!hooksProceed)
            {
                WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.HookBlocked", "[launcher] 插件阻止了启动：{0}", hookReason));
                FailStageCore("verify", L.T("Launch.Hook.Blocked", "插件阻止了启动：{0}", hookReason), null, runGeneration);
                return;
            }

            if (!string.IsNullOrWhiteSpace(options.GameDirectory))
            {
                GameLaunch.SyncInstanceLanguage(options.GameDirectory,
                    message => WriteLog(LaunchLogLevel.Info,
                        L.T("Launch.Log.Language", "[launcher] {0}", message)));
            }

            // 账号：按当前选中的账号解析（正版会先刷新令牌，皮肤站会 validate / refresh）。
            // 优先读 GameState 的实时选择：开始栏在「选中账号已被删除」时会自动回退到现存账号，
            // 回退结果只写进 GameState，LocalSettings 里仍是旧名字；只读 LocalSettings 会拿已删账号去启动。
            string selectedAccount = GameState.HasSelectedAccount
                ? GameState.SelectedAccount
                : (LocalSettings.Current.SelectedAccountName ?? string.Empty);
            (IMinecraftAccount? account, string accountReason) = await LaunchAccountResolver
                .ResolveAsync(selectedAccount, token).ConfigureAwait(false);
            if (!IsCurrentRun(runGeneration)) return;
            if (account is null)
            {
                WriteLog(LaunchLogLevel.Error, L.T("Launch.Log.Account.Failed", "[launcher] 账号不可用：{0}", accountReason));
                FailStageCore("verify", accountReason, null, runGeneration);
                return;
            }

            options.Account = account;
            WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Account.Ready",
                "[launcher] 使用账号：{0}（{1}）", account.Username, account.Kind));

            // 救砖保障：启动前给实例目录打还原点快照，崩溃时可一键回档
            await PrepareRescueSnapshotAsync(options, token).ConfigureAwait(false);
            if (!IsCurrentRun(runGeneration)) return;

            MinecraftLaunchResult result = await GameLaunch.Shared.LaunchAsync(options, token).ConfigureAwait(false);
            if (token.IsCancellationRequested)
            {
                // Cancel() 在进程刚创建、_launchResult 尚未发布时看不到它；
                // 这里补一次收尾，避免点了取消后游戏仍被拉起。
                try
                {
                    result.Kill();
                }
                catch (Exception)
                {
                }
                return;
            }

            // 这一轮已被取消 / 被新一轮取代：刚拉起的进程属于旧运行，必须关掉，不能发布到新运行上。
            if (!IsCurrentRun(runGeneration))
            {
                try
                {
                    result.Kill();
                }
                catch (Exception)
                {
                }
                return;
            }

            ProcessStarted?.Invoke(result.Pid);
            lock (_sync) _launchResult = result;

            string pidText = L.T("Launch.Log.Real.ProcessStarted", "[launcher] Java 进程已启动（PID {0}）", result.Pid);
            MarkStage("java", L.T("Launch.Detail.Java", "由 MofuCore 定位并校验 Java 运行时"));
            MarkStage("verify", L.T("Launch.Detail.Verify", "版本 JSON / 继承链 / 依赖库校验通过"));
            MarkStage("download", L.T("Launch.Detail.Download", "依赖文件已就绪"));
            MarkStage("natives", L.T("Launch.Detail.Natives", "natives 已解压到实例目录"));
            MarkStage("arguments", L.T("Launch.Detail.Arguments", "启动参数已装配"));
            SetStage("process", 1, LaunchStageState.Running, pidText);
            SetStage("window", 0, LaunchStageState.Running, L.T("Launch.Detail.WindowWaiting", "等待游戏窗口输出（渲染线程）"));
            WriteLog(LaunchLogLevel.Success, pidText);

            int exitCode = await result.WaitForExitAsync().ConfigureAwait(false);
            // 只清理属于本轮的 _launchResult：若用户已停止并立刻重新启动，这里迟到回来时
            // 绝不能把新一轮刚发布的进程引用清空，也不能替新一轮收尾。
            lock (_sync)
            {
                if (runGeneration == _runGeneration) _launchResult = null;
            }
            if (!IsCurrentRun(runGeneration)) return;

            if (result.StoppedManually || token.IsCancellationRequested)
            {
                FinishRun(true, true, exitCode, L.T("Launch.Log.Real.Stopped", "游戏已停止"), _stopwatch.Elapsed, runGeneration);
                return;
            }

            // 退出语义对齐 HMCL ExitWaiter：退出码 0 不一定是正常退出——
            // LaunchWrapper 等加载器会吞掉异常后以 0 退出，日志里会留下崩溃标记。
            LaunchExitKind exitKind = result.ExitKind;
            if (exitKind == LaunchExitKind.Normal)
            {
                MarkStage("process", L.T("Launch.Detail.ProcessExit", "游戏进程已退出"));
                MarkStage("window", L.T("Launch.Detail.WindowClosed", "游戏窗口已正常关闭"));
                CompleteCore(0, L.T("Launch.Log.Real.Exited", "游戏已正常退出"), runGeneration);
                return;
            }

            string crashSummary = DiagnoseCrash(options, exitCode, exitKind);
            string stageDetail = exitKind switch
            {
                LaunchExitKind.JvmError => L.T("Launch.Detail.ProcessJvmFail", "Java 虚拟机启动失败（exit {0}）", exitCode),
                LaunchExitKind.Killed => L.T("Launch.Detail.ProcessKilled", "游戏进程被强制终止（exit {0}）", exitCode),
                _ when exitCode == 0 =>
                    L.T("Launch.Detail.ProcessCrashMarker", "游戏进程已退出（日志检测到崩溃标记）"),
                _ => L.T("Launch.Detail.ProcessCrash", "游戏进程异常退出（exit {0}）", exitCode),
            };
            MarkStage("process", stageDetail);
            FailStageCore("window", crashSummary, exitCode, runGeneration);
        }
        catch (OperationCanceledException) when (token.IsCancellationRequested)
        {
            FinishRun(false, true, null, L.T("Launch.Status.Cancelled", "启动已取消"), TimeSpan.Zero, runGeneration);
        }
        catch (Exception e)
        {
            // 这里也包括与本次启动取消令牌无关的 OperationCanceledException
            // （例如账号令牌刷新、插件钩子或外部 HTTP 的内部超时）。
            // 旧实现的过滤器把它排除在外，异常直接漏出 RunRealAsync：阶段永远停在「进行中」、
            // 启动器一直显示忙，既没有失败弹窗也无法再次启动。除 token 明确取消外，任何异常都必须落成一次失败收尾。
            if (!IsCurrentRun(runGeneration)) return;
            WriteLog(LaunchLogLevel.Error, L.T("Launch.Log.Real.Failed", "[launcher] 启动失败：{0}", e.Message));
            FailStageCore(ResolveFailingStage(), e.Message, null, runGeneration);
        }
    }

    private void HandleGameOutput(string line, bool isError, long runGeneration)
    {
        // 进程被停止 / 取消后仍可能有已排队的输出到达：此时这一轮已结束，绝不能再把它判成「窗口就绪」，
        // 否则 LaunchController 会被 WindowReady 重新拉回 Running 并卡在「停止游戏」状态。
        // 新一轮启动开始后，上一轮进程残留的输出同样按运行代号丢弃。
        lock (_sync)
        {
            if (!_running || runGeneration != _runGeneration) return;
        }

        WriteLog(isError ? LaunchLogLevel.Error : LaunchLogLevel.Info, line);

        bool justReady = false;
        lock (_sync)
        {
            if (!_running || runGeneration != _runGeneration) return;
            if (!_windowReady)
            {
                foreach (string hint in WindowReadyHints)
                {
                    if (line.Contains(hint, StringComparison.OrdinalIgnoreCase))
                    {
                        _windowReady = true;
                        justReady = true;
                        break;
                    }
                }
            }
        }
        if (!justReady || !IsCurrentRun(runGeneration)) return;

        MarkStage("process", L.T("Launch.Detail.ProcessStart", "Java 进程已启动"));
        MarkStage("window", L.T("Launch.Detail.WindowReady", "游戏窗口已就绪（检测到渲染线程输出）"));
        WriteLog(LaunchLogLevel.Success, L.T("Launch.Log.Real.WindowReady", "[launcher] 检测到游戏渲染线程输出，窗口已就绪"));
        WindowReady?.Invoke();
    }

    /// <summary>测试接缝：按运行代号投递一行游戏输出（走完整的阶段推断 / WindowReady 路径）。</summary>
    internal void HandleSimulatedGameOutput(long runGeneration, string line, bool isError = false)
        => HandleGameOutput(line, isError, runGeneration);

    private async Task PrepareRescueSnapshotAsync(MinecraftLaunchOptions options, CancellationToken token)
    {
        string gameDirectory = string.IsNullOrWhiteSpace(options.GameDirectory)
            ? options.MinecraftDirectory
            : options.GameDirectory;
        lock (_sync)
        {
            _rescueDirectory = gameDirectory;
            _rescueSnapshot = null;
        }

        if (!RewindSystem.LoadSettings().RescueEnabled) return;

        try
        {
            RewindSnapshot? snapshot = await RewindSystem
                .CreateLaunchSnapshotAsync(gameDirectory, RewindKind.Instance, token).ConfigureAwait(false);
            if (snapshot is not null)
            {
                WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Rescue.Created",
                    "[launcher] 救砖保障：已创建启动前快照 {0}", snapshot.Id));
            }
            else
            {
                IReadOnlyList<RewindSnapshot> snapshots = await RewindSystem
                    .ListSnapshotsAsync(gameDirectory, token).ConfigureAwait(false);
                snapshot = snapshots.Count > 0 ? snapshots[0] : null;
                if (snapshot is not null)
                {
                    WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Rescue.Reuse",
                        "[launcher] 救砖保障：内容未变化，沿用最近快照 {0}", snapshot.Id));
                }
            }

            lock (_sync) _rescueSnapshot = snapshot;
            if (snapshot is null)
            {
                WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Rescue.None",
                    "[launcher] 救砖保障：暂无可用快照，本次崩溃将无法一键回档"));
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception e)
        {
            WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Rescue.Failed",
                "[launcher] 救砖保障：启动前快照创建失败：{0}", e.Message));
        }
    }

    private string DiagnoseCrash(MinecraftLaunchOptions options, int exitCode, LaunchExitKind exitKind)
    {
        string message = exitKind switch
        {
            LaunchExitKind.JvmError => L.T("Launch.Log.Crash.JvmExit", "Java 虚拟机启动失败（exit {0}）", exitCode),
            LaunchExitKind.Killed => L.T("Launch.Log.Crash.Killed", "游戏进程被强制终止（exit {0}）", exitCode),
            _ when exitCode == 0 => L.T("Launch.Log.Crash.MarkerExit", "游戏异常退出（日志中检测到崩溃信息）"),
            _ => L.T("Launch.Log.Crash.Exit", "游戏异常退出（exit {0}）", exitCode),
        };
        try
        {
            string gameDirectory = string.IsNullOrWhiteSpace(options.GameDirectory)
                ? options.MinecraftDirectory
                : options.GameDirectory;
            string tail;
            DateTimeOffset startedAt;
            lock (_sync)
            {
                tail = _logTail.ToString();
                startedAt = _runStartedAtUtc;
            }

            LogAnalysisResult analysis = LogAnalysis.Analyze(new LogAnalysisInput
            {
                LogText = tail,
                CrashReportsDirectory = Path.Combine(gameDirectory, "crash-reports"),
                GameDirectory = gameDirectory,
                ExitCode = exitCode,
                MinecraftVersion = options.VersionId,
                MemoryMb = options.MaximumMemoryMb,
                GameStartedAt = startedAt,
            });

            WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Diagnosis.Summary", "[诊断] {0}", analysis.Summary));
            foreach (LogAnalysisFinding finding in analysis.Findings)
            {
                WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Diagnosis.Reason", "[诊断] 可能原因：{0}", finding.Title));
                foreach (string decision in finding.Decisions)
                {
                    WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Diagnosis.Suggestion", "[建议] {0}", decision));
                }

                foreach (string line in finding.Evidence)
                {
                    WriteLog(LaunchLogLevel.Warning, "  " + line);
                }
            }

            foreach (ModDependencyIssue issue in analysis.ModIssues)
            {
                WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Diagnosis.ModIssue", "[诊断] 模组问题：{0}", issue.ToString()));
            }

            if (!string.IsNullOrWhiteSpace(analysis.Summary)) message += "：" + analysis.Summary;

            RewindSnapshot? rescueSnapshot;
            string rescueDirectory;
            lock (_sync)
            {
                rescueSnapshot = _rescueSnapshot;
                rescueDirectory = _rescueDirectory;
            }
            ShowCrashPopup(analysis, rescueSnapshot is null
                ? null
                : new CrashRescueInfo(rescueDirectory, rescueSnapshot));
        }
        catch (Exception e)
        {
            WriteLog(LaunchLogLevel.Warning, L.T("Launch.Log.Diagnosis.Failed", "[诊断] 崩溃诊断失败：{0}", e.Message));
        }
        return message;
    }

    private void ShowCrashPopup(LogAnalysisResult analysis, CrashRescueInfo? rescue)
    {
        string instanceName = InstanceName;
        Dispatcher.UIThread.Post(() =>
        {
            try
            {
                Shell.Dialog(
                    CrashDialogContent.Build(analysis, instanceName, rescue),
                    L.T("Crash.Dialog.Title", "游戏崩溃分析"));
            }
            catch
            {
            }
        });
    }

    private string ResolveFailingStage()
    {
        LaunchStage? running = _stages.FirstOrDefault(stage => stage.State == LaunchStageState.Running);
        return running?.Id ?? "verify";
    }

    /// <summary>本轮是否仍是当前运行中的那一轮（未被取消、停止或被新一轮 ResetForRun 取代）。</summary>
    private bool IsCurrentRun(long? runGeneration)
    {
        lock (_sync)
        {
            return _running && (runGeneration is null || runGeneration.Value == _runGeneration);
        }
    }

    private void AppendLogTail(string text)
    {
        _logTail.Append(text).Append('\n');
        if (_logTail.Length > MaxLogTailChars)
        {
            _logTail.Remove(0, _logTail.Length - MaxLogTailChars);
        }
    }

    private void ResetForRun(string? instanceName, string? versionLabel)
    {
        CancellationTokenSource? previous;
        lock (_sync)
        {
            previous = _cts;
            _launchResult = null;
        }

        previous?.Cancel();
        previous?.Dispose();

        CancellationTokenSource cts = new();
        lock (_sync)
        {
            _cts = cts;
            _running = true;
            _runGeneration++;
            _windowReady = false;
            _lastDuration = TimeSpan.Zero;
            _stopwatch.Restart();
            _runStartedAtUtc = DateTimeOffset.UtcNow;
            _logTail.Clear();
            _logEntries.Clear();
            _lastCompleted = null;
            _gameDirectory = string.Empty;
            _rescueDirectory = string.Empty;
            _rescueSnapshot = null;
            InstanceName = string.IsNullOrWhiteSpace(instanceName) ? DefaultInstanceName : instanceName.Trim();
            VersionLabel = string.IsNullOrWhiteSpace(versionLabel) ? string.Empty : versionLabel.Trim();
            VersionId = string.Empty;
            foreach (LaunchStage stage in _stages)
            {
                stage.Progress = 0;
                stage.Duration = null;
                stage.StartedAtUtc = null;
                stage.EndedAtUtc = null;
                stage.ResetDetail();
                stage.State = LaunchStageState.Pending;
            }
        }

        Started?.Invoke(this, EventArgs.Empty);
        WriteLog(LaunchLogLevel.Info, L.T("Launch.Log.Init", "[launcher] 初始化启动流程 · {0}（{1}）",
            InstanceName, string.IsNullOrWhiteSpace(VersionLabel) ? "—" : VersionLabel));
    }

    private void SetStage(string stageId, double progress, LaunchStageState state, string? detail)
    {
        LaunchStage? stage = _stages.FirstOrDefault(item => string.Equals(item.Id, stageId, StringComparison.OrdinalIgnoreCase));
        if (stage is null) return;

        double overall;
        string activity;
        lock (_sync)
        {
            LaunchStageState previous = stage.State;
            DateTimeOffset now = DateTimeOffset.UtcNow;
            stage.State = state;
            stage.Progress = progress;
            if (!string.IsNullOrWhiteSpace(detail)) stage.Detail = detail;

            if (state == LaunchStageState.Running)
            {
                if (previous != LaunchStageState.Running)
                {
                    stage.StartedAtUtc = now;
                    stage.EndedAtUtc = null;
                    stage.Duration = null;
                }
            }
            else if (state is LaunchStageState.Succeeded or LaunchStageState.Failed or LaunchStageState.Skipped)
            {
                stage.EndedAtUtc ??= now;
                stage.Duration = stage.StartedAtUtc is { } started
                    ? stage.EndedAtUtc - started
                    : (stage.Duration ?? TimeSpan.Zero);
            }
            overall = _stages.Sum(item => item.Progress) / _stages.Count * 100;
            activity = string.IsNullOrWhiteSpace(detail) ? stage.Title : detail;
        }

        StageChanged?.Invoke(this, new LaunchStageChangedEventArgs
        {
            Stage = stage,
            OverallProgress = overall,
            Activity = activity,
        });
    }

    private void FinishRun(bool success, bool cancelled, int? exitCode, string message, TimeSpan duration,
        long? runGeneration = null)
    {
        TimeSpan total;
        lock (_sync)
        {
            if (!_running) return;
            // 带运行代号的收尾只允许作用于发起它的那一轮；上一轮迟到的回调直接作废。
            if (runGeneration is { } expected && expected != _runGeneration) return;
            _running = false;
            _lastDuration = duration > TimeSpan.Zero ? duration : _stopwatch.Elapsed;
            _stopwatch.Stop();
            DateTimeOffset now = DateTimeOffset.UtcNow;
            foreach (LaunchStage stage in _stages)
            {
                if (stage.State == LaunchStageState.Running)
                {
                    stage.State = cancelled ? LaunchStageState.Skipped : LaunchStageState.Succeeded;
                    stage.EndedAtUtc ??= now;
                    stage.Duration = stage.StartedAtUtc is { } started
                        ? stage.EndedAtUtc - started
                        : (stage.Duration ?? TimeSpan.Zero);
                }
            }
            total = _lastDuration;
        }

        WriteLog(cancelled ? LaunchLogLevel.Warning : success ? LaunchLogLevel.Success : LaunchLogLevel.Error,
            L.T("Launch.Log.Finish", "[launcher] {0}（用时 {1:0.0}s）", message, total.TotalSeconds));

        LaunchCompletedEventArgs completed = new()
        {
            Success = success,
            Cancelled = cancelled,
            ExitCode = exitCode,
            Message = message,
            Duration = total,
        };
        lock (_sync) _lastCompleted = completed;
        Completed?.Invoke(this, completed);
    }

    // ── 测试接缝（InternalsVisibleTo: Mofumofu.Launcher.Tests）────────────────────────
    // Headless 测试只走内存中的阶段 / 日志 / 事件，不会调用 GameLaunch，也不会启动任何真实 Minecraft 进程。

    internal bool BeginSimulatedRun(string instanceName, string? versionLabel = null, string? gameDirectory = null)
    {
        if (IsRunning) return false;
        ResetForRun(instanceName, versionLabel);
        lock (_sync) _gameDirectory = gameDirectory ?? string.Empty;
        SetStage("verify", 0, LaunchStageState.Running,
            L.T("Launch.Detail.PreVerifying", "MofuCore：解析版本 / 继承链 / 依赖库 / natives / Java"));
        return true;
    }

    internal void SimulateWindowReady()
    {
        if (!IsRunning || IsWindowReady) return;
        lock (_sync) _windowReady = true;
        MarkStage("process", L.T("Launch.Detail.ProcessStart", "Java 进程已启动"));
        MarkStage("window", L.T("Launch.Detail.WindowReady", "游戏窗口已就绪（检测到渲染线程输出）"));
        WriteLog(LaunchLogLevel.Success,
            L.T("Launch.Log.Real.WindowReady", "[launcher] 检测到游戏渲染线程输出，窗口已就绪"));
        WindowReady?.Invoke();
    }

    /// <summary>测试接缝：向当前模拟运行写入一条日志（走完整 LogAppended + 阶段推断路径）。</summary>
    internal void AppendSimulatedLog(LaunchLogLevel level, string text) => WriteLog(level, text);
}

/// <summary>
/// 从本地配置解析一次真实启动所需的 <see cref="MinecraftLaunchOptions"/>：
/// 游戏目录（config.minecraftPath）→ 选中实例（versions/&lt;实例名&gt;）→ Java（全局/实例配置/JAVA_HOME）。
/// 任一项缺失都返回 false 并给出可读原因，由调用方把失败原因展示在启动失败弹窗。
/// </summary>
internal static class LaunchRequestResolver
{
    public static string FallbackDisplayName
    {
        get
        {
            InstanceInfo? instance = SelectedInstance();
            return instance is null ? LaunchProgress.DefaultInstanceName : $"Minecraft {instance.Version} · {instance.Loader}";
        }
    }

    public static bool TryResolve(
        out MinecraftLaunchOptions options,
        out string displayName,
        out string versionLabel,
        out string reason)
    {
        options = new MinecraftLaunchOptions();
        InstanceInfo? instance = SelectedInstance();
        displayName = instance is null ? LaunchProgress.DefaultInstanceName : $"Minecraft {instance.Version} · {instance.Loader}";
        versionLabel = instance?.Name ?? string.Empty;
        reason = string.Empty;

        string minecraftDirectory = (YamlRead.GameDirectory ?? string.Empty).Trim();
        if (minecraftDirectory.Length == 0)
        {
            reason = L.T("Launch.Reason.NoGameDirectory", "未配置 Minecraft 游戏目录");
            return false;
        }
        if (!Directory.Exists(minecraftDirectory))
        {
            reason = L.T("Launch.Reason.DirectoryMissing", "游戏目录不存在：{0}", minecraftDirectory);
            return false;
        }
        if (instance is null || versionLabel.Length == 0)
        {
            reason = L.T("Launch.Reason.NoInstance", "没有可用的实例");
            return false;
        }

        string versionJson = Path.Combine(minecraftDirectory, "versions", versionLabel, versionLabel + ".json");
        if (!File.Exists(versionJson))
        {
            reason = L.T("Launch.Reason.VersionMissing", "未找到版本 {0}（{1}）", versionLabel, versionJson);
            return false;
        }

        GlobalLaunchSettings settings = YamlRead.LoadGlobalLaunchSettings();
        InstanceJavaConfig instanceConfig = YamlRead.LoadInstanceJavaConfig(
            Path.Combine(minecraftDirectory, "versions", versionLabel));

        // 实例自己的 java_config.yaml 比全局更具体，必须优先；之前只读全局，实例页设的 Java 完全不生效
        string javaExecutable = ResolveJavaExecutable(instanceConfig.JavaExecutable, settings.JavaExecutable);

        // 隔离目录缺失时创建而不是静默退回共根目录，否则存档/mods 会落回公共目录。
        string gameDirectory;
        try
        {
            gameDirectory = MofuCore.Launch.VersionIsolation.ResolveGameDirectory(
                minecraftDirectory, versionLabel, YamlRead.DefaultVersionIsolation);
        }
        catch (MofuCore.Launch.MinecraftLaunchException error)
        {
            reason = error.Message;
            return false;
        }

        int modCount = instance.ModCount;
        try
        {
            string modsDirectory = Path.Combine(gameDirectory, "mods");
            if (Directory.Exists(modsDirectory))
                modCount = Directory.EnumerateFiles(modsDirectory, "*.jar").Count();
        }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
        var memory = MofuCore.Launch.MemoryAllocation.Resolve(settings, instanceConfig, modCount,
            !string.Equals(instance.Loader, "Vanilla", StringComparison.OrdinalIgnoreCase));

            options = new MinecraftLaunchOptions
            {
                MinecraftDirectory = minecraftDirectory,
                GameDirectory = gameDirectory,
                VersionId = versionLabel,
                // 账号在真正启动前由 LaunchAccountResolver 按凭据存储解析（正版 / 皮肤站 / 离线），
                // 这里不能塞一个离线身份兜底，否则正版与皮肤站账号会被静默降级
                Account = null,
            JavaExecutable = javaExecutable,
            JavaRuntimeDirectory = JavaDownload.GetRuntimeDirectory(minecraftDirectory),
            MinimumMemoryMb = memory.MinimumMb,
            MaximumMemoryMb = memory.MaximumMb,
            AutomaticMemory = memory.Automatic,
            WindowWidth = settings.WindowWidth,
            WindowHeight = settings.WindowHeight,
            ProcessPriority = settings.ProcessPriority,
            WrapperCommand = settings.WrapperCommand,
            // 代理设置保存在 Launcher 的 LocalSettings（含加密密码），不在 MofuCore 的 GlobalLaunchSettings 里。
            Proxy = LocalSettings.Current.BuildLaunchProxySettings(),
            LaunchFullscreen = settings.LaunchFullscreen,
            JvmTuning = settings.JvmTuning,
            AllowUnsafeVersionJvmArguments = settings.AllowUnsafeVersionJvmArguments,
            AdditionalJvmArguments = [.. settings.AdditionalJvmArguments, .. instanceConfig.AdditionalJvmArguments],
            AdditionalGameArguments = [.. settings.AdditionalGameArguments, .. instanceConfig.AdditionalGameArguments],
        };
        foreach ((string key, string value) in ParseEnvironmentVariables(settings.AdditionalEnvironmentVariables))
        {
            options.EnvironmentVariables[key] = value;
        }
        return true;
    }

    private static InstanceInfo? SelectedInstance()
    {
        try
        {
            string root = (YamlRead.GameDirectory ?? string.Empty).Trim();
            if (root.Length == 0 || !Directory.Exists(root)) return null;

            string versionsRoot = Path.Combine(root, "versions");
            if (!Directory.Exists(versionsRoot)) return null;

            // 用 GameState 的实时选择：开始栏 / 小组件 / 下载页安装后选中实例都走 SetVersion（同时写入 LocalSettings）；
            // ApplyInstanceSnapshots 的兜底选中只写 GameState。只读 LocalSettings 会拉起旧实例。
            string selectedId = GameState.HasSelectedVersion
                ? GameState.SelectedVersion.Trim()
                : (LocalSettings.Current.SelectedInstanceId ?? string.Empty).Trim();
            List<string> candidateIds = [];
            foreach (string directory in Directory.GetDirectories(versionsRoot))
            {
                string? name = Path.GetFileName(directory);
                if (string.IsNullOrWhiteSpace(name)) continue;
                if (!File.Exists(Path.Combine(directory, name + ".json"))) continue;
                if (string.Equals(name, selectedId, StringComparison.OrdinalIgnoreCase))
                {
                    candidateIds.Insert(0, name);
                }
                else if (selectedId.Length == 0)
                {
                    candidateIds.Add(name);
                }
            }

            MofuCore.Launch.VersionLoader versionLoader = new();
            MofuCore.Launch.LaunchProfile? profile = null;
            string id = string.Empty;
            foreach (string candidate in candidateIds)
            {
                profile = versionLoader.TryLoad(root, candidate);
                if (profile is not null)
                {
                    id = candidate;
                    break;
                }
            }

            // 保留选中的实例，让启动管线有机会修复损坏的版本描述；绝不换成其他实例。
            if (profile is null && selectedId.Length > 0 && candidateIds.Count > 0)
            {
                id = candidateIds[0];
                profile = new MofuCore.Launch.LaunchProfile();
            }
            if (profile is null) return null;
            string probe = (profile.InheritsFrom + " " + profile.MainClass + " " + profile.SourceId + " " + id).ToLowerInvariant();
            string loader = probe.Contains("neoforge") ? "NeoForge"
                : (probe.Contains("cleanroom") || probe.Contains("cleanroommc")) ? "Cleanroom"
                : (probe.Contains("liteloader") || probe.Contains("com.mumfrey")) ? "LiteLoader"
                : (probe.Contains("legacy-fabric") || probe.Contains("legacyfabric")) ? "LegacyFabric"
                : probe.Contains("quilt") ? "Quilt"
                : probe.Contains("fabric") ? "Fabric"
                : probe.Contains("forge") ? "Forge"
                : "Vanilla";
            string version = !string.IsNullOrWhiteSpace(profile.InheritsFrom)
                ? profile.InheritsFrom
                : !string.IsNullOrWhiteSpace(profile.ClientVersion) ? profile.ClientVersion : id;

            return new InstanceInfo(
                id,
                id,
                version,
                loader,
                InstanceIcons.AssetPath("vanilla"),
                string.Empty,
                string.Empty,
                YamlRead.JavaExecutable,
                YamlRead.LoadGlobalLaunchSettings().MaximumMemoryMb,
                0,
                0,
                true);
        }
        catch (Exception)
        {
            return null;
        }
    }

    internal static string ResolveJavaExecutable(string configured, string instanceJava)
    {
        string trimmed = (configured ?? string.Empty).Trim().Trim('"');
        if (trimmed.Length > 0 &&
            !string.Equals(trimmed, YamlRead.Keys.AutomaticJavaValue, StringComparison.OrdinalIgnoreCase) &&
            File.Exists(trimmed))
        {
            return trimmed;
        }

        string instanceTrimmed = (instanceJava ?? string.Empty).Trim().Trim('"');
        if (instanceTrimmed.Length > 0 && File.Exists(instanceTrimmed))
        {
            return instanceTrimmed;
        }

        string? javaHome = Environment.GetEnvironmentVariable("JAVA_HOME");
        if (!string.IsNullOrWhiteSpace(javaHome))
        {
            string candidate = Path.Combine(javaHome, "bin", OperatingSystem.IsWindows() ? "java.exe" : "java");
            if (File.Exists(candidate)) return candidate;
        }

        return string.Empty;
    }

    private static (string Key, string Value)[] ParseEnvironmentVariables(IEnumerable<string>? entries)
    {
        List<(string Key, string Value)> result = [];
        foreach (string? entry in entries ?? [])
        {
            if (string.IsNullOrWhiteSpace(entry)) continue;
            int index = entry.IndexOf('=');
            if (index <= 0 || index >= entry.Length - 1) continue;
            string key = entry[..index].Trim();
            if (key.Length == 0) continue;
            result.Add((key, entry[(index + 1)..].Trim()));
        }
        return result.ToArray();
    }
}
