using System;
using System.Collections.Concurrent;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download;

namespace Mofumofu.Launcher.Services.Plugins;

public enum PluginRepoHost
{
    GitHub,
    Gitee,
    GitCode,
}

public sealed record PluginRepoRef(PluginRepoHost Host, string Owner, string Repo)
{
    public string Slug => $"{Owner}/{Repo}";

    public string HostName => Host switch
    {
        PluginRepoHost.Gitee => "Gitee",
        PluginRepoHost.GitCode => "GitCode",
        _ => "GitHub",
    };

    public string HomeUrl => Host switch
    {
        PluginRepoHost.Gitee => $"https://gitee.com/{Slug}",
        PluginRepoHost.GitCode => $"https://gitcode.com/{Slug}",
        _ => $"https://github.com/{Slug}",
    };

    public string RepoApiUrl => Host switch
    {
        PluginRepoHost.Gitee => $"https://gitee.com/api/v5/repos/{Slug}",
        PluginRepoHost.GitCode => $"https://api.gitcode.com/api/v5/repos/{Slug}",
        _ => $"https://api.github.com/repos/{Slug}",
    };

    public string LatestReleaseApiUrl => Host switch
    {
        PluginRepoHost.Gitee => $"https://gitee.com/api/v5/repos/{Slug}/releases/latest",
        PluginRepoHost.GitCode => $"https://api.gitcode.com/api/v5/repos/{Slug}/releases/latest",
        _ => $"https://api.github.com/repos/{Slug}/releases/latest",
    };

    public string RawFileUrl(string branch, string relativePath) => Host switch
    {
        PluginRepoHost.Gitee => $"https://gitee.com/{Slug}/raw/{branch}/{relativePath}",
        // GitCode 的 raw.gitcode.com 会把 .json/.nekoex 判为「暂不支持预览」(403)，png 也会替换成预览图；
        // 官方 v5 raw API 才能匿名返回原始文件字节。
        PluginRepoHost.GitCode => $"https://api.gitcode.com/api/v5/repos/{Slug}/raw/{relativePath}?ref={Uri.EscapeDataString(branch)}",
        _ => $"https://raw.githubusercontent.com/{Slug}/{branch}/{relativePath}",
    };

    public string ReleaseBaseUrl(string tag) => Host switch
    {
        PluginRepoHost.Gitee => $"https://gitee.com/{Slug}/releases/download/{tag}/",
        PluginRepoHost.GitCode => $"https://gitcode.com/{Slug}/releases/download/{tag}/",
        _ => $"https://github.com/{Slug}/releases/download/{tag}/",
    };

    public string AssetDownloadUrl(string tag, string fileName) => Host switch
    {
        PluginRepoHost.Gitee => $"https://gitee.com/{Slug}/releases/download/{tag}/{Uri.EscapeDataString(fileName)}",
        PluginRepoHost.GitCode => $"https://api.gitcode.com/api/v5/repos/{Slug}/releases/{tag}/attach_files/{Uri.EscapeDataString(fileName)}/download",
        _ => $"https://github.com/{Slug}/releases/download/{tag}/{Uri.EscapeDataString(fileName)}",
    };
}

public sealed record PluginStoreEntry(
    string RepoUrl,
    string RepoName,
    string Name,
    string Version,
    string Notes,
    string? AssetUrl,
    string? AssetName,
    long AssetSize,
    string HostName = "GitHub")
{
    public string? AssetDigest { get; init; }
    public string PluginId { get; init; } = string.Empty;
    public string Author { get; init; } = string.Empty;
    public string Description { get; init; } = string.Empty;
    public string? IconUrl { get; init; }
    public string ApiVersion { get; init; } = string.Empty;
    public IReadOnlyList<string> Tags { get; init; } = Array.Empty<string>();
    public string SourceTitle { get; init; } = string.Empty;
    public string SourceUrl { get; init; } = string.Empty;
    public string Body { get; init; } = string.Empty;
}

/// <summary>一个插件源（仓库索引或 Release 回退）的读取结果。</summary>
public sealed record PluginSourceResult(
    string SourceUrl,
    string Title,
    string Description,
    string Mode,
    IReadOnlyList<PluginStoreEntry> Entries)
{
    public bool IsIndex => Mode == "index";
    public string? IconUrl { get; init; }
}

