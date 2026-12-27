using System.Globalization;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Config;
using MofuCore.Download.Modrinth;
using MofuCore.Launch;

namespace MofuCore.Download.Minecraft;

/// <summary>
/// LiteLoader 加载器。
/// LiteLoader 没有现成的 Maven 版本清单，版本与 TweakClass 固定，来自 HMCL 内置的
/// <c>assets/liteloader/versions.json</c>；安装时只写版本 JSON，运行时库由启动阶段按 artifacts 下载。
/// </summary>
public static class LiteLoaderDownload
{
    public const string TweakClass = "com.mumfrey.liteloader.launch.LiteLoaderTweaker";
    public const string LaunchMainClass = "net.minecraft.launchwrapper.Launch";
    public const string MavenGroup = "com.mumfrey";
    public const string MavenArtifact = "liteloader";

    // gameVersion|version|snapshot|tweakClass|libraries(逗号分隔)|url
    // 与 HMCL assets/liteloader/versions.json（commit 3d690064）逐条对应；快照版也一并收录。
    private const string VersionTable = """
1.5.2|1.5.2_01|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.5,net.sf.jopt-simple:jopt-simple:4.5,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.5.2/liteloader-1.5.2_01.jar
1.6.2|1.6.2_01|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.6.2/liteloader-1.6.2_01.jar
1.6.2|1.6.2_02|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.6.2/liteloader-1.6.2_02.jar
1.6.2|1.6.2_03|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.6.2/liteloader-1.6.2_03.jar
1.6.2|1.6.2_04|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.6.2/liteloader-1.6.2_04.jar
1.6.4|1.6.4_00|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.8|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.6.4/liteloader-1.6.4_00.jar
1.6.4|1.6.4_01|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.8|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.6.4/liteloader-1.6.4_01.jar
1.7.2|1.7.2_02|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.2/liteloader-1.7.2_02.jar
1.7.2|1.7.2_03|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.2/liteloader-1.7.2_03.jar
1.7.2|1.7.2_04|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.2/liteloader-1.7.2_04.jar
1.7.2|1.7.2_05|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.2/liteloader-1.7.2_05.jar
1.7.10|1.7.10_00|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:5.0.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.10/liteloader-1.7.10_00.jar
1.7.10|1.7.10_01|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.10/liteloader-1.7.10_01.jar
1.7.10|1.7.10_02|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.10/liteloader-1.7.10_02.jar
1.7.10|1.7.10_03|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.9,org.ow2.asm:asm-all:4.1|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.10/liteloader-1.7.10_03.jar
1.7.10|1.7.10_04|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.11,org.ow2.asm:asm-all:5.0.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.7.10/liteloader-1.7.10_04.jar
1.8|1.8|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.11,org.ow2.asm:asm-all:5.0.3|https://dl.liteloader.com/versions/com/mumfrey/liteloader/1.8/liteloader-1.8.jar
1.8.9|20260727.184607-11|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.11,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.8.9-SNAPSHOT/liteloader-1.8.9-20260727.184607-11-release.jar
1.9|20160522.202455-18|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.11,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.9-SNAPSHOT/liteloader-1.9-20160522.202455-18-release.jar
1.9.4|1.9.4|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://dl.liteloader.com/repo/com/mumfrey/liteloader/1.9.4/liteloader-1.9.4.jar
1.9.4|20160613.172849-17|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.9.4-SNAPSHOT/liteloader-1.9.4-20160613.172849-17-release.jar
1.10|20160728.094226-5|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.10-SNAPSHOT/liteloader-1.10-20160728.094226-5-release.jar
1.10.2|1.10.2|0|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://dl.liteloader.com/repo/com/mumfrey/liteloader/1.10.2/liteloader-1.10.2.jar
1.10.2|20170201.221303-9|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.10.2-SNAPSHOT/liteloader-1.10.2-20170201.221303-9-release.jar
1.11|20170814.110841-8|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.11-SNAPSHOT/liteloader-1.11-20170814.110841-8-release.jar
1.11.2|20170904.174310-11|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.11.2-SNAPSHOT/liteloader-1.11.2-20170904.174310-11-release.jar
1.12|20170904.174625-9|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.12-SNAPSHOT/liteloader-1.12-20170904.174625-9-release.jar
1.12.1|20170904.174937-3|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.0.3|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.12.1-SNAPSHOT/liteloader-1.12.1-20170904.174937-3-release.jar
1.12.2|20171128.144431-4|1|com.mumfrey.liteloader.launch.LiteLoaderTweaker|net.minecraft:launchwrapper:1.12,org.ow2.asm:asm-all:5.2|https://repo.mumfrey.com/content/repositories/snapshots/com/mumfrey/liteloader/1.12.2-SNAPSHOT/liteloader-1.12.2-20171128.144431-4-release.jar
""";

    internal sealed record LiteLoaderEntry(
        string GameVersion,
        string Version,
        bool Snapshot,
        string TweakClass,
        string[] Libraries,
        string Url);

    private static readonly Lazy<IReadOnlyList<LiteLoaderEntry>> Entries = new(LoadEntries);

