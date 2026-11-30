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
                        AuthlibCredential updated = credential.Clone();
                        updated.AccessToken = freshToken;
                        handle.SaveAuthlibCredential(updated);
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
        Shell.Toast(L.T("Account.Toast.SetDefault", "已把「{0}」设为默认账号", row.Name));
    }

    /// <summary>删除账号：从凭据存储移除；删的是当前账号时选中相邻的一个，没有账号则清空预览。</summary>
    private void DeleteAccount(AccountRow row)
    {
        var index = _accounts.IndexOf(row);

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

        if (string.Equals(LocalSettings.Current.SelectedAccountName, row.Name, StringComparison.OrdinalIgnoreCase))
        {
            LocalSettings.Current.SelectedAccountName = string.Empty;
        }

        LocalSettings.Save();

        _accounts.Remove(row);
        if (_accounts.Count > 0)
        {
            var next = _accounts[Math.Clamp(index, 0, _accounts.Count - 1)];
            Select(next);
            next.IsDefault = true;
            LocalSettings.Current.SelectedAccountName = next.Name;
        }
        else
        {
            Select(null);
            ClearSkinPreview();
        }

        LocalSettings.Save();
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

    // ---------------- 添加账号（正版系统浏览器登录 / 离线账号） ----------------

    private void ShowAddAccountDialog(Control? anchor)
    {
        var nameBox = MofuDialog.Input(hint: L.T("Account.Add.NicknameHint", "例如：Mofu_Steve"));

        // 按钮自己要参与关闭流程，先声明再赋值（局部变量不能在自己的初始化器里被闭包引用）
        Button premiumButton = null!;
        premiumButton = MofuDialog.Primary(L.T("Account.Add.PremiumLogin", "Microsoft 正版登录"), () =>
        {
            CloseActiveDialog(premiumButton);
            StartPremiumLogin();
        });
        premiumButton.HorizontalAlignment = HorizontalAlignment.Stretch;

        Button cancelButton = null!;
        cancelButton = MofuDialog.Secondary(L.T("Common.Cancel", "取消"), () => CloseActiveDialog(cancelButton));

        var offlineButton = MofuDialog.Secondary(L.T("Account.Add.OfflineConfirm", "添加离线账号"), () => { });

        var form = MofuDialog.Stack(width: 340);
        form.Children.Add(MofuDialog.Message(L.T(
            "Account.Add.Hint",
            "正版登录会打开系统浏览器，登录完成后回到这里显示处理过程；离线账号直接输入名称即可。")));
        form.Children.Add(premiumButton);
        form.Children.Add(new Border { Height = 1, Background = ThemeTokens.Brush("NekoBorderBrush") });
        form.Children.Add(MofuDialog.Field(L.T("Account.Add.OfflineSection", "或添加离线账号"), nameBox));
        form.Children.Add(MofuDialog.Footer(cancelButton, offlineButton));

        offlineButton.Click += (_, _) =>
        {
            var name = (nameBox.Text ?? string.Empty).Trim();

            if (name.Length == 0)
            {
                Shell.Toast(L.T("Account.Add.EmptyName", "请输入账号名"));

                return;
            }

            try
            {
                new MinecraftTokenHandle().SaveOfflineAccount(name);
            }
            catch (Exception error)
            {
                SkinLog("save offline account failed", error);
                Shell.Toast(L.T("Account.Toast.AddOfflineFailed", "保存离线账号失败：{0}", error.Message));
                return;
            }

            LocalSettings.Current.SelectedAccountName = name;
            LocalSettings.Save();
            GameState.SetAccount(name);

            var row = new AccountRow(name, false, _accounts.Count == 0);
            _accounts.Add(row);
            Select(row);
            Shell.Toast(L.T("Account.Toast.AddedOffline", "已添加离线账号「{0}」", name));
            CloseActiveDialog(offlineButton);
        };

        Shell.Dialog(form, L.T("Account.Add.Title", "添加账号"), anchor);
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
