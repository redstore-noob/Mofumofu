using System;
using System.Collections.Generic;
using System.Threading.Tasks;
using Avalonia.Threading;
using MofuCore.Launch;
using Mofumofu.Launcher.Views;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

/// <summary>开始栏启动按钮 / 实例页启动按钮的三态。</summary>
public enum LaunchUiState
{
    Idle,
    Launching,
    Running,
}

/// <summary>
/// 启动协调层：所有启动入口（开始栏、实例页、Agent 工具、插件 API、小组件、崩溃弹窗重试）
/// 都收敛到这里，由它驱动 <see cref="LaunchProgress"/> 与 <see cref="GameState"/>，
/// 并把进度 / 状态变化统一派发到 UI 线程。
/// </summary>
public sealed class LaunchController
{
    public static LaunchController Shared { get; } = new();

    private readonly LaunchProgress _progress = LaunchProgress.Shared;
    private readonly object _sync = new();
    private bool _busy;
    private bool _preparing;
    private int _startEpoch;
    private LaunchUiState _state = LaunchUiState.Idle;
    private double _overall;
    private string _activity = string.Empty;

    private LaunchController()
    {
        _progress.Started += (_, _) => OnUi(() =>
        {
            _overall = 0;
            _activity = L.T("Launch.Button.Launching", "正在启动…");
            GameState.Start();
            SetState(LaunchUiState.Launching);
            ProgressChanged?.Invoke(_overall, _activity);
        });

        _progress.StageChanged += (_, e) => OnUi(() =>
        {
            _overall = e.OverallProgress;
            _activity = e.Stage.Title;
            ProgressChanged?.Invoke(_overall, _activity);
        });

        _progress.WindowReady += () => OnUi(() =>
        {
            // 先置位窗口就绪状态（触发启动器省内存清理），再切到「游戏运行中」。
            GameState.MarkWindowReady();
            SetState(LaunchUiState.Running);
        });

        _progress.Completed += (_, e) => OnUi(() => OnCompleted(e));
    }

    public LaunchUiState State
    {
        get { lock (_sync) return _state; }
    }

    /// <summary>当前总进度（0-100）。</summary>
    public double OverallProgress
    {
        get { lock (_sync) return _overall; }
    }

    /// <summary>当前阶段文案。</summary>
    public string Activity
    {
        get { lock (_sync) return _activity; }
    }

    public event Action<LaunchUiState>? StateChanged;

    public event Action<double, string>? ProgressChanged;

    /// <summary>启动按钮的唯一入口：空闲时启动，启动中取消，运行中停止游戏。</summary>
    public bool Toggle()
    {
        switch (State)
        {
            case LaunchUiState.Idle:
                return StartInteractive();
            case LaunchUiState.Launching:
                Cancel();
                return true;
            default:
                Stop();
                return true;
        }
    }

    /// <summary>交互式启动：解析当前实例后发起真实启动；解析失败或启动器正忙时直接弹失败窗。</summary>
    public bool StartInteractive()
    {
        int epoch = 0;
        lock (_sync)
        {
            if (_busy || _preparing || _progress.IsRunning)
            {
                epoch = 0;
            }
            else
            {
                _preparing = true;
                epoch = ++_startEpoch;
            }
        }

        if (epoch == 0)
        {
            ShowFailure(L.T("Launch.Failed.Busy", "启动器正忙，请稍后再试"));
            return false;
        }

        // 点击即反馈：状态、主按钮与全局浮层在点击的同一帧切到「正在启动…」，
        // 再把可能耗时的实例 / Java 解析放到后台线程，避免同步扫目录时看起来没反应。
        lock (_sync)
        {
            _overall = 0;
            _activity = L.T("Launch.Button.Launching", "正在启动…");
        }

        GameState.Start();
        SetState(LaunchUiState.Launching);
        ProgressChanged?.Invoke(0, _activity);

        _ = Task.Run(() => ResolveInteractiveStart(epoch));
        return true;
    }

    private void ResolveInteractiveStart(int epoch)
    {
        bool resolved;
        MinecraftLaunchOptions? options = null;
        string displayName = string.Empty;
        string versionLabel = string.Empty;
        string reason = string.Empty;

        try
        {
            resolved = LaunchRequestResolver.TryResolve(out MinecraftLaunchOptions resolvedOptions,
                out displayName, out versionLabel, out reason);
            options = resolvedOptions;
        }
        catch (Exception ex)
        {
            resolved = false;
            reason = ex.Message;
        }

        Dispatcher.UIThread.Post(() =>
            ContinueInteractiveStart(epoch, resolved, options, displayName, versionLabel, reason));
    }

