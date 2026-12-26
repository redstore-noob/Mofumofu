using System.IO.Compression;
using System.Text;
using MofuCore.Config;
using MofuCore.Download.Atomic;
using MofuCore.Download.ModpackFormats;
using MofuCore.Download.Modrinth;

namespace MofuCore.Download.MultiMc;

/// <summary>MultiMC / Prism 实例包（<c>instance.cfg</c> + 可选 <c>mmc-pack.json</c>）导入选项。</summary>
public sealed class MultiMcInstallOptions
{
    /// <summary>显式实例名；为空时沿用 HMCL 规则（根目录名，其次 zip 文件名），冲突时自动加序号。</summary>
    public string? InstanceName { get; set; }

    /// <summary>是否按组件安装加载器（含原版）；关闭时只写入覆盖内容。</summary>
    public bool InstallLoader { get; set; } = true;

    public string JavaExecutable { get; set; } = string.Empty;

    /// <summary>加载器安装处理器；默认走 <see cref="ModpackLoaderInstall.Default"/>（真实安装/下载）。</summary>
    public ModpackLoaderInstallHandler LoaderInstaller { get; set; } = ModpackLoaderInstall.Default;

    public Action<string>? Log { get; set; }
}

/// <summary>
/// MultiMC / Prism 实例包导入（对齐 HMCL <c>MultiMCModpackProvider</c> / <c>MultiMCModpackInstallTask</c> 的本地导入语义）：
/// 读取 <c>instance.cfg</c> 与 <c>mmc-pack.json</c> 判定 Minecraft 版本与加载器，复制 <c>.minecraft/</c> 内容到实例根、
/// <c>libraries/</c> 到实例根 libraries、<c>&lt;iconKey&gt;.png</c> 到 <c>icon.png</c>；<c>patches/</c> 由 Mofu 重新安装加载器替代。
/// <c>OverrideMemory</c> / <c>OverrideJavaLocation</c> / <c>OverrideJavaArgs</c> 为 true 时把对应设置写入 <c>java_config.yaml</c>。
/// </summary>
public static class MultiMcModpackInstall
{
    private const string InstanceCfgName = "instance.cfg";
    private const string PackManifestName = "mmc-pack.json";
    private const string MinecraftDirectory = ".minecraft/";
    private const int MinMemoryFloorMb = 256;
    private const int MaxMemoryCeilingMb = 1048576;

    /// <summary>MultiMC 组件 UID → Mofu 统一加载器名；原版/未知返回 null。</summary>
    public static string? LoaderNameFromUid(string? uid)
    {
        string value = (uid ?? string.Empty).Trim().ToLowerInvariant();
        return value switch
        {
            "net.minecraftforge" or "net.minecraftforge.forge" => ModpackLoaderInstall.Forge,
            "net.neoforged" or "net.neoforged.neoforge" => ModpackLoaderInstall.NeoForge,
            "net.fabricmc.fabric-loader" => ModpackLoaderInstall.Fabric,
            "org.quiltmc.quilt-loader" => ModpackLoaderInstall.Quilt,
            _ => null,
        };
    }

    public static async Task<ModpackFormatInstallResult> InstallAsync(
        string archivePath,
        string gameDirectory,
        MultiMcInstallOptions? options = null,
        IProgress<ModpackInstallProgress>? progress = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(archivePath);
        ArgumentException.ThrowIfNullOrWhiteSpace(gameDirectory);
        options ??= new MultiMcInstallOptions();
        if (!File.Exists(archivePath)) throw new FileNotFoundException("找不到整合包文件。", archivePath);

        string gameRoot = Path.GetFullPath(gameDirectory);
        string versionsRoot = Path.Combine(gameRoot, "versions");
        Directory.CreateDirectory(versionsRoot);

        await using FileStream archiveStream = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
        using ZipArchive archive = new(archiveStream, ZipArchiveMode.Read, leaveOpen: false);

        // 1. 先校验全部条目路径，再定位 instance.cfg（根目录，或唯一顶层目录）。
        var entries = new List<(ZipArchiveEntry Entry, string Normalized)>();
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (!ArchivePathSafety.TryNormalizeZipEntryName(entry.FullName, out string normalized, out bool isDirectory))
            {
                throw new InvalidDataException($"压缩包包含不安全的路径：{entry.FullName}");
            }
            if (!isDirectory) entries.Add((entry, normalized));
        }

