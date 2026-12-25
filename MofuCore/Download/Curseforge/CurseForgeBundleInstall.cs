using System.IO.Compression;
using System.Net.Http;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text.Json;
using System.Text.Json.Serialization;
using MofuCore.Download.Modrinth;

using MofuCore.Config;

namespace MofuCore.Download.CurseForge;

public sealed class CurseForgeMinecraft
{
    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;

    [JsonPropertyName("modLoaders")] public List<CurseForgeModLoader> ModLoaders { get; set; } = [];
}

public sealed class CurseForgeModLoader
{
    [JsonPropertyName("id")] public string Id { get; set; } = string.Empty;

    [JsonPropertyName("primary")] public bool Primary { get; set; }
}

public sealed class CurseForgeManifestFile
{
    [JsonPropertyName("projectID")] public int ProjectId { get; set; }

    [JsonPropertyName("fileID")] public int FileId { get; set; }

    [JsonPropertyName("required")] public bool Required { get; set; } = true;
}

public sealed class CurseForgeManifest
{
    [JsonPropertyName("manifestType")] public string ManifestType { get; set; } = string.Empty;

    [JsonPropertyName("manifestVersion")] public int ManifestVersion { get; set; }

    [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;

    [JsonPropertyName("version")] public string Version { get; set; } = string.Empty;

    [JsonPropertyName("author")] public string Author { get; set; } = string.Empty;

    [JsonPropertyName("minecraft")] public CurseForgeMinecraft Minecraft { get; set; } = new();

    [JsonPropertyName("files")] public List<CurseForgeManifestFile> Files { get; set; } = [];

    [JsonPropertyName("overrides")] public string Overrides { get; set; } = "overrides";
}

public static class CurseForgeBundleInstall
{
    private const string ApiRoot = "https://api.curseforge.com/v1";
    private const int MaxParallelDownloads = 8;
    // 清单文本与解压条目沿用 Bundle* 口径；整包体积上限沿用 Package* 口径
    private const long MaximumManifestBytes = MofuCore.Config.SizeLimits.BundleIndexMaximumBytes;
    private const long MaximumArchiveBytes = MofuCore.Config.SizeLimits.PackageArchiveMaximumBytes;
    private const long MaximumDownloadBytes = MofuCore.Config.SizeLimits.BundleEntryMaximumBytes;
    private const int MaximumExtractedEntries = 20000;
    private const long MaximumEntryBytes = MofuCore.Config.SizeLimits.BundleEntryMaximumBytes;
    private const long MaximumExtractedBytes = MofuCore.Config.SizeLimits.BundleExtractedMaximumBytes;
    private const int CopyBufferSize = 128 * 1024;

    private static readonly HttpClient Http = new() { Timeout = TimeSpan.FromMinutes(30) };

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    public static bool LooksLikeCurseForge(string packagePath)
    {
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(packagePath);
            return archive.GetEntry("modrinth.index.json") is null && archive.GetEntry("manifest.json") is not null;
        }
        catch
        {
            return false;
        }
    }

