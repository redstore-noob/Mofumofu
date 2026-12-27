using System;
using System.Linq;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Account;
using MofuCore.Launch;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 启动前的账号解析：按「当前选中的账号名」从凭据存储里取出对应账号，转成启动管线认识的身份。
/// 正版账号像 HMCL 一样先向服务端验证未过期令牌，失效时刷新；无法连接验证服务时保留未过期缓存供离线启动。
/// 刷新后的令牌会立刻落盘。皮肤站账号会先 validate / refresh，
/// 离线账号直接用名字派生 UUID。解析不到就给出可读原因，绝不悄悄退回离线身份。
/// </summary>
public static class LaunchAccountResolver
{
    /// <summary>
    /// 正版访问令牌是否需要刷新。除 MofuCore 的过期判定外，额外把 <c>ExpiresAt == default</c>
    /// 视为过期：<see cref="MicrosoftAccount.IsExpired"/> 对默认值会因 <c>MinValue.AddMinutes(-5)</c> 溢出抛异常。
    /// </summary>
    internal static bool IsMicrosoftTokenExpired(MicrosoftAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        return account.ExpiresAt == default || account.IsExpired;
    }

    private static bool HasCredentialChanges(MicrosoftAccount before, MicrosoftAccount after) =>
        !string.Equals(before.AccessToken, after.AccessToken, StringComparison.Ordinal) ||
        !string.Equals(before.RefreshToken, after.RefreshToken, StringComparison.Ordinal) ||
        before.ExpiresAt != after.ExpiresAt ||
        !string.Equals(before.Uuid, after.Uuid, StringComparison.OrdinalIgnoreCase) ||
        !string.Equals(before.Username, after.Username, StringComparison.Ordinal) ||
        !string.Equals(before.XboxUserId, after.XboxUserId, StringComparison.Ordinal) ||
        !string.Equals(before.ClientId, after.ClientId, StringComparison.Ordinal);

    public static Task<(IMinecraftAccount? Account, string Reason)> ResolveAsync(
        string? selectedName,
        CancellationToken cancellationToken = default,
        string? storageDirectory = null)
        => ResolveAsync(selectedName, cancellationToken, storageDirectory, httpClient: null);

    /// <summary>
    /// 可注入 <see cref="HttpClient"/> 的解析入口：离线测试用假传输层驱动正版刷新 / 皮肤站
    /// validate·refresh 的真实请求路径；生产入口保持三参重载，传输层使用默认系统配置。
    /// </summary>
    internal static async Task<(IMinecraftAccount? Account, string Reason)> ResolveAsync(
        string? selectedName,
        CancellationToken cancellationToken,
        string? storageDirectory,
        HttpClient? httpClient)
    {
        string name = (selectedName ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            return (null, L.T("Launch.Reason.NoAccount", "没有选择账号，请先在「账户」页登录或添加账号"));
        }

        MinecraftTokenHandle handle;
        try
        {
            handle = new MinecraftTokenHandle(httpClient: httpClient, storageDirectory: storageDirectory);
        }
        catch (Exception error)
        {
            return (null, L.T("Launch.Reason.AccountStore", "读取账号凭据失败：{0}", error.Message));
        }

        // 1) 正版账号：与 HMCL 的 Account.logIn 对齐，启动前校验未过期令牌；过期或被服务端拒绝时刷新并立刻写回。
        try
        {
            foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
            {
                if (!string.Equals(account.Username, name, StringComparison.OrdinalIgnoreCase)) continue;

                MicrosoftAccount current = account;
                // 旧版本 / 手改凭据里 ExpiresAt 可能是 default(DateTimeOffset)：MofuCore 的
                // MicrosoftAccount.IsExpired 直接对 MinValue.AddMinutes(-5)，会抛 ArgumentOutOfRangeException，
                // 这里先判默认值，把「从未记录过期时间」当作已过期走刷新，而不是让启动报「读取凭据失败」。
                try
                {
                    if (IsMicrosoftTokenExpired(current))
                    {
                        current = await handle.RefreshAsync(current, cancellationToken).ConfigureAwait(false);
                    }
                    else
                    {
                        try
                        {
                            current = await handle.ValidateAsync(current, cancellationToken).ConfigureAwait(false);
                        }
                        catch (MicrosoftAuthenticationException validation) when (validation.IsTransient)
                        {
                            // 只确认不了会话有效性（断网 / 超时 / 服务暂时不可用），不是服务端拒绝令牌。
                            // 保留尚未过期的本地会话，避免验证服务抖动导致无法离线启动或误轮换刷新令牌。
                            current = account;
                        }
                    }

                    // 验证期间账号可能被删除，不能复活它；只有确实刷新过的凭据才写回，
                    // 避免一次只读验证覆盖并发更新过的新令牌。
                    bool credentialsChanged = HasCredentialChanges(account, current);
                    if (credentialsChanged)
                    {
                        if (!handle.UpdateMicrosoftAccount(current))
                        {
                            return (null, L.T("Launch.Reason.AccountMissing",
                                "找不到账号「{0}」，它可能已被删除；请到「账户」页重新登录或添加账号", name));
                        }
                    }
                    else
                    {
                        MicrosoftAccount? stored = handle.LoadMicrosoftAccounts().FirstOrDefault(candidate =>
                            string.Equals(candidate.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase));
                        if (stored is null)
                        {
                            return (null, L.T("Launch.Reason.AccountMissing",
                                "找不到账号「{0}」，它可能已被删除；请到「账户」页重新登录或添加账号", name));
                        }
                        // 验证期间若有并发刷新，以凭据库里较新的会话为准，不用本次读到的旧副本。
                        current = stored;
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
                AuthlibCredential refreshed = credential;
                try
                {
                    refreshed = await handle.Authlib
                        .ValidateOrRefreshCredentialAsync(credential, clientToken, cancellationToken).ConfigureAwait(false);
                    bool changed = !string.Equals(refreshed.AccessToken, credential.AccessToken, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.ClientToken, credential.ClientToken, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.ProfileName, credential.ProfileName, StringComparison.Ordinal) ||
                        !string.Equals(refreshed.ProfileUuid, credential.ProfileUuid, StringComparison.Ordinal);
                    if (changed)
                    {
                        // 只更新仍存在的凭据：刷新期间账号可能已被删除，不能把它写回库里
                        if (!handle.UpdateAuthlibCredential(credential.ProfileUuid, credential.ApiRoot, refreshed))
                        {
                            return (null, L.T("Launch.Reason.AccountMissing",
                                "找不到账号「{0}」，它可能已被删除；请到「账户」页重新登录或添加账号", name));
                        }
                    }

                    accessToken = refreshed.AccessToken;
                    if (!string.IsNullOrWhiteSpace(refreshed.ProfileName))
                    {
                        // 角色在皮肤站改名后，本次启动与后续列表都必须使用服务器确认的新名字。
                        display = refreshed.ProfileName;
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
                    ProfileUuid = refreshed.ProfileUuid,
                    AccessToken = accessToken,
                    ApiRoot = credential.ApiRoot,
                    YggdrasilMetadata = credential.YggdrasilMetadata,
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