    public static Task<IReadOnlyList<ModLoaderVersionInfo>> GetVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken = default)
        => Task.FromResult(GetVersions(minecraftVersion));

    /// <summary>按 Minecraft 版本列出内置的 LiteLoader 版本（稳定版在前，版本号降序）。</summary>
    public static IReadOnlyList<ModLoaderVersionInfo> GetVersions(string minecraftVersion)
    {
        string mc = FabricDownload.RequireMinecraftVersion(minecraftVersion);
        List<ModLoaderVersionInfo> result = [];
        foreach (LiteLoaderEntry entry in Entries.Value)
        {
            if (!string.Equals(entry.GameVersion, mc, StringComparison.OrdinalIgnoreCase)) continue;
            result.Add(new ModLoaderVersionInfo(
                ModLoaderKind.LiteLoader,
                entry.GameVersion,
                entry.Version,
                $"LiteLoader {entry.Version}",
                !entry.Snapshot,
                entry.Url));
        }
        return ModLoaderInstaller.SortLoaderVersions(result);
    }

    internal static IReadOnlyList<string> GetSupportedMinecraftVersions()
        => Entries.Value.Select(entry => entry.GameVersion).Distinct(StringComparer.OrdinalIgnoreCase).ToList();

    /// <summary>内置版本表里是否有适用于该 Minecraft 版本的 LiteLoader（精确匹配版本号）。</summary>
    public static bool IsMinecraftVersionSupported(string minecraftVersion)
    {
        string mc = (minecraftVersion ?? string.Empty).Trim();
        if (mc.Length == 0) return false;
        foreach (LiteLoaderEntry entry in Entries.Value)
        {
            if (string.Equals(entry.GameVersion, mc, StringComparison.OrdinalIgnoreCase)) return true;
        }
        return false;
    }

    internal static bool TryFindEntry(
        string minecraftVersion,
        string loaderVersion,
        out string displayName,
        out bool isStable,
        out string installSource)
    {
        foreach (LiteLoaderEntry entry in Entries.Value)
        {
            if (string.Equals(entry.GameVersion, minecraftVersion, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(entry.Version, loaderVersion, StringComparison.Ordinal))
            {
                displayName = $"LiteLoader {entry.Version}";
                isStable = !entry.Snapshot;
                installSource = entry.Url;
                return true;
            }
        }
        displayName = string.Empty;
        isStable = false;
        installSource = string.Empty;
        return false;
    }

    internal static string BuildProfileJson(LiteLoaderEntry entry, string? id = null)
    {
        // 与 HMCL LiteLoaderInstallTask 生成的版本 JSON 同构：launchwrapper 主类 + TweakClass + 版本库 artifacts。
        string artifactPath = $"{MavenGroup.Replace('.', '/')}/{MavenArtifact}/{entry.Version}/{MavenArtifact}-{entry.Version}.jar";
        var libraries = new List<object>();
        foreach (string name in entry.Libraries)
        {
            libraries.Add(new Dictionary<string, object?> { ["name"] = name });
        }
        libraries.Add(new Dictionary<string, object?>
        {
            ["name"] = $"{MavenGroup}:{MavenArtifact}:{entry.Version}",
            ["downloads"] = new Dictionary<string, object?>
            {
                ["artifact"] = new Dictionary<string, object?>
                {
                    ["path"] = artifactPath,
                    ["url"] = entry.Url,
                    ["size"] = 0,
                },
            },
        });

        string now = DateTime.UtcNow.ToString("yyyy-MM-ddTHH:mm:ssZ", CultureInfo.InvariantCulture);
        var profile = new Dictionary<string, object?>
        {
            ["id"] = id ?? ModLoaderInstaller.DefaultInstanceName(ModLoaderKind.LiteLoader, entry.GameVersion, entry.Version),
            ["inheritsFrom"] = entry.GameVersion,
            ["time"] = now,
            ["releaseTime"] = now,
            ["type"] = "release",
            ["mainClass"] = LaunchMainClass,
            ["arguments"] = new Dictionary<string, object?>
            {
                ["game"] = new[] { "--tweakClass", entry.TweakClass },
            },
            ["libraries"] = libraries,
        };
        return JsonSerializer.Serialize(profile, new JsonSerializerOptions { WriteIndented = true });
    }

    private static IReadOnlyList<LiteLoaderEntry> LoadEntries()
    {
        List<LiteLoaderEntry> entries = [];
        foreach (string rawLine in VersionTable.Split('\n'))
        {
            string line = rawLine.Trim();
            if (line.Length == 0 || line.StartsWith('#')) continue;
            string[] parts = line.Split('|');
            if (parts.Length != 6)
            {
                throw new InvalidOperationException($"LiteLoader 内置版本表格式无效：{line}");
            }
            string[] libraries = parts[4].Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
            entries.Add(new LiteLoaderEntry(parts[0].Trim(), parts[1].Trim(), parts[2].Trim() == "1", parts[3].Trim(), libraries, parts[5].Trim()));
        }
        return entries;
    }

    public static async Task<string> InstallAsync(
        ModLoaderVersionInfo version,
        string gameDirectory,
        string instanceName,
        IProgress<ModLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        string mc = FabricDownload.RequireMinecraftVersion(version.MinecraftVersion);
        string loader = (version.LoaderVersion ?? string.Empty).Trim();
        if (loader.Length == 0)
        {
            throw new InvalidOperationException("LiteLoader 版本不能为空。");
        }

        LiteLoaderEntry? found = Entries.Value.FirstOrDefault(entry =>
            string.Equals(entry.GameVersion, mc, StringComparison.OrdinalIgnoreCase) &&
            string.Equals(entry.Version, loader, StringComparison.Ordinal));
        if (found is null)
        {
            throw new InvalidOperationException($"LiteLoader 没有适用于 Minecraft {mc} 的版本 {loader}。");
        }

        await ModLoaderInstaller.EnsureVanillaAsync(
            gameDirectory, mc, progress, cancellationToken, pauseGate).ConfigureAwait(false);
        ModLoaderInstaller.Report(progress, 60, "写入 LiteLoader 配置", $"正在生成 {loader} 的版本 JSON…");
        await ModLoaderInstaller.WaitForPauseAsync(pauseGate, cancellationToken).ConfigureAwait(false);
        string json = BuildProfileJson(found, instanceName);
        await ModLoaderInstaller.WriteProfileVersionAsync(
            gameDirectory, instanceName, json, progress, cancellationToken).ConfigureAwait(false);
        return instanceName;
    }
}

