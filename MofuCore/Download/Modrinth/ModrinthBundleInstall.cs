using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text.Json;
using MofuCore.Download.Atomic;
using MofuCore.Download.Minecraft;
using MofuCore.Download.ModpackFormats;
using MofuCore.Launch;

using MofuCore.Config;
namespace MofuCore.Download.Modrinth;

public enum ModpackLoader
{
    Vanilla,
    Fabric,
    Quilt,
    NeoForge,
    Forge,
    OptiFine,
}

public class ModpackRequirements
{
    public string MinecraftVersion { get; set; } = string.Empty;

    public ModpackLoader Loader { get; set; }

    public string LoaderVersion { get; set; } = string.Empty;

    /// <summary>原始加载器依赖键（如 fabric-loader / quilt-loader / neoforge / forge）。</summary>
    public string RawLoaderKey { get; set; } = string.Empty;

    public string LoaderName => ModpackLoaders.DisplayName(Loader);

    public bool LoaderSupported => Loader is ModpackLoader.Fabric or ModpackLoader.Quilt
        or ModpackLoader.Forge or ModpackLoader.NeoForge;
}

public static class ModpackLoaders
{
    public static string DisplayName(ModpackLoader loader) => loader switch
    {
        ModpackLoader.Fabric => "Fabric",
        ModpackLoader.Quilt => "Quilt",
        ModpackLoader.NeoForge => "NeoForge",
        ModpackLoader.Forge => "Forge",
        ModpackLoader.OptiFine => "OptiFine",
        _ => "Vanilla",
    };
}

public class ModpackInstallOptions
{
    public bool InstallLoader { get; set; } = true;

    public int ParallelDownloads { get; set; } = 16;

    public int MaximumRetries { get; set; } = 2;

    public string JavaExecutable { get; set; } = string.Empty;

    /// <summary>
    /// 非空时把整合包安装为自包含实例 <c>gameDirectory/versions/{InstanceId}</c>：覆盖文件、依赖下载、
    /// 加载器版本 JSON 与客户端 JAR 都落在该实例目录内，gameDirectory 仍是 Minecraft 根目录。
    /// 为空时保持旧语义：直接把 gameDirectory 当作安装根目录。
    /// </summary>
    public string InstanceId { get; set; } = string.Empty;

    /// <summary>可选的加载器安装处理器（测试/自定义）；为空时走内置安装。请求里的 GameRoot 是安装暂存根。</summary>
    public ModpackLoaderInstallHandler? LoaderInstaller { get; set; }

    /// <summary>测试用失败注入：提交阶段替换每个文件前回调（抛出异常模拟提交中途失败）。</summary>
    internal Action<string>? BeforeCommitFileForTests { get; set; }
}

public sealed record ModpackInstallProgress(
    string Phase,
    long CompletedBytes,
    long TotalBytes,
    int CompletedFiles,
    int TotalFiles)
{
    public double Percentage
    {
        get
        {
            if (TotalBytes <= 0) return 0;
            return Math.Clamp(CompletedBytes * 100.0 / TotalBytes, 0, 100);
        }
    }
}

public class ModpackInstallResult
{
    public string DetectedFormat { get; set; } = "modrinth";

    public int InstalledFiles { get; set; }

    public int DownloadedFiles { get; set; }

    public int ReusedFiles { get; set; }

    public List<string> Errors { get; } = [];

    public List<string> Warnings { get; } = [];

    public string DeclaredMinecraftVersion { get; set; } = string.Empty;

    public string DeclaredLoaderName { get; set; } = string.Empty;

    public string DeclaredLoaderVersion { get; set; } = string.Empty;

    public bool DeclaredLoaderSupported { get; set; } = true;

    public string InstalledLoaderVersionId { get; set; } = string.Empty;

    public bool Success => Errors.Count == 0;
}

public class ModrinthBundleInstall
{
    private const int MaximumArchiveEntries = 20000;
    private const long MaximumEntryBytes = SizeLimits.BundleEntryMaximumBytes;
    private const long MaximumExtractedBytes = SizeLimits.BundleExtractedMaximumBytes;
    private const long MaximumIndexBytes = SizeLimits.BundleIndexMaximumBytes;
    private const long MaximumDownloadBytes = SizeLimits.BundleEntryMaximumBytes;
    private const int CopyBufferSize = 128 * 1024;
    private const string ServerOverridesPrefix = "server-overrides/";
    // 禁用自动重定向，交由 DownloadUrlGuard 逐跳校验，防止 302 把下载引向内网 / 元数据地址
    private static readonly HttpClient Http = new(new HttpClientHandler { AllowAutoRedirect = false }) { Timeout = TimeSpan.FromMinutes(30) };
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly (string Prefix, int Layer)[] ContentRoots =
    [
        ("overrides/", 1),
        ("client-overrides/", 2),
        (".minecraft/", 1),
    ];

