using System.IO.Compression;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Nodes;

namespace MofuCore.Download.Minecraft;

/// <summary>
/// 安装器完整性校验：优先从官方 Maven 读取 <c>.sha256</c> / <c>.sha1</c> 侧车校验和，
/// 在运行安装器前对下载到的安装器 JAR 做字节级哈希校验。
/// </summary>
internal sealed record InstallerDigest(string Algorithm, string Hex);

internal static class InstallerIntegrity
{
    private const int MaxSidecarBytes = 4096;

    /// <summary>返回官方侧车校验和地址（按可信度排序）；没有官方侧车来源时返回空集合。</summary>
    internal static IReadOnlyList<string> GetSidecarBaseUrls(ModLoaderVersionInfo version)
    {
        string loader = (version.LoaderVersion ?? string.Empty).Trim();
        string mc = (version.MinecraftVersion ?? string.Empty).Trim();
        if (loader.Length == 0) return [];
        switch (version.Kind)
        {
            case ModLoaderKind.Forge:
                return
                [
                    ForgeDownload.InstallerUrl(loader, mc),
                ];
            case ModLoaderKind.NeoForge:
            {
                string neoName = $"neoforge-{Uri.EscapeDataString(loader)}-installer.jar";
                string neoPath = $"net/neoforged/neoforge/{Uri.EscapeDataString(loader)}/{neoName}";
                List<string> urls =
                [
                    $"https://maven.neoforged.net/releases/{neoPath}",
                    $"https://neoforged.forgecdn.net/releases/{neoPath}",
                ];
                if (string.Equals(mc, "1.20.1", StringComparison.OrdinalIgnoreCase))
                {
                    string legacyName = $"forge-{Uri.EscapeDataString(mc + "-" + loader)}-installer.jar";
                    string legacyPath = $"net/neoforged/forge/{Uri.EscapeDataString(mc + "-" + loader)}/{legacyName}";
                    urls.Add($"https://maven.neoforged.net/releases/{legacyPath}");
                    urls.Add($"https://neoforged.forgecdn.net/releases/{legacyPath}");
                }
                return urls;
            }
            case ModLoaderKind.Cleanroom:
                return
                [
                    CleanroomDownload.InstallerUrl(loader),
                ];
            default:
                return [];
        }
    }

    /// <summary>
    /// 尝试获取期望的安装器哈希。找不到（404/超时/内容不是十六进制摘要）时返回 null，
    /// 由调用方明确提示后降级为结构校验；只有取消令牌被触发时才抛出取消异常。
    /// </summary>
    internal static async Task<InstallerDigest?> TryFetchExpectedDigestAsync(
        ModLoaderVersionInfo version,
        CancellationToken cancellationToken)
    {
        foreach (string baseUrl in GetSidecarBaseUrls(version))
        {
            if (string.IsNullOrWhiteSpace(baseUrl)) continue;
            foreach ((string algorithm, string extension, int length) in new[]
                     {
                         ("SHA-256", ".sha256", 64),
                         ("SHA-1", ".sha1", 40),
                     })
            {
                string? hex = await TryFetchSidecarAsync(baseUrl + extension, length, cancellationToken).ConfigureAwait(false);
                if (hex is not null)
                {
                    return new InstallerDigest(algorithm, hex);
                }
            }
        }
        return null;
    }

    internal static async Task<string?> TryFetchSidecarAsync(string url, int expectedHexLength, CancellationToken cancellationToken)
    {
        try
        {
            using CancellationTokenSource timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
            timeout.CancelAfter(TimeSpan.FromSeconds(8));
            using HttpResponseMessage response = await DownloadSourceProvider.Http
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, timeout.Token)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;
            string body = await response.Content.ReadAsStringAsync(timeout.Token).ConfigureAwait(false);
            return ParseSidecarHex(body, expectedHexLength);
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception)
        {
            return null;
        }
    }

    /// <summary>解析侧车文件：<c>hex</c>、<c>hex  filename</c>、<c>hex *filename</c>、<c>SHA256 (file) = hex</c> 均可。</summary>
    internal static string? ParseSidecarHex(string? body, int expectedHexLength)
    {
        if (string.IsNullOrWhiteSpace(body) || body.Length > MaxSidecarBytes) return null;
        string text = body.Trim();
        int equals = text.LastIndexOf('=');
        if (equals >= 0 && equals < text.Length - 1) text = text[(equals + 1)..];
        string[] tokens = text.Split((char[]?)null, StringSplitOptions.RemoveEmptyEntries);
        if (tokens.Length == 0) return null;
        string candidate = tokens[0].Trim();
        if (candidate.Length != expectedHexLength) return null;
        foreach (char c in candidate)
        {
            if (!Uri.IsHexDigit(c)) return null;
        }
        return candidate.ToLowerInvariant();
    }

    internal static string ComputeHex(string algorithm, byte[] bytes)
    {
        byte[] hash = algorithm switch
        {
            "SHA-256" => SHA256.HashData(bytes),
            "SHA-1" => SHA1.HashData(bytes),
            "MD5" => MD5.HashData(bytes),
            _ => throw new ArgumentOutOfRangeException(nameof(algorithm), algorithm, "不支持的哈希算法。"),
        };
        return Convert.ToHexString(hash).ToLowerInvariant();
    }
}

/// <summary>
/// 安装器 JAR 与安装产物校验：ZIP 条目 CRC、install_profile.json 的目标版本匹配、版本 JSON 结构。
/// </summary>
internal static class InstallerPackageValidator
{
    private static readonly uint[] CrcTable = BuildCrcTable();