/// <summary>
/// Cleanroom Loader（Minecraft 1.12.2 的 Forge 分支）。
/// 版本列表来自 HMCL 的 cleanroom 元数据索引，安装走官方安装器（RequiresInstaller）。
/// 0.7 起换用新的安装器协议，当前只收录 &lt; 0.7 的 Forge 风格安装器版本。
/// </summary>
public static class CleanroomDownload
{
    public const string IndexUrl = "https://hmcl.glavo.site/metadata/cleanroom/index.json";
    public const string FilesRoot = "https://hmcl.glavo.site/metadata/cleanroom/files/";
    public const string SupportedMinecraftVersion = "1.12.2";

    /// <summary>Cleanroom 只支持 Minecraft 1.12.2。</summary>
    public static bool IsMinecraftVersionSupported(string minecraftVersion)
        => string.Equals((minecraftVersion ?? string.Empty).Trim(), SupportedMinecraftVersion, StringComparison.OrdinalIgnoreCase);

    public static string InstallerUrl(string loaderVersion)
    {
        string loader = (loaderVersion ?? string.Empty).Trim();
        if (loader.Length == 0) throw new InvalidOperationException("Cleanroom 版本不能为空。");
        return FilesRoot + "cleanroom-" + Uri.EscapeDataString(loader) + "-installer.jar";
    }

    public static async Task<IReadOnlyList<ModLoaderVersionInfo>> GetVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken = default)
    {
        string mc = FabricDownload.RequireMinecraftVersion(minecraftVersion);
        if (!string.Equals(mc, SupportedMinecraftVersion, StringComparison.OrdinalIgnoreCase))
        {
            return [];
        }

        string json = await DownloadSourceProvider.GetStringAsync(IndexUrl, TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        return ParseLoaderList(json);
    }

    internal static IReadOnlyList<ModLoaderVersionInfo> ParseLoaderList(string json)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

        List<(string Name, DateTimeOffset CreatedAt)> entries = [];
        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("name", out JsonElement nameElement) || nameElement.ValueKind != JsonValueKind.String) continue;
            string name = (nameElement.GetString() ?? string.Empty).Trim();
            if (!IsSupportedIndexVersion(name)) continue;
            DateTimeOffset createdAt = DateTimeOffset.MinValue;
            if (item.TryGetProperty("created_at", out JsonElement createdElement) && createdElement.ValueKind == JsonValueKind.String)
            {
                DateTimeOffset.TryParse(createdElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out createdAt);
            }
            if (entries.Any(existing => string.Equals(existing.Name, name, StringComparison.OrdinalIgnoreCase))) continue;
            entries.Add((name, createdAt));
        }

        return entries
            .OrderByDescending(entry => entry.CreatedAt)
            .ThenByDescending(entry => entry.Name, StringComparer.OrdinalIgnoreCase)
            .Select(entry => new ModLoaderVersionInfo(
                ModLoaderKind.Cleanroom,
                SupportedMinecraftVersion,
                entry.Name,
                $"Cleanroom {entry.Name}",
                false,
                InstallerUrl(entry.Name)))
            .ToList();
    }

    /// <summary>
    /// 索引里的版本名形如 <c>0.6.13-alpha</c>；只接受数字前缀小于 0.7 的版本（新版安装器协议不兼容）。
    /// </summary>
    internal static bool IsSupportedIndexVersion(string? name)
    {
        string value = (name ?? string.Empty).Trim();
        if (value.Length == 0) return false;
        int dash = value.IndexOf('-');
        string numeric = dash >= 0 ? value[..dash] : value;
        if (!Version.TryParse(numeric, out Version? parsed)) return false;
        return parsed.Major == 0 && parsed.Minor < 7;
    }

    public static async Task<string> InstallAsync(
        ModLoaderVersionInfo version,
        string gameDirectory,
        string instanceName,
        IProgress<ModLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        string mc = FabricDownload.RequireMinecraftVersion(version.MinecraftVersion);
        string loader = (version.LoaderVersion ?? string.Empty).Trim();
        if (loader.Length == 0 || !IsSupportedIndexVersion(loader))
        {
            throw new InvalidOperationException($"Cleanroom 没有可用的安装器版本 {loader}（仅支持 0.7 以前的 1.12.2 版本）。");
        }
        if (!string.Equals(mc, SupportedMinecraftVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"Cleanroom 只支持 Minecraft {SupportedMinecraftVersion}，不支持 {mc}。");
        }

        // 用索引重新校验版本确实存在（也避免伪造任意版本字符串拼安装器地址）。
        IReadOnlyList<ModLoaderVersionInfo> versions = await GetVersionsAsync(mc, cancellationToken).ConfigureAwait(false);
        ModLoaderVersionInfo? matched = versions.FirstOrDefault(item =>
            string.Equals(item.LoaderVersion, loader, StringComparison.OrdinalIgnoreCase));
        if (matched is null)
        {
            throw new InvalidOperationException($"Cleanroom 版本索引中没有适用于 Minecraft {mc} 的版本 {loader}。");
        }

        return await ModLoaderInstaller.InstallWithInstallerAsync(
            matched,
            gameDirectory,
            instanceName,
            progress,
            cancellationToken,
            installSources: [matched.InstallSource],
            directInstallSources: [matched.InstallSource],
            pauseGate: pauseGate).ConfigureAwait(false);
    }
}

