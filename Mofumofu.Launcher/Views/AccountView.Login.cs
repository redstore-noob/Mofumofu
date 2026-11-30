using System;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Controls;
using Avalonia.Threading;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;
using MofuCore.Account;
using MofuCore.Config;

namespace Mofumofu.Launcher.Views;

/// <summary>账户页 · Microsoft 正版登录：系统浏览器授权 + 主窗口内分步进度。</summary>
public partial class AccountView
{
    // ---------------- 正版登录（系统浏览器 + 主窗口内分步处理过程） ----------------

    private async void StartPremiumLogin()
    {
        if (_loginCts is not null)
        {
            Shell.Toast(L.T("Account.Login.Busy", "已有登录流程正在进行"));

            return;
        }

        var cts = new CancellationTokenSource();
        _loginCts = cts;

        var panel = new LoginProgressPanel();
        panel.CancelRequested += () => cts.Cancel();
        panel.CloseRequested += () => CloseActiveDialog(panel);
        panel.RetryRequested += () =>
        {
            CloseActiveDialog(panel);
            StartPremiumLogin();
        };

        Shell.Dialog(panel, L.T("Account.Login.DialogTitle", "Microsoft 登录"));

        var progress = new Progress<LoginStep>(step => panel.Advance(step));

        try
        {
            var account = await MinecraftTokenHandle.StartBrowserLoginAsync(
                url =>
                {
                    Dispatcher.UIThread.Post(() => OpenLoginPage(url, cts));

                    return Task.CompletedTask;
                },
                progress,
                cts.Token);

            var row = await AddLoggedInAccountAsync(account);
            var head = await SkinHeadService.LoadHeadAsync(row.Name);
            panel.ShowSuccess(row.Name, head);
            Shell.Toast(L.T("Account.Toast.LoginSucceeded", "已添加正版账号「{0}」", row.Name));
        }
        catch (OperationCanceledException)
        {
            if (_loginBrowserError is { Length: > 0 } browserError)
            {
                panel.ShowFailure(browserError);
                Shell.Toast(L.T("Account.Toast.LoginFailed", "登录失败：{0}", browserError));
            }
            else
            {
                panel.ShowCancelled();
                Shell.Toast(L.T("Account.Toast.LoginCancelled", "已取消 Microsoft 登录"));
            }
        }
        catch (MicrosoftAuthenticationException error)
        {
            SkinLog("premium login failed", error);
            panel.ShowFailure(error.Message);
            Shell.Toast(L.T("Account.Toast.LoginFailed", "登录失败：{0}", error.Message));
        }
        catch (Exception error)
        {
            SkinLog("premium login crashed", error);
            panel.ShowFailure(error.Message);
            Shell.Toast(L.T("Account.Toast.LoginFailed", "登录失败：{0}", error.Message));
        }
        finally
        {
            _loginWindow?.CloseSilently();
            _loginWindow = null;
            _loginBrowserError = null;
            _loginCts = null;
            cts.Dispose();
        }
    }

    private void OpenLoginPage(string url, CancellationTokenSource cts)
    {
        var window = LoginBrowserWindow.Show(url, cts.Cancel, () => OpenSystemLoginPage(url, cts));
        if (window is not null)
        {
            _loginWindow = window;
            return;
        }

        OpenSystemLoginPage(url, cts);
    }

    private void OpenSystemLoginPage(string url, CancellationTokenSource cts)
    {
        if (OpenLinkBrowser.TryOpenLogin(url, out string error)) return;

        SkinLog("open login browser failed", new InvalidOperationException(error));
        _loginBrowserError = L.T("Account.Login.WindowError", "无法打开系统浏览器：{0}", error);
        cts.Cancel();
    }

    /// <summary>把登录成功的账号加进列表并选中（同名离线账号会被升级成正版）。</summary>
    private async Task<AccountRow> AddLoggedInAccountAsync(MicrosoftAccount account)
    {
        var name = string.IsNullOrWhiteSpace(account.Username) ? "Minecraft" : account.Username.Trim();

        AccountRow? row = null;
        foreach (var candidate in _accounts)
        {
            if (!string.Equals(candidate.Name, name, StringComparison.OrdinalIgnoreCase)) continue;

            if (candidate.IsMicrosoft)
            {
                row = candidate;
            }
            else
            {
                // 离线账号升级成正版：原位替换，保留默认标记
                var index = _accounts.IndexOf(candidate);
                _accounts.RemoveAt(index);
                row = new AccountRow(name, true, candidate.IsDefault) { Uuid = account.Uuid };
                _accounts.Insert(index, row);
            }

            break;
        }

        if (row is null)
        {
            var makeDefault = _accounts.All(candidate => !candidate.IsDefault);
            row = new AccountRow(name, true, makeDefault) { Uuid = account.Uuid };
            _accounts.Insert(0, row);
        }

        LocalSettings.Current.SelectedAccountName = row.Name;
        try
        {
            new MinecraftTokenHandle().RemoveOfflineAccount(name);
        }
        catch (Exception error)
        {
            SkinLog("upgrade offline account failed", error);
        }

        LocalSettings.Save();
        GameState.SetAccount(row.Name);

        Select(row);

        await ApplySkinPaletteAsync(row);
        SkinHeadService.Invalidate(name);

        return row;
    }
}