    /// <summary>安装器运行前校验：ZIP 所有条目 CRC 正确、install_profile.json 存在且与目标版本匹配。</summary>
    internal static void ValidateInstallerPackage(byte[] bytes, ModLoaderVersionInfo version)
    {
        string display = ModLoaderInstaller.DisplayName(version.Kind);
        ZipArchive archive;
        try
        {
            archive = new ZipArchive(new MemoryStream(bytes, writable: false), ZipArchiveMode.Read);
        }
        catch (Exception e) when (e is InvalidDataException or IOException or ArgumentException)
        {
            throw new InvalidOperationException($"{display} 安装器不是有效的 JAR/ZIP 文件：{e.Message}", e);
        }

        using (archive)
        {
            byte[] buffer = new byte[81920];
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                try
                {
                    using Stream stream = entry.Open();
                    uint actual = ComputeCrc32(stream, buffer);
                    if (actual != (uint)entry.Crc32)
                    {
                        throw new InvalidOperationException(
                            $"{display} 安装器 JAR 校验失败：条目 {entry.FullName} 的 CRC32 不匹配（期望 {entry.Crc32:x8}，实际 {actual:x8}），下载内容可能已损坏或被篡改。");
                    }
                }
                catch (Exception e) when (e is InvalidDataException or IOException)
                {
                    throw new InvalidOperationException(
                        $"{display} 安装器 JAR 校验失败：条目 {entry.FullName} 无法解压（{e.Message}），下载内容可能已损坏或被篡改。", e);
                }
            }

            ZipArchiveEntry? profileEntry = FindEntry(archive, "install_profile.json");
            if (profileEntry is null)
            {
                throw new InvalidOperationException($"{display} 安装器缺少 install_profile.json，不是官方安装器或已损坏。");
            }

            string profileText;
            try
            {
                using Stream stream = profileEntry.Open();
                using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
                profileText = reader.ReadToEnd();
            }
            catch (Exception e) when (e is InvalidDataException or IOException)
            {
                throw new InvalidOperationException($"{display} 安装器 install_profile.json 读取失败：{e.Message}", e);
            }

            JsonObject? profile;
            try
            {
                profile = JsonNode.Parse(profileText) as JsonObject;
            }
            catch (JsonException e)
            {
                throw new InvalidOperationException($"{display} 安装器 install_profile.json 不是有效 JSON：{e.Message}", e);
            }
            if (profile is null)
            {
                throw new InvalidOperationException($"{display} 安装器 install_profile.json 格式无效（根节点不是对象）。");
            }

            ValidateProfile(archive, profile, version);
        }
    }

    private static void ValidateProfile(ZipArchive archive, JsonObject profile, ModLoaderVersionInfo version)
    {
        string display = ModLoaderInstaller.DisplayName(version.Kind);
        string mc = (version.MinecraftVersion ?? string.Empty).Trim();
        string loader = (version.LoaderVersion ?? string.Empty).Trim();
        bool lenient = version.Kind == ModLoaderKind.Cleanroom;

        string? mcField;
        string? profileVersion;

        if (profile["install"] is JsonObject install)
        {
            // 旧版 Forge 安装器（1.7.10 ~ 1.12.2）与 Test 版 Cleanroom 安装器：install + versionInfo。
            mcField = GetString(install, "minecraft") ?? GetString(profile, "minecraft");
            profileVersion = GetString(install, "version") ?? GetString(install, "target");
            bool hasVersionInfo = profile["versionInfo"] is JsonObject || install["versionInfo"] is JsonObject;
            string? jsonName = GetString(install, "json");
            string? filePath = GetString(install, "filePath");
            if (jsonName is not null && FindEntry(archive, jsonName) is null)
            {
                throw new InvalidOperationException(
                    $"{display} 安装器内容校验失败：install_profile.json 引用的版本配置 {jsonName} 不存在于安装器中。");
            }
            if (filePath is not null && FindEntry(archive, filePath) is null)
            {
                throw new InvalidOperationException(
                    $"{display} 安装器内容校验失败：install_profile.json 引用的安装载荷 {filePath} 不存在于安装器中。");
            }
            if (!hasVersionInfo && jsonName is null && filePath is null && !lenient)
            {
                throw new InvalidOperationException(
                    $"{display} 安装器内容校验失败：install 配置缺少 versionInfo / filePath / json，无法确认安装内容。");
            }
        }
        else
        {
            // 新版 Forge / NeoForge 安装器（spec 1，处理器管线）以及新版 Cleanroom 安装器。
            mcField = GetString(profile, "minecraft");
            profileVersion = GetString(profile, "version") ?? GetString(profile, "target") ?? GetString(profile, "profileVersion");
            bool looksLikeNew = profile.ContainsKey("spec") || profile.ContainsKey("processors")
                || profile.ContainsKey("json") || profile.ContainsKey("libraries");
            if (!looksLikeNew)
            {
                throw new InvalidOperationException(
                    $"{display} 安装器内容校验失败：install_profile.json 既不是旧版 install/versionInfo 格式，也不是新版 spec 格式。");
            }

            string? jsonName = GetString(profile, "json");
            if (string.IsNullOrWhiteSpace(jsonName))
            {
                if (!lenient || profile["processors"] is not JsonArray)
                {
                    throw new InvalidOperationException(
                        $"{display} 安装器内容校验失败：install_profile.json 缺少 json 版本配置引用。");
                }
            }
            else if (FindEntry(archive, jsonName) is null)
            {
                throw new InvalidOperationException(
                    $"{display} 安装器内容校验失败：install_profile.json 引用的版本配置 {jsonName} 不存在于安装器中。");
            }

            if (!lenient && profile["processors"] is JsonArray processors)
            {
                foreach (JsonNode? node in processors)
                {
                    if (node is not JsonObject processor || GetString(processor, "jar") is not { Length: > 0 } jar)
                    {
                        throw new InvalidOperationException(
                            $"{display} 安装器内容校验失败：processors 中存在缺少 jar 声明的处理器。");
                    }
                    // Maven 坐标形式的处理器由安装器从仓库解析，不要求内嵌于安装器。
                    if (!IsMavenCoordinate(jar) && FindEntry(archive, jar) is null && FindEntry(archive, "maven/" + jar) is null)
                    {
                        throw new InvalidOperationException(
                            $"{display} 安装器内容校验失败：安装器缺少处理器 {jar}。");
                    }
                }
            }
        }

        CheckCompatibility(display, mc, loader, mcField, profileVersion, lenient);
    }

    private static void CheckCompatibility(
        string display,
        string mc,
        string loader,
        string? mcField,
        string? profileVersion,
        bool lenient)
    {
        bool mcOk;
        if (!string.IsNullOrWhiteSpace(mcField))
        {
            mcOk = string.Equals(mcField.Trim(), mc, StringComparison.OrdinalIgnoreCase);
        }
        else if (lenient)
        {
            mcOk = true;
        }
        else
        {
            mcOk = profileVersion is not null &&
                   (profileVersion.StartsWith(mc + "-", StringComparison.OrdinalIgnoreCase) ||
                    profileVersion.StartsWith(mc + "_", StringComparison.OrdinalIgnoreCase) ||
                    string.Equals(profileVersion, mc, StringComparison.OrdinalIgnoreCase));
        }

        bool versionOk;
        if (string.IsNullOrWhiteSpace(profileVersion))
        {
            versionOk = lenient;
        }
        else
        {
            string bareLoader = loader.Trim();
            if (!string.IsNullOrWhiteSpace(mc) && bareLoader.StartsWith(mc + "-", StringComparison.OrdinalIgnoreCase))
            {
                bareLoader = bareLoader[(mc.Length + 1)..];
            }
            versionOk = bareLoader.Length > 0 && profileVersion.Contains(bareLoader, StringComparison.OrdinalIgnoreCase);
        }

        if (lenient)
        {
            // Cleanroom 旧安装器是 Forge 安装器的分支，install_profile 的版本字段可能是 Forge 版本号；只硬校验 Minecraft 版本。
            versionOk = true;
        }

        if (!mcOk || !versionOk)
        {
            throw new InvalidOperationException(
                $"{display} 安装器与目标版本不匹配：安装器声明 Minecraft {mcField ?? "（未声明）"} / {profileVersion ?? "（未声明）"}，" +
                $"期望 Minecraft {mc} / {display} {loader}。安装器文件可能下错版本或来自不可信来源。");
        }
    }

    /// <summary>安装器运行后校验暂存区里生成的版本 JSON：id、mainClass、libraries、inheritsFrom。</summary>
    internal static void ValidateInstalledVersion(string stagedVersionDirectory, string instanceId, ModLoaderVersionInfo version)
    {
        string display = ModLoaderInstaller.DisplayName(version.Kind);
        string jsonPath = Path.Combine(stagedVersionDirectory, instanceId + ".json");
        if (!File.Exists(jsonPath))
        {
            throw new InvalidOperationException($"{display} 安装器没有生成版本配置 {instanceId}.json，安装不完整。");
        }

        string text;
        try
        {
            text = File.ReadAllText(jsonPath);
        }
        catch (IOException e)
        {
            throw new InvalidOperationException($"{display} 安装器生成的版本配置无法读取：{e.Message}", e);
        }

        JsonObject? root;
        try
        {
            root = JsonNode.Parse(text) as JsonObject;
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException($"{display} 安装器生成的版本配置不是有效 JSON：{e.Message}", e);
        }
        if (root is null)
        {
            throw new InvalidOperationException($"{display} 安装器生成的版本配置格式无效（根节点不是对象）。");
        }

        string? id = GetString(root, "id");
        if (!string.IsNullOrWhiteSpace(id) && !string.Equals(id.Trim(), instanceId, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"{display} 安装器生成的版本配置 id 为 {id}，与实例名 {instanceId} 不一致。");
        }

        if (string.IsNullOrWhiteSpace(GetString(root, "mainClass")))
        {
            throw new InvalidOperationException($"{display} 安装器生成的版本配置缺少 mainClass。");
        }

        if (root["libraries"] is not JsonArray libraries || libraries.Count == 0)
        {
            throw new InvalidOperationException($"{display} 安装器生成的版本配置缺少 libraries，安装不完整。");
        }
        foreach (JsonNode? node in libraries)
        {
            if (node is not JsonObject library || string.IsNullOrWhiteSpace(GetString(library, "name")))
            {
                throw new InvalidOperationException($"{display} 安装器生成的版本配置中 libraries 条目缺少 name。");
            }
        }

        string? inheritsFrom = GetString(root, "inheritsFrom");
        if (!string.IsNullOrWhiteSpace(inheritsFrom) &&
            !string.Equals(inheritsFrom.Trim(), version.MinecraftVersion, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException(
                $"{display} 安装器生成的版本配置 inheritsFrom={inheritsFrom}，与目标 Minecraft {version.MinecraftVersion} 不一致。");
        }
    }

    private static bool IsMavenCoordinate(string value)
    {
        string[] parts = value.Split(':');
        if (parts.Length is not (3 or 4)) return false;
        foreach (string part in parts)
        {
            if (string.IsNullOrWhiteSpace(part) || part.Any(char.IsWhiteSpace)) return false;
            if (part.Contains('/') || part.Contains('\\')) return false;
        }
        return true;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string name)
    {
        string trimmed = name.Trim().TrimStart('/', '\\').Replace('\\', '/');
        if (trimmed.Length == 0) return null;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string entryName = entry.FullName.Replace('\\', '/');
            if (string.Equals(entryName, trimmed, StringComparison.OrdinalIgnoreCase)) return entry;
            if (entryName.Length == trimmed.Length + 1 && entryName[0] == '/' &&
                string.Equals(entryName[1..], trimmed, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }
        return null;
    }

    private static string? GetString(JsonObject obj, string property)
        => obj[property] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static uint[] BuildCrcTable()
    {
        uint[] table = new uint[256];
        for (uint i = 0; i < 256; i++)
        {
            uint c = i;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : c >> 1;
            }
            table[i] = c;
        }
        return table;
    }

    private static uint ComputeCrc32(Stream stream, byte[] buffer)
    {
        uint crc = 0xFFFFFFFFu;
        int read;
        while ((read = stream.Read(buffer, 0, buffer.Length)) > 0)
        {
            for (int i = 0; i < read; i++)
            {
                crc = (crc >> 8) ^ CrcTable[(crc ^ buffer[i]) & 0xFF];
            }
        }
        return ~crc;
    }
}

