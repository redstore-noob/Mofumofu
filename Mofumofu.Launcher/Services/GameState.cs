using System;
using Avalonia.Threading;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

public static class GameState
{
    private static readonly object _sync = new();
    private static bool _isRunning;
    private static bool _gameWindowReady;
    private static bool _versionExplicitlySet;
    private static bool _accountExplicitlySet;
    // 内部只保存原始选中值（空串表示未选择），绝不缓存本地化占位文案：
    // 否则在 A 语言下缓存「No version」，切到 B 语言后 HasSelectedVersion 与 B 语言占位文案比较不相等，
    // 就会把占位文案当成真实实例名去解析 servers.dat / 启动路径。
    private static string _selectedVersion = string.Empty;
    private static string _selectedAccount = string.Empty;

    public static bool IsRunning { get { lock (_sync) return _isRunning; } }

    /// <summary>
    /// 本轮游戏窗口是否已就绪（<see cref="LaunchProgress.WindowReady"/> 检测到渲染线程输出）。
    /// 游戏会话本身在点击启动（进入「正在启动…」）时开始，但省内存清理只在这个信号置位后才执行。
    /// </summary>
    public static bool IsGameWindowReady { get { lock (_sync) return _gameWindowReady; } }

    public static string SelectedVersion
    {
        get
        {
            lock (_sync)
            {
                string raw = EffectiveVersionRawUnsafe();
                return string.IsNullOrWhiteSpace(raw)
                    ? L.T("Shell.StartBar.NoVersion", "未选择版本")
                    : raw;
            }
        }
    }

    public static string SelectedAccount
    {
        get
        {
            lock (_sync)
            {
                string raw = EffectiveAccountRawUnsafe();
                return string.IsNullOrWhiteSpace(raw)
                    ? L.T("Shell.StartBar.NoAccount", "未选择账号")
                    : raw;
            }
        }
    }

    public static string VersionName => SelectedVersion;

    public static string AccountName => SelectedAccount;

    public static bool HasSelectedVersion
    {
        get
        {
            lock (_sync)
            {
                return !string.IsNullOrWhiteSpace(EffectiveVersionRawUnsafe());
            }
        }
    }

    /// <summary>
    /// 是否真的选了账号。没选时 <see cref="SelectedAccount"/> 返回的是「未选择账号」占位文案，
    /// 调用方不能把它当成账号名用（和 <see cref="HasSelectedVersion"/> 对「未选择版本」的处理一致）。
    /// </summary>
    public static bool HasSelectedAccount
    {
        get
        {
            lock (_sync)
            {
                return !string.IsNullOrWhiteSpace(EffectiveAccountRawUnsafe());
            }
        }
    }

    public static event Action? Changed;

    /// <summary>游戏窗口就绪状态变化（就绪 / 会话结束）；只由 <see cref="MarkWindowReady"/> 与 <see cref="Stop"/> 触发。</summary>
    public static event Action? GameWindowReadyChanged;

    public static void Start()
    {
        lock (_sync)
        {
            if (_isRunning) return;
            _isRunning = true;
            _gameWindowReady = false;
        }

        // 游戏真的跑起来了：进入游戏会话，让动态动效策略自动停用动效。
        PerformancePolicy.EnterGameSession();
        RaiseChanged();
    }

    /// <summary>LaunchProgress 检测到游戏窗口就绪：只在本次启动仍在进行时生效，旧运行的迟到回调会被忽略。</summary>
    internal static void MarkWindowReady()
    {
        lock (_sync)
        {
            if (!_isRunning || _gameWindowReady) return;
            _gameWindowReady = true;
        }

        GameWindowReadyChanged?.Invoke();
    }

    public static void Stop()
    {
        bool wasReady;
        lock (_sync)
        {
            if (!_isRunning && !_gameWindowReady) return;
            wasReady = _gameWindowReady;
            _isRunning = false;
            _gameWindowReady = false;
        }

        // 最后一个游戏进程退出：结束游戏会话，动态动效策略随之恢复。
        PerformancePolicy.LeaveGameSession();
        RaiseChanged();
        if (wasReady) GameWindowReadyChanged?.Invoke();
    }

