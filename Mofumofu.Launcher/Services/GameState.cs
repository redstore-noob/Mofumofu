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

        // 游戏真的跑起来了：启动器进入低资源模式，把 CPU / GPU / 内存让给 Minecraft。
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

        // 最后一个游戏进程退出：回到用户选择的档位。
        PerformancePolicy.LeaveGameSession();
        RaiseChanged();
    }

    public static void SetVersion(string version)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(version) || version == SelectedVersion) return;
            _selectedVersion = version;
            _versionExplicitlySet = true;
        }
        RaiseChanged();
    }

    public static void SetAccount(string account)
    {
        lock (_sync)
        {
            if (string.IsNullOrWhiteSpace(account) || account == SelectedAccount) return;
            _selectedAccount = account;
            _accountExplicitlySet = true;
        }
        RaiseChanged();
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
