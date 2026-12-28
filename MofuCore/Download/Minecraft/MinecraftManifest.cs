using System.Net.Http;
using System.Text.Json;
using System.Text.Json.Serialization;

using MofuCore.Config;
using MofuCore.Download.Cache;

namespace MofuCore.Download.Minecraft;

public class MinecraftManifest
{
    public const string DefaultUrl = ApiEndpoints.MojangManifest;

    /// <summary>BMCL 等镜像偶尔会挂起数十秒，超过该预算就换下一个源。</summary>
    private const int ManifestAttemptTimeoutSeconds = 8;

    /// <summary>清单磁盘缓存新鲜期（期内直接读盘、不触网）；过期后带 ETag / Last-Modified 条件请求续期。</summary>
    private static readonly TimeSpan CacheTtl = TimeSpan.FromMinutes(10);

    /// <summary>网络全部不可用时，允许回退的旧清单最大年龄（离线安装兜底）。</summary>
    private static readonly TimeSpan OfflineStaleLimit = TimeSpan.FromDays(30);

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _url;
    private readonly SemaphoreSlim _gate = new(1, 1);
    private List<MinecraftVersion>? _cachedVersions;
    private DateTimeOffset _cachedAt;
    private TimeSpan _memoryTtl = CacheTtl;

    public MinecraftManifest(string url = DefaultUrl)
    {
        _url = string.IsNullOrWhiteSpace(url) ? DefaultUrl : url.Trim();
    }

    public string Url => _url;

    public LatestVersions? Latest { get; private set; }

    /// <summary>最近一次成功获取清单的缓存状态（Fresh / Revalidated / Network / StaleOffline），便于 UI 提示离线回退。</summary>
    public MetadataFetchResult? LastMetadata { get; private set; }

