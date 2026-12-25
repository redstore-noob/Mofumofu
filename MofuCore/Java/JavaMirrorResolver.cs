using MofuCore.Download.Minecraft;

namespace MofuCore.Java;

/// <summary>
/// 为 Java 下载地址生成按优先级排列的候选地址（主源 → 回退源 → 官方源兜底）。
/// 只改写 Mojang Java 运行时相关主机；Adoptium / Azul / Oracle 等供应商主机保持直连，
/// 绝不臆造不存在的第三方镜像。
/// </summary>
internal static class JavaMirrorResolver
{
    private const string OfficialRuntimeManifestBase = "https://launchermeta.mojang.com";
    private const string OfficialObjectBase = "https://launcher.mojang.com";

    internal static IReadOnlyList<string> GetCandidates(string url) =>
        BuildCandidates(url, DownloadSourceProvider.Active, DownloadSourceProvider.Fallback);

    /// <summary>
    /// 纯函数形式，便于不依赖全局下载源设置的测试。
    /// </summary>
    internal static IReadOnlyList<string> BuildCandidates(
        string url,
        DownloadSource active,
        DownloadSource? fallback)
    {
        if (string.IsNullOrWhiteSpace(url))
        {
            throw new ArgumentException("Java 下载地址不能为空。", nameof(url));
        }

        string trimmed = url.Trim();
        if (!Uri.TryCreate(trimmed, UriKind.Absolute, out Uri? uri) ||
            !string.Equals(uri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Java 下载地址必须使用 HTTPS：" + trimmed);
        }

        // 镜像返回的清单可能把后续地址也改写成镜像主机；先归一化回官方地址再生成候选，
        // 这样「主源是官方 + 回退是镜像」时仍能正确地把镜像排在官方之后。
        string official = CanonicalizeMirroredUrl(trimmed, active, fallback);
        if (!Uri.TryCreate(official, UriKind.Absolute, out Uri? officialUri) || !IsMojangJavaHost(officialUri.Host))
        {
            // 供应商 API / 安装包：不套用 Mojang 镜像规则，只保留原始地址。
            return [trimmed];
        }

        List<string> candidates = [];
        bool activeIsOfficial = IsOfficial(active);
        if (activeIsOfficial)
        {
            // 主源就是官方：官方优先，回退的镜像排在官方之后。
            Add(candidates, official);
        }

        if (!activeIsOfficial)
        {
            Add(candidates, MirrorMojangUrl(official, active));
            if (fallback is not null && !IsOfficial(fallback))
            {
                Add(candidates, MirrorMojangUrl(official, fallback));
            }

            // 官方地址始终保留：镜像不可用或缺少该对象时作为最终回退。
            Add(candidates, official);
        }
        else if (fallback is not null && !IsOfficial(fallback))
        {
            Add(candidates, MirrorMojangUrl(official, fallback));
        }

        return candidates;
    }

    internal static bool IsMojangJavaHost(string host) =>
        host.Equals("piston-meta.mojang.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("launchermeta.mojang.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("piston-data.mojang.com", StringComparison.OrdinalIgnoreCase) ||
        host.Equals("launcher.mojang.com", StringComparison.OrdinalIgnoreCase);

    private static bool IsOfficial(DownloadSource source) =>
        string.Equals(source.Name, DownloadSources.Official.Name, StringComparison.Ordinal);

    private static void Add(List<string> candidates, string? candidate)
    {
        if (string.IsNullOrWhiteSpace(candidate))
        {
            return;
        }

        if (!candidates.Contains(candidate, StringComparer.OrdinalIgnoreCase))
        {
            candidates.Add(candidate);
        }
    }

    /// <summary>
    /// 把镜像主机上的 Mojang Java 运行时地址还原成官方地址；无法识别的地址原样返回。
    /// </summary>
    private static string CanonicalizeMirroredUrl(
        string url,
        DownloadSource active,
        DownloadSource? fallback)
    {
        List<DownloadSource> sources = [active];
        if (fallback is not null)
        {
            sources.Add(fallback);
        }

        foreach (DownloadSource source in sources)
        {
            if (IsOfficial(source))
            {
                continue;
            }

            foreach (string baseUrl in EnumerateBases(source))
            {
                string? relative = TryGetRelativePath(url, baseUrl);
                if (relative is null)
                {
                    continue;
                }

                if (relative.StartsWith("/v1/products/java-runtime/", StringComparison.Ordinal))
                {
                    return OfficialRuntimeManifestBase + relative;
                }

                if (relative.StartsWith("/v1/objects/", StringComparison.Ordinal))
                {
                    return OfficialObjectBase + relative;
                }
            }
        }

        // 已知的 BMCLAPI 主机即使当前未设为活动源，也应还原成官方地址，避免把镜像地址当成官方主源。
        string? bmclRelative = TryGetRelativePath(url, DownloadSources.Bmcl.Meta);
        if (bmclRelative is not null)
        {
            if (bmclRelative.StartsWith("/v1/products/java-runtime/", StringComparison.Ordinal))
            {
                return OfficialRuntimeManifestBase + bmclRelative;
            }

            if (bmclRelative.StartsWith("/v1/objects/", StringComparison.Ordinal))
            {
                return OfficialObjectBase + bmclRelative;
            }
        }

        return url;
    }

    private static IEnumerable<string> EnumerateBases(DownloadSource source)
    {
        yield return source.Meta;
        yield return source.DataBase;
        yield return source.Libraries;
        yield return source.Maven;
        yield return source.Resources;
    }

    private static string? TryGetRelativePath(string url, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            return null;
        }

        string normalizedBase = baseUrl.TrimEnd('/');
        if (normalizedBase.Length == 0 ||
            !url.StartsWith(normalizedBase + "/", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }

        return url[normalizedBase.Length..];
    }

    private static string? MirrorMojangUrl(string officialUrl, DownloadSource target)
    {
        if (!Uri.TryCreate(officialUrl, UriKind.Absolute, out Uri? uri))
        {
            return null;
        }

        bool isObjectHost =
            uri.Host.Equals("piston-data.mojang.com", StringComparison.OrdinalIgnoreCase) ||
            uri.Host.Equals("launcher.mojang.com", StringComparison.OrdinalIgnoreCase);

        string baseUrl = isObjectHost && !string.IsNullOrWhiteSpace(target.DataBase)
            ? target.DataBase
            : target.Meta;

        if (string.IsNullOrWhiteSpace(baseUrl))
        {
            // 例如只配置了库/资源镜像而没有整站镜像：该源无法覆盖运行时清单与文件。
            return null;
        }

        if (!Uri.TryCreate(baseUrl.TrimEnd('/'), UriKind.Absolute, out Uri? baseUri) ||
            !string.Equals(baseUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("Java 下载镜像必须使用 HTTPS：" + baseUrl);
        }

        return baseUrl.TrimEnd('/') + uri.PathAndQuery;
    }
}