/// <summary>
/// Legacy Fabric（旧版本 Minecraft 的 Fabric 分支）。
/// 元数据与 profile 结构和 Fabric 一致，只是换用 meta.legacyfabric.net，并带上 net.legacyfabric:intermediary。
/// </summary>
public static class LegacyFabricDownload
{
    public const string MetaRoot = "https://meta.legacyfabric.net/v2";
    public const string LoaderRoot = MetaRoot + "/versions/loader/";

    // 来自 https://meta.legacyfabric.net/v2/versions/game 的全部游戏版本（2026-12-26 拉取）。
    // Legacy Fabric 目前最高只支持到 1.13.2：对 1.14+ 请求 /v2/versions/loader/<mc> 会返回 HTTP 400。
    // 需要更新支持范围时按该元数据端点重新核对本表，不要直接放宽成「所有旧版本」。
    private static readonly HashSet<string> SupportedMinecraftVersions = new(StringComparer.OrdinalIgnoreCase)
    {
        "1.3", "1.3.1", "1.3.2",
        "1.4", "1.4.1", "1.4.2", "1.4.3", "1.4.4", "1.4.5", "1.4.6", "1.4.7",
        "1.5", "1.5.1", "1.5.2",
        "1.6", "1.6.1", "1.6.2", "1.6.3", "1.6.4",
        "1.7", "1.7.1", "1.7.2", "1.7.3", "1.7.4", "1.7.5", "1.7.6", "1.7.7", "1.7.8", "1.7.9", "1.7.10",
        "1.7.6-pre1", "1.7.6-pre2", "1.7.10-pre1", "1.7.10-pre2", "1.7.10-pre3", "1.7.10-pre4",
        "1.8", "1.8.1", "1.8.2", "1.8.3", "1.8.4", "1.8.5", "1.8.6", "1.8.7", "1.8.8", "1.8.9",
        "1.8.1-pre1", "1.8.1-pre2", "1.8.1-pre3", "1.8.1-pre4", "1.8.1-pre5",
        "1.8.2-pre1", "1.8.2-pre2", "1.8.2-pre3", "1.8.2-pre4", "1.8.2-pre5", "1.8.2-pre6", "1.8.2-pre7",
        "1.9.4", "1.10.2", "1.11.2", "1.12.2", "1.13.2",
        "13w11a", "13w47a", "13w47b", "13w47c", "13w47d", "13w47e", "13w48a", "13w48b", "13w49a", "15w14a",
        "2point0_blue", "2point0_purple", "2point0_red",
    };

    /// <summary>判断 Legacy Fabric 是否为该 Minecraft 版本提供加载器（仅 1.3.1–1.13.2 及同时代的预发布/快照）。</summary>
    public static bool IsMinecraftVersionSupported(string minecraftVersion)
    {
        string mc = (minecraftVersion ?? string.Empty).Trim();
        return mc.Length > 0 && SupportedMinecraftVersions.Contains(mc);
    }

    public static async Task<IReadOnlyList<ModLoaderVersionInfo>> GetVersionsAsync(
        string minecraftVersion,
        CancellationToken cancellationToken = default)
    {
        string mc = FabricDownload.RequireMinecraftVersion(minecraftVersion);
        if (!IsMinecraftVersionSupported(mc)) return [];
        string url = LoaderRoot + Uri.EscapeDataString(mc);
        string json = await DownloadSourceProvider.GetStringAsync(url, TimeSpan.FromSeconds(10), cancellationToken)
            .ConfigureAwait(false);
        return ParseLoaderList(json, mc);
    }

    internal static IReadOnlyList<ModLoaderVersionInfo> ParseLoaderList(string json, string minecraftVersion)
    {
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array)
        {
            throw new InvalidOperationException("Legacy Fabric 版本列表格式无效。");
        }