        (string prefix, ZipArchiveEntry instanceCfgEntry, string topDirectoryName) = LocateInstanceCfg(entries);
        string instanceCfgText = await ReadEntryTextAsync(instanceCfgEntry, cancellationToken).ConfigureAwait(false);
        MultiMcInstanceConfiguration config = MultiMcInstanceConfiguration.Parse(instanceCfgText);

        // 2. mmc-pack.json（若存在，则必须含 net.minecraft 组件；否则退回 IntendedVersion）。
        MultiMcPackManifest? packManifest = null;
        ZipArchiveEntry? packEntry = FindAtRoot(entries, prefix, PackManifestName);
        if (packEntry is not null)
        {
            string packJson = await ReadEntryTextAsync(packEntry, cancellationToken).ConfigureAwait(false);
            packManifest = MultiMcPackManifest.Parse(packJson);
        }

        string? gameVersion;
        if (packManifest is not null)
        {
            gameVersion = packManifest.Components
                .FirstOrDefault(component => string.Equals(component.Uid, "net.minecraft", StringComparison.OrdinalIgnoreCase))?.Version;
            if (string.IsNullOrWhiteSpace(gameVersion))
            {
                throw new InvalidDataException("mmc-pack.json 格式不正确：components 缺少 net.minecraft 组件。");
            }
        }
        else
        {
            gameVersion = config.IntendedVersion;
            if (string.IsNullOrWhiteSpace(gameVersion))
            {
                throw new InvalidDataException("instance.cfg 没有 IntendedVersion，且压缩包里没有 mmc-pack.json，无法确定 Minecraft 版本。");
            }
        }
        gameVersion = gameVersion!.Trim();

        // 3. 解析加载器与警告。
        ModpackFormatInstallResult result = new()
        {
            DetectedFormat = "multimc",
            MinecraftVersion = gameVersion,
        };
        string loaderName = ModpackLoaderInstall.Vanilla;
        string loaderVersion = string.Empty;
        if (packManifest is not null)
        {
            bool loaderChosen = false;
            foreach (MultiMcComponent component in packManifest.Components)
            {
                string uid = component.Uid.ToLowerInvariant();
                if (uid == "net.minecraft") continue;
                string? mapped = LoaderNameFromUid(uid);
                if (mapped is null)
                {
                    string label = uid switch
                    {
                        "com.mumfrey.liteloader" => "LiteLoader",
                        "optifine" or "optifine.optifine" => "OptiFine",
                        _ => component.Uid,
                    };
                    result.Warnings.Add($"已跳过 Mofu 不安装的组件：{label} {component.Version}".Trim());
                    continue;
                }
                if (loaderChosen)
                {
                    result.Warnings.Add($"清单包含多个加载器，仅安装第一个（{loaderName}），已忽略：{component.Uid} {component.Version}".Trim());
                    continue;
                }
                loaderChosen = true;
                loaderName = mapped;
                loaderVersion = (component.Version ?? string.Empty).Trim();
            }
        }
        result.LoaderName = loaderName;
        result.LoaderVersion = loaderVersion;

