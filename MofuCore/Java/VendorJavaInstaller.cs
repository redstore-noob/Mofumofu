using System.Diagnostics;
using System.Formats.Tar;
using System.IO.Compression;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;

using MofuCore.Download;
using MofuCore.Download.Minecraft;

namespace MofuCore.Java;

public sealed record VendorJavaProgress(
    string Phase,
    long CompletedBytes,
    long TotalBytes,
    double BytesPerSecond);

public enum VendorJavaKind
{
    /// <summary>默认，官方构建、免费商用。</summary>
    Zulu,

    /// <summary>Oracle JDK（官方直接下载不提供可信校验值，当前版本已停用该下载入口）。</summary>
    Oracle,

    /// <summary>Eclipse Temurin（Adoptium，带 SHA-256 校验）。</summary>
    Temurin
}

public sealed record VendorJavaRuntime(
    string DirectoryPath,
    string JavaExecutablePath,
    int? MajorVersion,
    VendorJavaKind? Vendor)
{
    public string DisplayName
    {
        get
        {
            var version = MajorVersion is int major ? $"JDK {major}" : "JDK";
            return Vendor is VendorJavaKind vendor ? $"{VendorDisplayName(vendor)} {version}" : $"Java {version}";
        }
    }

    public static string VendorDisplayName(VendorJavaKind vendor) => vendor switch
    {
        VendorJavaKind.Zulu => "Zulu",
        VendorJavaKind.Oracle => "Oracle",
        VendorJavaKind.Temurin => "Temurin",
        _ => vendor.ToString()
    };
}

public sealed record VendorJavaCandidate(
    VendorJavaKind Vendor,
    int MajorVersion,
    string BuildVersion,
    string DownloadUrl,
    string? Sha256,
    long SizeBytes)
{
    public string VendorName => VendorJavaRuntime.VendorDisplayName(Vendor);

    public string SizeDisplay => SizeBytes > 0 ? $"{SizeBytes / 1048576.0:0.0} MB" : "";

    public string DisplayName => $"{VendorName} JDK {MajorVersion}";

    public string DetailText
    {
        get
        {
            var build = string.IsNullOrWhiteSpace(BuildVersion) ? "latest" : BuildVersion;
            return SizeDisplay.Length > 0 ? $"{build} · {SizeDisplay}" : build;
        }
    }
}

public sealed class VendorJavaInstaller
{
    public static readonly int[] SupportedVersions = [8, 11, 17, 21, 25];

    /// <summary>Oracle JDK 官方直接下载仅支持 Java 21+（11/17 的 latest 链接返回 404，8 需登录许可）。</summary>
    public const string OracleUnsupportedMessage =
        "Oracle JDK 官方直接下载仅提供 Java 21 及以上版本，请选择 21 / 25 或改用 Zulu / Temurin。";

    /// <summary>
    /// Oracle 官方直链不公布 SHA-256 / SHA-1 等校验值；没有可信摘要的安装包无法验证完整性，
    /// 因此不再提供 Oracle 下载候选，而不是跳过校验静默安装。
    /// </summary>
    public const string OracleChecksumUnavailableMessage =
        "Oracle JDK 官方直接下载不提供可信的 SHA-256 校验值，出于完整性安全已停用 Oracle 下载；请改用 Zulu 或 Temurin，或提供带可信校验值的安装包。";

    private const string ZuluMetadataApi =
        "https://api.azul.com/metadata/v1/zulu/packages/";

    private const string AdoptiumAssetsApi =
        "https://api.adoptium.net/v3/assets/latest/{0}/hotspot";

    internal const string PackageCacheDirectoryName = ".mofu-cache";

    private readonly string _runtimeDirectory;

    public VendorJavaInstaller(string gameDirectory)
    {
        _runtimeDirectory = GetRuntimeDirectory(gameDirectory);
    }

    public static string GetRuntimeDirectory(string gameDirectory) =>
        Path.Combine(gameDirectory, "runtime");

    public static string GetPlatformDisplayName()
    {
        var os = OperatingSystem.IsWindows() ? "Windows"
            : OperatingSystem.IsMacOS() ? "macOS"
            : "Linux";
        var arch = RuntimeInformation.ProcessArchitecture switch
        {
            Architecture.Arm64 => OperatingSystem.IsMacOS() ? "Apple Silicon" : "ARM64",
            Architecture.X86 => "x86",
            Architecture.X64 => "x64",
            Architecture.Arm => "ARM",
            _ => RuntimeInformation.ProcessArchitecture.ToString(),
        };
        return $"{os} {arch}";
    }