/// <summary>
/// 在运行官方 Java 安装器前预取运行库与 processor classpath，避免安装器内部 Java 下载器只走单一 Maven/镜像而失败。
/// 内嵌 maven/ 库优先提取；其余依赖使用启动器的哈希校验、候选源与断点续传下载器。
/// </summary>
internal static class InstallerLibraryPreparer
{
    private const string BmclMavenRoot = "https://bmclapi2.bangbang93.com/maven/";
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private sealed record LibraryWorkItem(
        string RelativePath,
        string TargetPath,
        string? Sha1,
        long Size,
        List<string> Urls);

    internal static async Task<int> PrepareAsync(
        string installerPath,
        string gameDirectory,
        IProgress<ModLoaderInstallProgress>? progress,
        PauseGate? pauseGate,
        CancellationToken cancellationToken,
        string? sharedGameDirectory = null)
    {
        if (!File.Exists(installerPath)) return 0;
        using ZipArchive archive = ZipFile.OpenRead(installerPath);
        ZipArchiveEntry? profileEntry = FindEntry(archive, "install_profile.json");
        if (profileEntry is null) return 0;
        JsonObject? profile = JsonNode.Parse(await ReadEntryTextAsync(profileEntry, cancellationToken).ConfigureAwait(false)) as JsonObject;
        if (profile is null) return 0;

        string librariesRoot = Path.GetFullPath(Path.Combine(gameDirectory, "libraries"));
        var items = new Dictionary<string, LibraryWorkItem>(StringComparer.OrdinalIgnoreCase);

        void AddLibraryPlan(LibraryDownloadPlan plan)
        {
            if (string.IsNullOrWhiteSpace(plan.RelativePath)) return;
            string relative = NormalizeRelative(plan.RelativePath);
            string target = ResolveUnderRoot(librariesRoot, relative);
            if (!items.TryGetValue(target, out LibraryWorkItem? item))
            {
                item = new LibraryWorkItem(relative, target, plan.Sha1, plan.Size, new List<string>());
                items[target] = item;
            }
            if (string.IsNullOrWhiteSpace(item.Sha1) && !string.IsNullOrWhiteSpace(plan.Sha1))
            {
                item = item with { Sha1 = plan.Sha1, Size = plan.Size };
                items[target] = item;
            }
            AddUrls(item, plan.Url, relative);
        }

        void CollectLibraries(JsonNode? node, bool onlyExplicitArtifacts = false)
        {
            if (node is not JsonArray array || array.Count == 0) return;
            List<MinecraftLibrary>? libraries = JsonSerializer.Deserialize<List<MinecraftLibrary>>(array.ToJsonString(), JsonOptions);
            if (libraries is null) return;
            if (onlyExplicitArtifacts)
            {
                libraries = libraries.Where(library => library.Downloads?.Artifact is not null ||
                    library.Downloads?.Classifiers is { Count: > 0 } || !string.IsNullOrWhiteSpace(library.Url)).ToList();
            }
            foreach (LibraryDownloadPlan plan in new LibraryResolver().ResolveDownloads(libraries, MinecraftRuleEvaluator.DefaultFeatures()))
            {
                AddLibraryPlan(plan);
            }
            // Forge/Cleanroom 安装器会检查所有已声明的 native classifier，不只当前 OS 的那一个。
            foreach (MinecraftLibrary library in libraries)
            {
                if (library.Downloads is not { Classifiers: { Count: > 0 } classifiers }) continue;
                foreach (MinecraftDownloadInfo native in classifiers.Values)
                {
                    if (native is { Path.Length: > 0 })
                    {
                        AddLibraryPlan(new LibraryDownloadPlan(native.Path, native.Url, native.Sha1, native.Size, true, "安装器分类库"));
                    }
                }
            }
        }

        CollectLibraries(profile["libraries"]);
        if (profile["versionInfo"] is JsonObject rootVersionInfo)
            CollectLibraries(rootVersionInfo["libraries"], onlyExplicitArtifacts: true);
        if (profile["install"] is JsonObject legacyInstall && legacyInstall["versionInfo"] is JsonObject nestedVersionInfo)
            CollectLibraries(nestedVersionInfo["libraries"], onlyExplicitArtifacts: true);
        string? versionJsonName = profile["json"] is JsonValue value && value.TryGetValue(out string? jsonName) ? jsonName : null;
        if (!string.IsNullOrWhiteSpace(versionJsonName) && FindEntry(archive, versionJsonName) is { } versionEntry)
        {
            JsonObject? versionJson = JsonNode.Parse(await ReadEntryTextAsync(versionEntry, cancellationToken).ConfigureAwait(false)) as JsonObject;
            CollectLibraries(versionJson?["libraries"], onlyExplicitArtifacts: true);
        }

        if (profile["processors"] is JsonArray processors)
        {
            foreach (JsonNode? processorNode in processors)
            {
                if (processorNode is not JsonObject processor) continue;
                AddCoordinate(GetString(processor, "jar"));
                if (processor["classpath"] is JsonArray classpath)
                {
                    foreach (JsonNode? node in classpath)
                    {
                        if (node is JsonValue text && text.TryGetValue(out string? coordinate)) AddCoordinate(coordinate);
                    }
                }
            }
        }

        void AddCoordinate(string? rawCoordinate)
        {
            if (string.IsNullOrWhiteSpace(rawCoordinate)) return;
            string value = rawCoordinate.Trim().TrimStart('[').TrimEnd(']');
            string extension = "jar";
            int at = value.IndexOf('@');
            if (at >= 0)
            {
                string declaredExtension = value[(at + 1)..];
                if (!IsSafeMavenToken(declaredExtension)) return;
                extension = declaredExtension;
                value = value[..at];
            }
            string[] parts = value.Split(':');
            if (parts.Length is not (3 or 4)) return;
            if (parts.Take(3).Any(part => !IsSafeMavenToken(part))) return;
            string? classifier = parts.Length == 4 ? parts[3] : null;
            if (classifier is not null && !IsSafeMavenToken(classifier)) return;

            string suffix = (classifier is null ? string.Empty : "-" + classifier) + "." + extension;
            string relative = parts[0].Replace('.', '/') + "/" + parts[1] + "/" + parts[2] + "/" + parts[1] + "-" + parts[2] + suffix;
            AddLibraryPlan(new LibraryDownloadPlan(relative, RepositoryForGroup(parts[0]) + relative, null, 0, false, "处理器依赖"));
        }

        var embedded = new Dictionary<string, ZipArchiveEntry>(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string name = entry.FullName.Replace('\\', '/').TrimStart('/');
            if (name.StartsWith("maven/", StringComparison.OrdinalIgnoreCase) && name.Length > 6)
            {
                embedded[NormalizeRelative(name[6..])] = entry;
            }
        }

        int prepared = 0;
        string? sharedLibrariesRoot = string.IsNullOrWhiteSpace(sharedGameDirectory)
            ? null
            : Path.GetFullPath(Path.Combine(sharedGameDirectory, "libraries"));
        foreach (LibraryWorkItem item in items.Values.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (sharedLibrariesRoot is not null && !File.Exists(item.TargetPath))
            {
                string sharedFile = ResolveUnderRoot(sharedLibrariesRoot, item.RelativePath);
                if (await IsValidAsync(sharedFile, item.Sha1, item.Size, cancellationToken).ConfigureAwait(false))
                {
                    Directory.CreateDirectory(Path.GetDirectoryName(item.TargetPath)!);
                    File.Copy(sharedFile, item.TargetPath, true);
                    prepared++;
                }
            }
        }

        foreach (LibraryWorkItem item in items.Values.ToArray())
        {
            cancellationToken.ThrowIfCancellationRequested();
            if (await IsValidAsync(item.TargetPath, item.Sha1, item.Size, cancellationToken).ConfigureAwait(false)) continue;
            if (embedded.TryGetValue(NormalizeRelative(item.RelativePath), out ZipArchiveEntry? entry))
            {
                Directory.CreateDirectory(Path.GetDirectoryName(item.TargetPath)!);
                string temporary = item.TargetPath + ".mofu-prepare";
                try
                {
                    await using (Stream source = entry.Open())
                    await using (FileStream output = new(temporary, FileMode.Create, FileAccess.Write, FileShare.None))
                    {
                        await source.CopyToAsync(output, cancellationToken).ConfigureAwait(false);
                    }
                    if (await IsValidAsync(temporary, item.Sha1, item.Size, cancellationToken).ConfigureAwait(false))
                    {
                        File.Move(temporary, item.TargetPath, true);
                        prepared++;
                        continue;
                    }
                    File.Delete(temporary);
                }
                finally
                {
                    if (File.Exists(temporary)) File.Delete(temporary);
                }
            }
        }

        var pending = new List<LibraryWorkItem>();
        foreach (LibraryWorkItem item in items.Values)
        {
            if (!await IsValidAsync(item.TargetPath, item.Sha1, item.Size, cancellationToken).ConfigureAwait(false)) pending.Add(item);
        }

        int maxUrls = pending.Count == 0 ? 0 : pending.Max(item => item.Urls.Count);
        for (int round = 0; round < maxUrls && pending.Count > 0; round++)
        {
            List<LibraryWorkItem> batch = pending.Where(item => item.Urls.Count > round).ToList();
            if (batch.Count == 0) break;
            ModLoaderInstaller.Report(progress, 63, "预取安装器依赖", $"正在准备 {batch.Count} 个安装器运行库与处理器依赖…");
            List<MinecraftSmallFileJob> jobs = batch
                .Select(item => new MinecraftSmallFileJob(Path.GetFileName(item.TargetPath), item.Urls[round], item.TargetPath, item.Sha1, null, item.Size))
                .ToList();
            Exception?[] errors = await MinecraftDownload.DownloadSmallFilesAsync(
                jobs, Math.Min(12, jobs.Count), null, cancellationToken, pauseGate).ConfigureAwait(false);

            var next = new List<LibraryWorkItem>();
            for (int i = 0; i < batch.Count; i++)
            {
                LibraryWorkItem item = batch[i];
                if (errors[i] is null && await IsValidAsync(item.TargetPath, item.Sha1, item.Size, cancellationToken).ConfigureAwait(false))
                {
                    prepared++;
                }
                else
                {
                    next.Add(item);
                }
            }
            pending = next;
        }

        if (pending.Count > 0)
        {
            string names = string.Join("、", pending.Take(5).Select(item => item.RelativePath));
            throw new InvalidOperationException($"{pending.Count} 个安装器依赖无法通过可用下载源获取：{names}");
        }
        return prepared;
    }