    public static Task<ModpackInstallResult> InstallAsync(
        string packagePath,
        string gameDirectory,
        string apiKey,
        ModpackInstallOptions? options = null,
        IProgress<ModpackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => InstallCoreAsync(packagePath, gameDirectory, apiKey, Http, ApiRoot, options, progress, cancellationToken);

    /// <summary>测试入口：允许注入 API 与下载共用的 HttpClient 以及 API 根地址（生产路径始终使用固定官方地址）。</summary>
    internal static Task<ModpackInstallResult> InstallForTestsAsync(
        string packagePath,
        string gameDirectory,
        string apiKey,
        HttpClient http,
        string apiRoot,
        ModpackInstallOptions? options = null,
        IProgress<ModpackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
        => InstallCoreAsync(packagePath, gameDirectory, apiKey, http, apiRoot, options, progress, cancellationToken);

    private static async Task<ModpackInstallResult> InstallCoreAsync(
        string packagePath,
        string gameDirectory,
        string apiKey,
        HttpClient http,
        string apiRoot,
        ModpackInstallOptions? options,
        IProgress<ModpackInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        options ??= new ModpackInstallOptions();

        if (!File.Exists(packagePath)) throw new FileNotFoundException("整合包文件不存在。", packagePath);

        // 整包体积上限（Package* 口径），避免超大 zip 直接交给解压流程
        if (new FileInfo(packagePath).Length > MaximumArchiveBytes)
        {
            throw new InvalidOperationException("整合包体积超过上限。");
        }

        var result = new ModpackInstallResult { DetectedFormat = "curseforge" };

        using ZipArchive archive = ZipFile.OpenRead(packagePath);

        ZipArchiveEntry manifestEntry = archive.GetEntry("manifest.json")
            ?? throw new InvalidOperationException("压缩包里没有 manifest.json，不是 CurseForge 整合包。");

        CurseForgeManifest manifest = await ReadManifestAsync(manifestEntry, cancellationToken).ConfigureAwait(false);

        result.DeclaredMinecraftVersion = manifest.Minecraft.Version ?? string.Empty;

        ModpackRequirements? requirements = ResolveRequirements(manifest);
        if (requirements is not null)
        {
            result.DeclaredLoaderName = requirements.LoaderName;
            result.DeclaredLoaderVersion = requirements.LoaderVersion;
            result.DeclaredLoaderSupported = requirements.LoaderSupported;
        }

        var files = manifest.Files.Where(file => file is not null && file.ProjectId > 0 && file.FileId > 0).ToList();

        // 真实 CurseForge manifest 的文件条目只有 projectID/fileID/required，不含下载地址或哈希；
        // 清单里只要有文件要解析就确实需要 API。只有「仅 overrides、无文件条目」的包可以无 Key 安装，
        // 且该检查位于任何写入之前，缺 Key 时不会留下半解压目录。
        if (files.Count > 0 && string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "CurseForge 整合包需要 API Key 才能解析文件清单，请先在「设置 → 下载」里填写 CurseForge API Key。");
        }

        Directory.CreateDirectory(gameDirectory);

        progress?.Report(new ModpackInstallProgress("正在解压整合包内容…", 0, 0, 0, manifest.Files.Count));

        string overrides = string.IsNullOrWhiteSpace(manifest.Overrides)
            ? "overrides"
            : manifest.Overrides.Trim().TrimEnd('/');

        result.InstalledFiles = ExtractDirectory(archive, overrides + "/", gameDirectory, cancellationToken);

        if (files.Count > 0)
        {
            var client = new CurseForgeClient(apiKey, http, apiRoot);
            int completed = 0;
            int downloaded = 0;
            int reused = 0;
            var errors = new List<string>();
            var warnings = new List<string>();
            var gate = new object();

            progress?.Report(new ModpackInstallProgress(
                $"正在下载整合包依赖（0/{files.Count}）…", 0, 0, 0, files.Count));

            using var semaphore = new SemaphoreSlim(MaxParallelDownloads);

            await Parallel.ForEachAsync(
                files,
                new ParallelOptions { MaxDegreeOfParallelism = MaxParallelDownloads, CancellationToken = cancellationToken },
                async (file, token) =>
                {
                    await semaphore.WaitAsync(token).ConfigureAwait(false);
                    try
                    {
                        ResolvedCurseForgeFile resolved = await ResolveFileAsync(client, file, token).ConfigureAwait(false);

                        if (string.IsNullOrWhiteSpace(resolved.Url))
                        {
                            lock (gate)
                            {
                                warnings.Add($"项目 {file.ProjectId} 的文件 {file.FileId} 无法获取可用的下载地址（接口无数据、网络失败或作者关闭了第三方分发），已跳过");
                            }
                            return;
                        }

                        // 目标目录由 CurseForge 资源 classId 决定（与 HMCL CurseCompletionTask#guessFilePath 一致）：
                        // 12/6945 → resourcepacks，6552 → shaderpacks，其余（含未知）→ mods。
                        string targetDirectory = Path.Combine(gameDirectory, ResolveTargetDirectory(resolved.ClassId));
                        string fileName = SanitizeFileName(resolved.FileName ?? GetFileNameFromUrl(resolved.Url));
                        string target = Path.Combine(targetDirectory, fileName);

                        // 同名文件不再无条件复用：接口给了长度/哈希时必须校验通过才复用，
                        // 校验失败则重新下载并覆盖（下载到唯一临时文件，成功后原子替换）。
                        if (await IsExistingFileValidAsync(target, resolved.Size, resolved.Sha1, resolved.Sha512, token)
                                .ConfigureAwait(false))
                        {
                            Interlocked.Increment(ref reused);
                            return;
                        }

                        Directory.CreateDirectory(targetDirectory);
                        await DownloadAsync(url: resolved.Url, targetPath: target, cancellationToken: token,
                            expectedSize: resolved.Size, sha1: resolved.Sha1, sha512: resolved.Sha512).ConfigureAwait(false);
                        Interlocked.Increment(ref downloaded);
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception error)
                    {
                        lock (gate)
                        {
                            errors.Add($"项目 {file.ProjectId} / 文件 {file.FileId} 下载失败：{error.Message}");
                        }
                    }
                    finally
                    {
                        semaphore.Release();
                        int done = Interlocked.Increment(ref completed);

                        progress?.Report(new ModpackInstallProgress(
                            $"正在下载整合包依赖（{done}/{files.Count}）…",
                            0, 0, done, files.Count));
                    }
                }).ConfigureAwait(false);

            result.DownloadedFiles = downloaded;
            result.ReusedFiles = reused;
            result.Warnings.AddRange(warnings);
            result.Errors.AddRange(errors);
        }

        if (options.InstallLoader && requirements is { LoaderSupported: true })
        {
            try
            {
                progress?.Report(new ModpackInstallProgress("正在安装加载器…", 0, 0, 0, 0));

                result.InstalledLoaderVersionId = await ModrinthBundleInstall.InstallLoaderAsync(
                        gameDirectory,
                        requirements,
                        options,
                        new Progress<string>(text => progress?.Report(
                            new ModpackInstallProgress(text, 0, 0, 0, 0))),
                        cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch (Exception error)
            {
                result.Warnings.Add("加载器自动安装失败：" + error.Message);
            }
        }
        else if (options.InstallLoader && requirements is null)
        {
            result.Warnings.Add("清单没有声明可识别的加载器，已跳过加载器安装。");
        }

        return result;
    }

    private sealed record ResolvedCurseForgeFile(
        string? Url,
        string? FileName,
        long Size,
        string? Sha1,
        string? Sha512,
        int? ClassId);

    private sealed record CurseForgeFileInfo(
        string? FileName,
        string? DownloadUrl,
        long Size,
        string? Sha1,
        string? Sha512);

    /// <summary>
    /// 解析一个清单文件条目：优先取文件详情接口（文件名、长度、哈希、downloadUrl），
    /// 旧版/受限文件在详情里没有 downloadUrl 时再调用 download-url 接口；classId 决定安装目录。
    /// </summary>
    private static async Task<ResolvedCurseForgeFile> ResolveFileAsync(
        CurseForgeClient client, CurseForgeManifestFile file, CancellationToken cancellationToken)
    {
        CurseForgeFileInfo? info = await client
            .GetFileInfoAsync(file.ProjectId, file.FileId, cancellationToken)
            .ConfigureAwait(false);
        int? classId = await client
            .GetClassIdAsync(file.ProjectId, cancellationToken)
            .ConfigureAwait(false);

        string? url = info?.DownloadUrl;
        if (string.IsNullOrWhiteSpace(url))
        {
            url = await client
                .GetDownloadUrlAsync(file.ProjectId, file.FileId, cancellationToken)
                .ConfigureAwait(false);
        }

        return new ResolvedCurseForgeFile(
            string.IsNullOrWhiteSpace(url) ? null : url,
            info?.FileName,
            info?.Size ?? 0,
            info?.Sha1,
            info?.Sha512,
            classId);
    }

    /// <summary>
    /// 按 CurseForge 资源 classId 选择安装目录，与 HMCL <c>CurseCompletionTask#guessFilePath</c> 对齐：
    /// 12（资源包）/ 6945（数据包）→ resourcepacks，6552（光影包）→ shaderpacks，其余（含未知）→ mods。
    /// </summary>
    internal static string ResolveTargetDirectory(int? classId) => classId switch
    {
        12 or 6945 => "resourcepacks",
        6552 => "shaderpacks",
        _ => "mods",
    };

    /// <summary>
    /// 同名已存在文件是否可信：接口给了长度/哈希时必须校验通过才复用；接口完全没给元数据时保留原有行为。
    /// 校验失败（含不可读）返回 false，由调用方重新下载并覆盖。
    /// </summary>
    private static async Task<bool> IsExistingFileValidAsync(
        string path, long expectedSize, string? sha1, string? sha512, CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            if (expectedSize > 0 && info.Length != expectedSize) return false;
            if (string.IsNullOrWhiteSpace(sha1) && string.IsNullOrWhiteSpace(sha512)) return true;

            await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
            if (!string.IsNullOrWhiteSpace(sha1))
            {
                using var sha1Hasher = SHA1.Create();
                byte[] actual = await sha1Hasher.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
                if (!Convert.ToHexStringLower(actual).Equals(sha1.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
                stream.Position = 0;
            }

            if (!string.IsNullOrWhiteSpace(sha512))
            {
                using var sha512Hasher = SHA512.Create();
                byte[] actual = await sha512Hasher.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
                if (!Convert.ToHexStringLower(actual).Equals(sha512.Trim(), StringComparison.OrdinalIgnoreCase))
                {
                    return false;
                }
            }

            return true;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static ModpackRequirements? ResolveRequirements(CurseForgeManifest manifest)
    {
        if (string.IsNullOrWhiteSpace(manifest.Minecraft.Version)) return null;

        var loader = manifest.Minecraft.ModLoaders.FirstOrDefault(item => item.Primary)
                     ?? manifest.Minecraft.ModLoaders.FirstOrDefault();

        if (loader is null || string.IsNullOrWhiteSpace(loader.Id))
        {
            return new ModpackRequirements
            {
                MinecraftVersion = manifest.Minecraft.Version,
                Loader = ModpackLoader.Vanilla,
            };
        }

        int separator = loader.Id.IndexOf('-');
        if (separator <= 0) return null;

        string name = loader.Id[..separator].Trim().ToLowerInvariant();
        string version = loader.Id[(separator + 1)..].Trim();

        ModpackLoader kind = name switch
        {
            "fabric" => ModpackLoader.Fabric,
            "quilt" => ModpackLoader.Quilt,
            "forge" => ModpackLoader.Forge,
            "neoforge" => ModpackLoader.NeoForge,
            "optifine" => ModpackLoader.OptiFine,
            _ => ModpackLoader.Vanilla,
        };

        return new ModpackRequirements
        {
            MinecraftVersion = manifest.Minecraft.Version,
            Loader = kind,
            LoaderVersion = version,
            RawLoaderKey = name,
        };
    }

    private static async Task<CurseForgeManifest> ReadManifestAsync(
        ZipArchiveEntry entry,
        CancellationToken cancellationToken)
    {
        if (entry.Length > MaximumManifestBytes)
        {
            throw new InvalidOperationException("manifest.json 体积超过上限。");
        }

        await using Stream stream = entry.Open();
        using var buffer = new MemoryStream();
        byte[] chunk = new byte[81920];
        long total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read <= 0) break;
            total += read;
            if (total > MaximumManifestBytes)
            {
                throw new InvalidOperationException("manifest.json 体积超过上限。");
            }
            buffer.Write(chunk, 0, read);
        }
        buffer.Position = 0;

        try
        {
            CurseForgeManifest? manifest = await JsonSerializer
                .DeserializeAsync<CurseForgeManifest>(buffer, JsonOptions, cancellationToken)
                .ConfigureAwait(false);

            if (manifest is null) throw new InvalidOperationException("manifest.json 内容为空。");

            // JSON 里显式写入的 null 会覆盖属性默认值；归一化后再交给上层解引用
            manifest.Minecraft ??= new CurseForgeMinecraft();
            manifest.Minecraft.ModLoaders ??= [];
            manifest.Files ??= [];
            return manifest;
        }
        catch (JsonException error)
        {
            throw new InvalidOperationException("manifest.json 解析失败：" + error.Message, error);
        }
    }

    private static int ExtractDirectory(
        ZipArchive archive,
        string prefix,
        string destination,
        CancellationToken cancellationToken)
    {
        int count = 0;
        long extracted = 0;

        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            cancellationToken.ThrowIfCancellationRequested();

            string name = entry.FullName.Replace('\\', '/');
            if (!name.StartsWith(prefix, StringComparison.OrdinalIgnoreCase)) continue;

            string relative = name[prefix.Length..];
            if (relative.Length == 0 || relative.EndsWith('/')) continue;

            relative = SanitizeRelativePath(relative);
            if (relative.Length == 0) continue;

            string target;
            try
            {
                target = ResolveInsideDirectory(destination, relative);
            }
            catch (InvalidOperationException)
            {
                continue;
            }

            // 条目数 / 声明体积 / 累计体积上限：防压缩炸弹
            if (count >= MaximumExtractedEntries)
            {
                throw new InvalidOperationException("整合包解压条目数超过上限，疑似压缩炸弹。");
            }
            if (entry.Length > MaximumEntryBytes || extracted + entry.Length > MaximumExtractedBytes)
            {
                throw new InvalidOperationException($"整合包解压体积超过上限：{entry.FullName}");
            }

            string? directory = Path.GetDirectoryName(target);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

            // 逐块读取并累计实际解压字节，避免声明大小被伪造；读写失败显式抛出，不再静默跳过
            using Stream source = entry.Open();
            using FileStream output = new(target, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize);
            byte[] buffer = new byte[CopyBufferSize];
            long written = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                written += read;
                if (written > MaximumEntryBytes || extracted + written > MaximumExtractedBytes)
                {
                    throw new InvalidOperationException($"条目 {entry.FullName} 实际解压大小超过上限，疑似压缩炸弹。");
                }
                output.Write(buffer, 0, read);
            }
            extracted += written;
            count++;
        }

        return count;
    }

    private static string SanitizeRelativePath(string relative)
    {
        string[] parts = relative.Split(['/', '\\'], StringSplitOptions.RemoveEmptyEntries);
        var safe = new List<string>(parts.Length);

        foreach (string part in parts)
        {
            if (part is "." or "..") continue;
            if (part.Contains(':')) continue;
            safe.Add(part);
        }

        return string.Join(Path.DirectorySeparatorChar, safe);
    }

    private static string ResolveInsideDirectory(string destination, string relative)
    {
        string root = Path.GetFullPath(destination).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string target = Path.GetFullPath(Path.Combine(root, relative));
        if (!string.Equals(target, root, StringComparison.OrdinalIgnoreCase)
            && !target.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException($"压缩包条目超出目标目录：{relative}");
        }
        return target;
    }

    private static string GetFileNameFromUrl(string url)
    {
        try
        {
            var uri = new Uri(url);
            string name = Path.GetFileName(uri.AbsolutePath);
            return string.IsNullOrWhiteSpace(name) ? "downloaded.jar" : name;
        }
        catch
        {
            return "downloaded.jar";
        }
    }

    private static string SanitizeFileName(string name)
    {
        string trimmed = (name ?? string.Empty).Trim();
        if (trimmed.Length == 0) return "downloaded.jar";

        foreach (char invalid in Path.GetInvalidFileNameChars())
        {
            trimmed = trimmed.Replace(invalid, '_');
        }

        trimmed = trimmed.Replace('/', '_').Replace('\\', '_');
        return trimmed is "." or ".." ? "downloaded.jar" : trimmed;
    }

    private static async Task DownloadAsync(
        string url,
        string targetPath,
        CancellationToken cancellationToken,
        long expectedSize = 0,
        string? sha1 = null,
        string? sha512 = null)
    {
        if (!ModrinthApiClient.IsAllowedDownloadUrl(url))
        {
            throw new InvalidOperationException($"下载地址不是允许的 HTTPS URL：{url}");
        }

        // 唯一临时名避免复用上个 URL 留下的半成品；逐跳 HTTPS/DNS 私网校验、体积上限、重试与分段由下载器负责。
        string temporary = targetPath + ".mofu-download-" + Guid.NewGuid().ToString("N");
        try
        {
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    url,
                    temporary,
                    Size: expectedSize > 0 ? expectedSize : 0,
                    Sha1: string.IsNullOrWhiteSpace(sha1) ? null : sha1.Trim(),
                    Sha512: string.IsNullOrWhiteSpace(sha512) ? null : sha512.Trim(),
                    MaxBytes: MaximumDownloadBytes,
                    GuardRedirects: true),
                4,
                null,
                cancellationToken).ConfigureAwait(false);
            File.Move(temporary, targetPath, overwrite: true);
        }
        catch
        {
            try
            {
                if (File.Exists(temporary)) File.Delete(temporary);
            }
            catch
            {
            }

            throw;
        }
    }