    public static IReadOnlyList<VendorJavaRuntime> GetInstalledRuntimes(string gameDirectory)
    {
        var runtimeDirectory = GetRuntimeDirectory(gameDirectory);
        if (!Directory.Exists(runtimeDirectory))
            return [];

        var result = new List<VendorJavaRuntime>();
        foreach (var directory in Directory.EnumerateDirectories(runtimeDirectory))
        {
            // 跳过安装 / 备份 / 缓存等隐藏目录，避免把半个 JDK 或缓存目录当成已安装运行时
            if (Path.GetFileName(directory).StartsWith('.'))
                continue;
            var javaPath = FindJavaExecutable(directory);
            if (javaPath is null)
                continue;
            var version = TryGetJavaMajorVersion(javaPath);
            result.Add(new VendorJavaRuntime(
                directory, javaPath, version, ResolveVendorFromDirectory(directory)));
        }

        return result
            .OrderByDescending(runtime => runtime.MajorVersion ?? 0)
            .ToArray();
    }

    public void DeleteRuntime(string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(directoryPath))
            return;
        var fullPath = Path.GetFullPath(directoryPath);
        var runtimeRoot = Path.TrimEndingDirectorySeparator(Path.GetFullPath(_runtimeDirectory));
        if (!fullPath.StartsWith(runtimeRoot + Path.DirectorySeparatorChar,
                OperatingSystem.IsWindows() ? StringComparison.OrdinalIgnoreCase : StringComparison.Ordinal))
        {
            throw new InvalidOperationException("仅允许删除 runtime 目录内的 Java 运行时。");
        }

