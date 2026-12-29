using System.Diagnostics;
using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Text.RegularExpressions;

using MofuCore.Config;
using MofuCore.Download;
using MofuCore.Download.Minecraft;

namespace MofuCore.Java;

/// <summary>安装目录为 {游戏目录}/runtime/{组件}/{平台}，与官方启动器一致。</summary>
public class JavaDownload
{
    public const string DefaultAllManifestUrl =
        "https://launchermeta.mojang.com/v1/products/java-runtime/2ec0cc96c44e5a76b9c8b7c39df7210883d12871/all.json";

    internal const string RuntimeFileCacheDirectoryName = ".mofu-cache";
    private const string BackupPrefix = ".mofu-backup-";
    private const string StagingPrefix = ".mofu-staging-";
    private const string MarkerFileName = ".mofu-java-runtime.json";

    private const int MaximumParallelDownloads = 8;
    private static readonly TimeSpan CacheTtl = NetworkDefaults.CacheTtl;
    private static readonly TimeSpan ProgressInterval = TimeSpan.FromMilliseconds(200);
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private static readonly object __cacheLock = new();
    private static IReadOnlyList<MojangJavaRuntime>? __cachedRuntimes;
    private static DateTimeOffset __cachedAt;

    private static readonly object InstallGatesLock = new();
    private static readonly Dictionary<string, SemaphoreSlim> InstallGates =
        new(OperatingSystem.IsWindows() ? StringComparer.OrdinalIgnoreCase : StringComparer.Ordinal);

    public static string PlatformKey
    {
        get
        {
            OSPlatform os = OperatingSystem.IsWindows()
                ? OSPlatform.Windows
                : OperatingSystem.IsMacOS() ? OSPlatform.OSX : OSPlatform.Linux;
            return TryGetPlatformKey(os, RuntimeInformation.ProcessArchitecture) ?? "unsupported";
        }
    }

    public static string PlatformDisplayName
    {
        get
        {
            string osName = OperatingSystem.IsWindows()
                ? "Windows"
                : OperatingSystem.IsMacOS() ? "macOS" : "Linux";
            string architecture = RuntimeInformation.ProcessArchitecture switch
            {
                Architecture.Arm64 => OperatingSystem.IsMacOS() ? "Apple Silicon" : "ARM64",
                Architecture.X86 => "x86",
                Architecture.X64 => "x64",
                Architecture.Arm => "ARM",
                _ => RuntimeInformation.ProcessArchitecture.ToString(),
            };
            return osName + " " + architecture;
        }
    }

    /// <summary>
    /// 把操作系统与进程架构映射为 Mojang all.json 的平台键。
    /// 只返回确实有对应运行时条目的组合；其余返回 null，避免把 x86 / ARM32 误当成 x64 下载无法执行的运行时。
    /// </summary>
    internal static string? TryGetPlatformKey(OSPlatform os, Architecture architecture)
    {
        if (os == OSPlatform.Windows)
        {
            return architecture switch
            {
                Architecture.X64 => "windows-x64",
                Architecture.X86 => "windows-x86",
                Architecture.Arm64 => "windows-arm64",
                _ => null,
            };
        }

        if (os == OSPlatform.OSX)
        {
            return architecture switch
            {
                Architecture.X64 => "mac-os",
                Architecture.Arm64 => "mac-os-arm64",
                _ => null,
            };
        }

        if (os == OSPlatform.Linux)
        {
            // Mojang 清单目前没有 linux-arm64 条目：返回该键会得到空的可用列表，
            // 比误装 x86_64 运行时（在 ARM64 上无法执行）更诚实；ARM64 应走供应商 Java。
            return architecture switch
            {
                Architecture.X64 => "linux",
                Architecture.X86 => "linux-i386",
                Architecture.Arm64 => "linux-arm64",
                _ => null,
            };
        }

        return null;
    }

    public static string GetRuntimeDirectory(string gameDirectory)
    {
        return Path.Combine(gameDirectory, "runtime");
    }

