using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download.Minecraft;
using MofuCore.Download.Modrinth;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 把本地设置里的下载源键解析为具体 <see cref="DownloadSource"/>，并应用到 <see cref="DownloadSourceProvider"/>。
/// 键值：auto（自动选择）/ region-cn（中国大陆优先）/ region-global（海外优先）/ bmcl / official / custom / none。
/// 同步 <see cref="Resolve"/>/<see cref="Apply"/> 绝不发起网络请求：auto 使用最近一次探测结果或本地启发式；
/// 需要真实延迟探测时调用 <see cref="ApplyAsync"/> / <see cref="ResolveAsync"/>。
/// </summary>
public static class DownloadSourceSettings
{
    public const string Auto = "auto";
    public const string RegionCn = "region-cn";
    public const string RegionGlobal = "region-global";
    public const string Bmcl = "bmcl";
    public const string Official = "official";
    public const string Custom = "custom";
    public const string None = "none";

    private static DownloadSource? _autoSelected;

    /// <summary>最近一次 <see cref="ApplyAsync"/> 探测得到的自动选源结果；尚未探测时为 null。</summary>
    public static DownloadSource? AutoSelected => _autoSelected;

    /// <summary>清除缓存的自动选源结果（例如网络环境变化或设置页重新探测前）。</summary>
    public static void InvalidateAutoSelection() => _autoSelected = null;

    public static bool IsCustom(string? key) =>
        string.Equals(key?.Trim(), Custom, StringComparison.OrdinalIgnoreCase);

    /// <summary>把任意历史别名归一化为公开键值；未知值原样返回（去空白、小写）。</summary>
    public static string NormalizeKey(string? key) => key?.Trim().ToLowerInvariant() switch
    {
        "auto" => Auto,
        "region-cn" or "cn" or "china" => RegionCn,
        "region-global" or "global" or "intl" or "overseas" => RegionGlobal,
        "official" => Official,
        "bmcl" or "mirror" => Bmcl,
        "custom" => Custom,
        "none" => None,
        var other => other ?? string.Empty,
    };

