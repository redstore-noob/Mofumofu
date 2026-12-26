using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;
using MofuCore.Download.Minecraft;

namespace MofuCore.Launch;

/// <summary>一次本地版本元数据自愈的结果。</summary>
public sealed record VersionMetadataRepairResult(bool Repaired, IReadOnlyList<string> RebuiltVersions, string Summary)
{
    public static readonly VersionMetadataRepairResult NotNeeded = new(false, [], string.Empty);
}

/// <summary>
/// 启动前修复损坏 / 被篡改的本地版本 JSON：只信任官方或当前下载源允许的主机，
/// 发现占位校验值、不可信下载地址或损坏 JSON 时，从 Mojang 清单 / Fabric·Quilt Meta 重建对应版本配置。
/// 不会放行本地文件里的任意下载地址；24.12 修复目标：避免启动阶段因为本机版本 JSON 中的
/// https://example.invalid/client.jar 一路走到补全阶段才报「下载地址主机不在允许列表」。
/// </summary>
public static class VersionMetadataRepair
{
    private static readonly TimeSpan MetadataTimeout = TimeSpan.FromSeconds(30);

    private sealed record LocalInspection(bool Exists, bool Corrupt, string Reason, string InheritsFrom);

    private sealed record LoaderInfo(string Kind, string? Version);

    public static async Task<VersionMetadataRepairResult> RepairAsync(
        string minecraftDirectory,
        string versionId,
        Action<string>? log = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(minecraftDirectory) || string.IsNullOrWhiteSpace(versionId))
            return VersionMetadataRepairResult.NotNeeded;
        string root = Path.GetFullPath(minecraftDirectory);
        string checkedId = versionId.Trim();
        if (!IsValidVersionId(checkedId))
        {
            // 非法实例 id 不进入自愈流程（否则拼接 versions/<id> 会越出目录）；交给 VersionLoader 报可读错误。
            return VersionMetadataRepairResult.NotNeeded;
        }

        // 先只读本地继承链：没有损坏节点时零网络、零写盘。
        string? firstCorrupt = null;
        string current = checkedId;
        HashSet<string> visited = new(StringComparer.OrdinalIgnoreCase);
        while (current.Length > 0 && visited.Add(current))
        {
            if (!IsValidVersionId(current))
            {
                break;
            }

            LocalInspection info = Inspect(root, current);
            if (!info.Exists) break;
            if (info.Corrupt)
            {
                firstCorrupt = current;
                break;
            }
            current = info.InheritsFrom;
        }
        if (firstCorrupt is null) return VersionMetadataRepairResult.NotNeeded;

        IReadOnlyList<MinecraftVersion> versions = await MinecraftDownload.GetVersionsAsync(cancellationToken).ConfigureAwait(false);
        List<string> rebuilt = [];
        string? pendingId = firstCorrupt;
        bool expectingParent = false;
        int guard = 0;
        while (!string.IsNullOrWhiteSpace(pendingId) && guard++ < 8)
        {
            cancellationToken.ThrowIfCancellationRequested();
            pendingId = pendingId.Trim();
            if (!IsValidVersionId(pendingId))
            {
                break;
            }

            LocalInspection info = Inspect(root, pendingId);
            if (!info.Exists)
            {
                if (!expectingParent) break;
                // 重建后的 Fabric/Quilt 配置会声明一个官方父版本；父版本缺失时直接补回官方 JSON。
                if (!versions.Any(v => string.Equals(v.Id, pendingId, StringComparison.OrdinalIgnoreCase))) break;
                log?.Invoke($"正在补回父版本配置：{pendingId}");
                await RebuildVanillaAsync(root, pendingId, pendingId, versions, cancellationToken).ConfigureAwait(false);
                rebuilt.Add(pendingId);
                log?.Invoke($"已从官方元数据重建版本配置：{pendingId}");
                break;
            }
            if (!info.Corrupt)
            {
                pendingId = info.InheritsFrom;
                expectingParent = pendingId.Length > 0;
                continue;
            }

            log?.Invoke($"检测到本地版本配置损坏：{pendingId}（{info.Reason}），正在从官方元数据重建…");
            string inherits = await RebuildOneAsync(root, pendingId, versions, cancellationToken).ConfigureAwait(false);
            rebuilt.Add(pendingId);
            log?.Invoke($"已从官方元数据重建版本配置：{pendingId}");
            pendingId = inherits;
            expectingParent = pendingId.Length > 0;
        }