public static class PluginStore
{
    public static readonly string[] IndexFileNames = ["mofumofu-plugins.json", "plugins.json", "index.json"];

    private static readonly HttpClient Client = CreateClient();
    private static readonly ConcurrentDictionary<string, string> DefaultBranches = new(StringComparer.OrdinalIgnoreCase);
    private static readonly ConcurrentDictionary<string, (DateTimeOffset At, PluginSourceResult Result)> SourceCache = new(StringComparer.OrdinalIgnoreCase);
    private static readonly TimeSpan SourceCacheTtl = TimeSpan.FromMinutes(3);

    private static HttpClient CreateClient()
    {
        var client = new HttpClient(new SocketsHttpHandler
        {
            ConnectTimeout = TimeSpan.FromSeconds(20),
        })
        {
            Timeout = TimeSpan.FromSeconds(30),
        };
        client.DefaultRequestHeaders.UserAgent.ParseAdd("Mofumofu-Launcher-PluginStore");
        client.DefaultRequestHeaders.Accept.ParseAdd("application/vnd.github+json");
        return client;
    }

    /// <summary>
    /// 解析仓库链接：github.com / gitee.com / gitcode.com 的 owner/repo（允许带尾部路径），
    /// 也兼容裸 owner/repo（按 GitHub 处理，旧配置如此保存）。
    /// </summary>
    public static PluginRepoRef? ParseRepo(string url)
    {
        string trimmed = (url ?? string.Empty).Trim().TrimEnd('/');
        if (trimmed.Length == 0) return null;

        foreach (var (marker, host) in new[]
                 {
                     ("github.com/", PluginRepoHost.GitHub),
                     ("gitee.com/", PluginRepoHost.Gitee),
                     ("gitcode.com/", PluginRepoHost.GitCode),
                 })
        {
            int at = trimmed.IndexOf(marker, StringComparison.OrdinalIgnoreCase);
            if (at < 0) continue;

            string rest = trimmed[(at + marker.Length)..];
            if (rest.StartsWith("repos/", StringComparison.OrdinalIgnoreCase))
            {
                rest = rest["repos/".Length..];
            }

            string[] parts = rest.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (parts.Length < 2) return null;
            string repo = parts[1];
            if (repo.EndsWith(".git", StringComparison.OrdinalIgnoreCase)) repo = repo[..^4];
            return parts[0].Length > 0 && repo.Length > 0
                ? new PluginRepoRef(host, parts[0], repo)
                : null;
        }

        if (trimmed.Count(c => c == '/') == 1 &&
            trimmed.Contains(' ') == false &&
            trimmed.StartsWith("http", StringComparison.OrdinalIgnoreCase) == false)
        {
            string[] parts = trimmed.Split('/');
            string repo = parts[1].EndsWith(".git", StringComparison.OrdinalIgnoreCase) ? parts[1][..^4] : parts[1];
            return new PluginRepoRef(PluginRepoHost.GitHub, parts[0], repo);
        }

        return null;
    }

    public static string? NormalizeRepo(string url) => ParseRepo(url)?.Slug;

    public static bool IsDirectIndexUrl(string url)
    {
        if (Uri.TryCreate(url?.Trim(), UriKind.Absolute, out Uri? uri) == false || uri.Scheme != Uri.UriSchemeHttps)
            return false;
        string path = uri.AbsolutePath;
        return path.EndsWith(".json", StringComparison.OrdinalIgnoreCase);
    }

    /// <summary>
    /// 读取一个插件源：优先读取仓库根目录或 Release 附件里的多插件索引 JSON；
    /// 找不到索引时回退到最新 Release 的全部 .nekoex 资产（兼容旧单插件仓库）。
    /// </summary>
    public static async Task<PluginSourceResult> FetchSourceAsync(
        string sourceUrl,
        bool forceRefresh = false,
        CancellationToken cancellationToken = default)
    {
        string key = sourceUrl.Trim();
        if (forceRefresh == false &&
            SourceCache.TryGetValue(key, out var cached) &&
            DateTimeOffset.UtcNow - cached.At < SourceCacheTtl)
        {
            return cached.Result;
        }

        PluginSourceResult result = await FetchSourceCoreAsync(key, cancellationToken).ConfigureAwait(false);
        SourceCache[key] = (DateTimeOffset.UtcNow, result);
        return result;
    }