    public static void SetVersion(string version)
    {
        string trimmed = (version ?? string.Empty).Trim();
        bool changed;
        lock (_sync)
        {
            string previousEffective = EffectiveVersionRawUnsafe();
            changed = !string.Equals(trimmed, previousEffective, StringComparison.Ordinal);
            _selectedVersion = trimmed;
            _versionExplicitlySet = true;
        }

        // 当前实例选择必须同时落进 LocalSettings：启动管线、Agent 工具、插件 API 以及下次启动
        // 都按 LocalSettings.SelectedInstanceId 读取「当前实例」。只在 GameState 里记一份的话，
        // 下载页安装新版本 / 实例更新 / 桌面小组件选中实例后，按启动键拉起的仍是旧实例。
        // 空串同样要落盘与标记显式：删除最后一个实例时（MainWindow / InstancesView）调用 SetVersion("") 清空选择。
        PersistSelectedVersion(trimmed);
        if (changed) RaiseChanged();
    }

    private static void PersistSelectedVersion(string version)
    {
        if (!string.Equals(LocalSettings.Current.SelectedInstanceId, version, StringComparison.Ordinal))
        {
            LocalSettings.Current.SelectedInstanceId = version;
            LocalSettings.Save();
        }
    }

    /// <summary>
    /// 设置当前显式选中账号并触发 Changed。修复：调用方先写 LocalSettings 再调 SetAccount 时，
    /// 不能因 SelectedAccount getter 读到刚写入的新值而误判相等提前 return（否则 _accountExplicitlySet 与
    /// GameState.Changed 都不生效，开始栏仍显示旧账号但启动用新账号）。持久化由 UI 调用方显式写 LocalSettings。
    /// </summary>
    public static void SetAccount(string account)
    {
        string trimmed = (account ?? string.Empty).Trim();
        if (trimmed.Length == 0) return;

        bool changed;
        lock (_sync)
        {
            string previousEffective = EffectiveAccountRawUnsafe();
            changed = !_accountExplicitlySet || !string.Equals(trimmed, previousEffective, StringComparison.Ordinal);
            _selectedAccount = trimmed;
            _accountExplicitlySet = true;
        }

        if (changed) RaiseChanged();
    }

    /// <summary>
    /// 清空显式账号选择（最后一个账号被删除时调用）：退回本地设置里的默认值。
    /// <see cref="SetAccount"/> 拒绝空串，删账号后不清这里，开始栏会一直显示已删除的账号。
    /// </summary>
    public static void ClearAccount()
    {
        lock (_sync)
        {
            _accountExplicitlySet = false;
            _selectedAccount = string.Empty;
        }
        RaiseChanged();
    }

    /// <summary>测试用：清掉显式选择，回到 LocalSettings 里的默认值（不触发持久化、不改运行状态）。</summary>
    internal static void ResetForTests()
    {
        lock (_sync)
        {
            _versionExplicitlySet = false;
            _accountExplicitlySet = false;
            _selectedVersion = string.Empty;
            _selectedAccount = string.Empty;
        }
    }

    /// <summary>状态变更统一派发到 UI 线程，避免后台回调直接触发 UI。</summary>
    private static void RaiseChanged()
    {
        var handler = Changed;
        if (handler is null) return;
        if (Dispatcher.UIThread.CheckAccess()) handler();
        else Dispatcher.UIThread.Post(handler);
    }

    private static string EffectiveVersionRawUnsafe()
    {
        if (_versionExplicitlySet) return _selectedVersion;
        var saved = LocalSettings.Current.SelectedInstanceId;
        return string.IsNullOrWhiteSpace(saved) ? _selectedVersion : saved;
    }

    private static string EffectiveAccountRawUnsafe()
    {
        if (_accountExplicitlySet) return _selectedAccount;
        var saved = LocalSettings.Current.SelectedAccountName;
        return string.IsNullOrWhiteSpace(saved) ? _selectedAccount : saved;
    }
}