    private static void AddUrls(LibraryWorkItem item, string? primaryUrl, string relative)
    {
        void Add(string? url)
        {
            if (string.IsNullOrWhiteSpace(url) || !url.StartsWith("https://", StringComparison.OrdinalIgnoreCase)) return;
            if (!item.Urls.Contains(url, StringComparer.OrdinalIgnoreCase)) item.Urls.Add(url);
        }

        string? bmclUrl = DownloadSourceProvider.FallbackDisabled ? null : BmclMavenRoot + relative.Replace('\\', '/');
        if (!string.IsNullOrWhiteSpace(primaryUrl) &&
            DownloadSourceProvider.TryGetMavenCentralEquivalent(primaryUrl, relative, out string centralUrl))
        {
            Add(centralUrl);
            Add(bmclUrl);
        }
        Add(primaryUrl);
        Add(bmclUrl);
    }

    private static string RepositoryForGroup(string group)
    {
        if (group.StartsWith("net.neoforged", StringComparison.Ordinal)) return "https://maven.neoforged.net/releases/";
        if (group.StartsWith("net.minecraftforge", StringComparison.Ordinal) || group.StartsWith("cpw.mods", StringComparison.Ordinal))
            return "https://maven.minecraftforge.net/";
        if (group.StartsWith("net.fabricmc", StringComparison.Ordinal)) return "https://maven.fabricmc.net/";
        if (group.StartsWith("org.quiltmc", StringComparison.Ordinal)) return "https://maven.quiltmc.org/repository/release/";
        return "https://repo1.maven.org/maven2/";
    }