    private static async Task<PluginSourceResult> FetchSourceCoreAsync(string sourceUrl, CancellationToken ct)
    {
        if (IsDirectIndexUrl(sourceUrl))
        {
            using var response = await Client.GetAsync(sourceUrl, ct).ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            string json = await response.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
            PluginRepoRef? directRef = ParseRepo(sourceUrl);
            PluginSourceResult? parsed = TryBuildIndexResult(json, sourceUrl, directRef, null, sourceUrl);
            if (parsed is null)
                throw new InvalidOperationException("该 JSON 不是有效的插件源索引（缺少 plugins 数组）。");
            return parsed;
        }

        PluginRepoRef reference = ParseRepo(sourceUrl)
            ?? throw new InvalidOperationException("无法识别的仓库地址：" + sourceUrl);

        string branch = await ResolveDefaultBranchAsync(reference, ct).ConfigureAwait(false);
        var branches = new List<string> { branch };
        foreach (string fallbackBranch in new[] { "main", "master" })
        {
            if (!branches.Contains(fallbackBranch, StringComparer.Ordinal)) branches.Add(fallbackBranch);
        }

        foreach (string candidateBranch in branches)
        {
            foreach (string fileName in IndexFileNames)
            {
                string rawUrl = reference.RawFileUrl(candidateBranch, fileName);
                using var rawResponse = await Client.GetAsync(rawUrl, ct).ConfigureAwait(false);
                if (rawResponse.IsSuccessStatusCode == false) continue;

                string json = await rawResponse.Content.ReadAsStringAsync(ct).ConfigureAwait(false);
                PluginSourceResult? parsed = TryBuildIndexResult(json, reference.HomeUrl, reference, candidateBranch, reference.HomeUrl);
                if (parsed is not null) return parsed;
            }
        }

        return await FetchReleaseFallbackAsync(reference, ct).ConfigureAwait(false);
    }

    private static async Task<string> ResolveDefaultBranchAsync(PluginRepoRef reference, CancellationToken ct)
    {
        if (DefaultBranches.TryGetValue(reference.Slug, out string? cached)) return cached;

        try
        {
            using var response = await Client.GetAsync(reference.RepoApiUrl, ct).ConfigureAwait(false);
            if (response.IsSuccessStatusCode)
            {
                await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
                using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
                if (json.RootElement.TryGetProperty("default_branch", out var branchEl))
                {
                    string? branch = branchEl.GetString();
                    if (string.IsNullOrWhiteSpace(branch) == false)
                    {
                        DefaultBranches[reference.Slug] = branch;
                        return branch;
                    }
                }
            }
        }
        catch (Exception) when (ct.IsCancellationRequested == false)
        {
            // 分支查询失败时退回 main / master 尝试。
        }

        return "main";
    }