        if (Directory.Exists(fullPath))
            Directory.Delete(fullPath, recursive: true);
    }

    /// <summary>
    /// 查询供应商可用候选。元数据带 ETag / 磁盘缓存与离线回退；Zulu / Temurin 仅返回带有效 SHA-256 的候选。
    /// Oracle 官方直链不提供校验值，因此明确拒绝而不是返回不可验证的候选。
    /// </summary>
    public static async Task<IReadOnlyList<VendorJavaCandidate>> QueryAvailableVersionsAsync(
        VendorJavaKind vendor,
        CancellationToken cancellationToken = default)
        => await QueryAvailableVersionsAsync(vendor, offline: false, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 查询供应商可用候选；<paramref name="offline"/> 为 true 时只读磁盘缓存，绝不发起网络请求。
    /// </summary>
    public static async Task<IReadOnlyList<VendorJavaCandidate>> QueryAvailableVersionsAsync(
        VendorJavaKind vendor,
        bool offline,
        CancellationToken cancellationToken = default)
    {
        OSPlatform currentOs = OperatingSystem.IsWindows()
            ? OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
        if (!TryGetVendorPlatform(currentOs, RuntimeInformation.ProcessArchitecture, out var os, out var arch))
        {
            throw new PlatformNotSupportedException(
                $"当前平台 / 架构（{RuntimeInformation.OSDescription} / {RuntimeInformation.ProcessArchitecture}）没有可用的 {VendorJavaRuntime.VendorDisplayName(vendor)} JDK 下载。");
        }

        if (vendor == VendorJavaKind.Oracle)
        {
            throw new InvalidOperationException(OracleChecksumUnavailableMessage);
        }

        var errors = new List<Exception>();
        var tasks = SupportedVersions.Select(async version =>
        {
            try
            {
                return vendor == VendorJavaKind.Zulu
                    ? await QueryZuluCandidateAsync(version, os, arch, offline, cancellationToken).ConfigureAwait(false)
                    : await QueryTemurinCandidateAsync(version, os, arch, offline, cancellationToken).ConfigureAwait(false);
            }
            catch (Exception ex) when (!cancellationToken.IsCancellationRequested)
            {
                System.Diagnostics.Debug.WriteLine($"查询 Java {version} ({vendor}) 失败：{ex.Message}");
                if (offline)
                {
                    lock (errors)
                    {
                        errors.Add(ex);
                    }
                }

                return null;
            }
        });

        var results = await Task.WhenAll(tasks).ConfigureAwait(false);
        var candidates = results
            .Where(candidate => candidate is not null)
            .Cast<VendorJavaCandidate>()
            .OrderBy(candidate => candidate.MajorVersion)
            .ToArray();

        if (offline && candidates.Length == 0)
        {
            Exception? firstError;
            lock (errors)
            {
                firstError = errors.FirstOrDefault();
            }

            if (firstError is not null)
            {
                throw new InvalidOperationException(
                    $"离线模式下没有可用的 {VendorJavaRuntime.VendorDisplayName(vendor)} JDK 缓存。{firstError.Message}",
                    firstError);
            }
        }

        return candidates;
    }

    /// <summary>只查询指定主版本的单个供应商候选（不像全量列表一次发 5 个版本请求）。</summary>
    public static async Task<VendorJavaCandidate?> QueryCandidateAsync(
        VendorJavaKind vendor,
        int majorVersion,
        CancellationToken cancellationToken = default)
        => await QueryCandidateAsync(vendor, majorVersion, offline: false, cancellationToken).ConfigureAwait(false);

    public static async Task<VendorJavaCandidate?> QueryCandidateAsync(
        VendorJavaKind vendor,
        int majorVersion,
        bool offline,
        CancellationToken cancellationToken)
    {
        if (vendor == VendorJavaKind.Oracle)
            throw new InvalidOperationException(OracleChecksumUnavailableMessage);

        OSPlatform currentOs = OperatingSystem.IsWindows()
            ? OSPlatform.Windows
            : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
        if (!TryGetVendorPlatform(currentOs, RuntimeInformation.ProcessArchitecture, out var os, out var arch))
            return null;

        return vendor == VendorJavaKind.Zulu
            ? await QueryZuluCandidateAsync(majorVersion, os, arch, offline, cancellationToken).ConfigureAwait(false)
            : await QueryTemurinCandidateAsync(majorVersion, os, arch, offline, cancellationToken).ConfigureAwait(false);
    }

    /// <summary>
    /// 当 Mojang 官方 JRE 清单在当前平台/架构（典型如 Linux ARM64）没有对应运行时，或官方源不可达时，
    /// 依次尝试 Zulu、Temurin 的带 SHA-256 校验 JDK 包安装所需主版本；全部失败返回 null（不抛非取消异常）。
    /// </summary>
    public static async Task<VendorJavaRuntime?> TryInstallWithVendorFallbackAsync(
        int majorVersion,
        string gameDirectory,
        IProgress<VendorJavaProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        if (majorVersion <= 0 || string.IsNullOrWhiteSpace(gameDirectory)) return null;

        VendorJavaKind[] vendors = [VendorJavaKind.Zulu, VendorJavaKind.Temurin];
        VendorJavaInstaller installer = new(gameDirectory);
        foreach (VendorJavaKind vendor in vendors)
        {
            cancellationToken.ThrowIfCancellationRequested();
            try
            {
                VendorJavaCandidate? candidate = await QueryCandidateAsync(
                    vendor, majorVersion, offline: false, cancellationToken).ConfigureAwait(false);
                if (candidate is null) continue;

                VendorJavaRuntime runtime = await installer.InstallCandidateAsync(
                    candidate, progress, cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(runtime.JavaExecutablePath) &&
                    File.Exists(runtime.JavaExecutablePath))
                {
                    return runtime;
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 换下一个供应商候选；最终仍由调用方给出原始解析错误与回退失败上下文。
            }
        }

        return null;
    }

    private static async Task<VendorJavaCandidate?> QueryZuluCandidateAsync(
        int majorVersion,
        string os,
        string arch,
        bool offline,
        CancellationToken cancellationToken)
    {
        var archiveType = os == "windows" ? "zip" : "tar.gz";
        var url = $"{ZuluMetadataApi}?java_version={majorVersion}" +
                  $"&os={os}&arch={arch}&archive_type={archiveType}" +
                  $"&java_package_type=jdk&latest=true&release_status=ga&page_size=1";

        return await JavaHttpCache.GetAsync(
                url,
                "vendor-zulu|" + url,
                bytes => ParseZuluCandidate(bytes, majorVersion),
                allowStaleOnError: true,
                cancellationToken,
                offline)
            .ConfigureAwait(false);
    }

    private static VendorJavaCandidate? ParseZuluCandidate(byte[] json, int majorVersion)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array ||
            document.RootElement.GetArrayLength() == 0)
        {
            return null;
        }

        var first = document.RootElement[0];
        var downloadUrl = first.TryGetProperty("download_url", out var urlElement)
            ? urlElement.GetString()
            : null;
        if (string.IsNullOrWhiteSpace(downloadUrl))
            return null;

        // 从文件名提取实际构建版本，如 "zulu21.52.203-ca-jdk21.0.12.1-win_x64.zip" → "21.0.12.1"
        var name = first.TryGetProperty("name", out var nameElement)
            ? nameElement.GetString()
            : string.Empty;
        var buildVersion = ExtractJdkVersionFromName(name);
        // 只提供带有效 SHA-256 的候选；缺少或格式非法的摘要无法验证安装包完整性，直接忽略该候选。
        var sha256 = first.TryGetProperty("sha256_hash", out var shaElement) &&
                     shaElement.ValueKind == JsonValueKind.String
            ? JavaHash.NormalizeHex(shaElement.GetString(), 64)
            : null;
        if (sha256 is null)
            return null;
        var size = first.TryGetProperty("size", out var sizeElement) &&
                   sizeElement.TryGetInt64(out var parsedSize) && parsedSize > 0
            ? parsedSize
            : 0;
        return new VendorJavaCandidate(
            VendorJavaKind.Zulu, majorVersion, buildVersion, downloadUrl, sha256, size);
    }

    private static async Task<VendorJavaCandidate?> QueryTemurinCandidateAsync(
        int majorVersion,
        string os,
        string arch,
        bool offline,
        CancellationToken cancellationToken)
    {
        // Adoptium API 的 os 枚举是 linux/windows/mac（无 macos），需单独映射
        var adoptiumOs = os == "macos" ? "mac" : os;
        var url = string.Format(AdoptiumAssetsApi, majorVersion) +
                  $"?architecture={arch}&image_type=jdk&os={adoptiumOs}&vendor=eclipse&page_size=1";

        return await JavaHttpCache.GetAsync(
                url,
                "vendor-temurin|" + url,
                bytes => ParseTemurinCandidate(bytes, majorVersion),
                allowStaleOnError: true,
                cancellationToken,
                offline)
            .ConfigureAwait(false);
    }

    private static VendorJavaCandidate? ParseTemurinCandidate(byte[] json, int majorVersion)
    {
        using var document = JsonDocument.Parse(json);
        if (document.RootElement.ValueKind != JsonValueKind.Array ||
            document.RootElement.GetArrayLength() == 0)
        {
            return null;
        }

        var entry = document.RootElement[0];
        if (!entry.TryGetProperty("binary", out var binary) || binary.ValueKind != JsonValueKind.Object)
            return null;
        if (!binary.TryGetProperty("package", out var package) || package.ValueKind != JsonValueKind.Object)
            return null;
        var link = package.TryGetProperty("link", out var linkElement) && linkElement.ValueKind == JsonValueKind.String
            ? linkElement.GetString()
            : null;
        var checksum = package.TryGetProperty("checksum", out var checksumElement) &&
                       checksumElement.ValueKind == JsonValueKind.String
            ? JavaHash.NormalizeHex(checksumElement.GetString(), 64)
            : null;
        // 只提供带有效 SHA-256 的候选；没有可信校验值的安装包不能进入下载与安装流程。
        if (string.IsNullOrWhiteSpace(link) || checksum is null)
            return null;
        var size = package.TryGetProperty("size", out var sizeElement) &&
                   sizeElement.TryGetInt64(out var parsedSize) && parsedSize > 0
            ? parsedSize
            : 0;
        var buildVersion = binary.TryGetProperty("version", out var versionElement) &&
                           versionElement.TryGetProperty("semver", out var semverElement) &&
                           semverElement.ValueKind == JsonValueKind.String
            ? semverElement.GetString() ?? string.Empty
            : string.Empty;

        return new VendorJavaCandidate(
            VendorJavaKind.Temurin, majorVersion, buildVersion, link, checksum, size);
    }

    internal static bool TryGetVendorPlatform(
        OSPlatform os,
        Architecture architecture,
        out string osKey,
        out string archKey)
    {
        osKey = os == OSPlatform.Windows ? "windows"
            : os == OSPlatform.OSX ? "macos"
            : os == OSPlatform.Linux ? "linux"
            : string.Empty;
        archKey = architecture switch
        {
            Architecture.X64 => "x64",
            Architecture.Arm64 => "aarch64",
            _ => string.Empty,
        };
        return osKey.Length > 0 && archKey.Length > 0;
    }

    internal static string ExtractJdkVersionFromName(string? fileName)
    {
        if (string.IsNullOrWhiteSpace(fileName))
            return string.Empty;
        var marker = fileName.IndexOf("jdk", StringComparison.OrdinalIgnoreCase);
        if (marker < 0)
            return string.Empty;
        var segment = fileName[(marker + 3)..];
        var end = segment.IndexOfAny(['-', '_', '+']);
        if (end < 0)
            end = segment.Length;
        return segment[..end];
    }

    public async Task<VendorJavaRuntime> InstallCandidateAsync(
        VendorJavaCandidate candidate,
        IProgress<VendorJavaProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(candidate);

        // 安装包必须能通过 SHA-256 验证；Oracle 官方直链不公布校验值，不能静默跳过校验安装。
        var normalizedSha256 = JavaHash.NormalizeHex(candidate.Sha256, 64);
        if (normalizedSha256 is null)
        {
            throw new InvalidDataException(candidate.Vendor == VendorJavaKind.Oracle
                ? OracleChecksumUnavailableMessage
                : "Java 安装包缺少有效的 SHA-256 校验值，已拒绝安装。");
        }
        if (!Uri.TryCreate(candidate.DownloadUrl, UriKind.Absolute, out var downloadUri) ||
            downloadUri.Scheme != Uri.UriSchemeHttps)
        {
            throw new InvalidDataException("Java 安装包下载地址必须使用 HTTPS：" + candidate.DownloadUrl);
        }

        var runtimeDirectory = _runtimeDirectory;
        Directory.CreateDirectory(runtimeDirectory);
        var vendorKey = candidate.Vendor.ToString().ToLowerInvariant();
        var targetDirectory = Path.Combine(
            runtimeDirectory, $"java-{vendorKey}-{candidate.MajorVersion}");

        var vendorDisplay = candidate.VendorName;
        var extension = ResolveArchiveExtension(candidate.DownloadUrl, candidate.Vendor);
        // 下载暂存放在 runtime 目录内：与解压 / 安装目录同分区（分卷移动不受 %TEMP% 跨盘影响），
        // 也避免受限环境下无法写入系统临时目录。无论成败都会在 finally 中删除。
        var temporaryArchive = Path.Combine(
            runtimeDirectory, $".java-download-{vendorKey}-{candidate.MajorVersion}-{Guid.NewGuid():N}.{extension}");
        // 安装包按内容寻址缓存（文件名即 SHA-256），同一摘要的重复安装无需再次下载。
        var cacheDirectory = Path.Combine(runtimeDirectory, PackageCacheDirectoryName, "packages");
        var cachedArchive = Path.Combine(cacheDirectory, $"{normalizedSha256}.{extension}");
        try
        {
            string archivePath;
            if (await IsValidPackageAsync(cachedArchive, normalizedSha256, candidate.SizeBytes, cancellationToken)
                    .ConfigureAwait(false))
            {
                archivePath = cachedArchive;
                Report(progress, $"使用已缓存的 {vendorDisplay} JDK {candidate.MajorVersion}",
                    candidate.SizeBytes, candidate.SizeBytes, 0);
            }
            else
            {
                TryDeleteFile(cachedArchive);
                Report(progress, $"正在下载 {vendorDisplay} JDK {candidate.MajorVersion}", 0, candidate.SizeBytes, 0);
                await DownloadAsync(candidate.DownloadUrl, temporaryArchive, candidate.SizeBytes, normalizedSha256, progress, cancellationToken)
                    .ConfigureAwait(false);

                Report(progress, "校验文件完整性", candidate.SizeBytes, candidate.SizeBytes, 0);
                await VerifySha256Async(temporaryArchive, normalizedSha256, cancellationToken)
                    .ConfigureAwait(false);
                archivePath = temporaryArchive;
                TryStorePackageCache(temporaryArchive, cachedArchive);
            }

            // 解压到临时目录（防部分解压污染已有安装）。
            // 临时目录必须与目标同分区：Linux 的 /tmp 常为 tmpfs，Windows 的 %TEMP% 也可能与游戏目录不同盘，
            // 跨设备 Directory.Move 会直接失败，因此放在 runtimeDirectory 内。
            var extractionDirectory = Path.Combine(
                runtimeDirectory, $".java-extract-{Guid.NewGuid():N}");
            try
            {
                Directory.CreateDirectory(extractionDirectory);
                Report(progress, "正在解压", candidate.SizeBytes, candidate.SizeBytes, 0);
                await ExtractArchiveAsync(archivePath, extractionDirectory, cancellationToken)
                    .ConfigureAwait(false);

                var extractedRoot = FindJdkRoot(extractionDirectory);
                if (extractedRoot is null)
                    throw new InvalidDataException("下载的压缩包中没有找到 JDK 目录。");

                // 覆盖安装先把旧目录改名到备份位置（同一分区，运行中 java 的文件占用不影响改名），
                // 再把解压出的新目录就位；就位失败则回滚，避免先删后移在中途失败留下不可用状态。
                string? backupDirectory = null;
                if (Directory.Exists(targetDirectory))
                {
                    var runtimeParent = Path.GetDirectoryName(Path.GetFullPath(runtimeDirectory))!;
                    backupDirectory = Path.Combine(runtimeParent,
                        $".java-backup-{vendorKey}-{candidate.MajorVersion}-{Guid.NewGuid():N}");
                    Directory.Move(targetDirectory, backupDirectory);
                }

                try
                {
                    Directory.Move(extractedRoot, targetDirectory);
                }
                catch
                {
                    TryDeleteDirectory(targetDirectory);
                    if (backupDirectory is not null && !Directory.Exists(targetDirectory))
                    {
                        Directory.Move(backupDirectory, targetDirectory);
                    }
                    throw;
                }

                if (backupDirectory is not null)
                {
                    TryDeleteDirectory(backupDirectory);
                }
            }
            finally
            {
                TryDeleteDirectory(extractionDirectory);
            }

            var javaPath = FindJavaExecutable(targetDirectory)
                ?? throw new InvalidDataException("安装完成后未找到 java 可执行文件。");
            var installedVersion = TryGetJavaMajorVersion(javaPath);
            Report(progress, "安装完成", candidate.SizeBytes, candidate.SizeBytes, 0);
            return new VendorJavaRuntime(
                targetDirectory, javaPath, installedVersion, candidate.Vendor);
        }
        finally
        {
            for (int partIndex = 0; partIndex < 8; partIndex++)
                TryDeleteFile(temporaryArchive + ".part" + partIndex);
            TryDeleteFile(temporaryArchive);
        }
    }

    private static async Task<bool> IsValidPackageAsync(
        string path,
        string expectedSha256,
        long expectedSize,
        CancellationToken cancellationToken)
    {
        try
        {
            var info = new FileInfo(path);
            if (!info.Exists)
                return false;
            if (expectedSize > 0 && info.Length != expectedSize)
                return false;
            await using var stream = new FileStream(
                path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
            var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
            return string.Equals(
                Convert.ToHexStringLower(hash), expectedSha256, StringComparison.OrdinalIgnoreCase);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            return false;
        }
    }

    /// <summary>把已校验的安装包写入按摘要命名的缓存；缓存只是加速层，写入失败不影响安装。</summary>
    private static void TryStorePackageCache(string archivePath, string cachedArchive)
    {
        var tempPath = cachedArchive + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            var directory = Path.GetDirectoryName(cachedArchive);
            if (!string.IsNullOrEmpty(directory))
                Directory.CreateDirectory(directory);
            File.Copy(archivePath, tempPath, overwrite: true);
            File.Move(tempPath, cachedArchive, overwrite: true);
        }
        catch (Exception ex) when (ex is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            TryDeleteFile(tempPath);
        }
    }

    /// <summary>
    /// 安装包类型以实际下载地址为准而不是宿主系统：Zulu / Temurin 的下载链接本身带 .zip / .tar.gz，
    /// 测试夹具、镜像或跨平台下载源可能提供与宿主不同的归档格式，按宿主猜测会把 ZIP 当 tar.gz 解压。
    /// 链接没有可识别后缀时才回退到当前系统的默认格式。
    /// </summary>
    internal static string ResolveArchiveExtension(string? downloadUrl, VendorJavaKind vendor)
    {
        var fallback = OperatingSystem.IsWindows() ? "zip" : "tar.gz";
        if (string.IsNullOrWhiteSpace(downloadUrl) ||
            !Uri.TryCreate(downloadUrl, UriKind.Absolute, out var uri))
        {
            return fallback;
        }

        var path = uri.AbsolutePath;
        if (path.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
            return "zip";
        if (path.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase) ||
            path.EndsWith(".tgz", StringComparison.OrdinalIgnoreCase))
            return "tar.gz";
        return fallback;
    }

    private static async Task DownloadAsync(
        string url,
        string targetPath,
        long expectedSize,
        string expectedSha256,
        IProgress<VendorJavaProgress>? progress,
        CancellationToken cancellationToken)
    {
        long totalBytes = expectedSize > 0 ? expectedSize : 0;
        var candidates = JavaMirrorResolver.GetCandidates(url);

        long downloaded = 0;
        var stopwatch = Stopwatch.StartNew();
        void OnBytes(long delta)
        {
            long current = Interlocked.Add(ref downloaded, delta);
            if (current < 0) current = 0;
            long reported = totalBytes > 0 ? Math.Min(current, totalBytes) : current;
            double speed = stopwatch.Elapsed.TotalSeconds > 0
                ? current / stopwatch.Elapsed.TotalSeconds
                : 0;
            Report(progress, "正在下载 JDK", reported, totalBytes, speed);
        }

        await FastDownloader.DownloadFileAsync(
            new FastDownloadItem(
                candidates[0],
                targetPath,
                totalBytes,
                Sha256: expectedSha256,
                FallbackUrls: candidates.Count > 1 ? candidates.Skip(1).ToArray() : null),
            4,
            OnBytes,
            cancellationToken).ConfigureAwait(false);
    }

    private static async Task VerifySha256Async(
        string path,
        string expectedSha256,
        CancellationToken cancellationToken)
    {
        await using var stream = new FileStream(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        var hash = await SHA256.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        var actual = Convert.ToHexStringLower(hash);
        if (!string.Equals(actual, expectedSha256, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException(
                "Java 安装包校验失败（SHA-256 不匹配，文件可能损坏或被篡改）。");
        }
    }

    internal static async Task ExtractArchiveAsync(
        string archivePath,
        string destinationDirectory,
        CancellationToken cancellationToken)
    {
        var root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destinationDirectory));
        var rootPrefix = root + Path.DirectorySeparatorChar;
        var comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

        if (archivePath.EndsWith(".zip", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() =>
            {
                using var archive = ZipFile.OpenRead(archivePath);
                foreach (var entry in archive.Entries)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var destination = ResolveArchiveEntryPath(root, rootPrefix, comparison, entry.FullName);
                    // ZIP 符号链接等以 Unix 外部属性高位标记（S_IFLNK=0xA000）；非普通文件/目录一律拒绝落地
                    var unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
                    if (unixMode != 0 && unixMode != 0x8000 && unixMode != 0x4000)
                    {
                        continue;
                    }

                    if (IsDirectoryEntry(entry.FullName))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    var parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    entry.ExtractToFile(destination, false);
                    EnsureUnixExecutableMode(destination, entry.FullName, unchecked((int)((uint)entry.ExternalAttributes >> 16)));
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        else if (archivePath.EndsWith(".tar.gz", StringComparison.OrdinalIgnoreCase))
        {
            await Task.Run(() =>
            {
                using var fileStream = File.OpenRead(archivePath);
                using var gzip = new GZipStream(fileStream, CompressionMode.Decompress);
                using var reader = new TarReader(gzip);
                while (reader.GetNextEntry() is TarEntry entry)
                {
                    cancellationToken.ThrowIfCancellationRequested();

                    var destination = ResolveArchiveEntryPath(root, rootPrefix, comparison, entry.Name);
                    // 仅落地普通文件与目录；符号链接、硬链接、设备、FIFO 等全部拒绝，防止经链接写出到目标目录之外
                    if (entry.EntryType == TarEntryType.Directory || IsDirectoryEntry(entry.Name))
                    {
                        Directory.CreateDirectory(destination);
                        continue;
                    }

                    if (entry.EntryType is not (TarEntryType.RegularFile or TarEntryType.V7RegularFile))
                    {
                        continue;
                    }

                    var parent = Path.GetDirectoryName(destination);
                    if (!string.IsNullOrEmpty(parent))
                        Directory.CreateDirectory(parent);
                    entry.ExtractToFile(destination, false);
                    EnsureUnixExecutableMode(destination, entry.Name, (int)entry.Mode);
                }
            }, cancellationToken).ConfigureAwait(false);
        }
        else
        {
            throw new InvalidDataException($"不支持的安装包格式：{archivePath}");
        }

        // 解压后兜底：确认所有产物仍在目标目录内
        AssertExtractedContained(root, rootPrefix, comparison);
    }

    /// <summary>
    /// Unix 下保证 JDK 的 bin 工具（java / javac / jar 等）与 lib/jspawnhelper 具备可执行位。
    /// ZIP 条目 ExtractToFile 不恢复 Unix 权限位；tar 中少数打包器也可能漏掉脚本 +x，这里统一兜底。
    /// 普通配置文件（如 java.security）不会被加上可执行位。
    /// </summary>
    internal static void EnsureUnixExecutableMode(string destination, string entryRelativePath, int archiveUnixMode = 0)
    {
        if (OperatingSystem.IsWindows() || string.IsNullOrEmpty(destination) || !File.Exists(destination))
            return;

        string[] segments = entryRelativePath.Replace('\\', '/')
            .Split('/', StringSplitOptions.RemoveEmptyEntries);
        bool isBinTool = segments.Length >= 2 &&
                         segments[^2].Equals("bin", StringComparison.Ordinal);
        bool isJspawnHelper = segments.Length >= 1 &&
                              segments[^1].Equals("jspawnhelper", StringComparison.Ordinal);
        bool archiveExec = (archiveUnixMode & 0x49) != 0; // 八进制 0111
        if (!isBinTool && !isJspawnHelper && !archiveExec)
            return;

        try
        {
            const UnixFileMode nonExecBits =
                UnixFileMode.UserRead | UnixFileMode.UserWrite |
                UnixFileMode.GroupRead | UnixFileMode.GroupWrite |
                UnixFileMode.OtherRead | UnixFileMode.OtherWrite;
            UnixFileMode current = File.GetUnixFileMode(destination);
            UnixFileMode next = current & nonExecBits;
            next |= UnixFileMode.UserRead | UnixFileMode.UserExecute;
            if ((current & UnixFileMode.GroupRead) != 0 || archiveExec)
                next |= UnixFileMode.GroupRead | UnixFileMode.GroupExecute;
            if ((current & UnixFileMode.OtherRead) != 0 || archiveExec)
                next |= UnixFileMode.OtherRead | UnixFileMode.OtherExecute;

            if (next != current)
                File.SetUnixFileMode(destination, next);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 文件系统不支持 Unix 权限位（如 vfat 默认挂载已带执行位）时交由后续 java 启动探测判定
        }
    }

    private static string ResolveArchiveEntryPath(
        string root,
        string rootPrefix,
        StringComparison comparison,
        string entryName)
    {
        if (string.IsNullOrWhiteSpace(entryName) || entryName.Contains('\0'))
        {
            throw new InvalidDataException("压缩包含非法条目名。");
        }

        var normalized = entryName.Replace('\\', '/');
        // 显式拒绝绝对路径、盘符（含 Windows ADS）与任何 .. 上跳段
        if (normalized[0] == '/' || Path.IsPathRooted(entryName) || normalized.Contains(':'))
        {
            throw new InvalidDataException($"压缩包含绝对路径或盘符条目：{entryName}");
        }
        foreach (var segment in normalized.Split('/'))
        {
            if (segment == "..")
            {
                throw new InvalidDataException($"压缩包含目录穿越条目：{entryName}");
            }
        }

        var combined = Path.GetFullPath(Path.Combine(root, normalized.Replace('/', Path.DirectorySeparatorChar)));
        if (!combined.Equals(root, comparison) && !combined.StartsWith(rootPrefix, comparison))
        {
            throw new InvalidDataException($"压缩包条目越出目标目录：{entryName}");
        }

        return combined;
    }

    private static bool IsDirectoryEntry(string name) =>
        name.EndsWith('/') || name.EndsWith('\\');

    private static void AssertExtractedContained(
        string root,
        string rootPrefix,
        StringComparison comparison)
    {
        foreach (var path in Directory.EnumerateFileSystemEntries(root, "*", SearchOption.AllDirectories))
        {
            var full = Path.GetFullPath(path);
            if (!full.Equals(root, comparison) && !full.StartsWith(rootPrefix, comparison))
            {
                throw new InvalidDataException($"解压产物越出目标目录：{path}");
            }
        }
    }

    private static string? FindJdkRoot(string baseDirectory)
    {
        var root = FindJavaExecutable(baseDirectory);
        return root is null ? null : Directory.GetParent(root)?.Parent?.FullName;
    }

    internal static string? FindJavaExecutable(string directory)
    {
        var executableName = JavaPathSearch.JavaExecutableName;
        // 优先根目录的 bin/java：JDK 8 同时存在 <jdk>/bin/java 与 <jdk>/jre/bin/java，
        // 若先碰到 jre/bin/java，FindJdkRoot 会把 JDK 根错认成 jre/ 并丢掉顶层 bin 等目录。
        string direct = Path.Combine(directory, "bin", executableName);
        if (JavaPathSearch.IsExecutableOnPlatform(direct))
            return Path.GetFullPath(direct);

        string macHomeDirect = Path.Combine(directory, "Contents", "Home", "bin", executableName);
        if (JavaPathSearch.IsExecutableOnPlatform(macHomeDirect))
            return Path.GetFullPath(macHomeDirect);

        foreach (var candidate in Directory.EnumerateFiles(
                     directory, executableName, SearchOption.AllDirectories))
        {
            var parent = Directory.GetParent(candidate)?.Name;
            if (string.Equals(parent, "bin", StringComparison.Ordinal) &&
                JavaPathSearch.IsExecutableOnPlatform(candidate))
                return candidate;
        }
        return null;
    }

    private static VendorJavaKind? ResolveVendorFromDirectory(string directoryPath)
    {
        var name = Path.GetFileName(directoryPath);
        if (string.IsNullOrWhiteSpace(name))
            return null;
        foreach (VendorJavaKind vendor in Enum.GetValues<VendorJavaKind>())
        {
            if (name.StartsWith($"java-{vendor.ToString().ToLowerInvariant()}-",
                    StringComparison.OrdinalIgnoreCase))
            {
                return vendor;
            }
        }
        return null;
    }

    private static readonly System.Text.RegularExpressions.Regex JavaVersionPattern =
        new("version\\s+\"(?<major>\\d+)(?:\\.(?<minor>\\d+))?",
            System.Text.RegularExpressions.RegexOptions.CultureInvariant |
            System.Text.RegularExpressions.RegexOptions.IgnoreCase);

    /// <summary>先等待退出（带 3 秒超时）再读流，避免同步 ReadToEnd 永久阻塞 UI 线程。</summary>
    private static int? TryGetJavaMajorVersion(string javaExecutable)
    {
        try
        {
            var startInfo = new ProcessStartInfo
            {
                FileName = javaExecutable,
                UseShellExecute = false,
                CreateNoWindow = true,
                RedirectStandardError = true,
                RedirectStandardOutput = true
            };
            startInfo.ArgumentList.Add("-version");
            using var process = Process.Start(startInfo);
            if (process is null)
                return null;

            if (!process.WaitForExit(3000))
            {
                process.Kill(entireProcessTree: true);
                return null;
            }

            var standardError = process.StandardError.ReadToEnd();
            var standardOutput = process.StandardOutput.ReadToEnd();

            var match = JavaVersionPattern.Match($"{standardError}\n{standardOutput}");
            if (!match.Success || !int.TryParse(match.Groups["major"].Value, out var major))
                return null;
            if (major == 1 && int.TryParse(match.Groups["minor"].Value, out var legacyMajor))
                return legacyMajor;
            return major;
        }
        catch
        {
            return null;
        }
    }

    private static void Report(
        IProgress<VendorJavaProgress>? progress,
        string phase,
        long completedBytes,
        long totalBytes,
        double speed) =>
        progress?.Report(new VendorJavaProgress(
            phase, completedBytes, totalBytes, speed));

    private static void TryDeleteFile(string path)
    {
        try { if (File.Exists(path)) File.Delete(path); } catch { }
    }

    private static void TryDeleteDirectory(string path)
    {
        try { if (Directory.Exists(path)) Directory.Delete(path, recursive: true); } catch { }
    }
}