    private static bool IsSafeMavenToken(string token)
        => !string.IsNullOrWhiteSpace(token) && token.All(c => char.IsLetterOrDigit(c) || c is '.' or '_' or '-' or '+');

    private static string NormalizeRelative(string path) => path.Replace('\\', '/').TrimStart('/');

    private static string ResolveUnderRoot(string root, string relative)
    {
        string target = Path.GetFullPath(Path.Combine(root, relative.Replace('/', Path.DirectorySeparatorChar)));
        if (!target.StartsWith(root.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("安装器依赖路径超出 libraries 目录：" + relative);
        }
        return target;
    }

    private static async Task<bool> IsValidAsync(string path, string? sha1, long size, CancellationToken cancellationToken)
    {
        if (!File.Exists(path)) return false;
        if (MinecraftFileHash.IsSha1(sha1))
            return await MinecraftFileHash.MatchesSha1Async(path, sha1, cancellationToken).ConfigureAwait(false);
        long length = new FileInfo(path).Length;
        return size > 0 ? length == size : length > 0;
    }

    private static ZipArchiveEntry? FindEntry(ZipArchive archive, string name)
    {
        string wanted = NormalizeRelative(name);
        return archive.Entries.FirstOrDefault(entry => NormalizeRelative(entry.FullName) == wanted);
    }

    private static string? GetString(JsonObject obj, string property)
        => obj[property] is JsonValue value && value.TryGetValue(out string? text) ? text : null;

    private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        using Stream stream = entry.Open();
        using StreamReader reader = new(stream, Encoding.UTF8, true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }
}

/// <summary>
/// 安装器暂存沙箱：先在 <c>&lt;root&gt;/.mofu-loader-staging/&lt;guid&gt;/root</c> 复制一份原版基础（versions/&lt;mc&gt; 与 launcher_profiles.json），
/// 让安装器只往沙箱里写；全部校验通过后由 <see cref="Commit"/> 逐项并入真实根目录（被覆盖的旧文件/旧版本目录先备份），
/// 任何一步失败按日志逆序回滚，真实目录不留半成品。无论成功失败，<see cref="Dispose"/> 都清理暂存目录。
/// </summary>
internal sealed class StagedGameRoot : IDisposable
{
    internal const string StagingDirectoryName = ".mofu-loader-staging";
    private const string LauncherProfilesTemplate = """
        {
          "profiles": {},
          "selectedProfile": "(Default)",
          "clientToken": "mofumofu",
          "authenticationDatabase": {}
        }
        """;