    private static async Task<PluginSourceResult> FetchReleaseFallbackAsync(PluginRepoRef reference, CancellationToken ct)
    {
        using var response = await Client.GetAsync(reference.LatestReleaseApiUrl, ct).ConfigureAwait(false);
        if (response.IsSuccessStatusCode == false)
        {
            throw new InvalidOperationException(
                $"未找到仓库根目录的 {IndexFileNames[0]} / index.json，且读取最新 Release 失败（HTTP {(int)response.StatusCode}）。");
        }

        await using var stream = await response.Content.ReadAsStreamAsync(ct).ConfigureAwait(false);
        using var json = await JsonDocument.ParseAsync(stream, cancellationToken: ct).ConfigureAwait(false);
        var root = json.RootElement;

        string tag = root.GetProperty("tag_name").GetString() ?? string.Empty;
        string name = root.TryGetProperty("name", out var nameEl) ? nameEl.GetString() ?? string.Empty : string.Empty;
        string notes = root.TryGetProperty("body", out var bodyEl) ? bodyEl.GetString() ?? string.Empty : string.Empty;

        string? indexAssetUrl = null;
        var nekoexAssets = new List<(string Url, string FileName, long Size, string? Digest)>();
        if (root.TryGetProperty("assets", out var assets))
        {
            foreach (var asset in assets.EnumerateArray())
            {
                string current = asset.GetProperty("name").GetString() ?? string.Empty;
                string? listed = asset.TryGetProperty("browser_download_url", out var urlEl) ? urlEl.GetString() : null;
                if (IsTrustedAssetUrl(listed) == false && tag.Length > 0)
                {
                    listed = reference.AssetDownloadUrl(tag, current);
                }
                if (IsTrustedAssetUrl(listed) == false) continue;

                if (IndexFileNames.Contains(current, StringComparer.OrdinalIgnoreCase))
                {
                    indexAssetUrl = listed;
                    continue;
                }
                if (current.EndsWith(".nekoex", StringComparison.OrdinalIgnoreCase) == false) continue;

                string? digest = asset.TryGetProperty("digest", out var digestEl) ? digestEl.GetString() : null;
                long size = asset.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number
                    ? sizeEl.GetInt64()
                    : 0;
                nekoexAssets.Add((listed!, current, size, digest));
            }
        }

        if (indexAssetUrl is not null)
        {
            string indexJson = await Client.GetStringAsync(indexAssetUrl, ct).ConfigureAwait(false);
            PluginSourceResult? parsed = TryBuildIndexResult(indexJson, reference.HomeUrl, reference, null, reference.HomeUrl);
            if (parsed is not null) return parsed with { Mode = "index" };
        }

        string repoSlug = reference.Slug;
        var entries = new List<PluginStoreEntry>();
        for (int i = 0; i < nekoexAssets.Count; i++)
        {
            var asset = nekoexAssets[i];
            string fallbackId = nekoexAssets.Count == 1 ? reference.Repo : StripVersionFromFileName(asset.FileName);
            entries.Add(new PluginStoreEntry(
                reference.HomeUrl, repoSlug,
                nekoexAssets.Count == 1 && string.IsNullOrWhiteSpace(name) == false ? name : asset.FileName,
                tag.TrimStart('v', 'V'), notes,
                asset.Url, asset.FileName, asset.Size, reference.HostName)
            {
                AssetDigest = asset.Digest,
                PluginId = fallbackId,
                SourceTitle = repoSlug,
                SourceUrl = reference.HomeUrl,
            });
        }

        return new PluginSourceResult(reference.HomeUrl, repoSlug, "来自仓库最新 Release（未使用索引文件）", "release", entries);
    }

    internal static string StripVersionFromFileName(string fileName)
    {
        string stem = Path.GetFileNameWithoutExtension(fileName);
        int dash = stem.LastIndexOf('-');
        if (dash > 0 && stem.Length - dash > 1 && char.IsDigit(stem[dash + 1])) return stem[..dash];
        return stem;
    }