    /// <summary>
    /// 获取 Mojang 运行时清单。默认源会走 <see cref="JavaMirrorResolver"/> 候选（镜像 → 官方回退），
    /// 并写入带 ETag 复核的磁盘缓存；<paramref name="offline"/> 为 true 时只读缓存。
    /// </summary>
    public static async Task<IReadOnlyList<MojangJavaRuntime>> GetAvailableAsync(
        string? allManifestUrl = null,
        CancellationToken cancellationToken = default,
        bool offline = false)
    {
        string url = string.IsNullOrWhiteSpace(allManifestUrl) ? DefaultAllManifestUrl : allManifestUrl.Trim();
        if (string.Equals(url, DefaultAllManifestUrl, StringComparison.Ordinal) &&
            TryGetCached(out IReadOnlyList<MojangJavaRuntime>? cached))
        {
            return cached!;
        }

        List<MojangJavaRuntime> sorted;
        try
        {
            sorted = await JavaHttpCache.GetAsync(
                url,
                "runtime-all-manifest|" + url,
                ParseAllManifest,
                allowStaleOnError: true,
                cancellationToken,
                offline).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (!e.Message.StartsWith("获取 Java 运行时清单失败", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("获取 Java 运行时清单失败：" + e.Message, e);
        }

        if (string.Equals(url, DefaultAllManifestUrl, StringComparison.Ordinal))
        {
            lock (__cacheLock)
            {
                __cachedRuntimes = sorted;
                __cachedAt = DateTimeOffset.UtcNow;
            }
        }

        return sorted;
    }

    public static void InvalidateCache()
    {
        lock (__cacheLock)
        {
            __cachedRuntimes = null;
        }

        JavaDownloadCache.ClearSharedCache();
    }

    /// <summary>仅供测试：清空内存中的清单缓存，模拟应用重启后只依赖磁盘缓存 / 离线回退。</summary>
    internal static void ClearMemoryCacheForTests()
    {
        lock (__cacheLock)
        {
            __cachedRuntimes = null;
        }
    }

    public static async Task<InstalledJavaRuntime> InstallAsync(
        string component,
        string gameDirectory,
        IProgress<JavaRuntimeInstallProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await InstallCoreAsync(component, gameDirectory, offline: false, progress, cancellationToken).ConfigureAwait(false);

    /// <summary>
    /// 安装 Mojang Java 运行时；<paramref name="offline"/> 为 true 时只使用本地缓存
    /// （清单、组件清单与运行时文件缓存），完全不发起网络请求。缓存不完整时抛出异常。
    /// </summary>
    public static async Task<InstalledJavaRuntime> InstallAsync(
        string component,
        string gameDirectory,
        bool offline,
        IProgress<JavaRuntimeInstallProgress>? progress = null,
        CancellationToken cancellationToken = default) =>
        await InstallCoreAsync(component, gameDirectory, offline, progress, cancellationToken).ConfigureAwait(false);

    private static async Task<InstalledJavaRuntime> InstallCoreAsync(
        string component,
        string gameDirectory,
        bool offline,
        IProgress<JavaRuntimeInstallProgress>? progress,
        CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(component))
        {
            throw new ArgumentException("组件名不能为空。", nameof(component));
        }

        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            throw new ArgumentException("游戏目录不能为空。", nameof(gameDirectory));
        }

        IReadOnlyList<MojangJavaRuntime> available = await GetAvailableAsync(null, cancellationToken, offline).ConfigureAwait(false);
        MojangJavaRuntime? selected = available.FirstOrDefault(runtime =>
            string.Equals(runtime.Component, component.Trim(), StringComparison.OrdinalIgnoreCase));
        if (selected is null)
        {
            throw new InvalidOperationException($"当前平台没有名为 {component} 的 Java 运行时。");
        }

        // 组件名来自远端清单，会拼进本地路径；只接受安全字符，防止路径穿越。
        if (!IsSafeComponentName(selected.Component))
        {
            throw new InvalidDataException("Java 运行时清单包含非法的组件名：" + selected.Component);
        }

        string platform = PlatformKey;
        if (string.Equals(platform, "unsupported", StringComparison.Ordinal))
        {
            throw new PlatformNotSupportedException("当前平台 / 架构没有可用的 Mojang Java 运行时下载。");
        }

        RuntimeManifest manifest = await FetchManifestAsync(selected.ManifestUrl, selected.ManifestSha1, offline, cancellationToken).ConfigureAwait(false);

        // 先完整校验清单（路径、SHA-1、URL、重复项），任何一项非法都在发起下载前拒绝。
        List<RuntimeFileEntry> entries = BuildEntries(manifest);

        string runtimeBase = GetRuntimeDirectory(Path.GetFullPath(gameDirectory.Trim()));
        string componentDirectory = Path.Combine(runtimeBase, selected.Component);
        string targetDirectory = Path.Combine(componentDirectory, platform);

        long totalBytes = entries.Sum(entry => entry.Download.Size);
        int totalFiles = entries.Count;

        SemaphoreSlim installGate = GetInstallGate(componentDirectory, platform);
        await installGate.WaitAsync(cancellationToken).ConfigureAwait(false);
        try
        {
            Directory.CreateDirectory(componentDirectory);
            // 暂存目录与目标同目录，保证替换是同一卷内的原子改名；以点开头避免被已安装列表扫描到。
            string stagingRoot = Path.Combine(
                componentDirectory, $"{StagingPrefix}{platform}-{Guid.NewGuid():N}");
            Directory.CreateDirectory(stagingRoot);

            int completedFiles = 0;
            long completedBytes = 0;
            long lastReportTicks = -ProgressInterval.Ticks;
            Stopwatch stopwatch = Stopwatch.StartNew();
            object reportLock = new();

            ReportProgress(progress, "正在准备 Java 运行时", 0, totalBytes, stopwatch, 0, totalFiles);

            try
            {
                using SemaphoreSlim gate = new(MaximumParallelDownloads, MaximumParallelDownloads);
                Task[] tasks = entries.Select(entry => Task.Run(async () =>
                {
                    await gate.WaitAsync(cancellationToken).ConfigureAwait(false);
                    try
                    {
                        string stagingPath = ResolveTargetPath(stagingRoot, entry.RelativePath);
                        string existingPath = ResolveTargetPath(targetDirectory, entry.RelativePath);
                        await AcquireFileAsync(
                            entry.Download,
                            entry.RelativePath,
                            stagingPath,
                            existingPath,
                            runtimeBase,
                            cancellationToken).ConfigureAwait(false);

                        if (entry.File.Executable)
                        {
                            MarkExecutable(stagingPath);
                        }

                        Interlocked.Add(ref completedBytes, entry.Download.Size);
                        int done = Interlocked.Increment(ref completedFiles);
                        lock (reportLock)
                        {
                            long nowTicks = stopwatch.Elapsed.Ticks;
                            if (nowTicks - lastReportTicks >= ProgressInterval.Ticks || done == totalFiles)
                            {
                                lastReportTicks = nowTicks;
                                ReportProgress(
                                    progress,
                                    "正在下载 Java 运行时",
                                    Interlocked.Read(ref completedBytes),
                                    totalBytes,
                                    stopwatch,
                                    done,
                                    totalFiles);
                            }
                        }
                    }
                    finally
                    {
                        gate.Release();
                    }
                }, cancellationToken)).ToArray();

                try
                {
                    await Task.WhenAll(tasks).ConfigureAwait(false);
                }
                catch (Exception)
                {
                    // 任一下载 / 校验失败时终止整次安装；旧的运行时目录尚未被替换。
                    throw;
                }

                // 替换前确认新目录完整，避免把缺少 java 的目录换上后又破坏旧安装。
                string? stagedJava = JavaPathSearch.FindJavaExecutableInDirectory(stagingRoot);
                if (stagedJava is null)
                {
                    throw new InvalidOperationException("安装完成后未找到 java 可执行文件。");
                }

                WriteInstallMarker(
                    stagingRoot,
                    selected,
                    platform,
                    entries.Select(entry => entry.RelativePath).ToArray());

                // 旧目录先改名备份，新目录就位；就位失败则回滚备份，成功后清理备份。
                CommitStaging(componentDirectory, platform, stagingRoot, targetDirectory);
            }
            finally
            {
                TryDeleteDirectory(stagingRoot);
            }

            string? javaPath = JavaPathSearch.FindJavaExecutableInDirectory(targetDirectory);
            if (javaPath is null)
            {
                throw new InvalidOperationException("安装完成后未找到 java 可执行文件。");
            }

            JavaRuntime? runtime = await JavaPathSearch.DetectAsync(javaPath, cancellationToken).ConfigureAwait(false);
            ReportProgress(progress, "安装完成", totalBytes, totalBytes, stopwatch, totalFiles, totalFiles);

            return new InstalledJavaRuntime
            {
                DirectoryPath = targetDirectory,
                JavaExecutablePath = javaPath,
                Component = selected.Component,
                Platform = platform,
                VersionName = runtime?.VersionString ?? selected.VersionName,
                MajorVersion = runtime?.MajorVersion ?? selected.MajorVersion,
                Vendor = runtime?.Vendor ?? JavaVendor.Unknown,
            };
        }
        finally
        {
            installGate.Release();
        }
    }

    public static async Task<InstalledJavaRuntime?> InstallForMajorVersionAsync(
        int majorVersion,
        string gameDirectory,
        IProgress<JavaRuntimeInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        IReadOnlyList<MojangJavaRuntime> available = await GetAvailableAsync(null, cancellationToken).ConfigureAwait(false);
        MojangJavaRuntime? selected = available
            .Where(runtime => runtime.MajorVersion == majorVersion)
            .OrderByDescending(runtime => runtime.Released)
            .FirstOrDefault();
        return selected is null
            ? null
            : await InstallAsync(selected.Component, gameDirectory, progress, cancellationToken).ConfigureAwait(false);
    }

    public static async Task<IReadOnlyList<InstalledJavaRuntime>> GetInstalledRuntimesAsync(
        string gameDirectory,
        CancellationToken cancellationToken = default)
    {
        List<InstalledJavaRuntime> result = [];
        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            return result;
        }

        string runtimeRoot = GetRuntimeDirectory(Path.GetFullPath(gameDirectory.Trim()));
        if (!Directory.Exists(runtimeRoot))
        {
            return result;
        }

        foreach (string componentDirectory in Directory.GetDirectories(runtimeRoot))
        {
            // 跳过 .mofu-cache 以及安装 / 备份用的隐藏目录。
            if (Path.GetFileName(componentDirectory).StartsWith('.'))
            {
                continue;
            }

            foreach (string platformDirectory in Directory.GetDirectories(componentDirectory))
            {
                if (Path.GetFileName(platformDirectory).StartsWith('.'))
                {
                    continue;
                }

                cancellationToken.ThrowIfCancellationRequested();
                // 只把带有效安装标记（且标记列出的文件都在）的目录当作已安装运行时：
                // 安装中断 / 被手工拷一半 / 备份残留的目录即使碰巧有 java 可执行文件也不能算
                // 「已安装」，否则会被自动选作启动用 Java 或展示成可用运行时。
                string componentName = Path.GetFileName(componentDirectory);
                string platformName = Path.GetFileName(platformDirectory);
                if (!HasValidInstallMarker(platformDirectory, componentName, platformName))
                {
                    continue;
                }

                string? javaPath = JavaPathSearch.FindJavaExecutableInDirectory(platformDirectory);
                if (javaPath is null)
                {
                    continue;
                }

                JavaRuntime? runtime = await JavaPathSearch.DetectAsync(javaPath, cancellationToken).ConfigureAwait(false);
                result.Add(new InstalledJavaRuntime
                {
                    DirectoryPath = platformDirectory,
                    JavaExecutablePath = javaPath,
                    Component = Path.GetFileName(componentDirectory),
                    Platform = Path.GetFileName(platformDirectory),
                    VersionName = runtime?.VersionString ?? string.Empty,
                    MajorVersion = runtime?.MajorVersion,
                    Vendor = runtime?.Vendor ?? JavaVendor.Unknown,
                });
            }
        }

        return result
            .OrderByDescending(runtime => runtime.MajorVersion ?? 0)
            .ThenBy(runtime => runtime.Component, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    public static bool DeleteRuntime(string gameDirectory, string directoryPath)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory) || string.IsNullOrWhiteSpace(directoryPath))
        {
            return false;
        }