    /// <summary>
    /// 按玩家明确给出的 modId / fileId 下载单个模组文件；不搜索、不浏览、不推荐任何 CurseForge 内容。
    /// 返回 null 表示作者关闭了第三方分发或接口没有可用下载地址。
    /// </summary>
    public static async Task<string?> DownloadModFileAsync(
        int modId, int fileId, string destinationDirectory, string apiKey,
        IProgress<(int Completed, int Total, string Detail)>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(apiKey))
            throw new ArgumentException("CurseForge API Key 未配置。", nameof(apiKey));

        var client = new CurseForgeClient(apiKey, Http, ApiRoot);
        string? url = await client.GetDownloadUrlAsync(modId, fileId, cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(url)) return null;

        Directory.CreateDirectory(destinationDirectory);
        string fileName = SanitizeFileName(GetFileNameFromUrl(url));
        string target = Path.Combine(destinationDirectory, fileName);
        await DownloadAsync(url, target, cancellationToken).ConfigureAwait(false);
        progress?.Report((1, 1, fileName));
        return target;
    }

    private sealed class CurseForgeClient
    {
        private readonly string _apiKey;
        private readonly HttpClient _http;
        private readonly string _apiRoot;
        private readonly ConcurrentDictionary<int, int?> _classIds = new();

        public CurseForgeClient(string apiKey, HttpClient http, string apiRoot)
        {
            _apiKey = apiKey;
            _http = http;
            _apiRoot = apiRoot.TrimEnd('/');
        }

        /// <summary>GET /v1/mods/{modId}/files/{fileId}：文件名、长度、哈希与（作者允许时的）downloadUrl。</summary>
        public async Task<CurseForgeFileInfo?> GetFileInfoAsync(int modId, int fileId, CancellationToken cancellationToken)
        {
            using JsonDocument? document = await GetJsonAsync($"/mods/{modId}/files/{fileId}", cancellationToken)
                .ConfigureAwait(false);
            if (document is null || !document.RootElement.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.Object)
            {
                return null;
            }

            string? fileName = ReadString(data, "fileName");
            string? downloadUrl = ReadString(data, "downloadUrl");
            if (!ModrinthApiClient.IsAllowedDownloadUrl(downloadUrl)) downloadUrl = null;

            long size = 0;
            if (data.TryGetProperty("fileLength", out JsonElement length) &&
                length.ValueKind == JsonValueKind.Number &&
                length.TryGetInt64(out long parsedLength) &&
                parsedLength > 0)
            {
                size = parsedLength;
            }

            string? sha1 = null;
            string? sha512 = null;
            if (data.TryGetProperty("hashes", out JsonElement hashes) && hashes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement hash in hashes.EnumerateArray())
                {
                    if (hash.ValueKind != JsonValueKind.Object) continue;
                    string? value = ReadString(hash, "value");
                    if (string.IsNullOrWhiteSpace(value)) continue;
                    string? algorithm = ReadString(hash, "algo");
                    if (algorithm is not null)
                    {
                        if (algorithm.Equals("sha1", StringComparison.OrdinalIgnoreCase) &&
                            value.Length == 40 && IsHex(value))
                        {
                            sha1 = value;
                        }
                        else if (algorithm.Equals("sha512", StringComparison.OrdinalIgnoreCase) &&
                                 value.Length == 128 && IsHex(value))
                        {
                            sha512 = value;
                        }
                    }
                    else if (value.Length == 40 && IsHex(value))
                    {
                        sha1 ??= value;
                    }
                    else if (value.Length == 128 && IsHex(value))
                    {
                        sha512 ??= value;
                    }
                }
            }

            return new CurseForgeFileInfo(
                string.IsNullOrWhiteSpace(fileName) ? null : fileName,
                string.IsNullOrWhiteSpace(downloadUrl) ? null : downloadUrl,
                size,
                sha1,
                sha512);
        }

        /// <summary>GET /v1/mods/{modId}：取 classId 决定安装目录（资源包/光影包/数据包/模组），按 modId 缓存。</summary>
        public async Task<int?> GetClassIdAsync(int modId, CancellationToken cancellationToken)
        {
            if (_classIds.TryGetValue(modId, out int? cached)) return cached;

            int? classId = null;
            using JsonDocument? document = await GetJsonAsync($"/mods/{modId}", cancellationToken).ConfigureAwait(false);
            if (document is not null &&
                document.RootElement.TryGetProperty("data", out JsonElement data) &&
                data.ValueKind == JsonValueKind.Object &&
                data.TryGetProperty("classId", out JsonElement value) &&
                value.ValueKind == JsonValueKind.Number &&
                value.TryGetInt32(out int parsed))
            {
                classId = parsed;
            }

            _classIds[modId] = classId;
            return classId;
        }

        public async Task<string?> GetDownloadUrlAsync(int modId, int fileId, CancellationToken cancellationToken)
        {
            using JsonDocument? document = await GetJsonAsync(
                    $"/mods/{modId}/files/{fileId}/download-url", cancellationToken)
                .ConfigureAwait(false);
            if (document is null || !document.RootElement.TryGetProperty("data", out JsonElement data) ||
                data.ValueKind != JsonValueKind.String)
            {
                return null;
            }

            string? downloadUrl = data.GetString();
            return ModrinthApiClient.IsAllowedDownloadUrl(downloadUrl) ? downloadUrl : null;
        }

        private async Task<JsonDocument?> GetJsonAsync(string relativePath, CancellationToken cancellationToken)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, _apiRoot + relativePath);

            request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
            request.Headers.TryAddWithoutValidation("Accept", "application/json");

            try
            {
                using HttpResponseMessage response = await _http
                    .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                    .ConfigureAwait(false);

                if (!response.IsSuccessStatusCode) return null;

                await using Stream stream = await response.Content
                    .ReadAsStreamAsync(cancellationToken)
                    .ConfigureAwait(false);

                return await JsonDocument
                    .ParseAsync(stream, cancellationToken: cancellationToken)
                    .ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                throw;
            }
            catch
            {
                return null;
            }
        }

        private static string? ReadString(JsonElement element, string propertyName)
            => element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

        private static bool IsHex(string value)
        {
            foreach (char c in value)
            {
                if (!Uri.IsHexDigit(c)) return false;
            }
            return true;
        }
    }
}