    internal static PluginSourceResult? TryBuildIndexResult(
        string json,
        string repoUrl,
        PluginRepoRef? reference,
        string? branch,
        string sourceUrl)
    {
        using var doc = JsonDocument.Parse(json);
        var root = doc.RootElement;
        JsonElement items;
        if (root.ValueKind == JsonValueKind.Array)
        {
            items = root;
        }
        else if (root.ValueKind == JsonValueKind.Object &&
                 root.TryGetProperty("plugins", out var pluginsEl) &&
                 pluginsEl.ValueKind == JsonValueKind.Array)
        {
            items = pluginsEl;
        }
        else
        {
            return null;
        }

        string title = reference?.Slug ?? sourceUrl;
        string sourceDescription = string.Empty;
        if (root.ValueKind == JsonValueKind.Object)
        {
            title = ReadString(root, "name") ?? title;
            sourceDescription = ReadString(root, "description") ?? string.Empty;
        }

        string fallbackTag = root.ValueKind == JsonValueKind.Object ? ReadString(root, "releaseTag") ?? string.Empty : string.Empty;
        string rawBase = reference is not null && branch is not null
            ? reference.RawFileUrl(branch, string.Empty)
            : sourceUrl;
        string releaseBase = reference is not null && fallbackTag.Length > 0
            ? reference.ReleaseBaseUrl(fallbackTag)
            : rawBase;
        if (root.ValueKind == JsonValueKind.Object && ReadString(root, "downloadBase") is { Length: > 0 } customBase)
        {
            releaseBase = ResolveAssetReference(customBase, rawBase) ?? rawBase;
        }

        var entries = new List<PluginStoreEntry>();
        foreach (var item in items.EnumerateArray())
        {
            if (item.ValueKind != JsonValueKind.Object) continue;
            string? id = ReadString(item, "id") ?? ReadString(item, "pluginId");
            string? download = ReadString(item, "downloadUrl") ?? ReadString(item, "url") ?? ReadString(item, "assetUrl");
            string? assetName = ReadString(item, "assetName") ?? ReadString(item, "fileName");
            string? tag = ReadString(item, "releaseTag") ?? fallbackTag;
            if (string.IsNullOrWhiteSpace(id) && !string.IsNullOrWhiteSpace(assetName))
                id = StripVersionFromFileName(assetName);
            if (string.IsNullOrWhiteSpace(id) || PluginManifest.IsValidPluginId(id) == false) continue;

            string? resolvedDownload = ResolveAssetReference(download ?? assetName, releaseBase);
            string? resolvedIcon = ResolveAssetReference(ReadString(item, "icon") ?? ReadString(item, "iconUrl"), rawBase);
            string version = (ReadString(item, "version") ?? tag).TrimStart('v', 'V');
            if (version.Length == 0) version = "0.0.0";

            long size = 0;
            if (item.TryGetProperty("size", out var sizeEl) && sizeEl.ValueKind == JsonValueKind.Number)
                size = sizeEl.GetInt64();
            else if (item.TryGetProperty("assetSize", out var assetSizeEl) && assetSizeEl.ValueKind == JsonValueKind.Number)
                size = assetSizeEl.GetInt64();

            string? digest = ReadString(item, "sha256") ?? ReadString(item, "digest");
            if (string.IsNullOrWhiteSpace(digest) == false && digest.StartsWith("sha256:", StringComparison.OrdinalIgnoreCase) == false)
                digest = "sha256:" + digest;

            var tags = new List<string>();
            if (item.TryGetProperty("tags", out var tagsEl) && tagsEl.ValueKind == JsonValueKind.Array)
            {
                foreach (var tagEl in tagsEl.EnumerateArray())
                {
                    if (tagEl.ValueKind == JsonValueKind.String && tagEl.GetString() is { Length: > 0 } tagText)
                        tags.Add(tagText);
                }
            }

            string name = ReadString(item, "name") ?? id;
            string notes = ReadString(item, "releaseNotes") ?? ReadString(item, "notes") ?? string.Empty;
            entries.Add(new PluginStoreEntry(
                repoUrl,
                reference?.Slug ?? title,
                name,
                version,
                notes,
                resolvedDownload,
                assetName ?? (resolvedDownload is null ? null : Path.GetFileName(new Uri(resolvedDownload).LocalPath)),
                size,
                reference?.HostName ?? "GitHub")
            {
                PluginId = id,
                Author = ReadString(item, "author") ?? string.Empty,
                Description = ReadString(item, "description") ?? ReadString(item, "summary") ?? string.Empty,
                IconUrl = resolvedIcon,
                ApiVersion = ReadString(item, "apiVersion") ?? string.Empty,
                Tags = tags,
                AssetDigest = digest,
                SourceTitle = title,
                SourceUrl = sourceUrl,
                Body = ReadString(item, "body") ?? ReadString(item, "readme") ?? string.Empty,
            });
        }

        string? sourceIcon = root.ValueKind == JsonValueKind.Object
            ? ResolveAssetReference(ReadString(root, "icon") ?? ReadString(root, "image"), rawBase)
            : null;
        return new PluginSourceResult(sourceUrl, title, sourceDescription, "index", entries) { IconUrl = sourceIcon };
    }

    private static string? ReadString(JsonElement element, string property)
    {
        return element.TryGetProperty(property, out var value) && value.ValueKind == JsonValueKind.String
            ? value.GetString()
            : null;
    }

    private static string? ResolveAssetReference(string? reference, string baseUrl)
    {
        if (string.IsNullOrWhiteSpace(reference)) return null;
        string candidate = reference.Trim();
        string resolved;
        if (candidate.StartsWith("https://", StringComparison.OrdinalIgnoreCase))
        {
            resolved = candidate;
        }
        else if (candidate.StartsWith("http://", StringComparison.OrdinalIgnoreCase))
        {
            return null;
        }
        else
        {
            try
            {
                // GitCode raw API 的 ref 在 query 里（.../raw/?ref=main）：需保留 query，避免被相对拼接吞掉。
                int queryIndex = baseUrl.IndexOf('?');
                if (queryIndex >= 0)
                {
                    string pathPart = baseUrl[..queryIndex];
                    string queryPart = baseUrl[queryIndex..];
                    resolved = new Uri(new Uri(pathPart), reference.TrimStart('/')).ToString() + queryPart;
                }
                else
                {
                    resolved = new Uri(new Uri(baseUrl), reference.TrimStart('/')).ToString();
                }
            }
            catch (UriFormatException)
            {
                return null;
            }
        }

        return IsTrustedAssetUrl(resolved) ? resolved : null;
    }

