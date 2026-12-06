using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.Json;

namespace MofuCore.Tools;

/// <summary>一个实例的游玩情况：存档数、上次游玩时间、累计游玩时长。</summary>
/// <param name="WorldCount">存档数量（含有 level.dat 的目录）。</param>
/// <param name="LastPlayed">最近一次游玩时间；没有任何存档时为 null。</param>
/// <param name="Playtime">累计游玩时长（各存档统计文件求和）。</param>
public sealed record InstanceActivityInfo(int WorldCount, DateTime? LastPlayed, TimeSpan Playtime);

/// <summary>
/// 从实例的 saves 目录读「存档数量 / 上次游玩 / 游玩时间」。
///
/// 游玩时间取自每个存档的 <c>stats/&lt;玩家 uuid&gt;.json</c>：
/// <c>stats["minecraft:custom"]["minecraft:play_time"]</c>（单位是游戏刻，20 刻 = 1 秒），
/// 老版本里这个键叫 <c>minecraft:play_one_minute</c>，同样按刻计。
/// 上次游玩取所有存档 level.dat 里最新的修改时间。
/// 读不到就返回 0 / null，界面自己显示「未记录」，不做任何猜测。
/// </summary>
public static class InstanceActivity
{
    /// <summary>Minecraft 每秒的游戏刻数。</summary>
    public const double TicksPerSecond = 20d;

    private const string CustomCategory = "minecraft:custom";
    private const string PlayTimeKey = "minecraft:play_time";
    private const string PlayOneMinuteKey = "minecraft:play_one_minute";

    /// <summary>
    /// 扫描若干 saves 根目录（实例隔离目录优先，再退回游戏根目录），合并去重后统计。
    /// </summary>
    public static InstanceActivityInfo Read(params string?[] savesRoots)
    {
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        int worlds = 0;
        DateTime? lastPlayed = null;
        long ticks = 0;

        foreach (string? root in savesRoots)
        {
            if (string.IsNullOrWhiteSpace(root) || !Directory.Exists(root)) continue;

            string[] directories;
            try
            {
                directories = Directory.GetDirectories(root);
            }
            catch (Exception)
            {
                // 目录读不了（权限 / 正在被占用）就跳过这一个根，不影响其它根
                continue;
            }

            foreach (string directory in directories)
            {
                string full = Path.GetFullPath(directory);
                if (!seen.Add(full)) continue;

                string levelDat = Path.Combine(full, "level.dat");
                if (!File.Exists(levelDat)) continue;

                worlds++;

                try
                {
                    DateTime written = File.GetLastWriteTime(levelDat);
                    if (lastPlayed is null || written > lastPlayed) lastPlayed = written;
                }
                catch (Exception)
                {
                }

                ticks += ReadWorldPlaytimeTicks(full);
            }
        }

        return new InstanceActivityInfo(worlds, lastPlayed, TimeSpan.FromSeconds(ticks / TicksPerSecond));
    }

    /// <summary>读一个存档目录下所有 stats json 的游戏刻总数。</summary>
    public static long ReadWorldPlaytimeTicks(string worldDirectory)
    {
        string statsDirectory = Path.Combine(worldDirectory, "stats");
        if (!Directory.Exists(statsDirectory)) return 0;

        long total = 0;
        string[] files;
        try
        {
            files = Directory.GetFiles(statsDirectory, "*.json");
        }
        catch (Exception)
        {
            return 0;
        }

        foreach (string file in files)
        {
            try
            {
                total += ReadPlaytimeTicks(File.ReadAllText(file));
            }
            catch (Exception)
            {
                // 单个统计文件损坏不影响其它玩家 / 其它存档
            }
        }

        return total;
    }

    /// <summary>从一份 stats json 文本里取游玩游戏刻；没有就返回 0。</summary>
    public static long ReadPlaytimeTicks(string statsJson)
    {
        if (string.IsNullOrWhiteSpace(statsJson)) return 0;

        using JsonDocument document = JsonDocument.Parse(statsJson);
        if (!document.RootElement.TryGetProperty("stats", out JsonElement stats)) return 0;
        if (stats.ValueKind != JsonValueKind.Object) return 0;
        if (!stats.TryGetProperty(CustomCategory, out JsonElement custom)) return 0;
        if (custom.ValueKind != JsonValueKind.Object) return 0;

        foreach (string key in new[] { PlayTimeKey, PlayOneMinuteKey })
        {
            if (!custom.TryGetProperty(key, out JsonElement value)) continue;
            if (value.ValueKind == JsonValueKind.Number && value.TryGetInt64(out long ticks)) return ticks;
            if (value.ValueKind == JsonValueKind.String && long.TryParse(value.GetString(), out long parsed)) return parsed;
        }

        return 0;
    }
}
