using System;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Account;
using MofuCore.Launch;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 启动前的账号解析：按「当前选中的账号名」从凭据存储里取出对应账号，转成启动管线认识的身份。
/// 正版账号会先刷新过期令牌（刷新后立刻落盘），皮肤站账号会先 validate / refresh，
/// 离线账号直接用名字派生 UUID。解析不到就给出可读原因，绝不悄悄退回离线身份。
/// </summary>
public static class LaunchAccountResolver
{
    public static async Task<(IMinecraftAccount? Account, string Reason)> ResolveAsync(
        string? selectedName,
        CancellationToken cancellationToken = default,
        string? storageDirectory = null)
    {
        string name = (selectedName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return (null, L.T("Launch.Reason.NoAccount", "没有选择账号，请先在「账户」页登录或添加账号"));
        }

        MinecraftTokenHandle handle;
        try
        {
            handle = new MinecraftTokenHandle(storageDirectory: storageDirectory);
        }
        catch (Exception error)
        {
            return (null, L.T("Launch.Reason.AccountStore", "读取账号凭据失败：{0}", error.Message));
        }

        // 1) 正版账号：令牌过期先刷新，刷新后必须立刻写回，否则下次启动又会失效
        try
        {
            foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
            {
                if (!string.Equals(account.Username, name, StringComparison.OrdinalIgnoreCase)) continue;

                MicrosoftAccount current = account;
                if (current.IsExpired)
                {
                    try
                    {
                        current = await handle.RefreshAsync(current, cancellationToken).ConfigureAwait(false);
                        // 刷新期间账号可能已被删除：只写回仍存在的账号，不复活它
                        if (!handle.UpdateMicrosoftAccount(current))
                        {
                            return (null, L.T("Launch.Reason.AccountMissing",
                                "找不到账号「{0}」，它可能已被删除；请到「账户」页重新登录或添加账号", name));
                        }
                    }
                    catch (RotatedCredentialsException rotated)
                    {
                        // 令牌已轮换但档案没拿到：先把新凭据落盘，再让用户重新登录
                        handle.UpdateMicrosoftAccount(rotated.RefreshedAccount);
                        return (null, L.T("Launch.Reason.PremiumRefreshFailed",
                            "正版账号「{0}」的登录状态已失效，请到「账户」页重新登录（{1}）", name, rotated.Message));
                    }
                    catch (Exception error) when (error is not OperationCanceledException)
                    {
                        return (null, L.T("Launch.Reason.PremiumRefreshFailed",
                            "正版账号「{0}」的登录状态已失效，请到「账户」页重新登录（{1}）", name, error.Message));
                    }
                }

                return (MicrosoftLaunchAccount.From(current), string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            return (null, L.T("Launch.Reason.AccountStore", "读取账号凭据失败：{0}", error.Message));
        }

        // 2) 外置登录（皮肤站）账号：validate 失效就 refresh，新令牌写回凭据存储
        try
        {
            string clientToken = handle.GetOrCreateClientToken();
            foreach (AuthlibCredential credential in handle.LoadAuthlibCredentials())
            {
                string display = string.IsNullOrWhiteSpace(credential.ProfileName)
                    ? credential.Username
                    : credential.ProfileName;
                if (!string.Equals(display, name, StringComparison.OrdinalIgnoreCase)) continue;

                string accessToken = credential.AccessToken;
                try
                {
                    accessToken = await handle.Authlib
                        .ValidateOrRefreshAsync(credential, clientToken, cancellationToken).ConfigureAwait(false);
                    if (!string.Equals(accessToken, credential.AccessToken, StringComparison.Ordinal))
                    {
                        // 只更新仍存在的凭据：刷新期间账号可能已被删除，不能把它写回库里
                        if (!handle.UpdateAuthlibAccessToken(
                                credential.ProfileUuid, credential.ApiRoot, accessToken))
                        {
                            return (null, L.T("Launch.Reason.AccountMissing",
                                "找不到账号「{0}」，它可能已被删除；请到「账户」页重新登录或添加账号", name));
                        }
                    }
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    return (null, L.T("Launch.Reason.AuthlibExpired",
                        "皮肤站账号「{0}」的登录状态已失效，请到「账户」页重新登录（{1}）", name, error.Message));
                }

                return (new AuthlibLaunchAccount
                {
                    ProfileName = display,
                    ProfileUuid = credential.ProfileUuid,
                    AccessToken = accessToken,
                    ApiRoot = credential.ApiRoot,
                }, string.Empty);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            return (null, L.T("Launch.Reason.AccountStore", "读取账号凭据失败：{0}", error.Message));
        }

        // 3) 离线账号：名字必须合法，否则离线 UUID / 启动参数都会不对
        try
        {
            foreach (string offline in handle.LoadOfflineAccounts())
            {
                if (!string.Equals(offline, name, StringComparison.OrdinalIgnoreCase)) continue;

                return (OfflineAccount.Create(offline), string.Empty);
            }
        }
        catch (Exception error)
        {
            return (null, L.T("Launch.Reason.AccountStore", "读取账号凭据失败：{0}", error.Message));
        }

        return (null, L.T("Launch.Reason.AccountMissing",
            "找不到账号「{0}」，它可能已被删除；请到「账户」页重新登录或添加账号", name));
    }
}