    private void ContinueInteractiveStart(int epoch, bool resolved, MinecraftLaunchOptions? options,
        string displayName, string versionLabel, string reason)
    {
        lock (_sync)
        {
            // 已被取消，或被另一次启动取代：旧解析结果直接丢弃。
            if (!_preparing || epoch != _startEpoch) return;
        }

        if (!resolved || options is null)
        {
            AbortInteractiveStart(epoch, reason);
            return;
        }

        lock (_sync)
        {
            if (!_preparing || epoch != _startEpoch) return;
            _preparing = false;
            _busy = true;
        }

        bool started;
        try
        {
            started = _progress.StartReal(options, displayName, versionLabel);
        }
        catch (Exception ex)
        {
            started = false;
            reason = ex.Message;
        }
        finally
        {
            lock (_sync) _busy = false;
        }

        if (started) return;

        lock (_sync)
        {
            if (epoch != _startEpoch || _state != LaunchUiState.Launching || _progress.IsRunning) return;
        }

        AbortInteractiveStart(epoch, string.IsNullOrWhiteSpace(reason)
            ? L.T("Launch.Failed.Busy", "启动器正忙，请稍后再试")
            : reason);
    }

    private void AbortInteractiveStart(int epoch, string reason)
    {
        lock (_sync)
        {
            if (epoch != _startEpoch) return;
            _preparing = false;
            _startEpoch++;
            _overall = 0;
            _activity = string.Empty;
        }

        GameState.Stop();
        SetState(LaunchUiState.Idle);
        ProgressChanged?.Invoke(0, string.Empty);
        ShowFailure(string.IsNullOrWhiteSpace(reason)
            ? L.T("Launch.Failed.Busy", "启动器正忙，请稍后再试")
            : reason);
    }

    /// <summary>
    /// 用现成的启动参数发起启动（插件 / Agent / 小组件用）。返回 false 表示启动器正忙，
    /// 调用方自行决定抛异常还是提示。
    /// </summary>
    public bool Start(MinecraftLaunchOptions options, string? displayName = null, string? versionLabel = null,
        IEnumerable<string>? extraGameArgs = null)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (extraGameArgs is not null)
        {
            foreach (string argument in extraGameArgs) options.AdditionalGameArguments.Add(argument);
        }

        lock (_sync)
        {
            if (_busy || _preparing || _progress.IsRunning) return false;
            _busy = true;
        }

        try
        {
            return _progress.StartReal(options, displayName, versionLabel);
        }
        finally
        {
            lock (_sync) _busy = false;
        }
    }

    /// <summary>取消正在进行的启动，立即生效。</summary>
    public void Cancel()
    {
        bool wasPreparing = false;
        lock (_sync)
        {
            if (_preparing)
            {
                _preparing = false;
                _startEpoch++;
                wasPreparing = true;
            }
        }

        if (wasPreparing)
        {
            lock (_sync)
            {
                _overall = 0;
                _activity = string.Empty;
            }

            GameState.Stop();
            SetState(LaunchUiState.Idle);
            ProgressChanged?.Invoke(0, string.Empty);
            Shell.Toast(L.T("Launch.Toast.Cancelled", "已取消启动"));
            return;
        }

        _progress.Cancel();
    }

    /// <summary>停止正在运行的游戏，立即生效。</summary>
    public void Stop()
    {
        _progress.Cancel();
        GameLaunch.Shared.TryStopGame();
    }

    private void OnCompleted(LaunchCompletedEventArgs e)
    {
        GameState.Stop();
        SetState(LaunchUiState.Idle);

        if (e.Cancelled)
        {
            Shell.Toast(L.T("Launch.Toast.Cancelled", "已取消启动"));
            return;
        }

        // ExitCode 有值说明游戏进程起来之后才退出，属崩溃，崩溃分析弹窗已经在 LaunchProgress 里弹过。
        if (!e.Success && e.ExitCode is null) ShowFailure(e.Message, FirstFailedStageId());
    }

    private static string? FirstFailedStageId()
    {
        foreach (LaunchStage stage in LaunchProgress.Shared.Stages)
        {
            if (stage.State == LaunchStageState.Failed) return stage.Id;
        }
        return null;
    }

    private static void ShowFailure(string reason, string? failedStageId = null)
    {
        try
        {
            Shell.Dialog(
                LaunchFailedDialogContent.Build(reason, LaunchProgress.Shared.InstanceName, failedStageId),
                L.T("Launch.Failed.Title", "启动失败"));
        }
        catch
        {
        }
    }

    private void SetState(LaunchUiState state)
    {
        lock (_sync)
        {
            if (_state == state) return;
            _state = state;
        }

        StateChanged?.Invoke(state);
    }

    private static void OnUi(Action action)
    {
        if (Dispatcher.UIThread.CheckAccess()) action();
        else Dispatcher.UIThread.Post(action);
    }
}
