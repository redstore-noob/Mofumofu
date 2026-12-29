using System;
using Avalonia.Threading;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

public static class GameState
{
    private static readonly object _sync = new();
    private static bool _isRunning;
    private static bool _versionExplicitlySet;
    private static bool _accountExplicitlySet;
    private static string _selectedVersion = DefaultVersion();
    private static string _selectedAccount = DefaultAccount();

    public static bool IsRunning { get { lock (_sync) return _isRunning; } }

    public static string SelectedVersion
    {
        get
        {
            lock (_sync)
            {
                if (_versionExplicitlySet) return _selectedVersion;
                var saved = LocalSettings.Current.SelectedInstanceId;
                return string.IsNullOrWhiteSpace(saved) ? _selectedVersion : saved;
            }
        }
    }

    public static string SelectedAccount
    {
        get
        {
            lock (_sync)
            {
                if (_accountExplicitlySet) return _selectedAccount;
                var saved = LocalSettings.Current.SelectedAccountName;
                return string.IsNullOrWhiteSpace(saved) ? _selectedAccount : saved;
            }
        }
    }

    public static string VersionName => SelectedVersion;

    public static string AccountName => SelectedAccount;

    public static bool HasSelectedVersion
    {
        get
        {
            var version = SelectedVersion;
            return !string.IsNullOrWhiteSpace(version)
                   && !string.Equals(version, L.T("Shell.StartBar.NoVersion", "未选择版本"),
                       StringComparison.Ordinal);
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
            var account = SelectedAccount;
            return !string.IsNullOrWhiteSpace(account)
                   && !string.Equals(account, L.T("Shell.StartBar.NoAccount", "未选择账号"),
                       StringComparison.Ordinal);
        }
    }

    public static event Action? Changed;

    public static void Start()
    {
        lock (_sync)
        {
            if (_isRunning) return;
            _isRunning = true;
        }

        // 游戏真的跑起来了：进入游戏会话，让动态动效策略自动停用动效。
        PerformancePolicy.EnterGameSession();
        RaiseChanged();
    }

    public static void Stop()
    {
        lock (_sync)
        {
            if (!_isRunning) return;
            _isRunning = false;
        }

        // 最后一个游戏进程退出：结束游戏会话，动态动效策略随之恢复。
        PerformancePolicy.LeaveGameSession();
        RaiseChanged();
    }

    public static void SetVersion(string version)
    {
        string trimmed = (version ?? string.Empty).Trim();
        if (trimmed.Length == 0) return;
        lock (_sync)
        {
            if (trimmed == SelectedVersion) return;
            _selectedVersion = trimmed;
            _versionExplicitlySet = true;
        }

        // 当前实例选择必须同时落进 LocalSettings：启动管线、Agent 工具、插件 API 以及下次启动
        // 都按 LocalSettings.SelectedInstanceId 读取「当前实例」。只在 GameState 里记一份的话，
        // 下载页安装新版本 / 实例更新 / 桌面小组件选中实例后，按启动键拉起的仍是旧实例。
        PersistSelectedVersion(trimmed);
        RaiseChanged();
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
            string previousEffective = _accountExplicitlySet
                ? _selectedAccount
                : (string.IsNullOrWhiteSpace(LocalSettings.Current.SelectedAccountName)
                    ? _selectedAccount
                    : LocalSettings.Current.SelectedAccountName);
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
            _selectedAccount = DefaultAccount();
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
            _selectedVersion = DefaultVersion();
            _selectedAccount = DefaultAccount();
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

    private static string DefaultVersion()
    {
        var saved = LocalSettings.Current.SelectedInstanceId;
        return string.IsNullOrWhiteSpace(saved)
            ? L.T("Shell.StartBar.NoVersion", "未选择版本")
            : saved;
    }

    private static string DefaultAccount()
    {
        var saved = LocalSettings.Current.SelectedAccountName;
        return string.IsNullOrWhiteSpace(saved)
            ? L.T("Shell.StartBar.NoAccount", "未选择账号")
            : saved;
    }
}