    private readonly List<Placement> _placements = [];
    private readonly List<string> _createdDirectories = [];
    private readonly string _stagingDirectory;
    private readonly string _parentDirectory;
    private readonly string _backupDirectory;
    private bool _committed;
    private bool _disposed;

    private StagedGameRoot(string gameRoot, string parentDirectory, string stagingDirectory, string root, string versionsDirectory)
    {
        GameRoot = gameRoot;
        _parentDirectory = parentDirectory;
        _stagingDirectory = stagingDirectory;
        _backupDirectory = Path.Combine(stagingDirectory, "backup");
        Root = root;
        VersionsDirectory = versionsDirectory;
    }

    internal string GameRoot { get; }
    internal string Root { get; }
    internal string VersionsDirectory { get; }
    internal string StagingDirectory => _stagingDirectory;
    internal bool IsCommitted => _committed;

    /// <summary>仅供测试注入提交期故障（参数为即将写入的真实目标路径）；生产代码始终为 null。</summary>
    internal Action<string>? BeforePlaceForTests { get; set; }

    /// <summary>已真正写入真实目录的条目数（提交成功后才有意义）。</summary>
    internal int CommittedPlacementCount => _placements.Count;

    internal static StagedGameRoot Create(string gameRoot, string minecraftVersion)
    {
        string root = Path.GetFullPath(gameRoot);
        string parent = Path.Combine(root, StagingDirectoryName);
        Directory.CreateDirectory(parent);
        string staging = Path.Combine(parent, "run-" + Guid.NewGuid().ToString("N"));
        string stagedRoot = Path.Combine(staging, "root");
        string stagedVersions = Path.Combine(stagedRoot, "versions");
        Directory.CreateDirectory(stagedVersions);

        string profiles = Path.Combine(root, "launcher_profiles.json");
        if (File.Exists(profiles))
        {
            File.Copy(profiles, Path.Combine(stagedRoot, "launcher_profiles.json"), overwrite: true);
        }
        else
        {
            File.WriteAllText(Path.Combine(stagedRoot, "launcher_profiles.json"), LauncherProfilesTemplate, new UTF8Encoding(false));
        }

        string sourceVersion = Path.Combine(root, "versions", minecraftVersion);
        if (Directory.Exists(sourceVersion))
        {
            CopyDirectory(sourceVersion, Path.Combine(stagedVersions, minecraftVersion));
        }

        return new StagedGameRoot(root, parent, staging, stagedRoot, stagedVersions);
    }