    public static async Task<PluginStoreEntry> FetchLatestAsync(string repoUrl, CancellationToken cancellationToken = default)
    {
        PluginSourceResult result = await FetchSourceAsync(repoUrl, cancellationToken: cancellationToken).ConfigureAwait(false);
        return result.Entries.FirstOrDefault(e => e.AssetUrl is not null)
            ?? result.Entries.FirstOrDefault()
            ?? throw new InvalidOperationException("该插件源里没有可安装的插件。");
    }

    public static async Task<string> InstallAsync(
        PluginStoreEntry entry,
        IProgress<long>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (entry.AssetUrl is null)
        {
            throw new InvalidOperationException("该插件条目没有可用的 .nekoex 下载地址，无法安装。");
        }

        // 落盘前再校验一次下载地址：必须 HTTPS 且落在官方域白名单内（fail-closed）。
        if (IsTrustedAssetUrl(entry.AssetUrl) == false)
        {
            throw new InvalidOperationException("插件资产的下载地址非法（非官方 HTTPS 源），已中止下载。");
        }

        // 不使用 Path.GetTempPath()：部分 Windows 环境（含沙箱用户组 ACL）会拒绝当前进程写入系统 Temp。
        // 下载到启动器自身数据目录下的 cache/plugin-downloads/（LocalSettings 与插件包所在的同一可写数据根）。
        string downloadDir = Path.Combine(
            MofuCore.Config.YamlRead.DataRoot,
            MofuCore.Config.YamlRead.DataDirectoryName,
            "cache",
            "plugin-downloads");
        Directory.CreateDirectory(downloadDir);
        string temporary = Path.Combine(downloadDir, $"mofu-plugin-{Guid.NewGuid():N}.nekoex");
        try
        {
            try
            {
                // 插件包通常只有几十 KB ~ 几 MB：直接用拉取索引的同一个 HttpClient 做流式 GET，
                // 避免多线程/断点续传状态与部分平台 API（如 GitCode raw API 的重复 ETag / chunked 响应）不兼容。
                await DownloadEntryStreamAsync(entry.AssetUrl, temporary, entry.AssetSize, progress, cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (Exception primaryError) when (primaryError is not OperationCanceledException)
            {
                string? expectedSha256 = NormalizeSha256(entry.AssetDigest);
                try
                {
                    var item = new FastDownloadItem(entry.AssetUrl, temporary, entry.AssetSize, Sha256: expectedSha256);
                    await FastDownloader.DownloadFileAsync(
                        item, 4,
                        onBytes: received => progress?.Report(received),
                        cancellationToken: cancellationToken).ConfigureAwait(false);
                }
                catch (Exception fallbackError) when (fallbackError is not OperationCanceledException)
                {
                    throw new InvalidOperationException(
                        $"插件包下载失败：{DescribeError(fallbackError)}（直连下载也失败：{DescribeError(primaryError)}）");
                }
            }

            // 落盘后按 asset 的 size / digest 校验文件，校验通过才交给安装器解压加载。
            VerifyDownloadedAsset(temporary, entry);

            return await NekoexInstaller.InstallAsync(temporary, cancellationToken).ConfigureAwait(false);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch {  }
            try { if (File.Exists(temporary + ".mofu-resume")) File.Delete(temporary + ".mofu-resume"); } catch {  }
        }
    }

    /// <summary>
    /// 下载地址校验：强制 HTTPS，且 host 落在 GitHub / Gitee / GitCode 官方域白名单。
    /// </summary>
    private static async Task DownloadEntryStreamAsync(
        string url,
        string destinationPath,
        long expectedSize,
        IProgress<long>? progress,
        CancellationToken cancellationToken)
    {
        using var response = await Client.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
            .ConfigureAwait(false);
        response.EnsureSuccessStatusCode();

        long reported = 0;
        await using Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        await using (var destination = new FileStream(destinationPath, FileMode.Create, FileAccess.Write, FileShare.None))
        {
            byte[] buffer = new byte[65536];
            int read;
            while ((read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false)) > 0)
            {
                await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
                reported += read;
                progress?.Report(reported);
            }
        }

        if (expectedSize > 0 && reported != expectedSize)
        {
            try { File.Delete(destinationPath); } catch { }
            throw new InvalidOperationException($"下载文件大小不一致（{reported} != {expectedSize}）。");
        }
    }

    internal static string DescribeError(Exception error)
    {
        var parts = new List<string>();
        for (Exception? current = error; current is not null; current = current.InnerException)
        {
            string msg = (current.Message ?? string.Empty).Replace("\r", " ").Replace("\n", " ").Trim();
            if (msg.Length > 0 && !parts.Contains(msg)) parts.Add(msg);
            if (parts.Count >= 4) break;
        }
        return parts.Count > 0 ? string.Join("；原因：", parts) : error.GetType().Name;
    }

    internal static bool IsTrustedAssetUrl(string? url)
    {
        if (string.IsNullOrWhiteSpace(url)) return false;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? uri) == false) return false;
        if (uri.Scheme != Uri.UriSchemeHttps) return false;

