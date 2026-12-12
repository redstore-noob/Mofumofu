using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using Avalonia.Media;
using MofuCore.Launch;

namespace Mofumofu.Launcher.Services;

/// <summary>底栏实例选择器需要的轻量实例信息，不包含实例页的完整详情。</summary>
public sealed record InstanceSnapshot(
    string Id,
    string Name,
    string Version,
    string Loader,
    DateTime LastPlayed,
    int ModCount,
    IImage? Icon);

/// <summary>扫描游戏目录下的实例，供底栏芯片和弹出面板共用。</summary>
public static class InstanceCatalog
{
    private static readonly Dictionary<string, IImage?> IconCache = new(StringComparer.Ordinal);

    /// <summary>
    /// 扫描所有已登记的 Minecraft 文件夹：主目录在前，实例混在一起列出
    /// （插件 API 的约定：不同目录的实例会混在一起）。
    /// </summary>
    public static IReadOnlyList<InstanceSnapshot> Scan()
    {
        var result = new List<InstanceSnapshot>();
        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        foreach (string root in ResolveGameDirectories())
        {
            foreach (InstanceSnapshot snapshot in ScanDirectory(root))
            {
                if (seen.Add(snapshot.Id))
                {
                    result.Add(snapshot);
                }
            }
        }

        // 一个目录都没登记时退回主目录，保证列表不至于空掉。
        if (result.Count == 0)
        {
            return ScanDirectory(ResolveGameDirectory());
        }

        result.Sort((left, right) =>
        {
            var byTime = right.LastPlayed.CompareTo(left.LastPlayed);
            return byTime != 0 ? byTime : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        });

        return result;
    }

    /// <summary>已登记的所有 Minecraft 文件夹（主游戏目录 + 额外登记的目录）。</summary>
    public static IReadOnlyList<string> ResolveGameDirectories()
    {
        try
        {
            return MofuCore.Config.YamlRead.GameDirectories;
        }
        catch (Exception)
        {
            return Array.Empty<string>();
        }
    }

    /// <summary>统计某个游戏目录里大致有多少个实例：只看 versions 下带版本 JSON 的目录。</summary>
    public static int CountInstances(string root)
    {
        if (string.IsNullOrWhiteSpace(root)) return 0;

        string versionsRoot;
        try
        {
            versionsRoot = Path.Combine(root, "versions");
            if (!Directory.Exists(versionsRoot)) return 0;
        }
        catch (Exception)
        {
            return 0;
        }

        int count = 0;
        try
        {
            foreach (string directory in Directory.GetDirectories(versionsRoot))
            {
                string id = Path.GetFileName(directory);
                if (string.IsNullOrWhiteSpace(id)) continue;
                if (id.StartsWith(".mofu-update-", StringComparison.OrdinalIgnoreCase)) continue;
                if (!File.Exists(Path.Combine(directory, id + ".json"))) continue;
                count++;
            }
        }
        catch (Exception)
        {
            return count;
        }

        return count;
    }

    /// <summary>扫描指定游戏目录下的实例。</summary>
    public static IReadOnlyList<InstanceSnapshot> ScanDirectory(string root)
    {
        var result = new List<InstanceSnapshot>();
        if (string.IsNullOrWhiteSpace(root)) return result;
        var versionsRoot = Path.Combine(root, "versions");
        if (!Directory.Exists(versionsRoot)) return result;

        string[] directories;
        try
        {
            directories = Directory.GetDirectories(versionsRoot);
        }
        catch (Exception)
        {
            return result;
        }

        var versionLoader = new VersionLoader();
        foreach (var directory in directories)
        {
            var id = Path.GetFileName(directory);
            if (string.IsNullOrWhiteSpace(id)) continue;
            if (id.StartsWith(".mofu-update-", StringComparison.OrdinalIgnoreCase)) continue;

            var jsonPath = Path.Combine(directory, id + ".json");
            if (!File.Exists(jsonPath)) continue;

            DateTime lastPlayed;
            try
            {
                lastPlayed = File.GetLastWriteTime(jsonPath);
            }
            catch (Exception)
            {
                lastPlayed = DateTime.MinValue;
            }

            var version = id;
            var loader = "Vanilla";
            try
            {
                var profile = versionLoader.TryLoad(root, id);
                if (profile is not null)
                {
                    var source = string.IsNullOrWhiteSpace(profile.SourceId) ? id : profile.SourceId;
                    version = string.IsNullOrWhiteSpace(profile.InheritsFrom) ? source : profile.InheritsFrom;
                    loader = DetectLoader(profile);
                }
            }
            catch (Exception)
            {
                // 继承链或 JSON 损坏时仍保留实例，只是不显示加载器细节。
            }

            result.Add(new InstanceSnapshot(
                id,
                id,
                version,
                loader,
                lastPlayed,
                CountFiles(ContentDirectoryFor(root, id, "mods")),
                LoadIcon(loader)));
        }

        result.Sort((left, right) =>
        {
            var byTime = right.LastPlayed.CompareTo(left.LastPlayed);
            return byTime != 0 ? byTime : string.Compare(left.Name, right.Name, StringComparison.OrdinalIgnoreCase);
        });

        return result;
    }

    public static string ResolveGameDirectory()
    {
        try
        {
            var configured = MofuCore.Config.YamlRead.GameDirectory;
            if (!string.IsNullOrWhiteSpace(configured)) return Path.GetFullPath(configured);
        }
        catch (Exception)
        {
        }

        return Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, ".minecraft"));
    }

    private static string ContentDirectoryFor(string root, string id, string name)
        => MofuCore.Launch.VersionIsolation.ResolveContentDirectory(
            root, id, name, MofuCore.Config.YamlRead.DefaultVersionIsolation);

    private static int CountFiles(string directory)
    {
        try
        {
            return Directory.Exists(directory)
                ? Directory.GetFiles(directory, "*", SearchOption.TopDirectoryOnly).Length
                : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    private static string DetectLoader(LaunchProfile profile)
    {
        var probe = profile.MainClass + " " + string.Join(' ',
            profile.Libraries.Select(library => library.GetRawText()));
        if (probe.Contains("org.quiltmc.loader", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("quilt-loader", StringComparison.OrdinalIgnoreCase)) return "Quilt";
        if (probe.Contains("net.fabricmc.loader", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("fabric-loader", StringComparison.OrdinalIgnoreCase)) return "Fabric";
        if (probe.Contains("net.neoforged", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("neoforge-", StringComparison.OrdinalIgnoreCase)) return "NeoForge";
        if (probe.Contains("optifine", StringComparison.OrdinalIgnoreCase)) return "OptiFine";
        if (probe.Contains("net.minecraftforge", StringComparison.OrdinalIgnoreCase) ||
            probe.Contains("minecraftforge", StringComparison.OrdinalIgnoreCase)) return "Forge";
        if (probe.Contains("liteloader", StringComparison.OrdinalIgnoreCase)) return "LiteLoader";
        return "Vanilla";
    }

    /// <summary>示例图标统一走 <see cref="InstanceIcons"/>：全部是 SVG，按矢量绘制并缓存。</summary>
    private static IImage? LoadIcon(string loader) => InstanceIcons.Load(InstanceIcons.ForLoader(loader, string.Empty, "release"));
}