        List<ModLoaderVersionInfo> result = [];
        foreach (JsonElement entry in document.RootElement.EnumerateArray())
        {
            if (entry.ValueKind != JsonValueKind.Object) continue;
            if (!entry.TryGetProperty("loader", out JsonElement loader) || loader.ValueKind != JsonValueKind.Object) continue;
            if (!loader.TryGetProperty("version", out JsonElement versionElement) || versionElement.ValueKind != JsonValueKind.String) continue;
            string version = (versionElement.GetString() ?? string.Empty).Trim();
            if (version.Length == 0) continue;
            bool stable = loader.TryGetProperty("stable", out JsonElement stableElement) && stableElement.ValueKind == JsonValueKind.True;
            result.Add(new ModLoaderVersionInfo(
                ModLoaderKind.LegacyFabric,
                minecraftVersion,
                version,
                $"Legacy Fabric Loader {version}",
                stable,
                $"{LoaderRoot}{Uri.EscapeDataString(minecraftVersion)}/{Uri.EscapeDataString(version)}/profile/json"));
        }
        return ModLoaderInstaller.SortLoaderVersions(result);
    }

    public static async Task<string> InstallAsync(
        ModLoaderVersionInfo version,
        string gameDirectory,
        string instanceName,
        IProgress<ModLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        string mc = FabricDownload.RequireMinecraftVersion(version.MinecraftVersion);
        string loader = (version.LoaderVersion ?? string.Empty).Trim();
        if (loader.Length == 0)
        {
            throw new InvalidOperationException("Legacy Fabric Loader 版本不能为空。");
        }
        if (!IsMinecraftVersionSupported(mc))
        {
            throw new InvalidOperationException(
                $"Legacy Fabric 仅支持 Minecraft 1.3.1–1.13.2 的旧版本，不支持 {mc}。");
        }

        string profileUrl = $"{LoaderRoot}{Uri.EscapeDataString(mc)}/{Uri.EscapeDataString(loader)}/profile/json";
        await ModLoaderInstaller.EnsureVanillaAsync(
            gameDirectory, mc, progress, cancellationToken, pauseGate).ConfigureAwait(false);

        ModLoaderInstaller.Report(progress, 60, "获取 Legacy Fabric 配置", "正在读取 Legacy Fabric Loader 的版本 JSON…");
        await ModLoaderInstaller.WaitForPauseAsync(pauseGate, cancellationToken).ConfigureAwait(false);
        string json = await DownloadSourceProvider.GetStringAsync(
            profileUrl, TimeSpan.FromSeconds(30), cancellationToken).ConfigureAwait(false);
        await ModLoaderInstaller.WaitForPauseAsync(pauseGate, cancellationToken).ConfigureAwait(false);

        await ModLoaderInstaller.WriteProfileVersionAsync(
            gameDirectory, instanceName, json, progress, cancellationToken).ConfigureAwait(false);
        return instanceName;
    }
}

/// <summary>
/// 以 Modrinth 资源形式分发的 API 附加包：Fabric API / Quilt API（QSL，即 QFAPI）/ Legacy Fabric API。
/// 它们不是独立加载器，安装时必须指定一个已存在的对应加载器实例，JAR 写入该实例的 mods 目录。
/// </summary>
public static class LoaderAddonDownload
{
    internal sealed record AddonFile(
        string ProjectId,
        string VersionNumber,
        string FileName,
        string Url,
        string Sha1,
        string Sha512,
        long Size);

    private sealed record AddonSpec(string ProjectId, string FilePrefix, string DisplaySuffix, string[] CompatibleLibraries);

    private static AddonSpec SpecFor(ModLoaderKind kind) => kind switch
    {
        ModLoaderKind.FabricApi => new AddonSpec("fabric-api", "fabric-api", "Fabric API", ["net.fabricmc:fabric-loader", "org.quiltmc:quilt-loader"]),
        ModLoaderKind.QuiltApi => new AddonSpec("qsl", "quilt-api", "Quilt API", ["org.quiltmc:quilt-loader"]),
        ModLoaderKind.LegacyFabricApi => new AddonSpec("legacy-fabric-api", "legacy-fabric-api", "Legacy Fabric API", ["net.legacyfabric:intermediary"]),
        _ => throw new InvalidOperationException("不是 API 附加包类型。"),
    };

    public static bool IsAddonKind(ModLoaderKind kind)
        => kind is ModLoaderKind.FabricApi or ModLoaderKind.QuiltApi or ModLoaderKind.LegacyFabricApi;

    public static string DisplayName(ModLoaderKind kind) => kind switch
    {
        ModLoaderKind.FabricApi => "Fabric API",
        ModLoaderKind.QuiltApi => "Quilt API",
        ModLoaderKind.LegacyFabricApi => "Legacy Fabric API",
        _ => "API",
    };

    internal static string GetApiUrl(ModLoaderKind kind, string minecraftVersion, string? loaderVersion = null)
        => ApiEndpoints.ModrinthApi + GetApiPath(kind, minecraftVersion, loaderVersion);