        // 4. 映射要写入实例根的载荷：.minecraft/*、libraries/*、<iconKey>.png → icon.png。
        string? iconKey = string.IsNullOrWhiteSpace(config.IconKey) ? null : config.IconKey!.Trim();
        var payload = new List<(ZipArchiveEntry Entry, string TargetPath)>();
        bool sawPatches = false;
        foreach ((ZipArchiveEntry entry, string normalized) in entries)
        {
            if (prefix.Length > 0)
            {
                if (!normalized.StartsWith(prefix, StringComparison.Ordinal)) continue;
            }
            string relative = normalized[prefix.Length..];
            if (relative.Equals("patches", StringComparison.OrdinalIgnoreCase) ||
                relative.StartsWith("patches/", StringComparison.OrdinalIgnoreCase))
            {
                sawPatches = true;
                continue;
            }
            string? target = MapPayloadPath(relative, iconKey);
            if (target is null) continue;
            if (!ArchivePathSafety.TryNormalizeRelativePath(target, out string canonical) ||
                !string.Equals(canonical, target, StringComparison.Ordinal))
            {
                throw new InvalidDataException($"压缩包包含不安全的路径：{entry.FullName}");
            }
            payload.Add((entry, target));
        }
        if (sawPatches)
        {
            result.Warnings.Add("已跳过 patches/ 补丁文件：加载器由 Mofu 按 mmc-pack.json 组件重新安装。");
        }

        // 5. 实例名（HMCL 规则：首选顶层目录名，否则 zip 文件名；不读取 instance.cfg 的 name）。
        string instanceName;
        if (!string.IsNullOrWhiteSpace(options.InstanceName))
        {
            instanceName = ArchivePathSafety.SanitizeInstanceName(options.InstanceName, "multimc-instance");
        }
        else
        {
            string desiredRaw = topDirectoryName.Length > 0
                ? topDirectoryName
                : Path.GetFileNameWithoutExtension(archivePath);
            string desired = ArchivePathSafety.SanitizeInstanceName(desiredRaw, "multimc-instance");
            instanceName = ArchivePathSafety.EnsureUniqueInstanceName(gameRoot, desired, reservedVersionId: gameVersion);
        }
        result.InstanceName = instanceName;

        string finalDirectory = Path.Combine(versionsRoot, instanceName);
        bool instanceExisted = Directory.Exists(finalDirectory);
        string stagingRoot = Path.Combine(versionsRoot, ".mofu-multimc-" + Guid.NewGuid().ToString("N"));
        int totalSteps = 1 + payload.Count + 2;
        int completedSteps = 0;
        void Report(string phase) =>
            progress?.Report(new ModpackInstallProgress(phase, 0, 0, Math.Min(completedSteps, totalSteps), totalSteps));

        bool payloadCommitted = false;
        try
        {
            Report("解压实例包");
            Directory.CreateDirectory(stagingRoot);
            foreach ((ZipArchiveEntry entry, string targetPath) in payload)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string target = ArchivePathSafety.ResolveUnder(stagingRoot, targetPath);
                string? parent = Path.GetDirectoryName(target);
                if (!string.IsNullOrEmpty(parent)) Directory.CreateDirectory(parent);
                await using Stream source = entry.Open();
                await using FileStream destination = new(target, FileMode.Create, FileAccess.Write, FileShare.None);
                await source.CopyToAsync(destination, cancellationToken).ConfigureAwait(false);
                completedSteps++;
                Report("解压实例包");
            }

            result.InstalledFiles = CountFiles(stagingRoot);

