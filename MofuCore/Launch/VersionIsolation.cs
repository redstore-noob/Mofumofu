using System;
using System.IO;

namespace MofuCore.Launch;

/// <summary>
/// 版本隔离：开启后每个实例用 <c>versions/{版本号}/</c> 作为自己的游戏目录，
/// 存档、模组、资源包、光影各归各的；关闭时全部共用游戏根目录。
///
/// 这里「唯一一份」隔离规则。启动器里原本有三份拷贝（启动、启动前统计、实例扫描），
/// 三份各写各的：预建目录少一个 <c>shaderpacks</c>，实例页统计的模组数还可能和游戏实际加载的不一致。
/// </summary>
public static class VersionIsolation
{
    /// <summary>隔离目录里要预建的子目录：游戏启动时会去这些目录里找东西。</summary>
    public static readonly string[] IsolatedSubdirectories =
    [
        "mods", "saves", "resourcepacks", "shaderpacks", "config",
    ];

    /// <summary>
    /// 算出实例实际使用的游戏目录。隔离开启时是 <c>versions/{版本号}/</c>（并预建子目录），
    /// 关闭时就是游戏根目录。
    /// </summary>
    public static string ResolveGameDirectory(string minecraftDirectory, string versionId, bool enabled)
    {
        if (!enabled || string.IsNullOrWhiteSpace(minecraftDirectory))
        {
            return minecraftDirectory;
        }

        try
        {
            string checkedVersionId = VersionLoader.ValidateVersionId(versionId);
            string isolated = Path.Combine(minecraftDirectory, "versions", checkedVersionId);
            Directory.CreateDirectory(isolated);
            foreach (string sub in IsolatedSubdirectories)
            {
                Directory.CreateDirectory(Path.Combine(isolated, sub));
            }

            return isolated;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            throw new MinecraftLaunchException($"无法创建实例隔离目录：{error.Message}");
        }
    }

    /// <summary>
    /// 算出实例的内容目录（mods / resourcepacks / shaderpacks …）。
    /// 隔离开启时一律指向隔离目录，和游戏实际加载的位置保持一致——
    /// 不能「目录不存在就退回共享根目录」，否则界面显示的模组数会和游戏里加载的不一样。
    /// </summary>
    public static string ResolveContentDirectory(
        string minecraftDirectory,
        string instanceId,
        string name,
        bool enabled)
    {
        if (string.IsNullOrWhiteSpace(minecraftDirectory))
        {
            return name;
        }

        if (enabled && !string.IsNullOrWhiteSpace(instanceId))
        {
            try
            {
                string checkedId = VersionLoader.ValidateVersionId(instanceId);
                return Path.Combine(minecraftDirectory, "versions", checkedId, name);
            }
            catch (Exception)
            {
                // 版本 id 非法就退回共享根目录。
            }
        }

        return Path.Combine(minecraftDirectory, name);
    }
}