        string host = uri.Host;
        if (host.Equals("github.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".github.com", StringComparison.OrdinalIgnoreCase)
            || host.Equals("githubusercontent.com", StringComparison.OrdinalIgnoreCase)
            || host.EndsWith(".githubusercontent.com", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }
        return host.Equals("gitee.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".gitee.com", StringComparison.OrdinalIgnoreCase)
               || host.Equals("gitcode.com", StringComparison.OrdinalIgnoreCase)
               || host.EndsWith(".gitcode.com", StringComparison.OrdinalIgnoreCase);
    }

    private static string? NormalizeSha256(string? digest)
    {
        if (string.IsNullOrWhiteSpace(digest)) return null;
        string value = digest.Trim();
        const string prefix = "sha256:";
        if (value.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) value = value[prefix.Length..];
        if (value.Length != 64) return null;
        foreach (char c in value)
        {
            if (!char.IsAsciiHexDigit(c)) return null;
        }
        return value;
    }

    private static void VerifyDownloadedAsset(string path, PluginStoreEntry entry)
    {
        var info = new FileInfo(path);
        if (info.Exists == false)
        {
            throw new InvalidOperationException("商店插件下载失败：文件不存在。");
        }
        if (entry.AssetSize > 0 && info.Length != entry.AssetSize)
        {
            throw new InvalidOperationException("商店插件文件大小与索引声明不一致，已中止安装。");
        }
        if (string.IsNullOrWhiteSpace(entry.AssetDigest)) return;

        string? expected = NormalizeSha256(entry.AssetDigest);
        if (expected is null)
        {
            throw new InvalidOperationException("商店插件绑定的 SHA256 摘要格式非法，已中止安装。");
        }
        using FileStream stream = File.OpenRead(path);
        byte[] hash = SHA256.HashData(stream);
        if (!string.Equals(Convert.ToHexString(hash), expected, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("商店插件 SHA256 校验失败，已中止安装。");
        }
    }

    public static bool IsUpToDate(PluginStoreEntry entry)
    {
        PluginRuntime? installed = PluginManager.ById(RepoId(entry));
        if (installed is null) return false;
        return CompareVersions(installed.Manifest.Version, entry.Version) >= 0;
    }

    public static int CompareVersions(string? currentRaw, string? latestRaw)
    {
        static string Clean(string? value)
        {
            string text = (value ?? string.Empty).Trim().TrimStart('v', 'V');
            int cut = text.IndexOfAny(['-', '+']);
            return cut >= 0 ? text[..cut] : text;
        }

        if (Version.TryParse(Clean(currentRaw), out var current) == false) return 0;
        if (Version.TryParse(Clean(latestRaw), out var latest) == false) return 1;
        return current.CompareTo(latest);
    }

    public static string RepoId(PluginStoreEntry entry)
    {
        if (string.IsNullOrWhiteSpace(entry.PluginId) == false) return entry.PluginId;
        string[] parts = entry.RepoName.Split('/');
        return parts[^1];
    }
}