    private static readonly HashSet<string> LauncherMetadataNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "modrinth.index.json", "index.json", "manifest.json", "mmc-pack.json",
        "instance.cfg", ".packignore", "icon.png",
    };

    public static async Task<ModpackInstallResult> InstallAsync(
        string mrpackPath,
        string gameDirectory,
        ModpackInstallOptions? options = null,
        IProgress<ModpackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mrpackPath))
        {
            throw new ArgumentException("mrpackPath 不能为空。", nameof(mrpackPath));
        }

        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new ArgumentException("gameDirectory 不能为空。", nameof(gameDirectory));
        }

        options ??= new ModpackInstallOptions();
        string archivePath = Path.GetFullPath(mrpackPath.Trim());
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("整合包不存在：" + archivePath, archivePath);
        }

        string gameRoot = Path.GetFullPath(gameDirectory.Trim());
        string instanceId = ResolveInstanceId(options);

        ModpackInstallResult result = new();
        await using FileStream stream = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using ZipArchive archive = new(stream, ZipArchiveMode.Read);
        if (archive.Entries.Count > MaximumArchiveEntries)
        {
            throw new InvalidOperationException($"整合包含 {archive.Entries.Count} 个条目，超过安全上限（{MaximumArchiveEntries}）。");
        }

        ZipArchiveEntry? indexEntry = FindIndexEntry(archive);
        if (indexEntry is null)
        {
            throw new InvalidOperationException("不是有效的 Modrinth 整合包（缺少 modrinth.index.json / index.json）。");
        }

        byte[] indexBytes = await ReadEntryBytesAsync(indexEntry, MaximumIndexBytes, cancellationToken).ConfigureAwait(false);
        ModrinthIndex index;
        try
        {
            index = JsonSerializer.Deserialize<ModrinthIndex>(indexBytes, JsonOptions)
                    ?? throw new InvalidOperationException("整合包索引为空。");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("整合包索引不是有效 JSON：" + e.Message, e);
        }

        ModpackRequirements? requirements = BuildRequirements(index.Dependencies);
        result.DeclaredMinecraftVersion = requirements?.MinecraftVersion ?? string.Empty;
        result.DeclaredLoaderName = requirements?.LoaderName ?? string.Empty;
        result.DeclaredLoaderVersion = requirements?.LoaderVersion ?? string.Empty;
        result.DeclaredLoaderSupported = requirements is null || requirements.LoaderSupported;

        long totalArchiveBytes = 0;
        HashSet<string> archiveNames = new(StringComparer.OrdinalIgnoreCase);
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = NormalizeEntryName(entry.FullName);
            archiveNames.Add(normalized);
            if (!normalized.EndsWith('/') && normalized.Length > 0)
            {
                totalArchiveBytes += entry.Length;
            }
        }

        // 所有解压、下载与加载器安装都先写进目标同卷的暂存目录；只有全部成功后才提交到 gameDirectory。
        // 任一环节出错都会丢弃暂存内容并恢复已覆盖的旧文件，不留下半成品，也不触碰无关文件。
        AtomicInstallTransaction? transaction = null;
        try
        {
            transaction = await AtomicInstallTransaction.BeginAsync(gameRoot, cancellationToken).ConfigureAwait(false);
            transaction.BeforeCommitFile = options.BeforeCommitFileForTests;
            string stagingRoot = transaction.StagingDirectory;
            // InstanceId 为空时内容根就是 gameDirectory；非空时是 <root>/versions/<id>（自包含实例目录）。
            // 加载器仍以 stagingRoot 为游戏根安装并显式指定实例名，因此版本 JSON/JAR 会落在同一实例目录内。
            string stagingContentRoot = ResolveContentRoot(stagingRoot, instanceId);
            string existingContentRoot = ResolveContentRoot(gameRoot, instanceId);

            long extractedBytes = 0;
            await ExtractLayeredAsync(
                archive, indexEntry, stagingContentRoot, result, archiveNames,
                totalArchiveBytes, progress, cancellationToken).ConfigureAwait(false);

            long declaredDownloadBytes = (index.Files ?? []).Where(file => file.FileSize > 0).Sum(file => file.FileSize);
            List<DependencyJob> jobs = result.Errors.Count == 0
                ? CollectDependencyJobs(index, archiveNames, existingContentRoot, stagingContentRoot, result)
                : [];
            if (jobs.Count > 0)
            {
                Report(progress, "下载依赖文件…", extractedBytes, totalArchiveBytes + declaredDownloadBytes, 0, jobs.Count);
                await DownloadDependenciesAsync(
                    jobs, options, extractedBytes, totalArchiveBytes + declaredDownloadBytes,
                    result, progress, cancellationToken).ConfigureAwait(false);
            }

            bool shouldInstallLoader = options.InstallLoader && requirements is not null
                && (requirements.Loader != ModpackLoader.Vanilla || instanceId.Length > 0);
            if (result.Errors.Count == 0 && shouldInstallLoader)
            {
                // 自包含实例即使只声明原版也必须产出 <instanceId>.json，否则实例不会被实例目录/启动器发现。
                bool loaderSupported = requirements!.LoaderSupported
                    || (instanceId.Length > 0 && requirements.Loader == ModpackLoader.Vanilla);
                if (loaderSupported)
                {
                    try
                    {
                        Report(progress, "安装加载器…", 0, 0, 0, 0);
                        result.InstalledLoaderVersionId = await InstallRequirementsAsync(
                            stagingRoot, requirements, options, instanceId, progress, cancellationToken).ConfigureAwait(false);
                        result.Warnings.Add(
                            $"已安装 {requirements.LoaderName} {requirements.LoaderVersion}（版本目录 {result.InstalledLoaderVersionId}）。");
                    }
                    catch (OperationCanceledException)
                    {
                        throw;
                    }
                    catch (Exception e)
                    {
                        result.Errors.Add($"安装加载器 {requirements.LoaderName} {requirements.LoaderVersion} 失败：{e.Message}");
                    }
                }
                else
                {
                    result.Warnings.Add(
                        $"整合包声明的加载器 {requirements.RawLoaderKey} {requirements.LoaderVersion} 暂不支持自动安装，" +
                        "文件已解压，需要手动装好加载器后再启动。");
                }
            }
            else if (result.Errors.Count == 0 && options.InstallLoader && requirements is null)
            {
                result.Warnings.Add("清单没有声明运行要求（dependencies.minecraft），未自动安装加载器。");
            }

            if (result.Errors.Count > 0)
            {
                // 收集式错误（解压/下载/加载器）与异常同等对待：整次安装回滚，已有实例保持原样。
                transaction.Rollback();
                return result;
            }

            cancellationToken.ThrowIfCancellationRequested();
            transaction.Commit();
            Report(progress, "完成", extractedBytes, totalArchiveBytes, result.InstalledFiles, archive.Entries.Count);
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

    public static async Task<ModrinthIndex> ReadIndexAsync(string mrpackPath, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(mrpackPath))
        {
            throw new ArgumentException("mrpackPath 不能为空。", nameof(mrpackPath));
        }

        string path = Path.GetFullPath(mrpackPath.Trim());
        if (!File.Exists(path))
        {
            throw new FileNotFoundException("整合包不存在：" + path, path);
        }

        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        using ZipArchive archive = new(stream, ZipArchiveMode.Read);
        ZipArchiveEntry? indexEntry = FindIndexEntry(archive);
        if (indexEntry is null)
        {
            throw new InvalidOperationException("不是有效的 Modrinth 整合包（缺少 modrinth.index.json / index.json）。");
        }

        byte[] bytes = await ReadEntryBytesAsync(indexEntry, MaximumIndexBytes, cancellationToken).ConfigureAwait(false);
        try
        {
            return JsonSerializer.Deserialize<ModrinthIndex>(bytes, JsonOptions)
                   ?? throw new InvalidOperationException("整合包索引为空。");
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("整合包索引不是有效 JSON：" + e.Message, e);
        }
    }

    public static async Task<ModpackRequirements?> ReadRequirementsAsync(
        string mrpackPath,
        CancellationToken cancellationToken = default)
    {
        ModrinthIndex index = await ReadIndexAsync(mrpackPath, cancellationToken).ConfigureAwait(false);
        return BuildRequirements(index.Dependencies);
    }

    /// <summary>Fabric/Quilt 直接写 meta profile JSON；Forge/NeoForge 下载安装器并运行 java -jar installer --installClient。</summary>
    public static async Task<string> InstallLoaderAsync(
        string gameDirectory,
        ModpackRequirements requirements,
        ModpackInstallOptions? options = null,
        IProgress<string>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(requirements);
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new ArgumentException("gameDirectory 不能为空。", nameof(gameDirectory));
        }

        string minecraftVersion = requirements.MinecraftVersion.Trim();
        string loaderVersion = requirements.LoaderVersion.Trim();
        if (minecraftVersion.Length == 0 || loaderVersion.Length == 0)
        {
            throw new InvalidOperationException("清单未声明 Minecraft 版本或加载器版本。");
        }

        string gameRoot = Path.GetFullPath(gameDirectory.Trim());
        string? instanceName = options is not null && !string.IsNullOrWhiteSpace(options.InstanceId)
            ? ResolveInstanceId(options)
            : null;
        ModLoaderKind kind = requirements.Loader switch
        {
            ModpackLoader.Fabric => ModLoaderKind.Fabric,
            ModpackLoader.Quilt => ModLoaderKind.Quilt,
            ModpackLoader.Forge => ModLoaderKind.Forge,
            ModpackLoader.NeoForge => ModLoaderKind.NeoForge,
            ModpackLoader.OptiFine => ModLoaderKind.OptiFine,
            _ => throw new InvalidOperationException($"不支持的加载器：{requirements.LoaderName}"),
        };
        if (kind == ModLoaderKind.OptiFine)
        {
            throw new InvalidOperationException("整合包暂不支持自动安装 OptiFine。");
        }

        ModLoaderVersionInfo version = ModLoaderInstaller.CreateVersion(kind, minecraftVersion, loaderVersion);
        IProgress<ModLoaderInstallProgress>? loaderProgress = progress is null
            ? null
            : new Progress<ModLoaderInstallProgress>(update =>
                progress.Report($"{update.StageName} · {update.Detail}"));

        return await ModLoaderInstaller.InstallAsync(
            version, gameRoot, instanceName, loaderProgress, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>校验可选的实例 ID；为空表示沿用旧语义（gameDirectory 即安装根）。</summary>
    internal static string ResolveInstanceId(ModpackInstallOptions options)
        => string.IsNullOrWhiteSpace(options.InstanceId)
            ? string.Empty
            : VersionLoader.ValidateVersionId(options.InstanceId);

    /// <summary>
    /// 实例内容在安装根/游戏根下的位置：InstanceId 非空时是 <c>versions/{InstanceId}</c>，否则就是根目录。
    /// 覆盖文件、依赖文件、复用校验都以此为内容根，保证它们和加载器版本目录落在同一处。
    /// </summary>
    internal static string ResolveContentRoot(string root, string instanceId)
        => instanceId.Length == 0 ? root : Path.Combine(root, "versions", instanceId);

    /// <summary>
    /// 安装整合包声明的运行环境：自包含实例模式统一由 <see cref="ModpackLoaderInstall.Default"/> 显式指定
    /// 实例名安装（Vanilla 也能生成独立的版本 JSON/JAR）；旧模式保持 Modrinth 原有安装路径；
    /// 测试通过 <see cref="ModpackInstallOptions.LoaderInstaller"/> 注入假安装器。
    /// </summary>
    internal static async Task<string> InstallRequirementsAsync(
        string stagingRoot,
        ModpackRequirements requirements,
        ModpackInstallOptions options,
        string instanceId,
        IProgress<ModpackInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        IProgress<string>? textProgress = progress is null
            ? null
            : new Progress<string>(text => progress.Report(new ModpackInstallProgress(text, 0, 0, 0, 0)));
        string instanceName = instanceId.Length > 0 ? instanceId : DefaultLoaderInstanceName(requirements);

        if (options.LoaderInstaller is { } custom)
        {
            var request = new ModpackLoaderInstallRequest(
                stagingRoot,
                instanceName,
                requirements.MinecraftVersion.Trim(),
                requirements.LoaderName,
                requirements.LoaderVersion.Trim(),
                options.JavaExecutable,
                textProgress);
            return await custom(request, cancellationToken).ConfigureAwait(false);
        }

        if (instanceId.Length == 0)
        {
            return await InstallLoaderAsync(stagingRoot, requirements, options, null, cancellationToken).ConfigureAwait(false);
        }

        return await ModpackLoaderInstall.Default(
            new ModpackLoaderInstallRequest(
                stagingRoot,
                instanceName,
                requirements.MinecraftVersion.Trim(),
                requirements.LoaderName,
                requirements.LoaderVersion.Trim(),
                options.JavaExecutable,
                textProgress),
            cancellationToken).ConfigureAwait(false);
    }

    private static string DefaultLoaderInstanceName(ModpackRequirements requirements)
    {
        string minecraftVersion = (requirements.MinecraftVersion ?? string.Empty).Trim();
        string loaderVersion = (requirements.LoaderVersion ?? string.Empty).Trim();
        return ModpackLoaderInstall.TryGetKind(requirements.LoaderName, out ModLoaderKind kind)
            ? ModLoaderInstaller.DefaultInstanceName(kind, minecraftVersion, loaderVersion)
            : loaderVersion;
    }

    private static async Task ExtractLayeredAsync(
        ZipArchive archive,
        ZipArchiveEntry indexEntry,
        string gameRoot,
        ModpackInstallResult result,
        HashSet<string> archiveNames,
        long totalArchiveBytes,
        IProgress<ModpackInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        long extractedBytes = 0;
        for (int layer = 0; layer <= 2; layer++)
        {
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string name = NormalizeEntryName(entry.FullName);
                if (name.Length == 0 || name.EndsWith('/'))
                {
                    continue;
                }

                if (string.Equals(name, NormalizeEntryName(indexEntry.FullName), StringComparison.OrdinalIgnoreCase))
                {
                    continue;
                }

                if (!name.Contains('/') && LauncherMetadataNames.Contains(name))
                {
                    continue;
                }

                (string relative, int entryLayer, bool install) = ResolveEntry(name);
                if (!install || entryLayer != layer || relative.Length == 0)
                {
                    continue;
                }

                if (entry.Length > MaximumEntryBytes)
                {
                    result.Errors.Add($"跳过 {name}：单文件超过上限（{MaximumEntryBytes >> 20} MB）。");
                    continue;
                }

                try
                {
                    string target = SafeCombine(gameRoot, relative);
                    string? directory = Path.GetDirectoryName(target);
                    if (!string.IsNullOrWhiteSpace(directory))
                    {
                        Directory.CreateDirectory(directory);
                    }

                    long written = await CopyEntryAsync(entry, target, cancellationToken).ConfigureAwait(false);
                    extractedBytes += written;
                    if (extractedBytes > MaximumExtractedBytes)
                    {
                        throw new InvalidOperationException($"累计解压字节超过安全上限（{MaximumExtractedBytes >> 20} MB），疑似压缩炸弹。");
                    }

                    result.InstalledFiles++;
                    Report(progress, "解压整合包文件…", extractedBytes, totalArchiveBytes, result.InstalledFiles, archiveNames.Count);
                }
                catch (OperationCanceledException)
                {
                    throw;
                }
                catch (Exception e)
                {
                    result.Errors.Add($"解压 {name} 失败：{e.Message}");
                }
            }
        }
    }

    private static List<DependencyJob> CollectDependencyJobs(
        ModrinthIndex index,
        HashSet<string> archiveNames,
        string gameRoot,
        string stagingRoot,
        ModpackInstallResult result)
    {
        List<DependencyJob> jobs = [];
        HashSet<string> targets = new(StringComparer.OrdinalIgnoreCase);
        foreach (ModrinthIndexFile file in index.Files ?? [])
        {
            string declaredPath = (file.Path ?? string.Empty).Replace('\\', '/').Trim();
            if (declaredPath.Length == 0)
            {
                continue;
            }

            if (file.Env is not null
                && string.Equals(file.Env.Client, "unsupported", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (IsInArchive(archiveNames, declaredPath))
            {
                continue;
            }

            string? url = (file.Downloads ?? []).FirstOrDefault(IsHttpUrl);
            if (string.IsNullOrWhiteSpace(url))
            {
                result.Errors.Add($"跳过 {declaredPath}：清单没有可用的下载地址。");
                continue;
            }

            string stagedTarget;
            string existingTarget;
            try
            {
                string relative = CleanRelativePath(declaredPath);
                stagedTarget = SafeCombine(stagingRoot, relative);
                existingTarget = SafeCombine(gameRoot, relative);
            }
            catch (Exception e)
            {
                result.Errors.Add($"跳过 {declaredPath}：{e.Message}");
                continue;
            }

            if (!targets.Add(stagedTarget))
            {
                continue;
            }

            string sha1 = GetHash(file.Hashes, "sha1");
            string sha512 = GetHash(file.Hashes, "sha512");
            bool hasDeclaredHash = IsDeclaredHashWellFormed(sha1, 40) || IsDeclaredHashWellFormed(sha512, 128);
            if (!hasDeclaredHash)
            {
                // 清单未声明有效哈希时拒绝下载并显式告警，绝不静默跳过完整性校验
                result.Errors.Add($"跳过 {declaredPath}：清单未声明有效的 sha1/sha512 哈希，无法校验完整性。");
                continue;
            }

            // 复用判定要兼顾两处：暂存目录里已有同名文件时，它才是本次将生效的内容，只按它校验；
            // 暂存区没有时，再看现有实例里已安装且哈希完全匹配的文件（不重复下载，提交时也不改动它）。
            // 按 Modrinth 规范，整合包归档内自带的文件（overrides/、client-overrides/、根目录条目等）优先于
            // files 清单的下载；即便归档文件的哈希与清单声明不同，也不能下载覆盖它——作者可能故意放了定制版本。
            if (File.Exists(stagedTarget))
            {
                if (new FileInfo(stagedTarget).Length > 0 && FileMatchesHashes(stagedTarget, sha1, sha512))
                {
                    result.ReusedFiles++;
                }
                else
                {
                    result.Warnings.Add($"整合包已自带 {declaredPath}，优先使用包内文件，跳过清单下载");
                }
                continue;
            }

            if (File.Exists(existingTarget) && new FileInfo(existingTarget).Length > 0
                && FileMatchesHashes(existingTarget, sha1, sha512))
            {
                result.ReusedFiles++;
                continue;
            }

            jobs.Add(new DependencyJob(declaredPath, url, stagedTarget, sha1, sha512, file.FileSize));
        }

        return jobs;
    }

    private static async Task DownloadDependenciesAsync(
        List<DependencyJob> jobs,
        ModpackInstallOptions options,
        long extractedBytes,
        long totalBytes,
        ModpackInstallResult result,
        IProgress<ModpackInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        object gate = new();
        long completedBytes = 0;
        int completedFiles = 0;
        int parallelism = Math.Clamp(options.ParallelDownloads, 1, 128);
        using SemaphoreSlim semaphore = new(parallelism, parallelism);

        Task[] tasks = jobs.Select(job => Task.Run(async () =>
        {
            await semaphore.WaitAsync(cancellationToken).ConfigureAwait(false);
            try
            {
                string? directory = Path.GetDirectoryName(job.TargetPath);
                if (!string.IsNullOrWhiteSpace(directory))
                {
                    Directory.CreateDirectory(directory);
                }

                Exception? lastError = null;
                for (int attempt = 0; attempt <= Math.Max(0, options.MaximumRetries); attempt++)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    string temporary = job.TargetPath + ".tmp-" + Guid.NewGuid().ToString("N");
                    try
                    {
                        await DownloadToFileAsync(
                            job.Url, temporary, null, cancellationToken,
                            job.DeclaredSize, job.Sha1, job.Sha512).ConfigureAwait(false);
                        if (!FileMatchesHashes(temporary, job.Sha1, job.Sha512))
                        {
                            throw new InvalidOperationException("哈希校验失败。");
                        }

                        File.Move(temporary, job.TargetPath, overwrite: true);
                        lock (gate)
                        {
                            completedFiles++;
                            completedBytes += job.DeclaredSize > 0 ? job.DeclaredSize : new FileInfo(job.TargetPath).Length;
                            result.DownloadedFiles++;
                            Report(progress, "下载依赖文件…",
                                extractedBytes + completedBytes,
                                totalBytes,
                                completedFiles, jobs.Count);
                        }

                        return;
                    }
                    catch (OperationCanceledException)
                    {
                        TryDelete(temporary);
                        throw;
                    }
                    catch (Exception e)
                    {
                        lastError = e;
                        TryDelete(temporary);
                    }
                }

                lock (gate)
                {
                    result.Errors.Add($"下载依赖 {job.Label} 失败：{lastError?.Message}");
                }
            }
            finally
            {
                semaphore.Release();
            }
        }, cancellationToken)).ToArray();

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    private static async Task DownloadToFileAsync(
        string url,
        string targetPath,
        IProgress<long>? progress,
        CancellationToken cancellationToken,
        long expectedSize = 0,
        string? expectedSha1 = null,
        string? expectedSha512 = null)
    {
        if (!ModrinthApiClient.IsAllowedDownloadUrl(url))
        {
            throw new InvalidOperationException($"下载地址不是允许的 HTTPS URL：{url}");
        }

        // 下载源策略决定官方 CDN 与镜像的先后；镜像只是候选，声明的大小和哈希仍然是共同约束。
        IReadOnlyList<string> sources = ModrinthApiClient.ResolveDownloadUrls(url);
        // 统一走高速下载器：逐跳 HTTPS/DNS 私网校验、大小/哈希校验、体积上限、重试与分段。
        string? sha1 = IsDeclaredHashWellFormed(expectedSha1 ?? string.Empty, 40) ? expectedSha1 : null;
        string? sha512 = IsDeclaredHashWellFormed(expectedSha512 ?? string.Empty, 128) ? expectedSha512 : null;
        long downloaded = 0;
        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                sources[0],
                targetPath,
                expectedSize > 0 ? expectedSize : 0,
                Sha1: sha1,
                FallbackUrls: sources.Count > 1 ? sources.Skip(1).ToArray() : null,
                Sha512: sha512,
                MaxBytes: MaximumDownloadBytes,
                GuardRedirects: true),
            4,
            delta => progress?.Report(Math.Max(0, Interlocked.Add(ref downloaded, delta))),
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task<long> CopyEntryAsync(ZipArchiveEntry entry, string targetPath, CancellationToken cancellationToken)
    {
        await using Stream source = entry.Open();
        await using FileStream destination = new(targetPath, FileMode.Create, FileAccess.Write, FileShare.None, CopyBufferSize, useAsync: true);
        byte[] buffer = new byte[CopyBufferSize];
        long written = 0;
        while (true)
        {
            int read = await source.ReadAsync(buffer, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            written += read;
            if (written > MaximumEntryBytes)
            {
                throw new InvalidOperationException($"条目 {entry.FullName} 实际解压大小超过单文件上限，疑似压缩炸弹。");
            }

            await destination.WriteAsync(buffer.AsMemory(0, read), cancellationToken).ConfigureAwait(false);
        }

        return written;
    }

    private static async Task<byte[]> ReadEntryBytesAsync(
        ZipArchiveEntry entry,
        long limit,
        CancellationToken cancellationToken)
    {
        if (entry.Length > limit)
        {
            throw new InvalidOperationException("整合包索引体积超过上限。");
        }

        await using Stream stream = entry.Open();
        using MemoryStream buffer = new();
        byte[] chunk = new byte[CopyBufferSize];
        long total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read <= 0)
            {
                break;
            }

            total += read;
            if (total > limit)
            {
                throw new InvalidOperationException("整合包索引体积超过上限。");
            }

            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static ZipArchiveEntry? FindIndexEntry(ZipArchive archive)
    {
        foreach (string name in new[] { "modrinth.index.json", "index.json" })
        {
            ZipArchiveEntry? entry = archive.Entries.FirstOrDefault(candidate =>
            {
                string candidateName = NormalizeEntryName(candidate.FullName);
                return !candidateName.Contains('/')
                       && string.Equals(candidateName, name, StringComparison.OrdinalIgnoreCase);
            });
            if (entry is not null)
            {
                return entry;
            }
        }

        return null;
    }

    private static ModpackRequirements? BuildRequirements(Dictionary<string, string>? dependencies)
    {
        if (dependencies is null)
        {
            return null;
        }

        string minecraft = dependencies
            .FirstOrDefault(pair => string.Equals(pair.Key, "minecraft", StringComparison.OrdinalIgnoreCase))
            .Value ?? string.Empty;
        if (string.IsNullOrWhiteSpace(minecraft))
        {
            return null;
        }

        ModpackRequirements requirements = new() { MinecraftVersion = minecraft.Trim() };
        foreach (string key in new[] { "fabric-loader", "quilt-loader", "neoforge", "forge" })
        {
            if (!dependencies.TryGetValue(key, out string? value))
            {
                continue;
            }

            requirements.RawLoaderKey = key;
            requirements.Loader = MapLoader(key);
            requirements.LoaderVersion = (value ?? string.Empty).Trim();
            return requirements;
        }

        // 大小写变体 / 未知加载器：保留原始键与版本号，供上层提示"声明了但装不了"
        foreach ((string key, string value) in dependencies)
        {
            if (string.Equals(key, "minecraft", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            requirements.RawLoaderKey = key;
            requirements.LoaderVersion = (value ?? string.Empty).Trim();
            requirements.Loader = MapLoader(key);
            break;
        }

        return requirements;
    }

    private static ModpackLoader MapLoader(string key)
    {
        return key.Trim().ToLowerInvariant() switch
        {
            "fabric-loader" or "fabric" => ModpackLoader.Fabric,
            "quilt-loader" or "quilt" => ModpackLoader.Quilt,
            "neoforge" => ModpackLoader.NeoForge,
            "forge" => ModpackLoader.Forge,
            "optifine" => ModpackLoader.OptiFine,
            _ => ModpackLoader.Vanilla,
        };
    }

    private static (string Relative, int Layer, bool Install) ResolveEntry(string name)
    {
        string normalized = NormalizeEntryName(name);
        if (normalized.StartsWith(ServerOverridesPrefix, StringComparison.OrdinalIgnoreCase))
        {
            return (string.Empty, 0, false);
        }

        foreach ((string prefix, int layer) in ContentRoots)
        {
            if (normalized.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
            {
                return (normalized[prefix.Length..], layer, true);
            }
        }

        return (normalized, 0, true);
    }

    private static bool IsInArchive(HashSet<string> archiveNames, string declaredPath)
    {
        if (archiveNames.Contains(CleanRelativePath(declaredPath)))
        {
            return true;
        }

        foreach ((string prefix, _) in ContentRoots)
        {
            if (archiveNames.Contains(CleanRelativePath(prefix + declaredPath)))
            {
                return true;
            }
        }

        return false;
    }

    private static string NormalizeEntryName(string name) => (name ?? string.Empty).Replace('\\', '/');

    private static string CleanRelativePath(string path)
    {
        string normalized = NormalizeEntryName(path).Trim();
        while (normalized.StartsWith("./", StringComparison.Ordinal))
        {
            normalized = normalized[2..];
        }

        if (normalized.Length > 0 && normalized[0] == '/')
        {
            throw new InvalidOperationException("路径不能用绝对路径：" + path);
        }

        return normalized;
    }

    private static string SafeCombine(string root, string relative)
    {
        string rootFull = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string normalized = relative.Replace('\\', '/').Replace('/', Path.DirectorySeparatorChar);
        if (Path.IsPathRooted(normalized))
        {
            throw new InvalidOperationException("路径不能用绝对路径：" + relative);
        }

        string combined = Path.GetFullPath(Path.Combine(rootFull, normalized));
        if (!string.Equals(combined, rootFull, StringComparison.OrdinalIgnoreCase)
            && !combined.StartsWith(rootFull + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidOperationException("路径越出实例目录：" + relative);
        }

        return combined;
    }

    private static bool IsHttpUrl(string? value) => ModrinthApiClient.IsAllowedDownloadUrl(value);

    private static string GetHash(Dictionary<string, string>? hashes, string algorithm)
    {
        if (hashes is null)
        {
            return string.Empty;
        }

        return hashes.TryGetValue(algorithm, out string? value) ? (value ?? string.Empty).Trim() : string.Empty;
    }

    private static bool IsDeclaredHashWellFormed(string hash, int length)
    {
        return hash.Length == length && hash.All(Uri.IsHexDigit);
    }

    private static bool FileMatchesHashes(string path, string sha1, string sha512)
    {
        bool wantSha1 = IsDeclaredHashWellFormed(sha1, 40);
        bool wantSha512 = IsDeclaredHashWellFormed(sha512, 128);
        if (!wantSha1 && !wantSha512)
        {
            // 没有可校验的声明哈希时不再静默放行
            return false;
        }

        try
        {
            using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
            using IncrementalHash sha1Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA1);
            using IncrementalHash sha512Hash = IncrementalHash.CreateHash(HashAlgorithmName.SHA512);
            byte[] buffer = new byte[CopyBufferSize];
            while (true)
            {
                int read = stream.Read(buffer, 0, buffer.Length);
                if (read <= 0)
                {
                    break;
                }

                sha1Hash.AppendData(buffer, 0, read);
                sha512Hash.AppendData(buffer, 0, read);
            }

            if (wantSha1 && !string.Equals(Convert.ToHexString(sha1Hash.GetHashAndReset()), sha1, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            return !wantSha512
                   || string.Equals(Convert.ToHexString(sha512Hash.GetHashAndReset()), sha512, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void TryDelete(string path)
    {
        // FastDownloader 失败时可能留下分段文件，必须连主临时文件一起清理。
        for (int partIndex = -1; partIndex < 8; partIndex++)
        {
            try
            {
                string candidate = partIndex < 0 ? path : path + ".part" + partIndex;
                if (File.Exists(candidate))
                {
                    File.Delete(candidate);
                }
            }
            catch (Exception)
            {
            }
        }

        FastDownloader.DeleteResumeArtifacts(path);
    }

    private static void Report(
        IProgress<ModpackInstallProgress>? progress,
        string phase,
        long completedBytes,
        long totalBytes,
        int completedFiles,
        int totalFiles)
    {
        progress?.Report(new ModpackInstallProgress(phase, completedBytes, totalBytes, completedFiles, totalFiles));
    }

    private sealed record DependencyJob(
        string Label,
        string Url,
        string TargetPath,
        string Sha1,
        string Sha512,
        long DeclaredSize);
}
