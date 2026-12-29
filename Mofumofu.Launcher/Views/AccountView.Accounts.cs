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

        try
        {
            foreach (AccountRow row in _accountLoader()) _accounts.Add(row);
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
        }

        if (defaultRow is not null)
        {
            defaultRow.IsDefault = true;
            // 回退到首行时也要把真实选中的名字写进 SelectedAccountName 与 GameState，
            // 不能只改内存高亮而留着磁盘上的旧账号名（否则下次启动又选中已删除的账号）。
            LocalSettings.Current.SelectedAccountName = defaultRow.Name;
            LocalSettings.Save();
            GameState.SetAccount(defaultRow.Name);
        }

        Select(defaultRow);
        // 空账号库时 Select(null) 会因为 _selectedRow 本来就是 null 提前返回，必须补一次：
        // 否则空状态引导（EmptyHint）与 Plate / Dock / AppearanceCard 的可见性从未初始化。
        UpdateIdentity();

        foreach (var row in _accounts)
        {
            _ = LoadAccountHeadAsync(row);
        }

        // 账户读取链路：给皮肤站凭据保活，刷新成功即把新令牌写回凭据存储。
        // 测试注入账号列表时不触碰真实凭据库，也不发起令牌保活网络请求。
        if (_usesRealAccountStore) _ = RefreshAuthlibTokensAsync();
    }

    /// <summary>
    /// 皮肤站凭据保活：validate 失效则 refresh，刷新成功后把新 AccessToken 写回凭据存储，
    /// 供后续启动链路读取。皮肤站不可达时保持原凭据，不阻断界面。
    /// </summary>
    private int _authlibKeepAliveRunning;

    private async Task RefreshAuthlibTokensAsync()
    {
        // 防止每次 LoadAccounts（构造、重挂载、AccountsChanged）叠加并发保活循环。
        if (Interlocked.CompareExchange(ref _authlibKeepAliveRunning, 1, 0) != 0) return;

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
                    AuthlibCredential refreshed = await handle.Authlib
                        .ValidateOrRefreshCredentialAsync(credential, clientToken).ConfigureAwait(false);
                    bool changed = !string.Equals(refreshed.AccessToken, credential.AccessToken, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.ClientToken, credential.ClientToken, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.ProfileName, credential.ProfileName, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.ProfileUuid, credential.ProfileUuid, StringComparison.Ordinal);
                    if (changed)
                    {
                        // 只更新仍存在的凭据：保活期间账号可能已被删除，不能把它写回库里
                        handle.UpdateAuthlibCredential(credential.ProfileUuid, credential.ApiRoot, refreshed);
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
        finally
        {
            Interlocked.Exchange(ref _authlibKeepAliveRunning, 0);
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

    /// <summary>
    /// 删除账号：只删除这一行对应的那一类那一条凭据（绝不把同名跨类型/跨皮肤站的账号一并删掉），
    /// 删除失败时保留 UI 行与当前选择不动。删的是当前账号时选中相邻的一个，没有账号则清空预览。
    /// </summary>
    private void DeleteAccount(AccountRow row)
    {
        var index = _accounts.IndexOf(row);
        bool wasSelected = ReferenceEquals(_selectedRow, row);

        string? deleteFailure = null;
        string vaultDirectory = string.Empty;

        try
        {
            var handle = new MinecraftTokenHandle();
            vaultDirectory = handle.Crypto.StorageDirectory;

            bool stillThere;
            if (row.IsMicrosoft)
            {
                string targetUuid = row.Uuid;
                foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
                {
                    bool match = targetUuid.Length > 0
                        ? string.Equals((account.Uuid ?? string.Empty).Replace("-", string.Empty),
                                        targetUuid.Replace("-", string.Empty), StringComparison.OrdinalIgnoreCase)
                        : string.Equals(account.Username, row.Name, StringComparison.OrdinalIgnoreCase);
                    if (match) handle.RemoveMicrosoftAccount(account.Uuid);
                }

                stillThere = handle.LoadMicrosoftAccounts().Any(account =>
                    string.Equals(account.Username, row.Name, StringComparison.OrdinalIgnoreCase) &&
                    (targetUuid.Length == 0 || string.Equals((account.Uuid ?? string.Empty).Replace("-", string.Empty),
                        targetUuid.Replace("-", string.Empty), StringComparison.OrdinalIgnoreCase)));
            }
            else if (row.IsAuthlib)
            {
                var credentials = handle.LoadAuthlibCredentials();
                AuthlibCredential? target = SkinTextureService.FindAuthlibCredential(credentials, row);
                if (target is not null)
                {
                    handle.RemoveAuthlibCredential(target.ProfileUuid, target.ApiRoot);
                }

                var after = handle.LoadAuthlibCredentials();
                stillThere = SkinTextureService.FindAuthlibCredential(after, row) is not null;
            }
            else
            {
                handle.RemoveOfflineAccount(row.Name);
                stillThere = handle.LoadOfflineAccounts().Any(name =>
                    string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase));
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

        if (deleteFailure is not null)
        {
            // 删除失败绝不能改 UI 列表或当前选中状态（否则界面以为删了，重启又冒出来且选择被偷换）。
            Shell.Toast(L.T("Account.Toast.DeleteFailed",
                "「{0}」没有从凭据库删掉：{1}（{2}）", row.Name, deleteFailure, vaultDirectory));
            return;
        }

        // 凭据删干净后才清理该账号的本地数据：自定义皮肤 / 披风、Mojang 档案缓存、头像缓存。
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

        _accounts.Remove(row);
        bool otherSameNameRemains = _accounts.Any(r =>
            string.Equals(r.Name, row.Name, StringComparison.OrdinalIgnoreCase));
        if (!otherSameNameRemains &&
            string.Equals(LocalSettings.Current.SelectedAccountName, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.SelectedAccountName = string.Empty;
        }

        // 只有删的是当前账号才改选择；删别的账号不该把用户正在看的账号换掉
        if (wasSelected)
        {
            if (_accounts.Count > 0)
            {
                var next = _accounts[Math.Clamp(index, 0, _accounts.Count - 1)];
                foreach (var account in _accounts) account.IsDefault = ReferenceEquals(account, next);
                LocalSettings.Current.SelectedAccountName = next.Name;
                GameState.SetAccount(next.Name);
                Select(next);
            }
            else
            {
                Select(null);
                ClearSkinPreview();
                // Select(null) 不会同步游戏状态：必须显式清空，否则开始栏一直显示已删除的账号
                GameState.ClearAccount();
            }
        }
        else if (!otherSameNameRemains && GameState.HasSelectedAccount &&
                 string.Equals(GameState.SelectedAccount, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            if (_accounts.Count > 0)
            {
                LocalSettings.Current.SelectedAccountName = _accounts[0].Name;
                GameState.SetAccount(_accounts[0].Name);
            }
            else GameState.ClearAccount();
        }

        LocalSettings.Save();
        AccountsChanged.Notify();
        Shell.Toast(L.T("Account.Toast.Deleted", "已删除账号「{0}」", row.Name));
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
