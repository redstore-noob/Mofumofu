using System.IO.Compression;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Config;
using MofuCore.Download.Atomic;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Modrinth;

namespace MofuCore.Download.Mcbbs;

/// <summary>下载清单里缺失的 AddonFile 到指定目标（默认实现：GET <c>fileApi</c>/overrides/&lt;path&gt;）。</summary>
public delegate Task McbbsAddonFileDownloader(
    McbbsFileEntry entry,
    string url,
    string destinationPath,
    CancellationToken cancellationToken);

/// <summary>CurseFile 下载结果；<see cref="FileName"/> 为空时表示沿用清单里的 <c>fileName</c>。</summary>
public sealed record McbbsCurseDownloadResult(bool Success, string? FileName, string? Error);

/// <summary>下载清单里的 CurseFile 到实例的 mods 目录（默认实现：按 <c>url</c> 下载并写入 <c>modsDirectory</c>）。</summary>
public delegate Task<McbbsCurseDownloadResult> McbbsCurseFileDownloader(
    McbbsFileEntry entry,
    string modsDirectory,
    CancellationToken cancellationToken);

/// <summary>MCBBS 整合包（<c>mcbbs.packmeta</c> / 带 <c>addons</c> 的 <c>manifest.json</c>）导入选项。</summary>
public sealed class McbbsInstallOptions
{
    /// <summary>显式实例名；为空时按清单 <c>name</c> 自动去重（与 Minecraft 版本目录冲突也会避开）。</summary>
    public string? InstanceName { get; set; }

    /// <summary>是否按 <c>addons</c> 安装加载器（含原版）；关闭时只写入覆盖内容。</summary>
    public bool InstallLoader { get; set; } = true;

    /// <summary>校验已存在于 overrides 里的 AddonFile 的 SHA-1；不一致记为错误。</summary>
    public bool VerifyAddonHashes { get; set; } = true;

    /// <summary>是否允许下载 CurseFile（关闭后这些条目只记警告并计入 SkippedFiles）。</summary>
    public bool AllowCurseDownloads { get; set; } = true;

    public string JavaExecutable { get; set; } = string.Empty;

    /// <summary>加载器安装处理器；默认走 <see cref="ModpackLoaderInstall.Default"/>（真实安装/下载）。</summary>
    public ModpackLoaderInstallHandler LoaderInstaller { get; set; } = ModpackLoaderInstall.Default;

    /// <summary>AddonFile 补齐下载器；为空时用默认 HTTP 实现（<see cref="HttpHandler"/> 可注入测试桩）。</summary>
    public McbbsAddonFileDownloader? AddonFileDownloader { get; set; }

    /// <summary>CurseFile 下载器；为空时用默认 HTTP 实现（<see cref="HttpHandler"/> 可注入测试桩）。</summary>
    public McbbsCurseFileDownloader? CurseFileDownloader { get; set; }

    /// <summary>默认 HTTP 下载使用的消息处理器（测试可替换，避免真实网络）。</summary>
    public HttpMessageHandler? HttpHandler { get; set; }

    public Action<string>? Log { get; set; }
}

/// <summary>
/// MCBBS 整合包本地导入（对齐 HMCL <c>McbbsModpackProvider</c> / <c>McbbsModpackLocalInstallTask</c> /
/// <c>McbbsModpackCompletionTask</c> 的关键语义）：
/// 定位根（或唯一顶层目录）的 <c>mcbbs.packmeta</c>（否则 <c>manifest.json</c>），解压 <c>overrides/</c> 到版本目录，
/// 按 <c>addons</c> 安装加载器，再按 <c>files</c> 校验/补齐 AddonFile、下载 CurseFile 到 <c>mods/</c>，
/// 最后把 <c>launchInfo</c> 写进实例的 <c>java_config.yaml</c>。
/// </summary>
public static class McbbsModpackInstall
{
    private const string OverridesPrefix = "overrides/";
    private const string ModsDirectoryName = "mods";
    private const int MinMemoryFloorMb = 256;
    private const int MaxMemoryCeilingMb = 1048576;

