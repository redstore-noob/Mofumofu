using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Collections.Concurrent;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MofuCore.Download.Atomic;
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

    /// <summary>可选的内嵌文件名；HMCL 在完成安装后会把解析结果写回 manifest.json。</summary>
    [JsonPropertyName("fileName")] public string? FileName { get; set; }

    /// <summary>可选的内嵌下载地址；HMCL 的 manifest 使用 <c>url</c> 字段。</summary>
    [JsonPropertyName("url")] public string? Url { get; set; }

    [JsonPropertyName("downloadUrl")] public string? DownloadUrl { get; set; }

    /// <summary>可选的内嵌哈希表，键为 sha1/sha256/sha512/md5，与 HMCL CurseManifestFile 对齐。</summary>
    [JsonPropertyName("hashes")] public Dictionary<string, string?>? Hashes { get; set; }

    [JsonPropertyName("required")] public bool Required { get; set; } = true;

    /// <summary>兼容 HMCL 的 <c>url</c> 与部分导出工具使用的 <c>downloadUrl</c>。</summary>
    [JsonIgnore]
    public string? EmbeddedUrl => !string.IsNullOrWhiteSpace(Url) ? Url : DownloadUrl;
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

    private static readonly JsonSerializerOptions CompletedManifestJsonOptions = new()
    {
        WriteIndented = true,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
    };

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

        // 真实 CurseForge manifest 的文件条目通常只有 projectID/fileID/required；即使条目内嵌了
        // fileName/url/hashes，资源类型（classId → mods/resourcepacks/shaderpacks）仍要请求 CurseForge API
        // 才能确定目标目录，因此只要有文件条目就需要 API。只有「仅 overrides、无文件条目」的包可以无 Key 安装，
        // 且该检查位于任何写入之前，缺 Key 时不会留下半解压目录。
        if (files.Count > 0 && string.IsNullOrWhiteSpace(apiKey))
        {
            throw new InvalidOperationException(
                "CurseForge 整合包需要 API Key 才能解析文件清单，请先在「设置 → 下载」里填写 CurseForge API Key。");
        }

        string gameRoot = Path.GetFullPath(gameDirectory.Trim());
        string instanceId = ModrinthBundleInstall.ResolveInstanceId(options);

        progress?.Report(new ModpackInstallProgress("正在解压整合包内容…", 0, 0, 0, manifest.Files.Count));

        string overrides = string.IsNullOrWhiteSpace(manifest.Overrides)
            ? "overrides"
            : manifest.Overrides.Trim().TrimEnd('/');

        // 解压 overrides 与全部下载都先写入目标同卷的暂存目录；只有全部成功后才提交到 gameDirectory。
        // 任一步骤出错（含单文件下载失败）都会回滚整个事务，现有实例保持原样，不留下半成品。
        AtomicInstallTransaction? transaction = null;
        try
        {
            transaction = await AtomicInstallTransaction.BeginAsync(gameRoot, cancellationToken).ConfigureAwait(false);
            transaction.BeforeCommitFile = options.BeforeCommitFileForTests;
            string stagingRoot = transaction.StagingDirectory;
            // InstanceId 为空时内容根就是 gameDirectory；非空时是 <root>/versions/<id>（自包含实例目录）。
            // 覆盖文件、下载目标、复用校验与加载器版本目录都必须落在同一个内容根下。
            string stagingContentRoot = ModrinthBundleInstall.ResolveContentRoot(stagingRoot, instanceId);
            string existingContentRoot = ModrinthBundleInstall.ResolveContentRoot(gameRoot, instanceId);

            result.InstalledFiles = ExtractDirectory(archive, overrides + "/", stagingContentRoot, cancellationToken);

            var resolvedFiles = new ConcurrentDictionary<(int ProjectId, int FileId), ResolvedCurseForgeFile>();

            if (files.Count > 0)
            {
                var client = new CurseForgeClient(apiKey, http, apiRoot);
                int completed = 0;
                int downloaded = 0;
                int reused = 0;
                var errors = new List<string>();
                var warnings = new List<string>();
                var claimedTargets = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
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
                            resolvedFiles[(file.ProjectId, file.FileId)] = resolved;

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
                            string targetDirectory = ResolveTargetDirectory(resolved.ClassId);
                            string fileName = SanitizeFileName(resolved.FileName ?? GetFileNameFromUrl(resolved.Url));
                            string relative = Path.Combine(targetDirectory, fileName);

                            string stagedTarget;
                            string existingTarget;
                            try
                            {
                                stagedTarget = ResolveInsideDirectory(stagingContentRoot, relative);
                                existingTarget = ResolveInsideDirectory(existingContentRoot, relative);
                            }
                            catch (InvalidOperationException error)
                            {
                                throw new InvalidOperationException($"下载目标路径超出实例目录（{relative}）：{error.Message}", error);
                            }

                            // 同名文件不再无条件复用：暂存区里已有同名 overrides 文件时，它才是本次安装后将生效的内容；
                            // 否则再看现有实例中的同名文件，接口给了长度/哈希时必须校验通过才复用，
                            // 校验失败则重新下载到暂存区覆盖（不直接改动现有实例文件）。
                            bool stagedOverrideExists = File.Exists(stagedTarget);
                            bool canReuse = await IsExistingFileValidAsync(
                                    stagedTarget, resolved.Size, resolved.Sha1, resolved.Sha256,
                                    resolved.Sha512, resolved.Md5, token)
                                .ConfigureAwait(false);
                            if (!canReuse && !stagedOverrideExists)
                            {
                                canReuse = await IsExistingFileValidAsync(
                                        existingTarget, resolved.Size, resolved.Sha1, resolved.Sha256,
                                        resolved.Sha512, resolved.Md5, token)
                                    .ConfigureAwait(false);
                            }

                            if (canReuse)
                            {
                                Interlocked.Increment(ref reused);
                                return;
                            }

                            if (stagedOverrideExists)
                            {
                                // 整合包 overrides/ 自带的同名文件优先于清单声明的下载（与 HMCL 一致：overrides 先落盘，
                                // 补齐阶段只下载缺失文件，不覆盖已有内容）。作者可能故意在 overrides 里放定制或降级版本，
                                // 其哈希与 API 文件天然不同，不能因此重新下载把覆盖内容换回远端版本。
                                lock (gate)
                                {
                                    warnings.Add($"overrides 已提供 {relative}，优先使用整合包自带文件，跳过下载（项目 {file.ProjectId} / 文件 {file.FileId}）");
                                }
                                return;
                            }

                            // 不同项目/条目可能解析出同名文件：同一暂存路径只允许一个条目写入，避免并发互相覆盖
                            // 却都计入 DownloadedFiles。抢占失败的条目告警跳过；下载失败时释放占用供后续条目重试。
                            lock (gate)
                            {
                                if (!claimedTargets.Add(relative))
                                {
                                    warnings.Add(
                                        $"清单中已有其它文件条目写入 {relative}，已跳过项目 {file.ProjectId} / 文件 {file.FileId} 的重复下载");
                                    return;
                                }
                            }

                            try
                            {
                                string? stagedDirectory = Path.GetDirectoryName(stagedTarget);
                                if (!string.IsNullOrEmpty(stagedDirectory))
                                {
                                    Directory.CreateDirectory(stagedDirectory);
                                }

                                await DownloadAsync(url: resolved.Url, targetPath: stagedTarget, cancellationToken: token,
                                    expectedSize: resolved.Size, sha1: resolved.Sha1, sha256: resolved.Sha256,
                                    sha512: resolved.Sha512, md5: resolved.Md5).ConfigureAwait(false);
                            }
                            catch
                            {
                                lock (gate)
                                {
                                    claimedTargets.Remove(relative);
                                }

                                throw;
                            }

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

            bool shouldInstallLoader = options.InstallLoader && requirements is not null
                && (requirements.Loader != ModpackLoader.Vanilla || instanceId.Length > 0);
            bool loaderSupported = requirements is not null
                && (requirements.LoaderSupported || (instanceId.Length > 0 && requirements.Loader == ModpackLoader.Vanilla));
            if (result.Errors.Count == 0 && shouldInstallLoader && loaderSupported)
            {
                try
                {
                    progress?.Report(new ModpackInstallProgress("正在安装加载器…", 0, 0, 0, 0));

                    result.InstalledLoaderVersionId = await ModrinthBundleInstall.InstallRequirementsAsync(
                            stagingRoot,
                            requirements!,
                            options,
                            instanceId,
                            progress,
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
            else if (result.Errors.Count == 0 && options.InstallLoader && requirements is null)
            {
                result.Warnings.Add("清单没有声明可识别的加载器，已跳过加载器安装。");
            }
            else if (result.Errors.Count == 0 && options.InstallLoader && shouldInstallLoader && !loaderSupported)
            {
                string loaderLabel = string.IsNullOrWhiteSpace(requirements!.RawLoaderKey) ? requirements.LoaderName : requirements.RawLoaderKey;
                result.Warnings.Add($"整合包声明的加载器 {loaderLabel} {requirements.LoaderVersion} 暂不支持自动安装，需要手动装好加载器后再启动。");
            }

            if (result.Errors.Count > 0)
            {
                // 有文件下载失败即视为整次安装失败：不提交任何 overrides/已下载文件，保留原实例。
                transaction.Rollback();
                return result;
            }

            // 与 HMCL CurseCompletionTask 对齐：把解析完成的 fileName/url/hashes 写回实例根目录的
            // manifest.json（先写入暂存目录，随事务一起提交），供后续重装/导出复用内嵌元数据。
            if (files.Count > 0)
            {
                string completedManifestRelative = instanceId.Length == 0
                    ? "manifest.json"
                    : Path.Combine("versions", instanceId, "manifest.json");
                WriteCompletedManifest(
                    manifest, resolvedFiles, transaction.ResolveStagingPath(completedManifestRelative), cancellationToken);
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            return result;
        }
        catch (Exception error)
        {
            if (transaction is not null && !transaction.IsCommitted)
            {
                try
                {
                    transaction.Rollback();
                }
                catch (Exception rollbackError)
                {
                    throw new InvalidOperationException(
                        $"安装失败，且回滚未完全成功：{error.Message}",
                        new AggregateException(error, rollbackError));
                }
            }

            throw;
        }
        finally
        {
            transaction?.Dispose();
        }
    }

    private sealed record ResolvedCurseForgeFile(
        string? Url,
        string? FileName,
        long Size,
        string? Sha1,
        string? Sha256,
        string? Sha512,
        string? Md5,
        int? ClassId);

    private sealed record CurseForgeFileInfo(
        string? FileName,
        string? DownloadUrl,
        long Size,
        string? Sha1,
        string? Sha256,
        string? Sha512,
        string? Md5);

    /// <summary>
    /// 解析一个清单文件条目：若 manifest 已内嵌完整的 fileName + HTTPS url，则直接采用内嵌字段，
    /// 不再调用文件详情接口；否则才调用文件详情接口补全，并在缺失 downloadUrl 时调用 download-url 接口。
    /// classId 决定安装目录，始终来自 API。manifest 内嵌 hashes 与 HMCL CurseManifestFile 对齐
    /// （sha1/sha256/sha512/md5）；若文件详情接口返回哈希，则以接口为权威（与 HMCL 覆盖语义一致）。
    /// </summary>
    private static async Task<ResolvedCurseForgeFile> ResolveFileAsync(
        CurseForgeClient client, CurseForgeManifestFile file, CancellationToken cancellationToken)
    {
        string? embeddedFileName = NormalizeFileName(file.FileName);
        string? embeddedUrl = NormalizeDownloadUrl(file.EmbeddedUrl);
        string? embeddedSha1 = ReadManifestHash(file.Hashes, "sha1", 40);
        string? embeddedSha256 = ReadManifestHash(file.Hashes, "sha256", 64);
        string? embeddedSha512 = ReadManifestHash(file.Hashes, "sha512", 128);
        string? embeddedMd5 = ReadManifestHash(file.Hashes, "md5", 32);

        bool manifestComplete = embeddedFileName is not null && embeddedUrl is not null;
        CurseForgeFileInfo? info = null;
        if (!manifestComplete)
        {
            info = await client
                .GetFileInfoAsync(file.ProjectId, file.FileId, cancellationToken)
                .ConfigureAwait(false);
        }

        int? classId = await client
            .GetClassIdAsync(file.ProjectId, cancellationToken)
            .ConfigureAwait(false);

        string? fileName = embeddedFileName;
        string? url = embeddedUrl;
        long size = 0;
        string? sha1 = embeddedSha1;
        string? sha256 = embeddedSha256;
        string? sha512 = embeddedSha512;
        string? md5 = embeddedMd5;

        if (!manifestComplete)
        {
            fileName = NormalizeFileName(info?.FileName) ?? embeddedFileName;
            url = NormalizeDownloadUrl(info?.DownloadUrl) ?? embeddedUrl;
            size = info?.Size ?? 0;

            // API 返回任一哈希时以 API 为准；完全没返回时保留 manifest 内嵌哈希。
            bool apiHasHashes = info is not null &&
                (info.Sha1 is not null || info.Sha256 is not null ||
                 info.Sha512 is not null || info.Md5 is not null);
            if (apiHasHashes)
            {
                sha1 = info!.Sha1;
                sha256 = info.Sha256;
                sha512 = info.Sha512;
                md5 = info.Md5;
            }

            if (string.IsNullOrWhiteSpace(url))
            {
                url = NormalizeDownloadUrl(await client
                    .GetDownloadUrlAsync(file.ProjectId, file.FileId, cancellationToken)
                    .ConfigureAwait(false));
            }

            // HMCL CurseManifestFile#url()：有文件名但无 URL 时回退到 ForgeCDN。
            // 仅在 manifest 原本未声明 URL（或声明了非法 URL）且 API 也没有可用 URL 时使用。
            if (string.IsNullOrWhiteSpace(url) && fileName is not null)
            {
                url = BuildForgeCdnUrl(file.FileId, fileName);
            }
        }

        return new ResolvedCurseForgeFile(
            url,
            fileName,
            size,
            sha1,
            sha256,
            sha512,
            md5,
            classId);
    }

    private static string? NormalizeFileName(string? value)
        => string.IsNullOrWhiteSpace(value) ? null : value.Trim();

    private static string? NormalizeDownloadUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        return ModrinthApiClient.IsAllowedDownloadUrl(trimmed) ? trimmed : null;
    }

    private static string? ReadManifestHash(
        IReadOnlyDictionary<string, string?>? hashes, string algorithm, int expectedHexLength)
    {
        if (hashes is null) return null;
        foreach ((string key, string? value) in hashes)
        {
            if (key.Trim().Equals(algorithm, StringComparison.OrdinalIgnoreCase))
            {
                return NormalizeHash(value, expectedHexLength);
            }
        }

        return null;
    }

    private static string? NormalizeHash(string? value, int expectedHexLength)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        string trimmed = value.Trim();
        if (trimmed.Length != expectedHexLength) return null;
        foreach (char c in trimmed)
        {
            if (!Uri.IsHexDigit(c)) return null;
        }

        return trimmed.ToLowerInvariant();
    }

    private static string BuildForgeCdnUrl(int fileId, string fileName)
        => $"https://edge.forgecdn.net/files/{fileId / 1000}/{fileId % 1000}/{Uri.EscapeDataString(fileName)}";

    /// <summary>
    /// 与 HMCL <c>CurseCompletionTask</c> 对齐：把解析得到的 fileName / url / hashes 写回 manifest.json，
    /// 使后续重装或导出可以直接复用内嵌元数据而不再请求文件详情接口。写入暂存目录，随事务提交或回滚。
    /// </summary>
    private static void WriteCompletedManifest(
        CurseForgeManifest manifest,
        IReadOnlyDictionary<(int ProjectId, int FileId), ResolvedCurseForgeFile> resolvedFiles,
        string path,
        CancellationToken cancellationToken)
    {
        cancellationToken.ThrowIfCancellationRequested();

        foreach (CurseForgeManifestFile file in manifest.Files)
        {
            if (!resolvedFiles.TryGetValue((file.ProjectId, file.FileId), out ResolvedCurseForgeFile? resolved))
            {
                continue;
            }

            file.FileName = resolved.FileName;
            file.Url = resolved.Url;
            file.DownloadUrl = null;

            var hashes = new Dictionary<string, string?>();
            if (resolved.Sha1 is not null) hashes["sha1"] = resolved.Sha1;
            if (resolved.Sha256 is not null) hashes["sha256"] = resolved.Sha256;
            if (resolved.Sha512 is not null) hashes["sha512"] = resolved.Sha512;
            if (resolved.Md5 is not null) hashes["md5"] = resolved.Md5;
            // 空哈希表不写入（WhenWritingNull 会省略该字段），避免产生无意义的 "hashes": {}。
            file.Hashes = hashes.Count > 0 ? hashes : null;
        }

        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);

        string json = JsonSerializer.Serialize(manifest, CompletedManifestJsonOptions);
        File.WriteAllText(path, json, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false));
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
    /// 同名已存在文件是否可信：给了长度/哈希时必须校验通过才复用；完全没给元数据时保留原有行为。
    /// 校验失败（含不可读）返回 false，由调用方重新下载并覆盖。
    /// </summary>
    private static async Task<bool> IsExistingFileValidAsync(
        string path, long expectedSize, string? sha1, string? sha256, string? sha512, string? md5,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists) return false;
            if (expectedSize > 0 && info.Length != expectedSize) return false;
            if (string.IsNullOrWhiteSpace(sha1) && string.IsNullOrWhiteSpace(sha256) &&
                string.IsNullOrWhiteSpace(sha512) && string.IsNullOrWhiteSpace(md5))
            {
                return true;
            }

            return await MatchesHashAsync(path, sha1, HashAlgorithmName.SHA1, cancellationToken).ConfigureAwait(false)
                && await MatchesHashAsync(path, sha256, HashAlgorithmName.SHA256, cancellationToken).ConfigureAwait(false)
                && await MatchesHashAsync(path, sha512, HashAlgorithmName.SHA512, cancellationToken).ConfigureAwait(false)
                && await MatchesHashAsync(path, md5, HashAlgorithmName.MD5, cancellationToken).ConfigureAwait(false);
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

    private static async Task<bool> MatchesHashAsync(
        string path, string? expected, HashAlgorithmName algorithm, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(expected)) return true;

        using HashAlgorithm hasher = algorithm.Name switch
        {
            "SHA1" => SHA1.Create(),
            "SHA256" => SHA256.Create(),
            "SHA512" => SHA512.Create(),
            "MD5" => MD5.Create(),
            _ => throw new NotSupportedException($"不支持的哈希算法：{algorithm.Name}"),
        };
        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 81920, useAsync: true);
        byte[] actual = await hasher.ComputeHashAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexStringLower(actual).Equals(expected.Trim(), StringComparison.OrdinalIgnoreCase);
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
        string? sha256 = null,
        string? sha512 = null,
        string? md5 = null)
    {
        if (!ModrinthApiClient.IsAllowedDownloadUrl(url))
        {
            throw new InvalidOperationException($"下载地址不是允许的 HTTPS URL：{url}");
        }

        // CurseForge 文件同样按下载源策略选择 edge.forgecdn.net 官方或镜像；故障/篡改时由下载器换源回验。
        IReadOnlyList<string> sources = ModrinthApiClient.ResolveDownloadUrls(url);
        // 唯一临时名避免复用上个 URL 留下的半成品；逐跳 HTTPS/DNS 私网校验、体积上限、重试与分段由下载器负责。
        string temporary = targetPath + ".mofu-download-" + Guid.NewGuid().ToString("N");
        try
        {
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    sources[0],
                    temporary,
                    Size: expectedSize > 0 ? expectedSize : 0,
                    Sha1: string.IsNullOrWhiteSpace(sha1) ? null : sha1.Trim(),
                    FallbackUrls: sources.Count > 1 ? sources.Skip(1).ToArray() : null,
                    Sha256: string.IsNullOrWhiteSpace(sha256) ? null : sha256.Trim(),
                    Sha512: string.IsNullOrWhiteSpace(sha512) ? null : sha512.Trim(),
                    MaxBytes: MaximumDownloadBytes,
                    GuardRedirects: true),
                4,
                null,
                cancellationToken).ConfigureAwait(false);

            // FastDownloader 未覆盖 MD5；manifest 内嵌哈希可能只给 md5（HMCL 支持该算法），
            // 在移入正式文件前单独校验，失败则删除临时文件。
            if (!string.IsNullOrWhiteSpace(md5) &&
                !await MatchesHashAsync(temporary, md5, HashAlgorithmName.MD5, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidOperationException("下载文件 MD5 校验失败。");
            }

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

            FastDownloader.DeleteResumeArtifacts(temporary);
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

    /// <summary>CurseForge 元数据请求最终失败（瞬时错误耗尽重试或不可恢复的 HTTP 错误）。</summary>
    private sealed class CurseForgeApiException : Exception
    {
        public CurseForgeApiException(string message, Exception? innerException = null)
            : base(message, innerException)
        {
        }

        /// <summary>是否属于可在其他 API 候选（镜像/官方）上继续尝试的瞬时失败。</summary>
        public bool Retryable { get; init; }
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
            string? sha256 = null;
            string? sha512 = null;
            string? md5 = null;
            if (data.TryGetProperty("hashes", out JsonElement hashes) && hashes.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement hash in hashes.EnumerateArray())
                {
                    if (hash.ValueKind != JsonValueKind.Object) continue;
                    string? value = ReadString(hash, "value");
                    if (string.IsNullOrWhiteSpace(value)) continue;

                    // CurseForge 文件接口的 hashes 是数组，algo 为数字枚举：1=SHA-1、2=MD5
                    // （与 HMCL CurseForgeRemoteAddonRepository 的映射一致）。同时容忍字符串算法名。
                    int? algoCode = null;
                    string? algoName = null;
                    if (hash.TryGetProperty("algo", out JsonElement algoElement))
                    {
                        if (algoElement.ValueKind == JsonValueKind.Number &&
                            algoElement.TryGetInt32(out int parsedAlgo))
                        {
                            algoCode = parsedAlgo;
                        }
                        else if (algoElement.ValueKind == JsonValueKind.String)
                        {
                            algoName = algoElement.GetString();
                        }
                    }

                    if (algoCode is not null || algoName is not null)
                    {
                        string? normalized;
                        if (algoName is not null)
                        {
                            normalized = algoName.Trim().ToLowerInvariant() switch
                            {
                                "sha1" or "sha-1" => NormalizeHash(value, 40),
                                "sha256" or "sha-256" => NormalizeHash(value, 64),
                                "sha512" or "sha-512" => NormalizeHash(value, 128),
                                "md5" => NormalizeHash(value, 32),
                                _ => null,
                            };
                            switch (algoName.Trim().ToLowerInvariant())
                            {
                                case "sha1" or "sha-1": sha1 ??= normalized; break;
                                case "sha256" or "sha-256": sha256 ??= normalized; break;
                                case "sha512" or "sha-512": sha512 ??= normalized; break;
                                case "md5": md5 ??= normalized; break;
                            }
                        }
                        else
                        {
                            switch (algoCode)
                            {
                                case 1: sha1 ??= NormalizeHash(value, 40); break;
                                case 2: md5 ??= NormalizeHash(value, 32); break;
                                case 3: sha256 ??= NormalizeHash(value, 64); break;
                                case 4: sha512 ??= NormalizeHash(value, 128); break;
                            }
                        }
                    }
                    else if (NormalizeHash(value, 40) is { } legacySha1)
                    {
                        sha1 ??= legacySha1;
                    }
                    else if (NormalizeHash(value, 64) is { } legacySha256)
                    {
                        sha256 ??= legacySha256;
                    }
                    else if (NormalizeHash(value, 128) is { } legacySha512)
                    {
                        sha512 ??= legacySha512;
                    }
                    else if (NormalizeHash(value, 32) is { } legacyMd5)
                    {
                        md5 ??= legacyMd5;
                    }
                }
            }

            return new CurseForgeFileInfo(
                string.IsNullOrWhiteSpace(fileName) ? null : fileName,
                string.IsNullOrWhiteSpace(downloadUrl) ? null : downloadUrl,
                size,
                sha1,
                sha256,
                sha512,
                md5);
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

        private const int MaxApiAttempts = 3;
        private static readonly TimeSpan BaseRetryDelay = TimeSpan.FromMilliseconds(250);
        private static readonly TimeSpan MaxRetryDelay = TimeSpan.FromSeconds(5);

        /// <summary>
        /// CurseForge 元数据请求。404/410 表示接口明确没有数据（例如作者关闭第三方分发或未分类资源），
        /// 由调用方决定告警或回退；限流、服务端错误、超时和损坏响应会有限重试，最终仍失败则抛出，
        /// 由整合包安装将其计入错误并回滚，绝不能把“暂时查不到”当成“无需安装”。
        /// </summary>
        private async Task<JsonDocument?> GetJsonAsync(string relativePath, CancellationToken cancellationToken)
        {
            if (!string.Equals(_apiRoot, CurseForgeCatalog.OfficialApiRoot, StringComparison.OrdinalIgnoreCase))
            {
                return await GetJsonFromRootAsync(_apiRoot, relativePath, cancellationToken).ConfigureAwait(false);
            }

            IReadOnlyList<string> roots = ModrinthApiClient.ResolveCurseForgeApiRoots(_apiRoot);
            CurseForgeApiException? officialFailure = null;
            foreach (string root in roots)
            {
                bool usingMirror = !string.Equals(root, _apiRoot, StringComparison.OrdinalIgnoreCase);
                try
                {
                    JsonDocument? document = await GetJsonFromRootAsync(root, relativePath, cancellationToken).ConfigureAwait(false);
                    // 镜像的 404/410 不具权威性（镜像可能尚未同步或上游异常），必须回验官方。
                    if (usingMirror && document is null) continue;
                    ModrinthApiClient.RecordCurseForgeSuccess(usingMirror);
                    return document;
                }
                catch (CurseForgeApiException error) when (usingMirror || error.Retryable)
                {
                    if (usingMirror)
                    {
                        if (officialFailure is not null) throw officialFailure;
                        continue;
                    }
                    officialFailure = error;
                }
            }
            if (officialFailure is not null) throw officialFailure;
            return null;
        }

        /// <summary>在单个 API 根上请求：瞬时故障有限重试，永久业务错误立即抛出。</summary>
        private async Task<JsonDocument?> GetJsonFromRootAsync(string apiRoot, string relativePath, CancellationToken cancellationToken)
        {
            for (int attempt = 1; ; attempt++)
            {
                try
                {
                    using var request = new HttpRequestMessage(HttpMethod.Get, apiRoot + relativePath);
                    request.Headers.TryAddWithoutValidation("x-api-key", _apiKey);
                    request.Headers.TryAddWithoutValidation("Accept", "application/json");

                    using HttpResponseMessage response = await _http
                        .SendAsync(request, HttpCompletionOption.ResponseContentRead, cancellationToken)
                        .ConfigureAwait(false);

                    if (response.StatusCode is HttpStatusCode.NotFound or HttpStatusCode.Gone) return null;

                    if (IsRetryableStatus(response.StatusCode))
                    {
                        if (attempt >= MaxApiAttempts)
                        {
                            throw new CurseForgeApiException(
                                $"CurseForge API {relativePath} 请求失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}（共尝试 {MaxApiAttempts} 次）") { Retryable = true };
                        }

                        await Task.Delay(GetRetryDelay(response, attempt), cancellationToken).ConfigureAwait(false);
                        continue;
                    }

                    if (!response.IsSuccessStatusCode)
                    {
                        throw new CurseForgeApiException(
                            $"CurseForge API {relativePath} 请求失败：HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
                    }

                    await using Stream stream = await response.Content
                        .ReadAsStreamAsync(cancellationToken)
                        .ConfigureAwait(false);

                    return await JsonDocument
                        .ParseAsync(stream, cancellationToken: cancellationToken)
                        .ConfigureAwait(false);
                }
                catch (OperationCanceledException error) when (!cancellationToken.IsCancellationRequested)
                {
                    if (attempt >= MaxApiAttempts)
                    {
                        throw new CurseForgeApiException(
                            $"CurseForge API {relativePath} 请求超时（共尝试 {MaxApiAttempts} 次）", error) { Retryable = true };
                    }

                    await Task.Delay(GetBackoff(attempt), cancellationToken).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (CurseForgeApiException)
                {
                    throw;
                }
                catch (Exception error) when (IsRetryableError(error))
                {
                    if (attempt >= MaxApiAttempts)
                    {
                        throw new CurseForgeApiException(
                            $"CurseForge API {relativePath} 请求失败：{error.Message}（共尝试 {MaxApiAttempts} 次）", error) { Retryable = true };
                    }

                    await Task.Delay(GetBackoff(attempt), cancellationToken).ConfigureAwait(false);
                }
            }
        }

        private static bool IsRetryableStatus(HttpStatusCode statusCode)
            => statusCode is HttpStatusCode.RequestTimeout or HttpStatusCode.TooManyRequests
                || (int)statusCode >= 500;

        private static bool IsRetryableError(Exception error)
            => error is HttpRequestException or IOException or TimeoutException or JsonException;

        private static TimeSpan GetBackoff(int attempt)
            => TimeSpan.FromMilliseconds(BaseRetryDelay.TotalMilliseconds * (1 << (attempt - 1)));

        private static TimeSpan GetRetryDelay(HttpResponseMessage response, int attempt)
        {
            TimeSpan? requested = response.Headers.RetryAfter?.Delta;
            if (requested is null && response.Headers.RetryAfter?.Date is { } date)
            {
                requested = date - DateTimeOffset.UtcNow;
            }

            if (requested is { } wait && wait > TimeSpan.Zero)
            {
                return wait < MaxRetryDelay ? wait : MaxRetryDelay;
            }

            return GetBackoff(attempt);
        }

        private static string? ReadString(JsonElement element, string propertyName)
            => element.TryGetProperty(propertyName, out JsonElement value) && value.ValueKind == JsonValueKind.String
                ? value.GetString()
                : null;

    }
}
