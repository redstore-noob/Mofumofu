using System;
using System.Collections.Generic;
using MofuCore.Launch;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views.Widgets;

internal static class WidgetQuickLaunch
{
    /// <summary>
    /// 用当前（或指定）实例启动游戏，并附加额外游戏参数。
    /// 失败（缺目录 / 缺 Java / 已在运行）时以 Toast 说明原因。
    /// </summary>
    public static void Launch(string? instanceId, IEnumerable<string> extraGameArgs, string successToast)
    {
        try
        {
            if (GameState.IsRunning)
            {
                Shell.Toast(L.T("Home.QuickLaunch.AlreadyRunning", "游戏已在运行中"));
                return;
            }

            if (!string.IsNullOrWhiteSpace(instanceId)
                && !string.Equals(instanceId, GameState.SelectedVersion, StringComparison.Ordinal))
            {
                GameState.SetVersion(instanceId);
            }

            if (!LaunchRequestResolver.TryResolve(
                    out var options, out var displayName, out var versionLabel, out var reason))
            {
                Shell.Toast(reason);
                return;
            }

            if (LaunchController.Shared.Start(options, displayName, versionLabel, extraGameArgs))
            {
                Shell.Toast(successToast);
            }
        }
        catch (Exception ex)
        {
            Shell.Toast(L.T("Home.QuickLaunch.Failed", "启动失败：{0}", ex.Message));
        }
    }

    /// <summary>
    /// 启动某个存档所在实例，并尽量直接进入该世界。
    /// 版本不支持快速进入时退化为普通启动，并说明原因。
    /// </summary>
    public static void LaunchWorld(string? instanceId, string worldName, string? gameVersion, string successToast)
    {
        // 实例存档直接带真实 Minecraft 版本（DisplayVersion）；共享存档没有归属实例，未知版本按旧版处理，
        // 只做普通启动，不再把实例 id 当版本号猜 quick-play 能力。
        var arguments = BuildWorldArguments(worldName, gameVersion);
        Launch(instanceId, arguments, arguments.Count > 0
            ? successToast
            : L.T("Home.QuickPlay.Unsupported",
                "「{0}」所在版本不支持快速进入世界，已按普通方式启动，请手动选择存档", worldName));
    }

    /// <summary>
    /// 直达单个存档的游戏参数：Minecraft 1.20（含快照 23w14a）起支持 --quickPlaySingleplayer &lt;世界文件夹名&gt;。
    /// 更早的版本没有这个开关，硬塞进去原版会拒绝启动，所以按版本退回「只启动实例」。
    /// </summary>
    public static IReadOnlyList<string> BuildWorldArguments(string worldName, string? gameVersion)
        => GameLaunch.BuildWorldArguments(worldName, gameVersion);

    /// <summary>该版本是否支持 quick-play 参数（1.20 / 23w14a 起）。</summary>
    public static bool SupportsQuickPlay(string? gameVersion)
        => MinecraftVersionRules.SupportsQuickPlay(gameVersion);
}