    public static async Task<ModpackFormatInstallResult> InstallAsync(
        string archivePath,
        string gameDirectory,
        McbbsInstallOptions? options = null,
        IProgress<ModpackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        options ??= new McbbsInstallOptions();
        if (!File.Exists(archivePath)) throw new FileNotFoundException("找不到整合包文件。", archivePath);

        string gameRoot = Path.GetFullPath(gameDirectory);
        string versionsRoot = Path.Combine(gameRoot, "versions");
        Directory.CreateDirectory(versionsRoot);

        int totalSteps = 1;
        int completedSteps = 0;
        void Report(string phase) =>
            progress?.Report(new ModpackInstallProgress(phase, 0, 0, Math.Min(completedSteps, totalSteps), totalSteps));

        await using FileStream archiveStream = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        // 1. 定位清单与根前缀（唯一顶层目录写法）。
        (string prefix, ZipArchiveEntry manifestEntry, bool isPackMeta) = LocateManifest(archive);
        string manifestJson = await ReadEntryTextAsync(manifestEntry, cancellationToken).ConfigureAwait(false);
        McbbsManifest manifest;
        try
        {
            manifest = McbbsManifest.Parse(manifestJson);
        }
        catch (Exception parseError) when (parseError is InvalidDataException or JsonException or FormatException)
        {
            string sourceName = isPackMeta ? McbbsManifest.PackMetaEntryName : McbbsManifest.CurseManifestEntryName;
            throw new InvalidDataException($"MCBBS 整合包清单 {sourceName} 无效：{parseError.Message}", parseError);
        }

        // 2. 先校验整个压缩包的条目路径（含不参与提取的条目），再做任何落盘。
        var overrideEntries = new List<(ZipArchiveEntry Entry, string PayloadPath)>();
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!ArchivePathSafety.TryNormalizeZipEntryName(entry.FullName, out string normalized, out bool isDirectory))
            {
                throw new InvalidDataException($"压缩包包含不安全的路径：{entry.FullName}");
            }
            if (isDirectory) continue;
            if (prefix.Length > 0 && !normalized.StartsWith(prefix, StringComparison.Ordinal)) continue;
            string relative = normalized[prefix.Length..];
            if (!relative.StartsWith(OverridesPrefix, StringComparison.OrdinalIgnoreCase)) continue;
            string payloadPath = relative[OverridesPrefix.Length..];
            if (payloadPath.Length == 0) continue;
            if (!ArchivePathSafety.TryNormalizeRelativePath(payloadPath, out string canonical) ||
                !string.Equals(canonical, payloadPath, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"压缩包包含不安全的路径：{entry.FullName}");
            }
            overrideEntries.Add((entry, payloadPath));
        }

        totalSteps = 1 + overrideEntries.Count + manifest.Files.Count + 2;

        // 3. 决定实例名（自动去重，不覆盖已有实例；显式指定同名实例时写入已有目录）。
        string instanceName;
        if (!string.IsNullOrWhiteSpace(options.InstanceName))
        {
            instanceName = ArchivePathSafety.SanitizeInstanceName(options.InstanceName, "mcbbs-modpack");
        }
        else
        {
            string baseName = !string.IsNullOrWhiteSpace(manifest.Name)
                ? manifest.Name
                : Path.GetFileNameWithoutExtension(archivePath);
            string desired = ArchivePathSafety.SanitizeInstanceName(baseName, "mcbbs-modpack");
            instanceName = ArchivePathSafety.EnsureUniqueInstanceName(gameRoot, desired, reservedVersionId: manifest.GameVersion);
        }

        string finalDirectory = Path.Combine(versionsRoot, instanceName);
        bool instanceExisted = Directory.Exists(finalDirectory);
        string stagingRoot = Path.Combine(versionsRoot, ".mofu-mcbbs-" + Guid.NewGuid().ToString("N"));

        using HttpClient? defaultClient = options.AddonFileDownloader is null || options.CurseFileDownloader is null
            ? CreateClient(options.HttpHandler)
            : null;

        ModpackFormatInstallResult result = new()
        {
            DetectedFormat = "mcbbs",
            InstanceName = instanceName,
            MinecraftVersion = manifest.GameVersion,
            LoaderName = ModpackLoaderInstall.Vanilla,
            LoaderVersion = string.Empty,
        };

        if (manifest.Libraries.Count > 0)
        {
            // 清单的 libraries 是加载器/核心库补丁；Mofu 当前不安装自定义库，必须显式告警而不是静默丢弃。
            IEnumerable<string> shown = manifest.Libraries.Where(item => !string.IsNullOrWhiteSpace(item)).Take(8);
            string suffix = manifest.Libraries.Count > 8 ? " 等" : string.Empty;
            result.Warnings.Add(
                $"清单声明了 {manifest.Libraries.Count} 个自定义库（libraries），Mofu 不会自动安装：{string.Join("、", shown)}{suffix}。缺少这些库可能导致游戏无法启动。");
        }

        bool payloadCommitted = false;
        try
        {
            Report("解压整合包");
            Directory.CreateDirectory(stagingRoot);
            foreach ((ZipArchiveEntry entry, string payloadPath) in overrideEntries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = ArchivePathSafety.ResolveUnder(stagingRoot, payloadPath);
                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await using Stream source = entry.Open();
                await using FileStream destination = new(target, FileMode.Create, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                completedSteps++;
                Report("解压整合包");
            }

            // 4. 处理清单 files：AddonFile 校验/补齐；CurseFile 下载到 mods/。
            var overrideSet = new HashSet<string>(overrideEntries.Select(item => item.PayloadPath), StringComparer.OrdinalIgnoreCase);
            var installed = new HashSet<string>(overrideSet, StringComparer.OrdinalIgnoreCase);
            string modsDirectory = Path.Combine(stagingRoot, ModsDirectoryName);
            string? fileApi = NormalizeFileApi(manifest.FileApi);

            foreach (McbbsFileEntry file in manifest.Files)
            {
                cancellationToken.ThrowIfCancellationRequested();
                switch (file.Kind)
                {
                    case McbbsFileKind.Addon:
                        await ProcessAddonFileAsync(
                            file, stagingRoot, installed, fileApi,
                            options, defaultClient, result, cancellationToken).ConfigureAwait(false);
                        break;
                    case McbbsFileKind.Curse:
                        await ProcessCurseFileAsync(
                            file, modsDirectory, installed, options, defaultClient, result, cancellationToken).ConfigureAwait(false);
                        break;
                    default:
                        result.Warnings.Add($"跳过未知类型的清单文件（type={file.RawType}）。");
                        result.SkippedFiles++;
                        break;
                }
                completedSteps++;
                Report("下载缺失文件");
            }

            // 5. 确定要安装的加载器（取 addons 里第一个可识别的加载器；不支持/缺版本的给出警告）。
            (string loaderName, string loaderVersion) = ResolveLoader(manifest, result);
            result.LoaderName = loaderName;
            result.LoaderVersion = loaderVersion;

            string mcVersion = manifest.GameVersion;
            if (options.InstallLoader)
            {
                Report("安装加载器");
                if (loaderName != ModpackLoaderInstall.Vanilla && !ModpackLoaderInstall.IsSupported(loaderName))
                {
                    throw new InvalidOperationException(
                        $"暂不支持自动安装 {loaderName} 加载器，无法导入该整合包（Minecraft {mcVersion}）。");
                }
                if (loaderName != ModpackLoaderInstall.Vanilla && string.IsNullOrWhiteSpace(loaderVersion))
                {
                    throw new InvalidOperationException($"整合包清单未提供 {loaderName} 加载器版本。");
                }

                string installedId = await options.LoaderInstaller(
                    new ModpackLoaderInstallRequest(
                        gameRoot,
                        instanceName,
                        mcVersion,
                        loaderName,
                        loaderVersion,
                        options.JavaExecutable,
                        null),
                    cancellationToken).ConfigureAwait(false);
                if (!string.IsNullOrWhiteSpace(installedId) &&
                    !string.Equals(installedId, instanceName, StringComparison.Ordinal))
                {
                    result.Warnings.Add($"加载器安装返回的实例 ID（{installedId}）与预期（{instanceName}）不一致。");
                }
                result.InstalledFiles = CountFiles(stagingRoot);
            }
            else
            {
                result.Warnings.Add("已按选项跳过加载器安装，实例将只包含覆盖文件。");
                result.InstalledFiles = CountFiles(stagingRoot);
            }

            // 6. 把暂存的覆盖内容经原子事务合并进最终实例目录：先写入同卷事务暂存目录并做冲突/越界预检，
            // 任一文件替换失败都会恢复已被覆盖的旧文件、删除本次新增内容，避免已有实例停在半覆盖状态。
            // 事务开始前目标目录已有内容（已有实例或加载器刚写出的版本目录）会保留，事务只回滚自己改动的部分。
            Report("写入实例");
            using (AtomicInstallTransaction merge = await AtomicInstallTransaction.BeginAsync(finalDirectory, cancellationToken).ConfigureAwait(false))
            {
                CopyDirectory(stagingRoot, merge.StagingDirectory);
                cancellationToken.ThrowIfCancellationRequested();
                merge.Commit();
            }
            payloadCommitted = true;
            completedSteps++;
            Report("写入实例");

            // 7. launchInfo → java_config.yaml（minMemory / launchArgument / javaArgument）。
            ApplyJavaConfig(finalDirectory, manifest, result);
            options.Log?.Invoke($"MCBBS 整合包已导入为实例 {instanceName}（Minecraft {mcVersion}，{loaderName}）。");
            return result;
        }
        catch (Exception)
        {
            // 包括取消在内：新实例若已由加载器建出目录但载荷尚未提交成功，整目录清理，避免留下不完整实例。
            if (!payloadCommitted && !instanceExisted)
            {
                TryDeleteDirectory(finalDirectory);
            }
            throw;
        }
        finally
        {
            TryDeleteDirectory(stagingRoot);
        }
    }

    private static async Task ProcessAddonFileAsync(
        McbbsFileEntry file,
        string stagingRoot,
        HashSet<string> installed,
        string? fileApi,
        McbbsInstallOptions options,
        HttpClient? defaultClient,
        ModpackFormatInstallResult result,
        CancellationToken cancellationToken)
    {
        if (!ArchivePathSafety.TryNormalizeRelativePath(file.Path, out string relativePath))
        {
            result.Errors.Add($"清单里的 AddonFile 路径不安全，已跳过：{file.Path}");
            result.SkippedFiles++;
            return;
        }
        string target = ArchivePathSafety.ResolveUnder(stagingRoot, relativePath);
        if (File.Exists(target))
        {
            // overrides 已自带该文件：按需校验 SHA-1。
            if (options.VerifyAddonHashes && !string.IsNullOrWhiteSpace(file.Hash))
            {
                string actual = await ComputeSha1Async(target, cancellationToken).ConfigureAwait(false);
                string expected = McbbsManifest.NormalizeHash(file.Hash) ?? string.Empty;
                if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
                {
                    result.Errors.Add($"AddonFile 校验失败：{relativePath}（期望 SHA-1 {expected}，实际 {actual}）");
                }
            }
            return;
        }

        if (fileApi is null)
        {
            result.Warnings.Add($"清单声明的 AddonFile 不在 overrides 中，且清单未提供 fileApi，无法补齐：{relativePath}");
            result.SkippedFiles++;
            return;
        }

        if (!Uri.TryCreate($"{fileApi}/overrides/{EscapePathSegments(relativePath)}", UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            result.Errors.Add($"AddonFile 下载地址无效，无法补齐：{relativePath}");
            result.SkippedFiles++;
            return;
        }

        string url = uri.AbsoluteUri;
        try
        {
            if (options.AddonFileDownloader is not null)
            {
                await options.AddonFileDownloader(file, url, target, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                await DownloadToFileAsync(defaultClient!, url, target, cancellationToken).ConfigureAwait(false);
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception downloadError)
        {
            result.Errors.Add($"AddonFile 下载失败：{relativePath}（{downloadError.Message}）");
            result.SkippedFiles++;
            return;
        }

        if (!File.Exists(target))
        {
            result.Errors.Add($"AddonFile 下载后文件不存在：{relativePath}");
            result.SkippedFiles++;
            return;
        }

        if (options.VerifyAddonHashes && !string.IsNullOrWhiteSpace(file.Hash))
        {
            string actual = await ComputeSha1Async(target, cancellationToken).ConfigureAwait(false);
            string expected = McbbsManifest.NormalizeHash(file.Hash) ?? string.Empty;
            if (!string.Equals(actual, expected, StringComparison.OrdinalIgnoreCase))
            {
                TryDeleteFile(target);
                result.Errors.Add($"AddonFile 校验失败：{relativePath}（期望 SHA-1 {expected}，实际 {actual}），已删除下载的文件");
                result.SkippedFiles++;
                return;
            }
        }

        if (installed.Add(relativePath))
        {
            result.DownloadedFiles++;
        }
    }

    private static async Task ProcessCurseFileAsync(
        McbbsFileEntry file,
        string modsDirectory,
        HashSet<string> installed,
        McbbsInstallOptions options,
        HttpClient? defaultClient,
        ModpackFormatInstallResult result,
        CancellationToken cancellationToken)
    {
        if (!options.AllowCurseDownloads)
        {
            result.Warnings.Add(
                $"已跳过 CurseForge 文件 {DescribeCurse(file)}：当前未启用第三方下载。");
            result.SkippedFiles++;
            return;
        }

        string? declaredName = string.IsNullOrWhiteSpace(file.FileName) ? null : file.FileName!.Trim();
        string? existingPath = declaredName is not null && ArchivePathSafety.TryNormalizeRelativePath(declaredName, out string normalizedName) &&
                               !normalizedName.Contains('/')
            ? Path.Combine(modsDirectory, normalizedName)
            : null;
        if (existingPath is not null && File.Exists(existingPath) && !file.Force)
        {
            // overrides 里已经带了同名 mod，且清单不强制覆盖：保留本地版本。
            result.ReusedFiles++;
            return;
        }

        try
        {
            if (existingPath is not null && file.Force)
            {
                // 覆盖时先移除旧文件，失败也不会留下混合状态。
                TryDeleteFile(existingPath);
            }
            McbbsCurseDownloadResult downloadResult;
            if (options.CurseFileDownloader is not null)
            {
                downloadResult = await options.CurseFileDownloader(file, modsDirectory, cancellationToken).ConfigureAwait(false);
            }
            else
            {
                downloadResult = await DownloadCurseFileAsync(defaultClient!, file, modsDirectory, declaredName, cancellationToken).ConfigureAwait(false);
            }

            if (!downloadResult.Success)
            {
                result.Errors.Add($"CurseForge 文件下载失败：{DescribeCurse(file)}（{downloadResult.Error ?? "未知错误"}）");
                result.SkippedFiles++;
                return;
            }

            string? finalName = string.IsNullOrWhiteSpace(downloadResult.FileName) ? declaredName : downloadResult.FileName!.Trim();
            if (finalName is null ||
                !ArchivePathSafety.TryNormalizeRelativePath(finalName, out string safeName) ||
                safeName.Contains('/'))
            {
                result.Errors.Add($"CurseForge 文件下载后无法确定安全的文件名：{DescribeCurse(file)}");
                result.SkippedFiles++;
                return;
            }

            string destination = Path.Combine(modsDirectory, safeName);
            if (!File.Exists(destination))
            {
                // 有些下载器会把名字写进文件名参数；找不到就报错，避免误报成功。
                result.Errors.Add($"CurseForge 下载器未写出预期的文件：mods/{safeName}（{DescribeCurse(file)}）");
                result.SkippedFiles++;
                return;
            }
            if (installed.Add("mods/" + safeName))
            {
                result.DownloadedFiles++;
            }
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception downloadError)
        {
            result.Errors.Add($"CurseForge 文件下载失败：{DescribeCurse(file)}（{downloadError.Message}）");
            result.SkippedFiles++;
        }
    }

    private static string DescribeCurse(McbbsFileEntry file)
    {
        string name = string.IsNullOrWhiteSpace(file.FileName) ? "未指定文件名" : file.FileName!.Trim();
        return $"{name}（projectID {file.ProjectId} / fileID {file.FileId}）";
    }

    private static (string LoaderName, string LoaderVersion) ResolveLoader(McbbsManifest manifest, ModpackFormatInstallResult result)
    {
        string? unsupportedName = null;
        string? unsupportedVersion = null;
        foreach (McbbsAddon addon in manifest.LoaderAddons)
        {
            string name = ModpackLoaderInstall.NormalizeName(addon.Id);
            if (name == ModpackLoaderInstall.Vanilla) continue;
            string version = (addon.Version ?? string.Empty).Trim();
            if (!ModpackLoaderInstall.IsSupported(name))
            {
                // HMCL 也会忽略不认识的 addon；记录警告后尝试其它加载器，全部不认识则报错。
                unsupportedName ??= addon.Id;
                unsupportedVersion ??= version;
                continue;
            }
            return (name, version);
        }
        if (unsupportedName is not null)
        {
            result.Warnings.Add($"清单包含暂不支持的加载器 addon：{unsupportedName} {unsupportedVersion}".Trim());
            throw new InvalidOperationException(
                $"暂不支持整合包声明的加载器：{unsupportedName}（Minecraft {manifest.GameVersion}）。");
        }
        return (ModpackLoaderInstall.Vanilla, string.Empty);
    }

    private static void ApplyJavaConfig(string instanceDirectory, McbbsManifest manifest, ModpackFormatInstallResult result)
    {
        McbbsLaunchInfo info = manifest.LaunchInfo ?? new McbbsLaunchInfo();
        var config = new InstanceJavaConfig();
        bool hasValue = false;

        if (info.MinMemory > 0)
        {
            GlobalLaunchSettings global = YamlRead.LoadGlobalLaunchSettings();
            int minMemory = Math.Clamp(info.MinMemory, MinMemoryFloorMb, MaxMemoryCeilingMb);
            // Mofu 只有在手动内存或设置了 MaxMemoryMB 时才采用实例 MinMemoryMB；
            // 为了让 MCBBS 的 minMemory 真正生效，显式关闭自动内存并把上限抬到不低于 minMemory。
            int globalMax = global.MaximumMemoryMb > 0 ? global.MaximumMemoryMb : 4096;
            int maxMemory = Math.Clamp(Math.Max(globalMax, minMemory), minMemory, MaxMemoryCeilingMb);
            config.AutomaticMemory = false;
            config.MinMemoryMB = minMemory;
            config.MaxMemoryMB = maxMemory;
            hasValue = true;
        }

        List<string> gameArguments = info.LaunchArguments
            .Where(argument => !string.IsNullOrWhiteSpace(argument))
            .ToList();
        if (gameArguments.Count > 0)
        {
            config.AdditionalGameArguments = gameArguments;
            hasValue = true;
        }

        List<string> javaArguments = info.JavaArguments
            .Where(argument => !string.IsNullOrWhiteSpace(argument))
            .ToList();
        if (javaArguments.Count > 0)
        {
            config.AdditionalJvmArguments = javaArguments;
            hasValue = true;
        }

        if (!hasValue) return;
        try
        {
            if (!YamlRead.SaveInstanceJavaConfig(instanceDirectory, config))
            {
                result.Warnings.Add("未能写入实例的 java_config.yaml（launchInfo 未生效）。");
            }
        }
        catch (Exception error)
        {
            result.Warnings.Add($"写入实例的 java_config.yaml 失败：{error.Message}");
        }
    }

    private static (string Prefix, ZipArchiveEntry Entry, bool IsPackMeta) LocateManifest(ZipArchive archive)
    {
        List<(string Normalized, ZipArchiveEntry Entry)> files = [];
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!ArchivePathSafety.TryNormalizeZipEntryName(entry.FullName, out string normalized, out bool isDirectory))
            {
                throw new InvalidDataException($"压缩包包含不安全的路径：{entry.FullName}");
            }
            if (isDirectory) continue;
            files.Add((normalized, entry));
        }

        static (string Prefix, ZipArchiveEntry Entry, bool IsPackMeta)? TryPick(
            List<(string Normalized, ZipArchiveEntry Entry)> files, string fileName, bool isPackMeta)
        {
            // 优先根目录，其次唯一顶层目录（<top>/<fileName>）。
            foreach ((string normalized, ZipArchiveEntry entry) in files)
            {
                if (string.Equals(normalized, fileName, StringComparison.OrdinalIgnoreCase))
                {
                    return (string.Empty, entry, isPackMeta);
                }
            }
            foreach ((string normalized, ZipArchiveEntry entry) in files)
            {
                int slash = normalized.IndexOf('/');
                if (slash <= 0 || slash == normalized.Length - 1) continue;
                if (!string.Equals(normalized[(slash + 1)..], fileName, StringComparison.OrdinalIgnoreCase)) continue;
                string prefix = normalized[..(slash + 1)];
                // 顶层目录写法要求压缩包只有一个顶层目录，避免误把子目录里的 manifest 当成整合包清单。
                bool singleTop = true;
                foreach ((string other, _) in files)
                {
                    if (string.Equals(other, prefix[..^1], StringComparison.OrdinalIgnoreCase)) continue;
                    if (!other.StartsWith(prefix, StringComparison.Ordinal)) { singleTop = false; break; }
                }
                if (singleTop) return (prefix, entry, isPackMeta);
            }
            return null;
        }

        var packMeta = TryPick(files, McbbsManifest.PackMetaEntryName, isPackMeta: true);
        if (packMeta is not null) return packMeta.Value;
        var curseManifest = TryPick(files, McbbsManifest.CurseManifestEntryName, isPackMeta: false);
        if (curseManifest is not null) return curseManifest.Value;
        throw new InvalidDataException(
            $"压缩包里找不到 MCBBS 整合包清单（需要 {McbbsManifest.PackMetaEntryName} 或含 addons 的 {McbbsManifest.CurseManifestEntryName}）。");
    }

    private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        await using Stream stream = entry.Open();
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
    }

    private static string? NormalizeFileApi(string? raw)
    {
        if (string.IsNullOrWhiteSpace(raw)) return null;
        string value = raw.Trim().TrimEnd('/');
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri)) return null;
        if (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps) return null;
        return value;
    }

    private static string EscapePathSegments(string relativePath) =>
        string.Join('/', relativePath.Split('/').Select(Uri.EscapeDataString));

    private static HttpClient CreateClient(HttpMessageHandler? handler)
    {
        HttpClient client = handler is null ? new HttpClient() : new HttpClient(handler, disposeHandler: false);
        client.Timeout = TimeSpan.FromMinutes(10);
        return client;
    }

    private static async Task DownloadToFileAsync(
        HttpClient client, string url, string destinationPath, CancellationToken cancellationToken)
    {
        using HttpResponseMessage response = await client
            .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
        if (!response.IsSuccessStatusCode)
        {
            throw new HttpRequestException($"HTTP {(int)response.StatusCode} {response.ReasonPhrase}：{url}");
        }
        string? parent = Path.GetDirectoryName(destinationPath);
        if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
        string tempPath = destinationPath + ".mofu-part";
        try
        {
            await using (Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
            await using (FileStream target = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
            {
                await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
            }
            File.Move(tempPath, destinationPath, overwrite: true);
        }
        finally
        {
            TryDeleteFile(tempPath);
        }
    }

    private static async Task<McbbsCurseDownloadResult> DownloadCurseFileAsync(
        HttpClient client,
        McbbsFileEntry entry,
        string modsDirectory,
        string? declaredName,
        CancellationToken cancellationToken)
    {
        try
        {
            string url = entry.ResolveDownloadUrl();
            using HttpResponseMessage response = await client
                .GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode)
            {
                return new(false, null, $"HTTP {(int)response.StatusCode} {response.ReasonPhrase}");
            }
            string? fileName = declaredName ?? InferCurseFileName(response, entry);
            if (fileName is null || !ArchivePathSafety.TryNormalizeRelativePath(fileName, out string safeName) || safeName.Contains('/'))
            {
                return new(false, null, "无法从响应或清单确定安全的文件名");
            }
            Directory.CreateDirectory(modsDirectory);
            string destination = Path.Combine(modsDirectory, safeName);
            string tempPath = destination + ".mofu-part";
            try
            {
                await using (Stream source = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false))
                await using (FileStream target = new(tempPath, FileMode.Create, FileAccess.Write, FileShare.None))
                {
                    await source.CopyToAsync(target, cancellationToken).ConfigureAwait(false);
                }
                File.Move(tempPath, destination, overwrite: true);
            }
            finally
            {
                TryDeleteFile(tempPath);
            }
            return new(true, safeName, null);
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error)
        {
            return new(false, null, error.Message);
        }
    }

    private static string? InferCurseFileName(HttpResponseMessage response, McbbsFileEntry entry)
    {
        string? disposition = response.Content.Headers.ContentDisposition?.FileNameStar
            ?? response.Content.Headers.ContentDisposition?.FileName;
        if (!string.IsNullOrWhiteSpace(disposition))
        {
            string candidate = Path.GetFileName(disposition.Trim().Trim('"'));
            if (!string.IsNullOrWhiteSpace(candidate) && candidate.Contains('.')) return candidate;
        }
        Uri? finalUri = response.RequestMessage?.RequestUri;
        if (finalUri is not null)
        {
            string candidate = Uri.UnescapeDataString(Path.GetFileName(finalUri.AbsolutePath));
            if (!string.IsNullOrWhiteSpace(candidate) && candidate.Contains('.')) return candidate;
        }
        return $"curse-{entry.ProjectId}-{entry.FileId}.jar";
    }

    private static async Task<string> ComputeSha1Async(string path, CancellationToken cancellationToken)
    {
        await using FileStream stream = new(path, FileMode.Open, FileAccess.Read, FileShare.Read);
        byte[] hash = await SHA1.HashDataAsync(stream, cancellationToken).ConfigureAwait(false);
        return Convert.ToHexString(hash);
    }

    private static int CountFiles(string directory)
    {
        if (!Directory.Exists(directory)) return 0;
        return Directory.EnumerateFiles(directory, "*", SearchOption.AllDirectories).Count();
    }

    private static void CopyDirectory(string sourceDirectory, string destinationDirectory)
    {
        Directory.CreateDirectory(destinationDirectory);
        foreach (string sourceFile in Directory.EnumerateFiles(sourceDirectory, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(sourceDirectory, sourceFile).Replace('\\', '/');
            string destination = ArchivePathSafety.ResolveUnder(destinationDirectory, relative);
            string? parent = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
            File.Copy(sourceFile, destination, overwrite: true);
        }
    }

    private static void TryDeleteDirectory(string directory)
    {
        try
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
        }
        catch
        {
            // 清理失败不掩盖原始错误。
        }
    }

    private static void TryDeleteFile(string path)
    {
        try
        {
            if (File.Exists(path)) File.Delete(path);
        }
        catch
        {
            // 同上。
        }
    }
}