        return new VersionMetadataRepairResult(true, rebuilt, $"已重建 {rebuilt.Count} 个本地版本配置：{string.Join("、", rebuilt)}");
    }

    private static async Task<string> RebuildOneAsync(
        string root,
        string localId,
        IReadOnlyList<MinecraftVersion> versions,
        CancellationToken cancellationToken)
    {
        string path = Path.Combine(root, "versions", localId, localId + ".json");
        JsonObject? corrupt = null;
        try
        {
            corrupt = JsonNode.Parse(await File.ReadAllTextAsync(path, cancellationToken).ConfigureAwait(false)) as JsonObject;
        }
        catch (Exception)
        {
            corrupt = null;
        }
        corrupt ??= new JsonObject();
        string declaredInherits = (GetString(corrupt, "inheritsFrom") ?? string.Empty).Trim();
        if (declaredInherits.Length > 0 && !IsValidVersionId(declaredInherits))
        {
            // 损坏配置里的 inheritsFrom 是外部数据，不能拿来当基础版本或拼进 URL / versions 路径。
            declaredInherits = string.Empty;
        }

        LoaderInfo loader = DetectLoader(localId, corrupt);
        bool isOfficialVanilla = versions.Any(v => string.Equals(v.Id, localId, StringComparison.OrdinalIgnoreCase));
        if (loader.Kind == "vanilla" && isOfficialVanilla)
        {
            await RebuildVanillaAsync(root, localId, localId, versions, cancellationToken).ConfigureAwait(false);
            return string.Empty;
        }

        if (loader.Kind is "forge" or "neoforge")
        {
            throw new InvalidOperationException(
                $"本地版本配置 {localId} 已损坏（下载地址不受信任或为占位数据）。Forge/NeoForge 需要完整安装器流程，暂不支持仅凭本地配置自动重建；请重新安装该加载器或删除损坏的实例配置。");
        }
        string baseMc = declaredInherits.Length > 0 ? declaredInherits : FindBaseVersion(localId, versions);
        if (baseMc.Length == 0)
        {
            throw new InvalidOperationException(
                $"本地版本配置 {localId} 已损坏（下载地址不受信任或为占位数据），且无法从官方清单识别它对应的 Minecraft 版本，自动重建失败。");
        }
        if (loader.Kind == "fabric")
        {
            string loaderVersion = loader.Version ?? string.Empty;
            if (loaderVersion.Length == 0)
            {
                IReadOnlyList<ModLoaderVersionInfo> available = await FabricDownload.GetVersionsAsync(baseMc, cancellationToken).ConfigureAwait(false);
                ModLoaderVersionInfo? pick = available.FirstOrDefault(v => v.IsStable) ?? available.FirstOrDefault();
                if (pick is null)
                    throw new InvalidOperationException($"本地版本配置 {localId} 已损坏，且 Fabric Meta 没有 Minecraft {baseMc} 的可用加载器版本。");
                loaderVersion = pick.LoaderVersion;
            }
            string url = $"{FabricDownload.MetaRoot}{Uri.EscapeDataString(baseMc)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
            JsonObject profile = await FetchJsonObjectAsync(url, "Fabric Meta", cancellationToken).ConfigureAwait(false);
            return await WriteProfileAsync(root, localId, baseMc, profile, cancellationToken).ConfigureAwait(false);
        }
        if (loader.Kind == "legacyfabric")
        {
            string loaderVersion = loader.Version ?? string.Empty;
            if (loaderVersion.Length == 0)
            {
                IReadOnlyList<ModLoaderVersionInfo> available = await LegacyFabricDownload.GetVersionsAsync(baseMc, cancellationToken).ConfigureAwait(false);
                ModLoaderVersionInfo? pick = available.FirstOrDefault(v => v.IsStable) ?? available.FirstOrDefault();
                if (pick is null)
                    throw new InvalidOperationException($"本地版本配置 {localId} 已损坏，且 Legacy Fabric Meta 没有 Minecraft {baseMc} 的可用加载器版本。");
                loaderVersion = pick.LoaderVersion;
            }
            string url = $"{LegacyFabricDownload.MetaRoot}/versions/loader/{Uri.EscapeDataString(baseMc)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
            JsonObject profile = await FetchJsonObjectAsync(url, "Legacy Fabric Meta", cancellationToken).ConfigureAwait(false);
            return await WriteProfileAsync(root, localId, baseMc, profile, cancellationToken).ConfigureAwait(false);
        }
        if (loader.Kind == "quilt")
        {
            string loaderVersion = loader.Version ?? string.Empty;
            if (loaderVersion.Length == 0)
            {
                IReadOnlyList<ModLoaderVersionInfo> available = await QuiltLoaderDownload.GetVersionsAsync(baseMc, cancellationToken).ConfigureAwait(false);
                ModLoaderVersionInfo? pick = available.FirstOrDefault(v => v.IsStable) ?? available.FirstOrDefault();
                if (pick is null)
                    throw new InvalidOperationException($"本地版本配置 {localId} 已损坏，且 Quilt Meta 没有 Minecraft {baseMc} 的可用加载器版本。");
                loaderVersion = pick.LoaderVersion;
            }
            string url = $"{QuiltLoaderDownload.MetaRoot}{Uri.EscapeDataString(baseMc)}/{Uri.EscapeDataString(loaderVersion)}/profile/json";
            JsonObject profile = await FetchJsonObjectAsync(url, "Quilt Meta", cancellationToken).ConfigureAwait(false);
            return await WriteProfileAsync(root, localId, baseMc, profile, cancellationToken).ConfigureAwait(false);
        }

        throw new InvalidOperationException(
            $"本地版本配置 {localId} 已损坏（下载地址不受信任或为占位数据），且不是可识别的官方原版 / Fabric / Quilt 版本，自动重建失败。");
    }

    private static async Task<string> WriteProfileAsync(
        string root,
        string localId,
        string baseMc,
        JsonObject profile,
        CancellationToken cancellationToken)
    {
        string? officialInherits = GetString(profile, "inheritsFrom");
        if (!string.IsNullOrWhiteSpace(officialInherits) && !IsValidVersionId(officialInherits.Trim()))
        {
            throw new InvalidOperationException($"官方加载器元数据声明的 inheritsFrom 不是合法版本 ID：{officialInherits}");
        }

        string inherits = string.IsNullOrWhiteSpace(officialInherits) ? baseMc : officialInherits.Trim();
        profile["id"] = localId;
        profile["inheritsFrom"] = inherits;
        string text = profile.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        LocalInspection check = InspectJson(localId, text);
        if (check.Corrupt)
            throw new InvalidOperationException($"从官方加载器元数据获得的 {localId} 配置仍不可信：{check.Reason}");
        await WriteAtomicAsync(root, localId, text, cancellationToken).ConfigureAwait(false);
        return inherits;
    }

    private static async Task RebuildVanillaAsync(
        string root,
        string localId,
        string officialId,
        IReadOnlyList<MinecraftVersion> versions,
        CancellationToken cancellationToken)
    {
        if (!versions.Any(v => string.Equals(v.Id, officialId, StringComparison.OrdinalIgnoreCase)))
            throw new InvalidOperationException($"官方版本清单中没有 Minecraft {officialId}，无法重建 {localId}。");
        string? metadataUrl = await MinecraftDownload.FindVersionMetadataUrlAsync(officialId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(metadataUrl))
            throw new InvalidOperationException($"官方版本清单没有提供 {officialId} 的元数据地址，无法重建 {localId}。");
        string raw = await DownloadSourceProvider.GetStringAsync(metadataUrl, MetadataTimeout, cancellationToken).ConfigureAwait(false);
        if (JsonNode.Parse(raw) is not JsonObject official)
            throw new InvalidOperationException($"官方 {officialId} 元数据不是有效 JSON 对象。");
        LocalInspection officialCheck = InspectJson(officialId, raw);
        if (officialCheck.Corrupt)
            throw new InvalidOperationException($"官方 {officialId} 元数据未通过可信校验：{officialCheck.Reason}");
        official["id"] = localId;
        string text = official.ToJsonString(new JsonSerializerOptions { WriteIndented = true });
        await WriteAtomicAsync(root, localId, text, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonObject> FetchJsonObjectAsync(string url, string sourceName, CancellationToken cancellationToken)
    {
        string raw = await DownloadSourceProvider.GetStringAsync(url, MetadataTimeout, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonNode.Parse(raw) as JsonObject ?? throw new InvalidOperationException($"{sourceName} 返回的配置不是 JSON 对象。");
        }
        catch (JsonException ex)
        {
            throw new InvalidOperationException($"{sourceName} 返回的配置无法解析：{ex.Message}", ex);
        }
    }

    private static async Task WriteAtomicAsync(string root, string localId, string text, CancellationToken cancellationToken)
    {
        string directory = Path.Combine(root, "versions", localId);
        Directory.CreateDirectory(directory);
        string target = Path.Combine(directory, localId + ".json");
        if (File.Exists(target))
        {
            try { File.Copy(target, target + ".corrupt.bak", true); } catch (IOException) { }
        }
        string temporary = target + ".mofu-repair.tmp";
        try
        {
            await File.WriteAllTextAsync(temporary, text, new UTF8Encoding(false), cancellationToken).ConfigureAwait(false);
            File.Move(temporary, target, true);
        }
        finally
        {
            try { if (File.Exists(temporary)) File.Delete(temporary); } catch (IOException) { }
        }
    }

    private static string FindBaseVersion(string localId, IReadOnlyList<MinecraftVersion> versions)
    {
        string? best = null;
        foreach (MinecraftVersion version in versions)
        {
            string id = version.Id;
            if (id.Length == 0 || id.Length >= localId.Length) continue;
            bool prefix = localId.StartsWith(id + "-", StringComparison.OrdinalIgnoreCase);
            bool suffix = localId.EndsWith("-" + id, StringComparison.OrdinalIgnoreCase);
            if (!prefix && !suffix) continue;
            if (best is null || id.Length > best.Length) best = id;
        }
        return best ?? string.Empty;
    }

    private static LoaderInfo DetectLoader(string id, JsonObject root)
    {
        string lowerId = id.ToLowerInvariant();
        string mainClass = (GetString(root, "mainClass") ?? string.Empty).ToLowerInvariant();
        List<string> libraries = [];
        if (root["libraries"] is JsonArray array)
        {
            foreach (JsonNode? node in array)
            {
                if (node is JsonObject lib && GetString(lib, "name") is { Length: > 0 } name) libraries.Add(name);
            }
        }
        string libText = string.Join("|", libraries).ToLowerInvariant();

        if (lowerId.Contains("neoforge", StringComparison.Ordinal) || libText.Contains("net.neoforged", StringComparison.Ordinal))
            return new LoaderInfo("neoforge", ExtractLoaderVersion(id, "neoforge-"));
        if (lowerId.Contains("quilt", StringComparison.Ordinal) || mainClass.Contains("quiltmc", StringComparison.Ordinal) || libText.Contains("org.quiltmc:quilt-loader", StringComparison.Ordinal))
            return new LoaderInfo("quilt", ExtractLibraryVersion(libraries, "org.quiltmc:quilt-loader") ?? ExtractLoaderVersion(id, "quilt-loader-"));
        // LegacyFabric 的主类与 fabric-loader 坐标和 Fabric 相同，必须靠 net.legacyfabric 库或实例名先区分；
        // 否则会把 LegacyFabric 实例当成普通 Fabric 去请求 meta.fabricmc.net（旧 MC 版本不存在）并覆盖成错误配置。
        if (lowerId.Contains("legacyfabric", StringComparison.Ordinal) || lowerId.Contains("legacy-fabric", StringComparison.Ordinal) ||
            lowerId.Contains("legacy_fabric", StringComparison.Ordinal) || libText.Contains("net.legacyfabric", StringComparison.Ordinal))
            return new LoaderInfo("legacyfabric", ExtractLibraryVersion(libraries, "net.fabricmc:fabric-loader") ?? ExtractLoaderVersion(id, "fabric-loader-"));
        if (lowerId.Contains("fabric", StringComparison.Ordinal) || mainClass.Contains("fabricmc", StringComparison.Ordinal) || libText.Contains("net.fabricmc:fabric-loader", StringComparison.Ordinal))
            return new LoaderInfo("fabric", ExtractLibraryVersion(libraries, "net.fabricmc:fabric-loader") ?? ExtractLoaderVersion(id, "fabric-loader-"));
        if (lowerId.Contains("forge", StringComparison.Ordinal) || libText.Contains("net.minecraftforge:forge", StringComparison.Ordinal) || mainClass.Contains("bootstraplauncher", StringComparison.Ordinal))
            return new LoaderInfo("forge", ExtractLibraryVersion(libraries, "net.minecraftforge:forge"));
        return new LoaderInfo("vanilla", null);
    }

    private static string? ExtractLibraryVersion(IEnumerable<string> libraries, string coordinatePrefix)
    {
        foreach (string name in libraries)
        {
            if (!name.StartsWith(coordinatePrefix + ":", StringComparison.OrdinalIgnoreCase)) continue;
            string rest = name[(coordinatePrefix.Length + 1)..];
            int colon = rest.IndexOf(':');
            string version = colon >= 0 ? rest[..colon] : rest;
            if (version.Length > 0) return version;
        }
        return null;
    }

    private static string? ExtractLoaderVersion(string id, string prefix)
    {
        if (!id.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) return null;
        string rest = id[prefix.Length..];
        // fabric-loader-<loader>-<mc>：取最后一段前的全部作为加载器版本；neoforge-<mc>-<loader> 等其它格式交由调用方兜底。
        int lastDash = rest.LastIndexOf('-');
        if (lastDash <= 0) return null;
        string candidate = rest[..lastDash];
        // 形如 1.21.4-fabric（本地别名）时 rest="1.21.4"，lastDash 取到中间会得到 "1.21"；只在候选中含数字点时采用。
        return candidate.Contains('.') ? candidate : null;
    }

    private static LocalInspection Inspect(string root, string id)
    {
        string path = Path.Combine(root, "versions", id, id + ".json");
        if (!File.Exists(path)) return new LocalInspection(false, false, string.Empty, string.Empty);
        string text;
        try
        {
            text = File.ReadAllText(path);
        }
        catch (Exception ex)
        {
            return new LocalInspection(true, true, "无法读取版本 JSON：" + ex.Message, string.Empty);
        }
        return InspectJson(id, text);
    }

    private static LocalInspection InspectJson(string id, string text)
    {
        JsonObject? root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject;
        }
        catch (Exception ex)
        {
            return new LocalInspection(true, true, "版本 JSON 无法解析：" + ex.Message, string.Empty);
        }
        if (root is null) return new LocalInspection(true, true, "版本 JSON 根节点不是对象", string.Empty);
        string inherits = (GetString(root, "inheritsFrom") ?? string.Empty).Trim();
        if (inherits.Length > 0 && !IsValidVersionId(inherits))
        {
            // inheritsFrom 与实例 id 一样会拼进 versions/<id>/<id>.json：通信路径穿越/非法字符一律视为配置损坏，
            // 交给自愈流程按真实来源重建，绝不能沿它去读或写 root 之外的文件。
            return new LocalInspection(true, true, "版本 JSON 的 inheritsFrom 不是合法版本 ID：" + inherits, string.Empty);
        }

        string? reason = FindUntrustedReference(root);
        if (reason is not null) return new LocalInspection(true, true, reason, inherits);
        return new LocalInspection(true, false, string.Empty, inherits);
    }

    private static string? FindUntrustedReference(JsonObject root)
    {
        if (root["downloads"] is JsonObject downloads)
        {
            foreach (KeyValuePair<string, JsonNode?> entry in downloads)
            {
                if (entry.Value is not JsonObject file) continue;
                string? url = GetString(file, "url");
                string? bad = CheckUrl(url, "downloads." + entry.Key);
                if (bad is not null) return bad;
                if (!string.IsNullOrWhiteSpace(url))
                {
                    string? sha1 = GetString(file, "sha1");
                    if (string.IsNullOrWhiteSpace(sha1) || sha1.Length != 40 || !sha1.All(Uri.IsHexDigit) || sha1.All(c => c == '0'))
                        return $"downloads.{entry.Key} 的 SHA-1 校验值为占位或无效数据";
                }
            }
        }
        if (root["assetIndex"] is JsonObject assetIndex)
        {
            string? bad = CheckUrl(GetString(assetIndex, "url"), "assetIndex");
            if (bad is not null) return bad;
        }
        if (root["logging"] is JsonObject logging && logging["client"] is JsonObject client && client["file"] is JsonObject logFile)
        {
            string? bad = CheckUrl(GetString(logFile, "url"), "logging.client.file");
            if (bad is not null) return bad;
        }
        if (root["libraries"] is JsonArray libraries)
        {
            foreach (JsonNode? node in libraries)
            {
                if (node is not JsonObject lib) continue;
                string name = GetString(lib, "name") ?? "library";
                string? bad = CheckUrl(GetString(lib, "url"), "libraries[" + name + "].url");
                if (bad is not null) return bad;
                if (lib["downloads"] is JsonObject libDownloads)
                {
                    if (libDownloads["artifact"] is JsonObject artifact)
                    {
                        bad = CheckUrl(GetString(artifact, "url"), "libraries[" + name + "].artifact");
                        if (bad is not null) return bad;
                    }
                    if (libDownloads["classifiers"] is JsonObject classifiers)
                    {
                        foreach (KeyValuePair<string, JsonNode?> classifier in classifiers)
                        {
                            if (classifier.Value is JsonObject file)
                            {
                                bad = CheckUrl(GetString(file, "url"), "libraries[" + name + "].classifiers." + classifier.Key);
                                if (bad is not null) return bad;
                            }
                        }
                    }
                }
            }
        }
        return null;
    }

    /// <summary>
    /// 官方加载器仓库中不在 MinecraftDownload 下载源主机表里的主机。LegacyFabric Meta 返回的官方
    /// profile 把 net.legacyfabric:intermediary 固定在 https://maven.legacyfabric.net/；
    /// 该主机是可信的官方加载器 Maven，不能因为下载管线还没收录它就把正常实例判成被篡改并尝试重建。
    /// </summary>
    private static readonly HashSet<string> TrustedLoaderRepositoryHosts = new(StringComparer.OrdinalIgnoreCase)
    {
        "maven.legacyfabric.net",
    };

    private static string? CheckUrl(string? url, string where)
    {
        if (string.IsNullOrWhiteSpace(url)) return null;
        if (Uri.TryCreate(url, UriKind.Absolute, out Uri? trusted) &&
            string.Equals(trusted.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase) &&
            TrustedLoaderRepositoryHosts.Contains(trusted.Host))
        {
            return null;
        }

        try
        {
            DownloadSourceProvider.EnsureAllowedUrl(url);
        }
        catch (Exception ex)
        {
            return $"{where} 指向不可信地址：{ex.Message}";
        }
        return null;
    }

    private static string? GetString(JsonObject obj, string name)
    {
        if (obj.TryGetPropertyValue(name, out JsonNode? node) && node is JsonValue value && value.TryGetValue<string>(out string? text))
            return text;
        return null;
    }

    private static bool IsValidVersionId(string? value)
    {
        try
        {
            VersionLoader.ValidateVersionId(value ?? string.Empty);
            return true;
        }
        catch (MinecraftLaunchException)
        {
            return false;
        }
    }
}