    /// <summary>
    /// 把暂存区里的版本目录与其余产物（libraries/** 等，排除 versions/ 与 launcher_profiles*.json）并入真实根目录。
    /// 失败时自动回滚并把异常包装为带“已回滚”说明的 <see cref="InvalidOperationException"/>。
    /// </summary>
    internal void Commit(string stagedVersionDirectory, string instanceId)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        if (_committed) throw new InvalidOperationException("安装事务已提交，不能重复提交。");
        string fullSource = Path.GetFullPath(stagedVersionDirectory);
        string versionsPrefix = Path.GetFullPath(Path.Combine(Root, "versions")) + Path.DirectorySeparatorChar;
        if (!fullSource.StartsWith(versionsPrefix, StringComparison.OrdinalIgnoreCase) || !Directory.Exists(fullSource))
        {
            throw new InvalidOperationException("暂存版本目录不在暂存区内或不存在，无法提交安装产物。");
        }
        if (string.IsNullOrWhiteSpace(instanceId) || instanceId.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0)
        {
            throw new InvalidOperationException("实例名称无效，无法提交安装产物。");
        }
        try
        {
            Directory.CreateDirectory(Path.Combine(GameRoot, "versions"));
            string targetVersionDirectory = Path.Combine(GameRoot, "versions", instanceId);
            if (Directory.Exists(targetVersionDirectory))
            {
                // 目标实例已存在（重装 / 修复加载器）：逐文件并入，保留 mods / saves / config / options.txt 等玩家内容，
                // 只替换安装器新生成的版本配置与客户端 JAR。整体目录替换会把已有实例内容连同备份一起删掉。
                MergeVersionDirectory(fullSource, targetVersionDirectory, Path.Combine("versions", instanceId));
            }
            else
            {
                PlaceDirectory(fullSource, targetVersionDirectory, Path.Combine("versions", instanceId));
            }

            foreach (string sourceFile in EnumerateStagedSideFiles().OrderBy(path => path, StringComparer.OrdinalIgnoreCase))
            {
                string relative = Path.GetRelativePath(Root, sourceFile);
                string target = Path.Combine(GameRoot, relative);
                PlaceFile(sourceFile, target, relative);
            }

            _committed = true;
        }
        catch (Exception e)
        {
            string rollbackError = Rollback();
            _committed = false;
            if (rollbackError.Length > 0)
            {
                throw new InvalidOperationException(
                    $"加载器安装产物写入实例目录失败，且回滚未完全成功：{e.Message}；回滚错误：{rollbackError}", e);
            }
            throw new InvalidOperationException($"加载器安装产物写入实例目录失败，已回滚到安装前状态：{e.Message}", e);
        }
    }

    private IEnumerable<string> EnumerateStagedSideFiles()
    {
        foreach (string entry in Directory.EnumerateFileSystemEntries(Root))
        {
            string name = Path.GetFileName(entry);
            if (string.Equals(name, "versions", StringComparison.OrdinalIgnoreCase)) continue;
            if (name.StartsWith("launcher_profiles", StringComparison.OrdinalIgnoreCase)) continue;
            if (Directory.Exists(entry))
            {
                IEnumerable<string> files;
                try
                {
                    files = Directory.EnumerateFiles(entry, "*", SearchOption.AllDirectories).ToList();
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                    throw new IOException($"无法枚举暂存安装产物 {name}：{e.Message}", e);
                }
                foreach (string file in files) yield return file;
            }
            else if (File.Exists(entry))
            {
                yield return entry;
            }
        }
    }