    private static string GetApiPath(ModLoaderKind kind, string minecraftVersion, string? loaderVersion = null)
    {
        AddonSpec spec = SpecFor(kind);
        string mc = FabricDownload.RequireMinecraftVersion(minecraftVersion);
        string path = $"/project/{spec.ProjectId}/version?game_versions={Uri.EscapeDataString("[\"" + mc + "\"]")}";
        if (!string.IsNullOrWhiteSpace(loaderVersion))
        {
            path += $"&loaders={Uri.EscapeDataString("[\"" + loaderVersion.Trim() + "\"]")}";
        }
        // 注意：Legacy Fabric API 在 Modrinth 上只标了 ornithe/legacy-fabric 加载器，QSL 版本是 Quilt；
        // 因此默认不按 loaders 过滤，只按 game_versions 过滤，避免把真实存在的版本过滤没了。
        return path;
    }

    public static async Task<IReadOnlyList<ModLoaderVersionInfo>> GetVersionsAsync(
        ModLoaderKind kind,
        string minecraftVersion,
        CancellationToken cancellationToken = default)
    {
        string mc = FabricDownload.RequireMinecraftVersion(minecraftVersion);
        string json = await GetVersionListJsonAsync(kind, mc, cancellationToken).ConfigureAwait(false);
        return ParseVersionList(json, kind, mc, out _);
    }

    private static Task<string> GetVersionListJsonAsync(ModLoaderKind kind, string minecraftVersion, CancellationToken cancellationToken)
    {
        // 和资源检索共用 Modrinth 出口：校验 HTTP 状态与损坏响应，镜像失败时回退官方，且绝不把镜像 404 当作“没有版本”。
        return ModrinthApiClient.RequestJsonAsync(
            HttpMethod.Get,
            GetApiPath(kind, minecraftVersion),
            null,
            static payload =>
            {
                try
                {
                    using JsonDocument document = JsonDocument.Parse(payload);
                    return Encoding.UTF8.GetString(payload);
                }
                catch (JsonException error)
                {
                    throw new InvalidOperationException("解析 Modrinth API 附加包版本列表失败：" + error.Message, error);
                }
            },
            cancellationToken);
    }

    private static async Task<byte[]> DownloadVerifiedPayloadAsync(
        AddonFile file,
        ModLoaderKind kind,
        CancellationToken cancellationToken)
    {
        IReadOnlyList<string> sources = ModrinthApiClient.ResolveDownloadUrls(file.Url);
        List<Exception> failures = [];
        foreach (string source in sources)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                // 每个候选分别校验；镜像返回截断、哈希不符或 HTTP 错误时继续尝试下一个来源，绝不写入未校验的数据。
                byte[] payload = await DownloadSourceProvider.GetBytesDirectAsync(
                    source, TimeSpan.FromSeconds(120), cancellationToken).ConfigureAwait(false);
                VerifyPayload(file, payload, kind);
                return payload;
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception error) when (error is InvalidOperationException or HttpRequestException or IOException or OperationCanceledException)
            {
                failures.Add(error);
            }
        }

        if (failures.Count == 1)
        {
            System.Runtime.ExceptionServices.ExceptionDispatchInfo.Capture(failures[0]).Throw();
        }
        throw new InvalidOperationException(
            $"所有下载源均无法提供校验通过的 {DisplayName(kind)} 文件（共尝试 {sources.Count} 个地址）：" +
            string.Join("；", failures.Select(error => error.Message)),
            new AggregateException(failures));
    }

    internal static IReadOnlyList<ModLoaderVersionInfo> ParseVersionList(
        string json,
        ModLoaderKind kind,
        string minecraftVersion,
        out Dictionary<string, AddonFile> files)
    {
        AddonSpec spec = SpecFor(kind);
        string mc = FabricDownload.RequireMinecraftVersion(minecraftVersion);
        files = new Dictionary<string, AddonFile>(StringComparer.Ordinal);
        List<(ModLoaderVersionInfo Info, DateTimeOffset Published)> parsed = [];
        using JsonDocument document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array) return [];

        foreach (JsonElement item in document.RootElement.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            if (!item.TryGetProperty("version_number", out JsonElement numberElement) || numberElement.ValueKind != JsonValueKind.String) continue;
            string versionNumber = (numberElement.GetString() ?? string.Empty).Trim();
            if (versionNumber.Length == 0) continue;
            string versionType = item.TryGetProperty("version_type", out JsonElement typeElement) && typeElement.ValueKind == JsonValueKind.String
                ? (typeElement.GetString() ?? string.Empty)
                : string.Empty;

            DateTimeOffset published = DateTimeOffset.MinValue;
            if (item.TryGetProperty("date_published", out JsonElement publishedElement) && publishedElement.ValueKind == JsonValueKind.String)
            {
                DateTimeOffset.TryParse(publishedElement.GetString(), CultureInfo.InvariantCulture, DateTimeStyles.AssumeUniversal, out published);
            }

            JsonElement primaryFile = default;
            bool hasPrimaryFile = false;
            if (item.TryGetProperty("files", out JsonElement filesElement) && filesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement candidate in filesElement.EnumerateArray())
                {
                    if (candidate.ValueKind != JsonValueKind.Object) continue;
                    if (!hasPrimaryFile)
                    {
                        primaryFile = candidate;
                        hasPrimaryFile = true;
                    }
                    if (candidate.TryGetProperty("primary", out JsonElement primaryElement) && primaryElement.ValueKind == JsonValueKind.True)
                    {
                        primaryFile = candidate;
                        hasPrimaryFile = true;
                        break;
                    }
                }
            }
            if (!hasPrimaryFile) continue;
            if (!TryReadFile(primaryFile, spec, versionNumber, out AddonFile? file) || file is null) continue;
            if (files.ContainsKey(versionNumber)) continue;

            files[versionNumber] = file;
            parsed.Add((
                new ModLoaderVersionInfo(
                    kind,
                    mc,
                    versionNumber,
                    $"{spec.DisplaySuffix} {versionNumber}",
                    string.Equals(versionType, "release", StringComparison.OrdinalIgnoreCase),
                    file.Url),
                published));
        }

        // Modrinth 的返回顺序在不同 project 上并不稳定，这里统一按发布时间降序（同时间按版本号降序）展示。
        return parsed
            .OrderByDescending(entry => entry.Published)
            .ThenByDescending(entry => entry.Info.LoaderVersion, Comparer<string>.Create(ModLoaderInstaller.CompareLoaderVersion))
            .Select(entry => entry.Info)
            .ToList();
    }

    private static bool TryReadFile(JsonElement fileElement, AddonSpec spec, string versionNumber, out AddonFile? file)
    {
        file = null;
        if (!fileElement.TryGetProperty("url", out JsonElement urlElement) || urlElement.ValueKind != JsonValueKind.String) return false;
        string url = (urlElement.GetString() ?? string.Empty).Trim();
        if (!url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return false;

        string sha1 = string.Empty;
        string sha512 = string.Empty;
        if (fileElement.TryGetProperty("hashes", out JsonElement hashes) && hashes.ValueKind == JsonValueKind.Object)
        {
            if (hashes.TryGetProperty("sha1", out JsonElement sha1Element) && sha1Element.ValueKind == JsonValueKind.String)
            {
                sha1 = (sha1Element.GetString() ?? string.Empty).Trim();
            }
            if (hashes.TryGetProperty("sha512", out JsonElement sha512Element) && sha512Element.ValueKind == JsonValueKind.String)
            {
                sha512 = (sha512Element.GetString() ?? string.Empty).Trim();
            }
        }
        // Modrinth 一定提供 sha1；没有摘要的文件无法校验，直接跳过（不提供降级安装）。
        if (!IsHex(sha1, 40)) return false;
        if (sha512.Length > 0 && !IsHex(sha512, 128)) return false;

        long size = 0;
        if (fileElement.TryGetProperty("size", out JsonElement sizeElement) && sizeElement.ValueKind == JsonValueKind.Number)
        {
            sizeElement.TryGetInt64(out size);
        }
        if (size <= 0) return false;

        string serverFileName = fileElement.TryGetProperty("filename", out JsonElement nameElement) && nameElement.ValueKind == JsonValueKind.String
            ? (nameElement.GetString() ?? string.Empty).Trim()
            : string.Empty;
        // 目标文件名沿用 HMCL 的约定（fabric-api-<version>.jar / quilt-api-<version>.jar / legacy-fabric-api-<version>.jar），
        // 便于客户端按前缀识别已安装的 API；服务器给出的原始文件名只作为参考（QSL 实际叫 qfapi-…）。
        string targetName = spec.FilePrefix + "-" + SanitizeFileName(versionNumber) + ".jar";
        if (serverFileName.Length == 0) serverFileName = targetName;

        file = new AddonFile(spec.ProjectId, versionNumber, targetName, url, sha1.ToLowerInvariant(), sha512.ToLowerInvariant(), size);
        return true;
    }

    internal static string SanitizeFileName(string value)
    {
        StringBuilder builder = new(value.Length);
        foreach (char c in value)
        {
            builder.Append(char.IsLetterOrDigit(c) || c is '.' or '+' or '-' or '_' ? c : '_');
        }
        string result = builder.ToString().Trim('.');
        return result.Length == 0 ? "unknown" : result;
    }

    internal static bool IsHex(string? value, int length)
    {
        string text = (value ?? string.Empty).Trim();
        if (text.Length != length) return false;
        foreach (char c in text)
        {
            if (c is (>= '0' and <= '9') or (>= 'a' and <= 'f') or (>= 'A' and <= 'F')) continue;
            return false;
        }
        return true;
    }

    /// <summary>读取实例版本 JSON，确认它是与目标 API 匹配的加载器实例。</summary>
    internal static void ValidateTargetInstance(
        string root,
        string instanceName,
        ModLoaderKind kind,
        out string versionJsonPath)
    {
        versionJsonPath = Path.Combine(root, "versions", instanceName, instanceName + ".json");
        if (!File.Exists(versionJsonPath))
        {
            throw new InvalidOperationException(
                $"实例 {instanceName} 不存在（缺少 versions/{instanceName}/{instanceName}.json），无法安装 {DisplayName(kind)}。请先创建对应的加载器实例。");
        }

        string json;
        try
        {
            json = File.ReadAllText(versionJsonPath, Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"读取实例 {instanceName} 的版本配置失败，无法安装 {DisplayName(kind)}。", e);
        }

        AddonSpec spec = SpecFor(kind);
        bool compatible;
        if (kind == ModLoaderKind.LegacyFabricApi)
        {
            compatible = json.Contains("net.legacyfabric", StringComparison.OrdinalIgnoreCase) ||
                         json.Contains("legacyfabric", StringComparison.OrdinalIgnoreCase) ||
                         instanceName.StartsWith("legacy-fabric-", StringComparison.OrdinalIgnoreCase);
        }
        else
        {
            compatible = spec.CompatibleLibraries.Any(library => json.Contains(library, StringComparison.OrdinalIgnoreCase));
        }
        if (!compatible)
        {
            throw new InvalidOperationException(
                $"实例 {instanceName} 不是 {spec.DisplaySuffix} 对应的加载器实例，无法安装 {DisplayName(kind)}。");
        }
    }

    /// <summary>把指定版本的 API JAR 安装到目标实例的 mods 目录，返回落盘路径。</summary>
    public static async Task<string> InstallAsync(
        ModLoaderVersionInfo version,
        string gameDirectory,
        string instanceName,
        IProgress<ModLoaderInstallProgress>? progress = null,
        CancellationToken cancellationToken = default,
        PauseGate? pauseGate = null)
    {
        ArgumentNullException.ThrowIfNull(version);
        if (!IsAddonKind(version.Kind)) throw new InvalidOperationException("不是 API 附加包类型。");
        string root = ModLoaderInstaller.NormalizeGameDirectory(gameDirectory);
        string name = ModLoaderInstaller.ValidateInstanceName(instanceName);
        string mc = FabricDownload.RequireMinecraftVersion(version.MinecraftVersion);
        string loaderVersion = (version.LoaderVersion ?? string.Empty).Trim();
        if (loaderVersion.Length == 0)
        {
            throw new InvalidOperationException($"{DisplayName(version.Kind)} 版本不能为空。");
        }

        await ModLoaderInstaller.WaitForPauseAsync(pauseGate, cancellationToken).ConfigureAwait(false);
        ValidateTargetInstance(root, name, version.Kind, out _);

        ModLoaderInstaller.Report(progress, 10, "解析版本", $"正在确认 {DisplayName(version.Kind)} {loaderVersion}（Minecraft {mc}）…");
        string json = await GetVersionListJsonAsync(version.Kind, mc, cancellationToken).ConfigureAwait(false);
        IReadOnlyList<ModLoaderVersionInfo> versions = ParseVersionList(json, version.Kind, mc, out Dictionary<string, AddonFile> files);
        AddonFile? file = null;
        if (!files.TryGetValue(loaderVersion, out file) ||
            !versions.Any(item => string.Equals(item.LoaderVersion, loaderVersion, StringComparison.Ordinal)))
        {
            throw new InvalidOperationException(
                $"Modrinth 上没有适用于 Minecraft {mc} 的 {DisplayName(version.Kind)} {loaderVersion}。");
        }

        await ModLoaderInstaller.WaitForPauseAsync(pauseGate, cancellationToken).ConfigureAwait(false);
        ModLoaderInstaller.Report(progress, 35, "下载 API", $"正在下载 {DisplayName(version.Kind)} {loaderVersion}…");
        byte[] payload = await DownloadVerifiedPayloadAsync(file, version.Kind, cancellationToken).ConfigureAwait(false);
        await ModLoaderInstaller.WaitForPauseAsync(pauseGate, cancellationToken).ConfigureAwait(false);

        ModLoaderInstaller.Report(progress, 75, "校验文件", "正在校验大小、SHA-1 与 SHA-512…");
        VerifyPayload(file, payload, version.Kind);

        string modsDirectory = VersionIsolation.ResolveContentDirectory(
            root, name, "mods", YamlRead.DefaultVersionIsolation);
        Directory.CreateDirectory(modsDirectory);
        string target = Path.Combine(modsDirectory, file.FileName);
        string temporary = target + ".mofu-download";
        try
        {
            if (File.Exists(target) && await MatchesSha1Async(target, file.Sha1, cancellationToken).ConfigureAwait(false))
            {
                ModLoaderInstaller.Report(progress, 100, "安装完成", $"{file.FileName} 已存在于 mods 目录");
                return target;
            }

            await File.WriteAllBytesAsync(temporary, payload, cancellationToken).ConfigureAwait(false);
            File.Move(temporary, target, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new InvalidOperationException($"写入 {DisplayName(version.Kind)} 到实例 {name} 的 mods 目录失败：{e.Message}", e);
        }
        finally
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch (Exception)
            {
                // 清理临时文件失败不影响已落盘的结果。
            }
        }

        ModLoaderInstaller.Report(progress, 100, "安装完成", $"{file.FileName} 已写入实例 {name} 的 mods 目录");
        return target;
    }

    internal static void VerifyPayload(AddonFile file, byte[] payload, ModLoaderKind kind)
    {
        string label = DisplayName(kind);
        if (payload.Length != file.Size)
        {
            throw new InvalidOperationException(
                $"{label} 文件大小校验失败（期望 {file.Size} 字节，实际 {payload.Length} 字节），下载可能不完整。");
        }

        string actualSha1 = Convert.ToHexStringLower(SHA1.HashData(payload));
        if (!string.Equals(actualSha1, file.Sha1, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"{label} 文件 SHA-1 校验失败，下载内容已损坏或被篡改。");
        }

        if (file.Sha512.Length == 128)
        {
            string actualSha512 = Convert.ToHexStringLower(SHA512.HashData(payload));
            if (!string.Equals(actualSha512, file.Sha512, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidOperationException($"{label} 文件 SHA-512 校验失败，下载内容已损坏或被篡改。");
            }
        }
    }

    private static async Task<bool> MatchesSha1Async(string path, string expectedSha1, CancellationToken cancellationToken)
    {
        try
        {
            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            byte[] hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return string.Equals(Convert.ToHexStringLower(hash), expectedSha1, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }
}

/// <summary>
/// 仅对特定或旧版 Minecraft 有效的加载器兼容性规则，供下载安装面板与安装入口共用。
/// 未列出的加载器（Fabric / Quilt / Forge / NeoForge / OptiFine 等）仍按各自版本列表与安装器判断，不在这里误伤。
/// </summary>
public static class LoaderCompatibility
{
    /// <summary>
    /// 判断加载器 <paramref name="kind"/> 是否支持该 Minecraft 版本。
    /// 仅 LiteLoader / Cleanroom / Legacy Fabric 有固定的 Minecraft 版本支持范围；其余类型返回 true。
    /// </summary>
    public static bool IsMinecraftVersionSupported(ModLoaderKind kind, string minecraftVersion) => kind switch
    {
        ModLoaderKind.LiteLoader => LiteLoaderDownload.IsMinecraftVersionSupported(minecraftVersion),
        ModLoaderKind.Cleanroom => CleanroomDownload.IsMinecraftVersionSupported(minecraftVersion),
        ModLoaderKind.LegacyFabric => LegacyFabricDownload.IsMinecraftVersionSupported(minecraftVersion),
        _ => true,
    };
}