        try
        {
            string runtimeRoot = Path.GetFullPath(GetRuntimeDirectory(Path.GetFullPath(gameDirectory.Trim())))
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            string fullPath = Path.GetFullPath(directoryPath.Trim())
                .TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
            if (!fullPath.StartsWith(runtimeRoot + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            if (Directory.Exists(fullPath))
            {
                Directory.Delete(fullPath, recursive: true);
            }

            return true;
        }
        catch (Exception e)
        {
            Debug.WriteLine("[Java] 删除 Java 运行时失败: " + e.Message);
            return false;
        }
    }

    /// <summary>如 17.0.8 → 17，1.8.0_74 → 8。</summary>
    public static int? ParseMajorVersion(string? versionName)
    {
        if (string.IsNullOrWhiteSpace(versionName))
        {
            return null;
        }

        Match match = Regex.Match(versionName.Trim(), @"^(\d+)(?:\.(\d+))?");
        if (!match.Success || !int.TryParse(match.Groups[1].Value, out int major))
        {
            return null;
        }

        if (major == 1 && match.Groups[2].Success && int.TryParse(match.Groups[2].Value, out int legacyMajor))
        {
            return legacyMajor;
        }

        return major;
    }

    private static bool TryGetCached(out IReadOnlyList<MojangJavaRuntime>? runtimes)
    {
        lock (__cacheLock)
        {
            if (__cachedRuntimes is not null && DateTimeOffset.UtcNow - __cachedAt < CacheTtl)
            {
                runtimes = __cachedRuntimes;
                return true;
            }
        }

        runtimes = null;
        return false;
    }

    private static List<MojangJavaRuntime> ParseAllManifest(byte[] bytes)
    {
        Dictionary<string, Dictionary<string, List<AllManifestEntry>>>? manifest;
        try
        {
            manifest = JsonSerializer.Deserialize<Dictionary<string, Dictionary<string, List<AllManifestEntry>>>>(bytes, JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("Java 运行时清单格式错误：" + e.Message, e);
        }

        List<MojangJavaRuntime> result = [];
        if (manifest is not null && manifest.TryGetValue(PlatformKey, out Dictionary<string, List<AllManifestEntry>>? components)
            && components is not null)
        {
            foreach (KeyValuePair<string, List<AllManifestEntry>> component in components)
            {
                if (component.Value is null)
                {
                    continue;
                }

                // 同一组件可能返回多个版本条目，取发布日期最新的有效条目（旧实现只取第一个）。
                AllManifestEntry? entry = component.Value
                    .Where(item => item is not null &&
                                   item.Manifest is not null &&
                                   item.Version is not null &&
                                   !string.IsNullOrWhiteSpace(item.Manifest.Url))
                    .OrderByDescending(item => item.Version.Released)
                    .FirstOrDefault();
                if (entry is null)
                {
                    continue;
                }

                int? majorVersion = ParseMajorVersion(entry.Version.Name);
                result.Add(new MojangJavaRuntime
                {
                    Component = component.Key,
                    VersionName = entry.Version.Name,
                    Released = entry.Version.Released,
                    ManifestUrl = entry.Manifest.Url,
                    ManifestSha1 = entry.Manifest.Sha1,
                    MajorVersion = majorVersion,
                });
            }
        }

        return result
            .OrderByDescending(runtime => runtime.MajorVersion ?? 0)
            .ThenBy(runtime => runtime.Component, StringComparer.Ordinal)
            .ToList();
    }

    private static async Task<RuntimeManifest> FetchManifestAsync(
        string manifestUrl,
        string expectedSha1,
        bool offline,
        CancellationToken cancellationToken)
    {
        if (!Uri.TryCreate(manifestUrl, UriKind.Absolute, out Uri? manifestUri) ||
            !string.Equals(manifestUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
        {
            throw new InvalidDataException("Java 运行时组件清单地址必须使用 HTTPS：" + manifestUrl);
        }

        string? normalizedSha1 = JavaHash.NormalizeHex(expectedSha1, 40);
        if (normalizedSha1 is null)
        {
            throw new InvalidDataException("Java 运行时组件清单缺少有效的 SHA-1 校验值，已拒绝安装。");
        }

        try
        {
            return await JavaHttpCache.GetAsync(
                manifestUrl,
                "runtime-manifest|" + manifestUrl + "|" + normalizedSha1,
                bytes => ParseRuntimeManifest(bytes, normalizedSha1),
                allowStaleOnError: true,
                cancellationToken,
                offline).ConfigureAwait(false);
        }
        catch (InvalidOperationException e) when (e.InnerException is InvalidDataException invalidData)
        {
            // 所有候选都返回了校验不通过的清单（或只剩校验失败的缓存）：保留 InvalidDataException 语义。
            throw new InvalidDataException(invalidData.Message, invalidData);
        }
        catch (InvalidOperationException e) when (!e.Message.StartsWith("获取 Java 运行时清单失败", StringComparison.Ordinal))
        {
            throw new InvalidOperationException("获取 Java 运行时清单失败：" + e.Message, e);
        }
    }

    private static RuntimeManifest ParseRuntimeManifest(byte[] bytes, string expectedSha1)
    {
        string actual = JavaHash.Sha1Hex(bytes);
        if (!string.Equals(actual, expectedSha1, StringComparison.Ordinal))
        {
            throw new InvalidDataException("Java 运行时组件清单校验失败（SHA-1 不匹配）。");
        }

        RuntimeManifest? parsed;
        try
        {
            parsed = JsonSerializer.Deserialize<RuntimeManifest>(bytes, JsonOptions);
        }
        catch (JsonException e)
        {
            throw new InvalidOperationException("Java 运行时清单格式错误：" + e.Message, e);
        }

        if (parsed is null || parsed.Files is null)
        {
            throw new InvalidOperationException("Java 运行时清单为空或格式错误。");
        }

        return parsed;
    }

    private static List<RuntimeFileEntry> BuildEntries(RuntimeManifest manifest)
    {
        List<RuntimeFileEntry> entries = [];
        HashSet<string> seenPaths = new(StringComparer.OrdinalIgnoreCase);
        foreach (KeyValuePair<string, RuntimeFile> pair in manifest.Files)
        {
            RuntimeFile? file = pair.Value;
            if (file is null || !string.Equals(file.Type, "file", StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            RuntimeDownload? download = file.Downloads?.Raw;
            if (download is null || string.IsNullOrWhiteSpace(download.Url))
            {
                throw new InvalidDataException("Java 运行时清单缺少下载地址：" + pair.Key);
            }

            if (!Uri.TryCreate(download.Url, UriKind.Absolute, out Uri? downloadUri) ||
                !string.Equals(downloadUri.Scheme, Uri.UriSchemeHttps, StringComparison.OrdinalIgnoreCase))
            {
                throw new InvalidDataException("Java 运行时清单包含非 HTTPS 的下载地址：" + pair.Key);
            }

            string? sha1 = JavaHash.NormalizeHex(download.Sha1, 40);
            if (sha1 is null)
            {
                throw new InvalidDataException("Java 运行时清单缺少有效的 SHA-1 校验值：" + pair.Key);
            }

            if (download.Size < 0)
            {
                throw new InvalidDataException("Java 运行时清单包含非法的文件大小：" + pair.Key);
            }

            string relativePath = ValidateRelativePath(pair.Key);
            if (!seenPaths.Add(relativePath))
            {
                throw new InvalidDataException("Java 运行时清单包含重复的文件路径：" + pair.Key);
            }

            entries.Add(new RuntimeFileEntry(relativePath, file, download));
        }

        return entries;
    }

    /// <summary>
    /// 准备单个运行时文件：优先复用上一版安装中校验通过的文件，其次使用运行时文件缓存，
    /// 最后才走网络（镜像候选 + 失败回退）。任何来源进入暂存目录后都重新校验大小与 SHA-1。
    /// </summary>
    private static async Task AcquireFileAsync(
        RuntimeDownload download,
        string relativePath,
        string stagingPath,
        string existingPath,
        string runtimeBase,
        CancellationToken cancellationToken)
    {
        string expectedSha1 = JavaHash.NormalizeHex(download.Sha1, 40)
            ?? throw new InvalidDataException("Java 运行时清单缺少有效的 SHA-1 校验值：" + relativePath);
        long expectedSize = download.Size;

        // 1. 旧安装中的同路径文件（升级时避免重复下载未变化的文件）。
        if (await TryCopyVerifiedAsync(existingPath, stagingPath, expectedSize, expectedSha1, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        // 2. 运行时文件缓存 {runtime}/.mofu-cache/files/{sha1}（离线与跨版本复用）。
        string cachePath = GetRuntimeFileCachePath(runtimeBase, expectedSha1);
        if (await TryCopyVerifiedAsync(cachePath, stagingPath, expectedSize, expectedSha1, cancellationToken).ConfigureAwait(false))
        {
            return;
        }

        if (File.Exists(cachePath))
        {
            TryDeleteFile(cachePath); // 缓存损坏 / 被篡改，清掉后重下
        }

        // 3. 网络：JavaMirrorResolver 生成候选顺序，FastDownloader 负责重试 / 续传 / 逐候选切换。
        string? directory = Path.GetDirectoryName(stagingPath);
        if (!string.IsNullOrWhiteSpace(directory))
        {
            Directory.CreateDirectory(directory);
        }

        IReadOnlyList<string> candidates = JavaMirrorResolver.GetCandidates(download.Url);
        string temporaryPath = stagingPath + "." + Guid.NewGuid().ToString("N") + ".download";
        try
        {
            await FastDownloader.DownloadFileAsync(
                new FastDownloadItem(
                    candidates[0],
                    temporaryPath,
                    expectedSize,
                    Sha1: expectedSha1,
                    FallbackUrls: candidates.Count > 1 ? candidates.Skip(1).ToArray() : null),
                4,
                null,
                cancellationToken).ConfigureAwait(false);

            // 独立复核下载结果，防止下载器行为变化或磁盘异常导致坏文件进入运行时。
            if (!await MatchesFileAsync(temporaryPath, expectedSize, expectedSha1, cancellationToken).ConfigureAwait(false))
            {
                throw new InvalidDataException("Java 运行时文件校验失败（大小或 SHA-1 不匹配）：" + relativePath);
            }

            File.Move(temporaryPath, stagingPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(temporaryPath);
            for (int partIndex = 0; partIndex < 8; partIndex++)
            {
                TryDeleteFile(temporaryPath + ".part" + partIndex);
            }
        }

        // 4. 写入内容寻址缓存（失败不影响安装；缓存只保存校验通过的文件）。
        TryStoreRuntimeFileCache(stagingPath, cachePath);
    }

    private static async Task<bool> TryCopyVerifiedAsync(
        string sourcePath,
        string targetPath,
        long expectedSize,
        string expectedSha1,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(sourcePath))
        {
            return false;
        }

        try
        {
            if (expectedSize > 0 && new FileInfo(sourcePath).Length != expectedSize)
            {
                return false;
            }

            if (!await MatchesFileAsync(sourcePath, expectedSize, expectedSha1, cancellationToken).ConfigureAwait(false))
            {
                return false;
            }

            string? directory = Path.GetDirectoryName(targetPath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            await using (FileStream source = new(
                             sourcePath, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true))
            await using (FileStream destination = new(
                             targetPath, FileMode.Create, FileAccess.Write, FileShare.None, 128 * 1024, useAsync: true))
            {
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
            }

            // 复制后再校验目标文件，避免读源 / 写目标期间被外部修改。
            if (await MatchesFileAsync(targetPath, expectedSize, expectedSha1, cancellationToken).ConfigureAwait(false))
            {
                return true;
            }

            TryDeleteFile(targetPath);
            return false;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            TryDeleteFile(targetPath);
            return false;
        }
    }

    private static async Task<bool> MatchesFileAsync(
        string path,
        long expectedSize,
        string expectedSha1,
        CancellationToken cancellationToken)
    {
        if (!File.Exists(path))
        {
            return false;
        }

        if (expectedSize > 0 && new FileInfo(path).Length != expectedSize)
        {
            return false;
        }

        await using FileStream stream = new(
            path, FileMode.Open, FileAccess.Read, FileShare.Read, 128 * 1024, useAsync: true);
        string actual = Convert.ToHexString(
            await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false)).ToLowerInvariant();
        return string.Equals(actual, expectedSha1, StringComparison.Ordinal);
    }

    private static string GetRuntimeFileCachePath(string runtimeBase, string sha1) =>
        Path.Combine(runtimeBase, RuntimeFileCacheDirectoryName, "files", sha1);

    private static void TryStoreRuntimeFileCache(string sourcePath, string cachePath)
    {
        string temporaryPath = cachePath + "." + Guid.NewGuid().ToString("N") + ".tmp";
        try
        {
            string? directory = Path.GetDirectoryName(cachePath);
            if (!string.IsNullOrWhiteSpace(directory))
            {
                Directory.CreateDirectory(directory);
            }

            File.Copy(sourcePath, temporaryPath, overwrite: true);
            File.Move(temporaryPath, cachePath, overwrite: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or NotSupportedException)
        {
            // 缓存写入失败只影响下次复用，不影响本次安装
        }
        finally
        {
            TryDeleteFile(temporaryPath);
        }
    }

    private static void WriteInstallMarker(
        string stagingRoot,
        MojangJavaRuntime selected,
        string platform,
        IReadOnlyList<string> files)
    {
        RuntimeInstallMarker marker = new()
        {
            Component = selected.Component,
            Platform = platform,
            VersionName = selected.VersionName,
            ManifestUrl = selected.ManifestUrl,
            ManifestSha1 = selected.ManifestSha1,
            InstalledAtUtc = DateTimeOffset.UtcNow,
            Files = [.. files],
        };
        string json = JsonSerializer.Serialize(marker, JsonOptions);
        File.WriteAllText(Path.Combine(stagingRoot, MarkerFileName), json, new UTF8Encoding(false));
    }

    /// <summary>安装标记必须存在、可解析、组件 / 平台与目录名一致，且标记列出的每个文件都还在目录内。</summary>
    private static bool HasValidInstallMarker(string platformDirectory, string component, string platform)
    {
        try
        {
            string markerPath = Path.Combine(platformDirectory, MarkerFileName);
            if (!File.Exists(markerPath))
            {
                return false;
            }

            RuntimeInstallMarker? marker = JsonSerializer.Deserialize<RuntimeInstallMarker>(
                File.ReadAllText(markerPath, Encoding.UTF8), JsonOptions);
            if (marker is null || marker.Files is null || marker.Files.Count == 0 ||
                !string.Equals(marker.Component, component, StringComparison.OrdinalIgnoreCase) ||
                !string.Equals(marker.Platform, platform, StringComparison.OrdinalIgnoreCase))
            {
                return false;
            }

            foreach (string relativePath in marker.Files)
            {
                if (string.IsNullOrWhiteSpace(relativePath))
                {
                    return false;
                }

                string target = ResolveTargetPath(platformDirectory, relativePath);
                if (!File.Exists(target))
                {
                    return false;
                }
            }

            return true;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException
                                      or InvalidDataException or InvalidOperationException or ArgumentException
                                      or NotSupportedException)
        {
            return false;
        }
    }

    private static void CommitStaging(
        string componentDirectory,
        string platform,
        string stagingRoot,
        string targetDirectory)
    {
        string? backupDirectory = null;
        if (Directory.Exists(targetDirectory))
        {
            backupDirectory = Path.Combine(
                componentDirectory, $"{BackupPrefix}{platform}-{Guid.NewGuid():N}");
            Directory.Move(targetDirectory, backupDirectory);
        }

        try
        {
            Directory.Move(stagingRoot, targetDirectory);
        }
        catch
        {
            if (Directory.Exists(targetDirectory))
            {
                TryDeleteDirectory(targetDirectory);
            }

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

    private static SemaphoreSlim GetInstallGate(string componentDirectory, string platform)
    {
        string key = Path.GetFullPath(Path.Combine(componentDirectory, platform));
        lock (InstallGatesLock)
        {
            if (!InstallGates.TryGetValue(key, out SemaphoreSlim? gate))
            {
                gate = new SemaphoreSlim(1, 1);
                InstallGates[key] = gate;
            }

            return gate;
        }
    }

    private static bool IsSafeComponentName(string name)
    {
        if (string.IsNullOrWhiteSpace(name) || name is "." or "..")
        {
            return false;
        }

        foreach (char c in name)
        {
            if (!(char.IsAsciiLetterOrDigit(c) || c is '.' or '_' or '-'))
            {
                return false;
            }
        }

        return name[0] != '.';
    }

    private static string ValidateRelativePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath) ||
            relativePath.Contains('\\') ||
            relativePath.Contains(':') ||
            relativePath.StartsWith('/') ||
            Path.IsPathRooted(relativePath))
        {
            throw new InvalidDataException("非法的运行时文件路径：" + relativePath);
        }

        foreach (string segment in relativePath.Split('/'))
        {
            if (segment.Length == 0 || segment is "." or "..")
            {
                throw new InvalidDataException("非法的运行时文件路径：" + relativePath);
            }
        }

        return relativePath;
    }

    private static string ResolveTargetPath(string root, string relativePath)
    {
        string normalizedRoot = Path.GetFullPath(root).TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar);
        string combined = Path.GetFullPath(Path.Combine(normalizedRoot, relativePath.Replace('/', Path.DirectorySeparatorChar)));
        StringComparison comparison = OperatingSystem.IsWindows()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;
        if (!combined.StartsWith(normalizedRoot + Path.DirectorySeparatorChar, comparison))
        {
            throw new InvalidOperationException("非法的运行时文件路径：" + relativePath);
        }

        return combined;
    }

    private static void MarkExecutable(string path)
    {
        if (OperatingSystem.IsWindows())
        {
            return;
        }

        try
        {
            File.SetUnixFileMode(path,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute |
                UnixFileMode.GroupRead | UnixFileMode.GroupExecute |
                UnixFileMode.OtherRead | UnixFileMode.OtherExecute);
        }
        catch
        {
            // 权限设置失败时保持原样
        }
    }

    private static void TryDeleteFile(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void TryDeleteDirectory(string? path)
    {
        if (string.IsNullOrWhiteSpace(path))
        {
            return;
        }

        try
        {
            if (Directory.Exists(path))
            {
                Directory.Delete(path, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static void ReportProgress(
        IProgress<JavaRuntimeInstallProgress>? progress,
        string phase,
        long completedBytes,
        long totalBytes,
        Stopwatch stopwatch,
        int completedFiles,
        int totalFiles)
    {
        if (progress is null)
        {
            return;
        }

        double elapsed = stopwatch.Elapsed.TotalSeconds;
        progress.Report(new JavaRuntimeInstallProgress
        {
            Phase = phase,
            CompletedBytes = completedBytes,
            TotalBytes = totalBytes,
            FilesDone = completedFiles,
            FilesTotal = totalFiles,
            BytesPerSecond = elapsed > 0 ? (long)(completedBytes / elapsed) : 0,
        });
    }

    private sealed record RuntimeFileEntry(string RelativePath, RuntimeFile File, RuntimeDownload Download);

    private sealed class AllManifestEntry
    {
        [JsonPropertyName("manifest")] public ManifestReference Manifest { get; set; } = new();
        [JsonPropertyName("version")] public VersionReference Version { get; set; } = new();
    }

    private sealed class ManifestReference
    {
        [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
        [JsonPropertyName("sha1")] public string Sha1 { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
    }

    private sealed class VersionReference
    {
        [JsonPropertyName("name")] public string Name { get; set; } = string.Empty;
        [JsonPropertyName("released")] public DateTimeOffset Released { get; set; }
    }

    private sealed class RuntimeManifest
    {
        [JsonPropertyName("files")] public Dictionary<string, RuntimeFile> Files { get; set; } = new(StringComparer.Ordinal);
    }

    private sealed class RuntimeFile
    {
        [JsonPropertyName("type")] public string Type { get; set; } = string.Empty;
        [JsonPropertyName("executable")] public bool Executable { get; set; }
        [JsonPropertyName("downloads")] public RuntimeDownloads? Downloads { get; set; }
    }

    private sealed class RuntimeDownloads
    {
        [JsonPropertyName("raw")] public RuntimeDownload? Raw { get; set; }
    }

    private sealed class RuntimeDownload
    {
        [JsonPropertyName("url")] public string Url { get; set; } = string.Empty;
        [JsonPropertyName("sha1")] public string Sha1 { get; set; } = string.Empty;
        [JsonPropertyName("size")] public long Size { get; set; }
    }

    private sealed class RuntimeInstallMarker
    {
        [JsonPropertyName("component")] public string Component { get; set; } = string.Empty;
        [JsonPropertyName("platform")] public string Platform { get; set; } = string.Empty;
        [JsonPropertyName("versionName")] public string VersionName { get; set; } = string.Empty;
        [JsonPropertyName("manifestUrl")] public string ManifestUrl { get; set; } = string.Empty;
        [JsonPropertyName("manifestSha1")] public string ManifestSha1 { get; set; } = string.Empty;
        [JsonPropertyName("installedAtUtc")] public DateTimeOffset InstalledAtUtc { get; set; }
        [JsonPropertyName("files")] public List<string> Files { get; set; } = [];
    }
}

public class MojangJavaRuntime
{
    public string Component { get; set; } = string.Empty;

    public string VersionName { get; set; } = string.Empty;

    public DateTimeOffset Released { get; set; }

    public string ManifestUrl { get; set; } = string.Empty;

    public string ManifestSha1 { get; set; } = string.Empty;

    public int? MajorVersion { get; set; }

    public string DisplayName => MajorVersion is null ? Component : $"Java {MajorVersion}";

    public string DetailText => string.IsNullOrWhiteSpace(VersionName) ? Component : $"{VersionName} · {Component}";
}

public class JavaRuntimeInstallProgress
{
    public string Phase { get; set; } = string.Empty;

    public long CompletedBytes { get; set; }

    public long TotalBytes { get; set; }

    public long BytesPerSecond { get; set; }

    public int FilesDone { get; set; }

    public int FilesTotal { get; set; }

    public double Percent => TotalBytes > 0 ? Math.Clamp((double)CompletedBytes / TotalBytes * 100d, 0, 100) : 0;
}

public class InstalledJavaRuntime
{
    public string DirectoryPath { get; set; } = string.Empty;

    public string JavaExecutablePath { get; set; } = string.Empty;

    public string Component { get; set; } = string.Empty;

    public string Platform { get; set; } = string.Empty;

    public string VersionName { get; set; } = string.Empty;

    public int? MajorVersion { get; set; }

    public JavaVendor Vendor { get; set; } = JavaVendor.Unknown;

    public string DisplayName => MajorVersion is null ? Component : $"Java {MajorVersion}";
}