    /// <summary>把暂存版本目录里的产物逐文件并入已存在的实例目录（只备份被覆盖的文件，保留其余玩家内容）。</summary>
    private void MergeVersionDirectory(string sourceDirectory, string targetDirectory, string relativePrefix)
    {
        string[] files;
        try
        {
            files = Directory.GetFiles(sourceDirectory, "*", SearchOption.AllDirectories);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new IOException($"无法枚举暂存版本目录 {relativePrefix}：{e.Message}", e);
        }

        Array.Sort(files, StringComparer.OrdinalIgnoreCase);
        foreach (string sourceFile in files)
        {
            string relativeToVersion = Path.GetRelativePath(sourceDirectory, sourceFile);
            string targetPath = Path.Combine(targetDirectory, relativeToVersion);
            string relative = Path.Combine(relativePrefix, relativeToVersion);
            PlaceFile(sourceFile, targetPath, relative);
        }
    }

    private void PlaceDirectory(string sourceDirectory, string targetDirectory, string relative)
    {
        BeforePlaceForTests?.Invoke(targetDirectory);
        string? backup = null;
        if (Directory.Exists(targetDirectory))
        {
            backup = Path.Combine(_backupDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            Directory.Move(targetDirectory, backup);
            _placements.Add(new Placement(targetDirectory, backup, IsDirectory: true));
        }
        else if (File.Exists(targetDirectory))
        {
            throw new IOException($"目标路径 {relative} 已存在同名文件，无法写入版本目录。");
        }
        else
        {
            Directory.CreateDirectory(Path.GetDirectoryName(targetDirectory)!);
            _placements.Add(new Placement(targetDirectory, null, IsDirectory: true));
        }

        string? parent = Path.GetDirectoryName(targetDirectory);
        if (parent is not null) Directory.CreateDirectory(parent);
        Directory.Move(sourceDirectory, targetDirectory);
    }

    private void PlaceFile(string sourceFile, string targetPath, string relative)
    {
        BeforePlaceForTests?.Invoke(targetPath);
        if (Directory.Exists(targetPath))
        {
            throw new IOException($"目标路径 {relative} 已存在同名目录，无法写入文件。");
        }
        if (File.Exists(targetPath))
        {
            if (FilesAreEqual(sourceFile, targetPath)) return;
            string backup = Path.Combine(_backupDirectory, relative);
            Directory.CreateDirectory(Path.GetDirectoryName(backup)!);
            File.Move(targetPath, backup);
            _placements.Add(new Placement(targetPath, backup, IsDirectory: false));
        }
        else
        {
            _placements.Add(new Placement(targetPath, null, IsDirectory: false));
        }

        string? parent = Path.GetDirectoryName(targetPath);
        if (parent is not null) Directory.CreateDirectory(parent);
        File.Move(sourceFile, targetPath, overwrite: false);
    }

    /// <summary>按置入日志的逆序撤销；返回空串表示全部回滚成功，否则返回错误摘要。</summary>
    private string Rollback()
    {
        List<string> errors = [];
        for (int i = _placements.Count - 1; i >= 0; i--)
        {
            Placement placement = _placements[i];
            try
            {
                if (placement.IsDirectory)
                {
                    if (Directory.Exists(placement.Target)) Directory.Delete(placement.Target, recursive: true);
                }
                else if (File.Exists(placement.Target))
                {
                    File.Delete(placement.Target);
                }

                if (placement.Backup is not null)
                {
                    string? parent = Path.GetDirectoryName(placement.Target);
                    if (parent is not null) Directory.CreateDirectory(parent);
                    if (Directory.Exists(placement.Backup))
                    {
                        Directory.Move(placement.Backup, placement.Target);
                    }
                    else if (File.Exists(placement.Backup))
                    {
                        File.Move(placement.Backup, placement.Target, overwrite: true);
                    }
                }
            }
            catch (Exception e)
            {
                errors.Add($"{placement.Target}: {e.Message}");
            }
        }

        _placements.Clear();
        return string.Join("; ", errors);
    }

    private static bool FilesAreEqual(string left, string right)
    {
        try
        {
            FileInfo leftInfo = new(left);
            FileInfo rightInfo = new(right);
            if (leftInfo.Length != rightInfo.Length) return false;
            using FileStream leftStream = File.OpenRead(left);
            using FileStream rightStream = File.OpenRead(right);
            byte[] leftHash = SHA256.HashData(leftStream);
            byte[] rightHash = SHA256.HashData(rightStream);
            return leftHash.AsSpan().SequenceEqual(rightHash);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void CopyDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string directory in Directory.EnumerateDirectories(source, "*", SearchOption.AllDirectories))
        {
            Directory.CreateDirectory(Path.Combine(target, Path.GetRelativePath(source, directory)));
        }
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string destination = Path.Combine(target, Path.GetRelativePath(source, file));
            string? parent = Path.GetDirectoryName(destination);
            if (parent is not null) Directory.CreateDirectory(parent);
            File.Copy(file, destination, overwrite: true);
        }
    }

    public void Dispose()
    {
        if (_disposed) return;
        _disposed = true;
        if (!_committed && _placements.Count > 0)
        {
            Rollback();
        }
        TryDeleteDirectory(_stagingDirectory);
        try
        {
            if (Directory.Exists(_parentDirectory) && !Directory.EnumerateFileSystemEntries(_parentDirectory).Any())
            {
                Directory.Delete(_parentDirectory);
            }
        }
        catch (Exception)
        {
        }
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception)
        {
        }
    }

    private sealed record Placement(string Target, string? Backup, bool IsDirectory);
}
