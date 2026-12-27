using System;
using System.Collections.Generic;
using MofuCore.Account;
using Mofumofu.Launcher.Models;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 凭据库中的账号目录。账户页与主页皮肤小组件共用同一套读取与命名规则，
/// 避免首页拿到的账号名、皮肤来源与账户页里看到的不一致。
/// </summary>
internal static class AccountDirectory
{
    public static List<AccountRow> Load()
    {
        var rows = new List<AccountRow>();
        HashSet<string> names = new(StringComparer.OrdinalIgnoreCase);
        var handle = new MinecraftTokenHandle();

        foreach (MicrosoftAccount account in handle.LoadMicrosoftAccounts())
        {
            if (string.IsNullOrWhiteSpace(account.Username) || !names.Add(account.Username)) continue;
            rows.Add(new AccountRow(account.Username, true, false)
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
            rows.Add(new AccountRow(name, false, false)
            {
                IsAuthlib = true,
                AuthlibApiRoot = credential.ApiRoot,
                AuthlibProfileUuid = credential.ProfileUuid,
                AuthlibMetadata = credential.YggdrasilMetadata,
                CustomSkinPath = SkinTextureService.ExistingCustomSkin(name),
                LocalCapePath = SkinTextureService.ExistingCape(name),
            });
        }

        foreach (string name in handle.LoadOfflineAccounts())
        {
            if (string.IsNullOrWhiteSpace(name) || !names.Add(name)) continue;
            rows.Add(new AccountRow(name, false, false)
            {
                CustomSkinPath = SkinTextureService.ExistingCustomSkin(name),
                LocalCapePath = SkinTextureService.ExistingCape(name),
            });
        }

        return rows;
    }
}
