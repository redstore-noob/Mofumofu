using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using MofuCore.Account;

namespace Mofumofu.Launcher.Services;

/// <summary>开始栏预读只返回显示用的账号名，不把凭据或 Avalonia 控件交给 UI。</summary>
internal static class StartBarAccountSnapshot
{
    public static Task<IReadOnlyList<string>> ReadAsync() => Task.Run(Read);

    private static IReadOnlyList<string> Read()
    {
        var handle = new MinecraftTokenHandle();
        return handle.LoadMicrosoftAccounts().Select(account => account.Username)
            .Concat(handle.LoadAuthlibCredentials().Select(credential =>
                string.IsNullOrWhiteSpace(credential.ProfileName) ? credential.Username : credential.ProfileName))
            .Concat(handle.LoadOfflineAccounts())
            .Where(name => !string.IsNullOrWhiteSpace(name))
            .Distinct(StringComparer.OrdinalIgnoreCase)
            .ToArray();
    }
}
