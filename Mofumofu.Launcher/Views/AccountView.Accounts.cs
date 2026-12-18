using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;
using MofuCore.Account;
using MofuCore.Config;

namespace Mofumofu.Launcher.Views;

/// <summary>账户页 · 账号列表：从凭据存储加载，以及添加 / 删除 / 设默认。</summary>
public partial class AccountView
{
    // ---------------- 账号列表 ----------------

    /// <summary>账号列表来自真实存储：MofuCore 的 Microsoft / Authlib 凭据 + 本机离线账号。</summary>
    private void LoadAccounts()
    {
        _accounts.Clear();
        string selected = LocalSettings.Current.SelectedAccountName;
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);

        try
        {
            var handle = new MinecraftTokenHandle();
            foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
            {
                if (string.IsNullOrWhiteSpace(account.Username) || !names.Add(account.Username)) continue;
                _accounts.Add(new AccountRow(account.Username, true, false)
                {
                    Uuid = account.Uuid,
                    CustomSkinPath = SkinTextureService.ExistingCustomSkin(account.Username),
                    LocalCapePath = SkinTextureService.ExistingCape(account.Username),
                });
            }

            foreach (AuthlibCredential credential in handle.LoadAuthlibCredentials())
            {
                string name = string.IsNullOrWhiteSpace(credential.ProfileName)
                    ? credential.Username
                    : credential.ProfileName;
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name)) continue;
                _accounts.Add(new AccountRow(name, false, false)
                {
                    CustomSkinPath = SkinTextureService.ExistingCustomSkin(name),
                    LocalCapePath = SkinTextureService.ExistingCape(name),
                });
            }

            foreach (string name in handle.LoadOfflineAccounts())
            {
                if (string.IsNullOrWhiteSpace(name) || !names.Add(name)) continue;
                _accounts.Add(new AccountRow(name, false, false)
                {
                    CustomSkinPath = SkinTextureService.ExistingCustomSkin(name),
                    LocalCapePath = SkinTextureService.ExistingCape(name),
                });
            }
        }
        catch (Exception error)
        {
            SkinLog("load stored accounts failed", error);
        }

        AccountRow? defaultRow = _accounts.FirstOrDefault(row =>
            string.Equals(row.Name, selected, StringComparison.OrdinalIgnoreCase));
        if (defaultRow is null && _accounts.Count > 0)
        {
            defaultRow = _accounts[0];
            LocalSettings.Save();
        }
        if (defaultRow is not null) defaultRow.IsDefault = true;

        Select(defaultRow);

        foreach (var row in _accounts)
        {
            _ = LoadAccountHeadAsync(row);
        }

        // 账户读取链路：给皮肤站凭据保活，刷新成功即把新令牌写回凭据存储
        _ = RefreshAuthlibTokensAsync();
    }

    /// <summary>
    /// 皮肤站凭据保活：validate 失效则 refresh，刷新成功后把新 AccessToken 写回凭据存储，
    /// 供后续启动链路读取。皮肤站不可达时保持原凭据，不阻断界面。
    /// </summary>
    private async Task RefreshAuthlibTokensAsync()
    {
        try
        {
            var handle = new MinecraftTokenHandle();
            string clientToken = handle.GetOrCreateClientToken();
            foreach (AuthlibCredential credential in handle.LoadAuthlibCredentials())
            {
                if (string.IsNullOrWhiteSpace(credential.ApiRoot) ||
                    string.IsNullOrWhiteSpace(credential.AccessToken))
                {
                    continue;
                }

                try
                {
                    string freshToken = await handle.Authlib
                        .ValidateOrRefreshAsync(credential, clientToken).ConfigureAwait(false);
                    if (!string.Equals(freshToken, credential.AccessToken, StringComparison.Ordinal))
                    {
                        // 只更新仍存在的凭据：保活期间账号可能已被删除，不能把它写回库里
                        handle.UpdateAuthlibAccessToken(
                            credential.ProfileUuid, credential.ApiRoot, freshToken);
                    }
                }
                catch (Exception error)
                {
                    SkinLog($"authlib token refresh failed for {credential.ProfileName}", error);
                }
            }
        }
        catch (Exception error)
        {
            SkinLog("authlib token refresh failed", error);
        }
    }

    /// <summary>给账号列表行补真实皮肤头像（双层皮肤会叠帽子层）；失败保持首字母占位。</summary>
    private async Task LoadAccountHeadAsync(AccountRow row)
    {
        try
        {
            IImage? head = await SkinHeadService.LoadHeadAsync(row.Name);
            if (head is null)
            {
                var slim = SkinTextureService.FindChoice(row.OfflineSkinId).Slim;
                var texture = await SkinTextureService.ResolveAsync(row, slim, false, CancellationToken.None);
                var bytes = texture?.SkinDataUrl is { Length: > 0 } dataUrl ? SkinTextureService.TryDecodeDataUrl(dataUrl) : null;
                if (bytes is not null)
                {
                    head = SkinHeadService.ComposeHead(bytes);
                    if (head is null)
                    {
                        head = await Dispatcher.UIThread.InvokeAsync(
                            () => (IImage?)SkinHeadService.ComposeHead(bytes));
                    }
                }
            }

            if (head is not null) row.Head = head;
        }
        catch (Exception error)
        {
            SkinLog($"avatar head failed for {row.Name}", error);
        }
    }

    /// <summary>把账号设为默认：更新默认标记、本地设置与游戏状态（不改变当前选中的账号）。</summary>
    private void SetDefault(AccountRow row)
    {
        foreach (var account in _accounts) account.IsDefault = ReferenceEquals(account, row);

        LocalSettings.Current.SelectedAccountName = row.Name;
        LocalSettings.Save();
        GameState.SetAccount(row.Name);
        AccountsChanged.Notify();
        Shell.Toast(L.T("Account.Toast.SetDefault", "已把「{0}」设为默认账号", row.Name));
    }

    /// <summary>删除账号：从凭据存储移除并清理本地皮肤数据；删的是当前账号时选中相邻的一个，没有账号则清空预览。</summary>
    private void DeleteAccount(AccountRow row)
    {
        var index = _accounts.IndexOf(row);
        bool wasSelected = ReferenceEquals(_selectedRow, row);

        // 删除后从磁盘重新读一遍核对：没删掉就把原因直接提示出来，不能再假装成功
        string? deleteFailure = null;
        var handle = new MinecraftTokenHandle();
        string vaultDirectory = handle.Crypto.StorageDirectory;

        try
        {
            foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
            {
                if (string.Equals(account.Username, row.Name, StringComparison.OrdinalIgnoreCase))
                {
                    handle.RemoveMicrosoftAccount(account.Uuid);
                }
            }

            // 外置登录（authlib）账号：列表里显示的名字与加载时保持同一套取法
            foreach (AuthlibCredential credential in handle.LoadAuthlibCredentials())
            {
                string name = string.IsNullOrWhiteSpace(credential.ProfileName)
                    ? credential.Username
                    : credential.ProfileName;
                if (string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase))
                {
                    handle.RemoveAuthlibCredential(credential.ProfileUuid, credential.ApiRoot);
                }
            }

            handle.RemoveOfflineAccount(row.Name);

            bool stillThere = false;
            foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
            {
                stillThere |= string.Equals(account.Username, row.Name, StringComparison.OrdinalIgnoreCase);
            }

            foreach (AuthlibCredential credential in handle.LoadAuthlibCredentials())
            {
                string name = string.IsNullOrWhiteSpace(credential.ProfileName)
                    ? credential.Username
                    : credential.ProfileName;
                stillThere |= string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase);
            }

            foreach (string name in handle.LoadOfflineAccounts())
            {
                stillThere |= string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase);
            }

            if (stillThere)
            {
                deleteFailure = L.T("Account.Toast.DeleteStillThere", "重新读取后账号仍然存在");
            }
        }
        catch (Exception error)
        {
            SkinLog("remove stored account failed", error);
            deleteFailure = error.GetType().Name + ": " + error.Message;
        }

        // 凭据删干净后才清理该账号的本地数据：自定义皮肤 / 披风、Mojang 档案缓存、头像缓存。
        // 不清的话，同名账号重新添加时会顶着上一位的皮肤，看起来就像「没删掉」。
        if (deleteFailure is null)
        {
            try
            {
                SkinTextureService.DeleteCustomSkin(row.Name);
                SkinTextureService.DeleteCape(row.Name);
                MojangProfileService.DeleteCache(row.Name);
                SkinHeadService.Invalidate(row.Name);
            }
            catch (Exception error)
            {
                SkinLog("clean account local data failed", error);
            }
        }

        if (string.Equals(LocalSettings.Current.SelectedAccountName, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.SelectedAccountName = string.Empty;
        }

        _accounts.Remove(row);

        // 只有删的是当前账号才改选择；删别的账号不该把用户正在看的账号换掉
        if (wasSelected)
        {
            if (_accounts.Count > 0)
            {
                var next = _accounts[Math.Clamp(index, 0, _accounts.Count - 1)];
                foreach (var account in _accounts) account.IsDefault = ReferenceEquals(account, next);
                Select(next);
                LocalSettings.Current.SelectedAccountName = next.Name;
            }
            else
            {
                Select(null);
                ClearSkinPreview();
                // Select(null) 不会同步游戏状态：必须显式清空，否则开始栏一直显示已删除的账号
                GameState.ClearAccount();
            }
        }
        else if (GameState.HasSelectedAccount &&
                 string.Equals(GameState.SelectedAccount, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            // 游戏状态里残留着被删账号（例如之前在开始栏选过它）：指向现存账号或清空
            if (_accounts.Count > 0) GameState.SetAccount(_accounts[0].Name);
            else GameState.ClearAccount();
        }

        LocalSettings.Save();
        AccountsChanged.Notify();
        if (deleteFailure is null)
        {
            Shell.Toast(L.T("Account.Toast.Deleted", "已删除账号「{0}」", row.Name));
        }
        else
        {
            Shell.Toast(L.T("Account.Toast.DeleteFailed",
                "「{0}」没有从凭据库删掉：{1}（{2}）", row.Name, deleteFailure, vaultDirectory));
        }
    }

    // ---------------- 添加账号（三种类型共用同一个标签面板） ----------------

    private void ShowAddAccountDialog(Control? anchor)
    {
        var panel = new AddAccountPanel();
        panel.AccountAdded += name =>
        {
            CloseActiveDialog(panel);
            Shell.Toast(L.T("Account.Toast.Added", "已添加账号「{0}」", name));
        };

        Shell.Dialog(panel, L.T("Account.Add.Title", "添加账号"), anchor);
    }

    /// <summary>弹窗内容里的按钮：取它所在的 MofuDialogHost 关掉当前弹窗。</summary>
    private static void CloseActiveDialog(object? source)
    {
        if (source is Visual visual)
        {
            var host = visual.FindAncestorOfType<MofuDialogHost>(true);

            host?.Manager?.DismissDialog();
        }
    }
}