            if (options.InstallLoader)
            {
                Report("安装加载器");
                if (loaderName != ModpackLoaderInstall.Vanilla)
                {
                    if (!ModpackLoaderInstall.IsSupported(loaderName))
                    {
                        throw new InvalidOperationException(
                            $"暂不支持自动安装 {loaderName} 加载器，无法导入该实例包（Minecraft {gameVersion}）。");
                    }
                    if (loaderVersion.Length == 0)
                    {
                        throw new InvalidOperationException($"mmc-pack.json 未提供 {loaderName} 加载器版本。");
                    }
                }
                string installedId = await options.LoaderInstaller(
                    new ModpackLoaderInstallRequest(
                        gameRoot,
                        instanceName,
                        gameVersion,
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
            }
            else
            {
                result.Warnings.Add("已按选项跳过加载器安装，实例将只包含覆盖文件。");
            }

            // 经原子事务合并进最终实例目录：先写入同卷事务暂存目录并做冲突/越界预检，
            // 任一文件替换失败都会恢复已被覆盖的旧文件、删除本次新增内容，避免已有实例停在半覆盖状态。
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

            ApplyJavaConfig(finalDirectory, config, result);
            options.Log?.Invoke($"MultiMC/Prism 实例包已导入为实例 {instanceName}（Minecraft {gameVersion}，{loaderName}）。");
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

    private static string? MapPayloadPath(string relativeToRoot, string? iconKey)
    {
        if (relativeToRoot.StartsWith(MinecraftDirectory, StringComparison.OrdinalIgnoreCase))
        {
            string inner = relativeToRoot[MinecraftDirectory.Length..];
            if (inner.Length == 0) return null;
            return ArchivePathSafety.TryNormalizeRelativePath(inner, out string canonical) ? canonical : null;
        }
        if (relativeToRoot.StartsWith("libraries/", StringComparison.OrdinalIgnoreCase))
        {
            return relativeToRoot;
        }
        if (iconKey is not null &&
            relativeToRoot.Equals(iconKey + ".png", StringComparison.OrdinalIgnoreCase))
        {
            return "icon.png";
        }
        return null;
    }

    private static void ApplyJavaConfig(string instanceDirectory, MultiMcInstanceConfiguration config, ModpackFormatInstallResult result)
    {
        var javaConfig = new InstanceJavaConfig();
        bool hasValue = false;

        if (config.OverrideMemory && (config.MaxMemAlloc is > 0 || config.MinMemAlloc is > 0))
        {
            int minMemory = config.MinMemAlloc is > 0
                ? Math.Clamp(config.MinMemAlloc.Value, MinMemoryFloorMb, MaxMemoryCeilingMb)
                : 0;
            int maxMemory;
            if (config.MaxMemAlloc is > 0)
            {
                maxMemory = Math.Clamp(config.MaxMemAlloc.Value, MinMemoryFloorMb, MaxMemoryCeilingMb);
            }
            else
            {
                GlobalLaunchSettings global = YamlRead.LoadGlobalLaunchSettings();
                int globalMax = global.MaximumMemoryMb > 0 ? global.MaximumMemoryMb : 4096;
                maxMemory = Math.Clamp(Math.Max(globalMax, minMemory), MinMemoryFloorMb, MaxMemoryCeilingMb);
            }
            if (minMemory > maxMemory) maxMemory = minMemory;
            javaConfig.AutomaticMemory = false;
            javaConfig.MinMemoryMB = minMemory;
            javaConfig.MaxMemoryMB = maxMemory;
            hasValue = true;
        }

        if (config.OverrideJavaLocation && !string.IsNullOrWhiteSpace(config.JavaPath))
        {
            javaConfig.JavaExecutable = config.JavaPath!.Trim();
            hasValue = true;
        }

        if (config.OverrideJavaArgs && !string.IsNullOrWhiteSpace(config.JvmArgs))
        {
            List<string> arguments = SplitCommandLine(config.JvmArgs!);
            if (arguments.Count > 0)
            {
                javaConfig.AdditionalJvmArguments = arguments;
                hasValue = true;
            }
        }

        if (!hasValue) return;
        try
        {
            if (!YamlRead.SaveInstanceJavaConfig(instanceDirectory, javaConfig))
            {
                result.Warnings.Add("未能写入实例的 java_config.yaml（instance.cfg 的内存/Java 覆盖项未生效）。");
            }
        }
        catch (Exception error)
        {
            result.Warnings.Add($"写入实例的 java_config.yaml 失败：{error.Message}");
        }
    }

    /// <summary>按 shell 风格拆分 JvmArgs（支持双引号/单引号分组与反斜杠转义）。</summary>
    internal static List<string> SplitCommandLine(string commandLine)
    {
        var arguments = new List<string>();
        var current = new StringBuilder();
        bool hasToken = false;
        char quote = '\0';
        for (int index = 0; index < commandLine.Length; index++)
        {
            char character = commandLine[index];
            if (quote != '\0')
            {
                if (character == quote)
                {
                    quote = '\0';
                }
                else if (character == '\\' && quote == '"' && index + 1 < commandLine.Length)
                {
                    current.Append(commandLine[++index]);
                }
                else
                {
                    current.Append(character);
                }
                hasToken = true;
                continue;
            }
            if (character is '"' or '\'')
            {
                quote = character;
                hasToken = true;
                continue;
            }
            if (character == '\\' && index + 1 < commandLine.Length)
            {
                current.Append(commandLine[++index]);
                hasToken = true;
                continue;
            }
            if (char.IsWhiteSpace(character))
            {
                if (hasToken)
                {
                    arguments.Add(current.ToString());
                    current.Clear();
                    hasToken = false;
                }
                continue;
            }
            current.Append(character);
            hasToken = true;
        }
        if (hasToken) arguments.Add(current.ToString());
        return arguments;
    }

    private static (string Prefix, ZipArchiveEntry Entry, string TopDirectoryName) LocateInstanceCfg(
        List<(ZipArchiveEntry Entry, string Normalized)> entries)
    {
        foreach ((ZipArchiveEntry entry, string normalized) in entries)
        {
            if (string.Equals(normalized, InstanceCfgName, StringComparison.OrdinalIgnoreCase))
            {
                return (string.Empty, entry, string.Empty);
            }
        }
        // 唯一顶层目录写法：<top>/instance.cfg，且所有条目都在该目录下。
        (string Prefix, ZipArchiveEntry Entry, string Top)? single = null;
        foreach ((ZipArchiveEntry entry, string normalized) in entries)
        {
            if (normalized.Length <= InstanceCfgName.Length + 1) continue;
            if (!normalized.EndsWith("/" + InstanceCfgName, StringComparison.OrdinalIgnoreCase)) continue;
            int slash = normalized.IndexOf('/');
            if (slash <= 0) continue;
            string prefix = normalized[..(slash + 1)];
            bool allInside = true;
            foreach ((_, string other) in entries)
            {
                if (string.Equals(other, prefix[..^1], StringComparison.OrdinalIgnoreCase)) continue;
                if (!other.StartsWith(prefix, StringComparison.Ordinal)) { allInside = false; break; }
            }
            if (!allInside) continue;
            single = (prefix, entry, prefix[..^1]);
            break;
        }
        if (single is not null) return single.Value;
        throw new InvalidDataException(
            $"压缩包里找不到 MultiMC/Prism 实例配置（根目录或唯一顶层目录下需要 {InstanceCfgName}）。");
    }

    private static ZipArchiveEntry? FindAtRoot(
        List<(ZipArchiveEntry Entry, string Normalized)> entries, string prefix, string fileName)
    {
        foreach ((ZipArchiveEntry entry, string normalized) in entries)
        {
            if (prefix.Length > 0)
            {
                if (!normalized.StartsWith(prefix, StringComparison.Ordinal)) continue;
            }
            if (string.Equals(normalized[prefix.Length..], fileName, StringComparison.OrdinalIgnoreCase))
            {
                return entry;
            }
        }
        return null;
    }

    private static async Task<string> ReadEntryTextAsync(ZipArchiveEntry entry, CancellationToken cancellationToken)
    {
        await using Stream stream = entry.Open();
        using StreamReader reader = new(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return await reader.ReadToEndAsync(cancellationToken).ConfigureAwait(false);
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
}