    public static DownloadSource? CreateCustom(LocalSettings settings)
    {
        if (string.IsNullOrWhiteSpace(settings.CustomDownloadSourceUrl)) return null;

        string baseUrl = settings.CustomDownloadSourceUrl.Trim().TrimEnd('/');
        if (!Uri.TryCreate(baseUrl, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        string name = string.IsNullOrWhiteSpace(settings.CustomDownloadSourceName)
            ? "Custom"
            : settings.CustomDownloadSourceName.Trim();

        return new DownloadSource
        {
            Name = name,
            LauncherMeta = baseUrl + "/mc/game/version_manifest_v2.json",
            Meta = baseUrl,
            Libraries = baseUrl + "/maven",
            Resources = baseUrl + "/assets",
            Maven = baseUrl + "/maven",
        };
    }

    /// <summary>同步解析源键，不访问网络。auto 使用缓存的探测结果，没有时按语言/时区启发式（zh-CN 或 UTC+8 → BMCL，其余官方）。</summary>
    public static DownloadSource? Resolve(string? key, LocalSettings settings) =>
        NormalizeKey(key) switch
        {
            Auto => _autoSelected ?? HeuristicAutoSource(),
            RegionCn => DownloadSources.Bmcl,
            RegionGlobal => DownloadSources.Official,
            Official => DownloadSources.Official,
            Bmcl => DownloadSources.Bmcl,
            Custom => CreateCustom(settings),
            _ => null,
        };

    /// <summary>同步应用设置（不探测网络）。auto 没有缓存结果时使用启发式；auto 为主源且回退源缺省/同源时，回退到另一个内置源。</summary>
    public static void Apply(LocalSettings settings) => ApplyResolved(settings);

    /// <summary>
    /// 异步解析源键：只有 auto（主源或回退源）才探测官方 / BMCLAPI 的延迟，选可用的较低延迟源；
    /// 全部探测失败时退回启发式。非 auto 键不产生任何网络请求。
    /// </summary>
    public static async Task<DownloadSource?> ResolveAsync(string? key, LocalSettings settings, CancellationToken cancellationToken = default)
    {
        string normalized = NormalizeKey(key);
        if (normalized != Auto) return Resolve(normalized, settings);
        await ProbeAutoSourceAsync(cancellationToken).ConfigureAwait(false);
        return _autoSelected ?? HeuristicAutoSource();
    }

    /// <summary>异步应用设置：auto 参与时先探测延迟并缓存结果，再与同步 <see cref="Apply"/> 相同的规则落到 Provider。</summary>
    public static async Task ApplyAsync(LocalSettings settings, CancellationToken cancellationToken = default)
    {
        string activeKey = NormalizeKey(settings.DownloadSource);
        string fallbackKey = NormalizeKey(settings.DownloadFallbackSource);
        if (activeKey == Auto || fallbackKey == Auto)
        {
            await ProbeAutoSourceAsync(cancellationToken).ConfigureAwait(false);
        }

        ApplyResolved(settings);
    }

    private static void ApplyResolved(LocalSettings settings)
    {
        string activeKey = NormalizeKey(settings.DownloadSource);
        string fallbackKey = NormalizeKey(settings.DownloadFallbackSource);
        DownloadSource active = Resolve(activeKey, settings) ?? DownloadSources.Official;
        DownloadSource? fallback = Resolve(fallbackKey, settings);

        if (fallbackKey == Auto)
        {
            // 回退源设为 auto：选择与主源不同的内置源；主源为自定义源时回退到官方。
            if (fallback is null || string.Equals(fallback.Name, active.Name, StringComparison.OrdinalIgnoreCase))
            {
                fallback = OppositeBuiltin(active) ?? DownloadSources.Official;
            }
        }
        else if (activeKey == Auto && fallback is null && fallbackKey != None)
        {
            // auto 主源没配回退（或回退为 none 以外的未知值）时，回退到另一个内置源；显式 none 保持无回退。
            fallback = OppositeBuiltin(active);
        }

        if (fallback is not null &&
            string.Equals(fallback.Name, active.Name, StringComparison.OrdinalIgnoreCase))
        {
            fallback = null;
        }

        DownloadSourceProvider.SetActive(active);
        if (fallback is null) DownloadSourceProvider.DisableFallback();
        else DownloadSourceProvider.SetFallback(fallback);

        // Modrinth 不存在于 BMCLAPI，但国内镜像同样属于可关闭的加速线路：
        // 官方主源+无回退/重复回退时严格只访问官方；任一选择 BMCL 才启用镜像，BMCL 主源时镜像优先。
        // 用户的自定义源只映射游戏资源，不擅自当作 Modrinth 镜像。
        bool activeBmcl = string.Equals(active.Name, DownloadSources.Bmcl.Name, StringComparison.OrdinalIgnoreCase);
        bool fallbackBmcl = fallback is not null &&
            string.Equals(fallback.Name, DownloadSources.Bmcl.Name, StringComparison.OrdinalIgnoreCase);
        ModrinthResourceSearch.SetMirrorPolicy(activeBmcl || fallbackBmcl, activeBmcl);
    }

    private static DownloadSource? OppositeBuiltin(DownloadSource active)
    {
        if (string.Equals(active.Name, DownloadSources.Official.Name, StringComparison.OrdinalIgnoreCase)) return DownloadSources.Bmcl;
        if (string.Equals(active.Name, DownloadSources.Bmcl.Name, StringComparison.OrdinalIgnoreCase)) return DownloadSources.Official;
        return null;
    }

    private static async Task ProbeAutoSourceAsync(CancellationToken cancellationToken)
    {
        try
        {
            IReadOnlyList<SourceLatency> latencies = await DownloadSourceProvider.MeasureLatenciesAsync(cancellationToken).ConfigureAwait(false);
            DownloadSource hint = HeuristicAutoSource();
            SourceLatency? best = null;
            foreach (SourceLatency item in latencies)
            {
                if (item.LatencyMs < 0) continue;
                if (best is null ||
                    item.LatencyMs < best.LatencyMs ||
                    (item.LatencyMs == best.LatencyMs && string.Equals(item.Name, hint.Name, StringComparison.OrdinalIgnoreCase)))
                {
                    best = item;
                }
            }

            if (best is not null)
            {
                DownloadSource? selected = DownloadSources.All.FirstOrDefault(source =>
                    string.Equals(source.Name, best.Name, StringComparison.OrdinalIgnoreCase));
                if (selected is not null)
                {
                    _autoSelected = selected;
                    return;
                }
            }
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch
        {
            // 探测失败时退回启发式。
        }

        _autoSelected = HeuristicAutoSource();
    }

    /// <summary>本地启发式：中文（中国大陆/新加坡）界面或 UTC+8 时区优先 BMCLAPI，其余优先官方源。</summary>
    public static DownloadSource HeuristicAutoSource()
    {
        try
        {
            string culture = CultureInfo.CurrentUICulture.Name;
            if (culture.StartsWith("zh-CN", StringComparison.OrdinalIgnoreCase) ||
                culture.StartsWith("zh-SG", StringComparison.OrdinalIgnoreCase) ||
                culture.StartsWith("zh-Hans", StringComparison.OrdinalIgnoreCase))
            {
                return DownloadSources.Bmcl;
            }

            TimeSpan offset = TimeZoneInfo.Local.GetUtcOffset(DateTimeOffset.UtcNow);
            if (offset == TimeSpan.FromHours(8))
            {
                return DownloadSources.Bmcl;
            }
        }
        catch
        {
        }

        return DownloadSources.Official;
    }
}