    public async Task<IReadOnlyList<MinecraftVersion>> GetVersionsAsync(
        CancellationToken cancellationToken = default, bool forceRefresh = false)
    {
        if (!forceRefresh && TryGetCached(out var cached))
        {
            return cached!;
        }

        await _gate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            if (!forceRefresh && TryGetCached(out cached))
            {
                return cached!;
            }

            MetadataFetchResult fetched = await FetchManifestAsync(cancellationToken, forceRefresh).ConfigureAwait(false);
            LastMetadata = fetched;

            VersionManifest manifest;
            try
            {
                manifest = JsonSerializer.Deserialize<VersionManifest>(fetched.Content, JsonOptions)
                           ?? throw new InvalidOperationException("版本清单响应为空或格式错误。");
            }
            catch (JsonException e)
            {
                throw new InvalidOperationException("版本清单响应为空或格式错误：" + e.Message, e);
            }

            List<MinecraftVersion> versions = manifest.Versions ?? [];
            LatestVersions latest = manifest.Latest ?? new LatestVersions();
            foreach (MinecraftVersion version in versions)
            {
                version.IsLatestRelease = version.Id == latest.Release;
                version.IsLatestSnapshot = version.Id == latest.Snapshot;
            }

            List<MinecraftVersion> sorted = versions.OrderByDescending(v => v.ReleaseTime).ToList();
            Latest = latest;
            _cachedVersions = sorted;
            _cachedAt = DateTimeOffset.UtcNow;
            // 离线回退拿到的旧清单只在内存里短留 30 秒，网络恢复后可尽快换到新数据。
            _memoryTtl = fetched.OfflineFallback ? TimeSpan.FromSeconds(30) : CacheTtl;
            return sorted;
        }
        finally
        {
            _gate.Release();
        }
    }

    /// <summary>清空内存缓存；<paramref name="includeDiskCache"/> 为 true 时同时删除磁盘上的候选清单缓存条目。</summary>
    public void InvalidateCache(bool includeDiskCache = false)
    {
        _cachedVersions = null;
        Latest = null;
        _memoryTtl = CacheTtl;
        if (!includeDiskCache) return;
        foreach (string candidate in BuildFetchCandidates())
        {
            DownloadMetadataCache.Remove(null, candidate);
        }
    }

    private bool TryGetCached(out IReadOnlyList<MinecraftVersion>? versions)
    {
        if (_cachedVersions is not null && DateTimeOffset.UtcNow - _cachedAt < _memoryTtl)
        {
            versions = _cachedVersions;
            return true;
        }

        versions = null;
        return false;
    }

    private async Task<MetadataFetchResult> FetchManifestAsync(CancellationToken cancellationToken, bool forceRefresh = false)
    {
        List<string> candidates = BuildFetchCandidates();
        if (candidates.Count == 0)
        {
            throw new InvalidOperationException("获取版本清单失败：没有可用的下载地址。");
        }

        try
        {
            return await DownloadMetadataCache.FetchAsync(
                candidates,
                new MetadataCacheOptions
                {
                    // 手动刷新时把 FreshFor 设为 0：跳过新鲜缓存直接发 ETag 条件请求，
                    // 失败仍按 MaxStale / OfflineFallback 回退旧缓存，不丢离线兜底。
                    FreshFor = forceRefresh ? TimeSpan.Zero : CacheTtl,
                    AttemptTimeout = TimeSpan.FromSeconds(ManifestAttemptTimeoutSeconds),
                    MaxStale = OfflineStaleLimit,
                    OfflineFallback = true,
                    Validator = IsManifestPayload,
                },
                DownloadMetadataCache.ResolveDefaultRoot(),
                cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception e)
        {
            if (candidates.Count == 1)
            {
                throw new InvalidOperationException($"获取版本清单失败（{candidates[0]}）：{e.Message}", e);
            }
            throw new InvalidOperationException(
                $"获取版本清单失败（已依次尝试 {string.Join("、", candidates)}）：{e.Message}", e);
        }
    }

    // 当前配置的源 → 其回退源 → 内置互备；传入的 _url 可能已是 BMCL 等镜像地址，
    // 因此再并入以官方 DefaultUrl 为基准的候选链（含官方 / BMCLAPI），保证总有官方兜底。
    private List<string> BuildFetchCandidates()
    {
        List<string> candidates = [];
        // 用户显式禁用回退源时，清单也只走当前主源。
        if (DownloadSourceProvider.FallbackDisabled)
        {
            foreach (string url in DownloadSourceProvider.GetCandidateUrls(_url)) AddCandidate(candidates, url);
            return candidates;
        }

        foreach (string url in DownloadSourceProvider.GetCandidateUrls(_url))
        {
            AddCandidate(candidates, url);
        }
        foreach (string url in DownloadSourceProvider.GetCandidateUrls(DefaultUrl))
        {
            AddCandidate(candidates, url);
        }
        AddCandidate(candidates, DefaultUrl);
        return candidates;
    }

    private static void AddCandidate(List<string> candidates, string? url)
    {
        string trimmed = (url ?? string.Empty).Trim();
        if (trimmed.Length == 0) return;
        if (!trimmed.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
        foreach (string existing in candidates)
        {
            if (string.Equals(existing, trimmed, StringComparison.OrdinalIgnoreCase)) return;
        }

        candidates.Add(trimmed);
    }

    /// <summary>校验响应确实是版本清单（JSON 对象且含 versions 数组），避免把 200 的错误页写进磁盘缓存。</summary>
    private static bool IsManifestPayload(byte[] payload)
    {
        if (payload.Length == 0) return false;
        try
        {
            using JsonDocument document = JsonDocument.Parse(payload);
            return document.RootElement.ValueKind == JsonValueKind.Object &&
                   document.RootElement.TryGetProperty("versions", out JsonElement versions) &&
                   versions.ValueKind == JsonValueKind.Array;
        }
        catch (JsonException)
        {
            return false;
        }
    }
}

public class VersionManifest
{
    [JsonPropertyName("latest")] public LatestVersions Latest { get; set; } = new();
    [JsonPropertyName("versions")] public List<MinecraftVersion> Versions { get; set; } = [];
}

public class LatestVersions
{
    [JsonPropertyName("release")] public string Release { get; set; } = string.Empty;
    [JsonPropertyName("snapshot")] public string Snapshot { get; set; } = string.Empty;
}

public class MinecraftVersion
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;
    [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
    [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
    [JsonPropertyName("time")] public DateTimeOffset Time { get; set; }
    [JsonPropertyName("releaseTime")] public DateTimeOffset ReleaseTime { get; set; }
    [JsonIgnore] public bool IsLatestRelease { get; set; }
    [JsonIgnore] public bool IsLatestSnapshot { get; set; }

    public string TypeDisplay => Type switch
    {
        "release" => "正式版",
        "snapshot" => "快照版",
        "pending" => "实验版",
        "old_beta" => "经典 Beta",
        "old_alpha" => "经典 Alpha",
        _ => Type,
    };

    public string DisplayName => $"Minecraft {Id}";
}

/// <summary>
/// 官方启动器收录的愚人节快照与未进官方清单的战斗更新测试目录。
/// 愚人节 8 个版本都在官方 manifest 里（仅快照勾选框与关键字影响展示）；战斗更新测试官方只发 ZIP，
/// 这里给出其公开原始 JSON 镜像地址（内部客户端 jar / 日志 / 资源索引地址仍是 Mojang 官方域）。
/// </summary>
public static class MinecraftSpecialVersions
{
    private static readonly HashSet<string> AprilFoolsIds = new(StringComparer.OrdinalIgnoreCase)
    {
        "15w14a", "1.RV-Pre1", "3D Shareware v1.34", "20w14infinite",
        "22w13oneblockatatime", "23w13a_or_b", "24w14potato", "25w14craftmine",
    };

    private const string CombatFileRoot =
        "https://zkitefly.github.io/unlisted-versions-of-minecraft/files/";

    private static readonly (string Id, string ReleaseTimeIso)[] CombatEntries =
    [
        ("1_14_combat-212796", "2019-06-20T13:23:44+00:00"),
        ("1_14_combat-0", "2019-08-13T07:33:42+00:00"),
        ("1_14_combat-3", "2019-10-31T14:31:38+00:00"),
        ("1_15_combat-1", "2019-11-29T15:41:39+00:00"),
        ("1_15_combat-6", "2020-01-15T09:46:35+00:00"),
        ("1_16_combat-0", "2020-08-07T10:44:47+00:00"),
        ("1_16_combat-1", "2020-08-12T14:07:25+00:00"),
        ("1_16_combat-2", "2020-08-13T11:56:30+00:00"),
        ("1_16_combat-3", "2020-08-14T09:02:15+00:00"),
        ("1_16_combat-4", "2020-08-19T11:14:58+00:00"),
        ("1_16_combat-5", "2020-08-21T09:23:13+00:00"),
        ("1_16_combat-6", "2020-08-26T06:24:28+00:00"),
    ];

    private static readonly IReadOnlyDictionary<string, string> CombatFriendlyNames =
        new Dictionary<string, string>(StringComparer.OrdinalIgnoreCase)
        {
            ["1_14_combat-212796"] = "1.14.3 - Combat Test",
            ["1_14_combat-0"] = "Combat Test 2",
            ["1_14_combat-3"] = "Combat Test 3",
            ["1_15_combat-1"] = "Combat Test 4",
            ["1_15_combat-6"] = "Combat Test 5",
            ["1_16_combat-0"] = "Combat Test 6",
            ["1_16_combat-1"] = "Combat Test 7",
            ["1_16_combat-2"] = "Combat Test 7b",
            ["1_16_combat-3"] = "Combat Test 7c",
            ["1_16_combat-4"] = "Combat Test 8",
            ["1_16_combat-5"] = "Combat Test 8b",
            ["1_16_combat-6"] = "Combat Test 8c",
        };

    private static readonly IReadOnlyList<MinecraftVersion> CombatList = CombatEntries
        .Select(entry =>
        {
            DateTimeOffset time = DateTimeOffset.Parse(entry.ReleaseTimeIso);
            return new MinecraftVersion
            {
                Id = entry.Id,
                Type = "pending",
                Url = CombatFileRoot + entry.Id + "/" + entry.Id + ".json",
                Time = time,
                ReleaseTime = time,
            };
        })
        .ToList();

    public static IReadOnlyList<MinecraftVersion> CombatVersions => CombatList;

    public static bool IsAprilFools(string? id) =>
        id is not null && AprilFoolsIds.Contains(id.Trim());

    public static bool IsCombatTest(string? id) =>
        id is not null && CombatFriendlyNames.ContainsKey(NormalizeId(id));

    public static string? CombatDisplayName(string? id) =>
        id is not null && CombatFriendlyNames.TryGetValue(NormalizeId(id), out string? name) ? name : null;

    /// <summary>把 1.14_combat-…（JSON 内 id 的点号写法）归一为目录 / 文件夹的 1_14_combat-… 写法。</summary>
    public static string NormalizeId(string id)
    {
        string value = id.Trim();
        int marker = value.IndexOf("_combat-", StringComparison.OrdinalIgnoreCase);
        if (marker <= 0) return value;
        string prefix = value[..marker];
        int dot = prefix.IndexOf('.');
        if (dot <= 0) return value;
        return prefix[..dot] + "_" + prefix[(dot + 1)..] + value[marker..];
    }
}
