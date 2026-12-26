using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MofuCore.Worlds;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services.Worlds;

/// <summary>导入存档 ZIP 失败：包内路径不安全，或包内不是可读取的存档。</summary>
public sealed class WorldImportException : InvalidOperationException
{
    public WorldImportException(string message)
        : base(message)
    {
    }

    public WorldImportException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>
/// 导入存档 ZIP 时的资源上限（防 ZIP 炸弹 / 解压耗尽磁盘）：条目数、单条目与总解压字节数、压缩比。
/// 生产代码固定使用 <see cref="Default"/>；测试通过 <see cref="WorldManagement.ImportZip(string, string, WorldImportLimits)"/> 注入更小的上限。
/// </summary>
internal sealed record WorldImportLimits
{
    public static WorldImportLimits Default { get; } = new();

    /// <summary>压缩包内允许的最大条目数（含目录 / 符号链接等所有条目）。默认 100,000。</summary>
    public int MaxEntryCount { get; init; } = WorldManagement.MaxZipEntryCount;

    /// <summary>所有待解压条目声明解压后字节数之和的上限。默认 64 GiB。</summary>
    public long MaxTotalUncompressedBytes { get; init; } = WorldManagement.MaxZipTotalUncompressedBytes;

    /// <summary>单个条目声明解压后字节数的上限。默认 32 GiB。</summary>
    public long MaxEntryUncompressedBytes { get; init; } = WorldManagement.MaxZipEntryUncompressedBytes;

    /// <summary>单条目允许的最大压缩比（解压后 : 压缩后）；&lt;= 0 表示关闭压缩比检查。默认 200:1。</summary>
    public long MaxCompressionRatio { get; init; } = WorldManagement.MaxZipCompressionRatio;

    /// <summary>整个归档允许的最大压缩比（声明解压总量 : ZIP 文件体积）；&lt;= 0 表示关闭。默认 50:1。</summary>
    public long MaxTotalCompressionRatio { get; init; } = WorldManagement.MaxZipTotalCompressionRatio;

    /// <summary>单个条目声明解压体积达到该值才参与单条目压缩比检查。默认 16 KiB。</summary>
    public long CompressionRatioMinEntryBytes { get; init; } = WorldManagement.ZipCompressionRatioMinEntryBytes;

    /// <summary>归档声明解压总量达到该值才参与整体压缩比检查。默认 256 MiB。</summary>
    public long CompressionRatioMinTotalBytes { get; init; } = WorldManagement.ZipCompressionRatioMinTotalBytes;
}

/// <summary>
/// 存档页的文件级操作（对齐 HMCL 的世界备份 / 导出 / 导入 / 元数据编辑）：
/// 所有会读写的操作都先通过 <see cref="WorldLock"/> 尝试独占存档目录——存档被运行中的游戏占用时
/// 抛 <see cref="WorldLockedException"/> 拒绝写入；备份与导出始终排除 <c>session.lock</c>，且不跟随存档内的符号链接 / 联接点；
/// 导入按条目安全解压（拒绝绝对路径 / 盘符 / <c>..</c> / 结尾点或空格 / 保留设备名 / 符号链接 / 大小写重复或冲突条目），
/// 并在写盘前按条目数、声明解压体积与压缩比拦截 ZIP 炸弹（见 <see cref="MaxZipTotalUncompressedBytes"/> 等上限），
/// 落盘前再用 <see cref="WorldMetadata.TryLoad"/> 校验包内确实是可读存档。
/// </summary>
public static class WorldManagement
{
    /// <summary>存档根目录里的锁文件名（与游戏 / <see cref="WorldLock"/> 一致）。</summary>
    public const string SessionLockFileName = WorldLock.SessionLockFileName;

    // ── 导入 ZIP 的资源上限（防 ZIP 炸弹）──────────────────────────────────────────
    // 依据：原版存档通常几十 MB 到 1 GB；大型整合包 / 多年生存存档（多维度、大量 region、数据包、
    // 地图数据）可达数 GB 到十几 GB。因此总解压上限取 64 GiB（约为“数 GB～十几 GB”合法大存档的 4～10 倍余量），
    // 单条目上限取 32 GiB（单个 region / 数据文件远超此值不现实）。所有上限都在写盘前按中央目录里的声明大小预检，
    // 超限归档不会有一个字节落到磁盘；解压阶段再按实际读出的字节数复核一次。
    // 压缩比：Minecraft 存档主体是已压缩的 region / gzip NBT（压缩比接近 1:1），200:1 对合法存档极宽松；
    // 而 Deflate 的零填充炸弹压缩比可达 ~1000:1。16 KiB 以下的小条目不做单条目压缩比检查（避免误伤小文本文件），
    // 由条目数上限（100,000）与整体压缩比（>=256 MiB 的归档对压缩包体积的比）兜底。
    /// <summary>导入 ZIP 默认允许的最大条目数（含目录 / 符号链接等所有条目）。</summary>
    public const int MaxZipEntryCount = 100_000;

    /// <summary>导入 ZIP 默认允许的解压后总字节数上限（64 GiB）。</summary>
    public const long MaxZipTotalUncompressedBytes = 64L * 1024 * 1024 * 1024;

    /// <summary>导入 ZIP 默认允许的单个条目解压后字节数上限（32 GiB）。</summary>
    public const long MaxZipEntryUncompressedBytes = 32L * 1024 * 1024 * 1024;

    /// <summary>导入 ZIP 默认允许的单条目最大压缩比（解压后 : 压缩后，200:1）；只对声明解压体积 >= <see cref="ZipCompressionRatioMinEntryBytes"/> 的条目生效。</summary>
    public const long MaxZipCompressionRatio = 200;

    /// <summary>
    /// 导入 ZIP 默认允许的整体最大压缩比（声明解压总量 : ZIP 文件体积，50:1）；只对声明解压总量 >= <see cref="ZipCompressionRatioMinTotalBytes"/> 的归档生效。
    /// 它拦截“把高压缩比炸弹拆成大量小于单条目阈值的小文件”的绕过：小条目头部开销会拉低整体压缩比，50:1 仍远高于正常存档（主体为近似不可压缩的 region 数据，通常 1~3:1）。
    /// </summary>
    public const long MaxZipTotalCompressionRatio = 50;

    /// <summary>单条目声明解压体积达到该值才做压缩比检查（16 KiB）。</summary>
    public const long ZipCompressionRatioMinEntryBytes = 16L * 1024;

    /// <summary>归档声明解压总量达到该值才做整体压缩比检查（256 MiB）。</summary>
    public const long ZipCompressionRatioMinTotalBytes = 256L * 1024 * 1024;

    /// <summary>扫描实例隔离目录 + 共享游戏目录的 saves：同名世界以先出现的目录为准，最近游玩的排前面，损坏的排最后。</summary>
    public static IReadOnlyList<WorldCatalogEntry> Scan(params string?[] savesDirectories)
    {
        ArgumentNullException.ThrowIfNull(savesDirectories);
        List<WorldCatalogEntry> result = [];
        HashSet<string> seen = new(StringComparer.OrdinalIgnoreCase);
        foreach (string? directory in savesDirectories)
        {
            if (string.IsNullOrWhiteSpace(directory)) continue;
            foreach (WorldCatalogEntry entry in WorldCatalog.Scan(directory))
            {
                if (!seen.Add(entry.FolderName)) continue;
                result.Add(entry);
            }
        }

        return result
            .OrderBy(entry => entry.IsValid ? 0 : 1)
            .ThenByDescending(entry => entry.Metadata?.LastPlayed ?? DateTimeOffset.MinValue)
            .ThenBy(entry => entry.FolderName, StringComparer.OrdinalIgnoreCase)
            .ToList();
    }

    /// <summary>存档当前是否被占用（本进程或其它进程通过 session.lock 持锁）。</summary>
    public static bool IsLocked(string worldDirectory)
    {
        if (string.IsNullOrWhiteSpace(worldDirectory)) return false;
        try
        {
            string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldDirectory));
            return Directory.Exists(fullPath) && WorldLock.IsLocked(fullPath);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
        {
            return false;
        }
    }

    /// <summary>
    /// 在 saves 根目录下创建带日期的副本 <c>&lt;文件夹名&gt; copy yyyy-MM-dd</c>。
    /// 持有 session.lock 期间复制，排除 <c>session.lock</c>；锁定则抛 <see cref="WorldLockedException"/>。
    /// 返回新副本的完整路径。
    /// </summary>
    public static string Backup(string worldDirectory)
    {
        string source = NormalizeWorldDirectory(worldDirectory);
        string? savesRoot = Path.GetDirectoryName(source);
        if (string.IsNullOrEmpty(savesRoot))
        {
            throw new IOException(L.T("Instances.Worlds.Backup.NoParent", "无法确定存档的 saves 目录：{0}", source));
        }

        string folderName = Path.GetFileName(source);
        using WorldLock worldLock = AcquireLockOrThrow(source);
        string stamp = DateTime.Now.ToString("yyyy-MM-dd", CultureInfo.InvariantCulture);
        string target = Path.Combine(savesRoot, $"{folderName} copy {stamp}");
        // 目标名被同名的旧文件占用时也继续追加序号，避免 Directory.CreateDirectory 抛 IOException。
        for (int suffix = 2; Directory.Exists(target) || File.Exists(target); suffix++)
        {
            target = Path.Combine(savesRoot, $"{folderName} copy {stamp} ({suffix})");
        }

        try
        {
            CopyWorldDirectory(source, target);
        }
        catch
        {
            TryDeleteDirectory(target);
            throw;
        }

        return target;
    }

    /// <summary>
    /// 把存档导出为 ZIP（内容位于压缩包根目录，可直接被导入 / 其它启动器识别）。
    /// 持有 session.lock 期间写入临时文件后原子替换目标，排除 <c>session.lock</c>；锁定则抛 <see cref="WorldLockedException"/>。
    /// </summary>
    public static void ExportZip(string worldDirectory, string zipPath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        string source = NormalizeWorldDirectory(worldDirectory);
        string fullZip = Path.GetFullPath(zipPath);
        string? zipDirectory = Path.GetDirectoryName(fullZip);
        if (!string.IsNullOrEmpty(zipDirectory)) Directory.CreateDirectory(zipDirectory);

        using WorldLock worldLock = AcquireLockOrThrow(source);
        // 先列出条目再创建临时文件：即使目标恰好位于存档目录内也不会把临时包写进归档；
        // 同时排除目标归档自身（位于存档目录内时，上一次导出的旧归档不能再被打进新归档里）。
        List<(string FullPath, string EntryName)> files = EnumerateWorldFiles(source)
            .Where(item => !string.Equals(item.FullPath, fullZip, PathComparison))
            .ToList();
        string temporaryPath = fullZip + ".tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
            {
                foreach ((string file, string entryName) in files)
                {
                    archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                }
            }

            File.Move(temporaryPath, fullZip, overwrite: true);
        }
        finally
        {
            try
            {
                if (File.Exists(temporaryPath)) File.Delete(temporaryPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// 从 ZIP 导入存档到 <paramref name="savesRoot"/>：兼容 level.dat 位于压缩包根目录，
    /// 或整个世界位于顶层子文件夹内的打包方式。损坏 / 越界路径的 ZIP 会被拒绝且不留下半成品。
    /// 返回导入后的世界文件夹名（重名时自动追加 (2)、(3)…）。
    /// </summary>
    public static string ImportZip(string zipPath, string savesRoot) => ImportZip(zipPath, savesRoot, WorldImportLimits.Default);

    /// <summary>测试接缝：使用自定义资源上限执行导入；生产路径始终使用 <see cref="WorldImportLimits.Default"/>。</summary>
    internal static string ImportZip(string zipPath, string savesRoot, WorldImportLimits limits)
    {
        ArgumentNullException.ThrowIfNull(limits);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(savesRoot);
        if (!File.Exists(zipPath))
        {
            throw new FileNotFoundException(L.T("Instances.Worlds.Import.NotFound", "找不到要导入的存档 ZIP：{0}", zipPath), zipPath);
        }

        string fullSavesRoot = Path.GetFullPath(savesRoot);
        // 暂存在 saves 的父目录（同卷、可写；不落在 %TEMP% 也不被 WorldCatalog 扫到），结束后无论成败都删除。
        string stagingParent = Path.GetDirectoryName(fullSavesRoot) is { Length: > 0 } parent ? parent : fullSavesRoot;
        Directory.CreateDirectory(stagingParent);
        string temporary = Path.Combine(stagingParent, ".mofumofu-world-import-" + Guid.NewGuid().ToString("N"));
        try
        {
            Directory.CreateDirectory(temporary);
            ExtractZipSafely(zipPath, temporary, limits);

            string worldRoot;
            string folderName;
            if (HasLevelData(temporary))
            {
                worldRoot = temporary;
                folderName = Path.GetFileNameWithoutExtension(zipPath);
            }
            else
            {
                // 顶层子文件夹布局：必须恰好只有一个顶层文件夹带 level.dat / special_level.dat。
                // 有多个候选时不能按字母序悄悄挑一个（会导入错世界并丢掉其余文件夹），直接拒绝。
                List<string> candidates = Directory.GetDirectories(temporary)
                    .Where(HasLevelData)
                    .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase)
                    .ToList();
                if (candidates.Count == 0)
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.NoLevel",
                        "ZIP 里没有找到 level.dat（需要放在压缩包根目录或唯一子文件夹内）"));
                }

                if (candidates.Count > 1)
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.Ambiguous",
                        "ZIP 内包含多个顶层存档文件夹（{0}），无法确定要导入哪一个",
                        string.Join(", ", candidates.Select(Path.GetFileName))));
                }

                worldRoot = candidates[0];
                folderName = Path.GetFileName(candidates[0]);
            }

            if (!WorldMetadata.TryLoad(worldRoot, out _, out string? error))
            {
                throw new WorldImportException(L.T("Instances.Worlds.Import.Corrupt",
                    "ZIP 里的 level.dat 无法解析，不是有效的存档：{0}", error ?? string.Empty));
            }

            Directory.CreateDirectory(fullSavesRoot);
            folderName = SanitizeFolderName(folderName);
            if (folderName.Length == 0) folderName = "world";
            string target = Path.Combine(fullSavesRoot, folderName);
            for (int suffix = 2; Directory.Exists(target) || File.Exists(target); suffix++)
            {
                target = Path.Combine(fullSavesRoot, $"{folderName} ({suffix})");
            }

            try
            {
                CopyWorldDirectory(worldRoot, target);
            }
            catch
            {
                TryDeleteDirectory(target);
                throw;
            }

            return Path.GetFileName(target);
        }
        finally
        {
            try
            {
                if (Directory.Exists(temporary)) Directory.Delete(temporary, recursive: true);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    /// <summary>
    /// 读取存档元数据、应用编辑并安全写回：编辑期间持有 session.lock；默认在覆盖前把原文件备份为 <c>*_old</c>。
    /// 没有实际修改时返回 <see cref="WorldSaveResult.Empty"/>；被游戏占用时抛 <see cref="WorldLockedException"/>。
    /// </summary>
    public static WorldSaveResult SaveEdits(string worldDirectory, Action<WorldMetadata> edit, bool createBackup = true)
    {
        ArgumentNullException.ThrowIfNull(edit);
        string directory = NormalizeWorldDirectory(worldDirectory);
        WorldMetadata metadata = WorldMetadata.Load(directory);
        edit(metadata);
        if (!metadata.HasPendingChanges) return WorldSaveResult.Empty;

        using WorldLock worldLock = AcquireLockOrThrow(directory);
        return metadata.Save(new WorldSaveOptions { CreateBackup = createBackup, IgnoreLock = false });
    }

    /// <summary>把任意显示名清洗成可用的存档文件夹名（去掉非法字符与结尾的点 / 空格）。</summary>
    public static string SanitizeFolderName(string? name)
    {
        string raw = (name ?? string.Empty).Trim();
        if (raw.Length == 0) return string.Empty;
        string cleaned = string.Concat(raw.Select(character => IsInvalidFileNameChar(character) ? '_' : character)).Trim().TrimEnd('.', ' ');
        if (cleaned is "." or "..") return string.Empty;
        // Windows 设备名（CON、NUL、COM1…）不能作为文件夹名：加下划线前缀，避免导入或导出时创建失败。
        string stem = cleaned.Split('.')[0].TrimEnd();
        return IsReservedDeviceName(stem) ? "_" + cleaned : cleaned;
    }

    // 存档内容要在 Windows / Linux / macOS 之间复制：Path.GetInvalidFileNameChars() 在 Unix 上只有 '/' 和 NUL，
    // 不会拒绝 * ? < > | " 等 Windows 非法字符；这里显式按所有目标平台的并集拒绝，避免解压出在 Windows 上
    // 无法打开 / 会被资源管理器改名的条目（也防止只存在于 Unix 的 * 等名称绕过安全检查）。
    private const string WindowsInvalidFileNameChars = "<>:\"/\\|?*";

    private static bool IsInvalidFileNameChar(char character) =>
        character < 0x20
        || character == 0x7F
        || WindowsInvalidFileNameChars.IndexOf(character) >= 0
        || Array.IndexOf(Path.GetInvalidFileNameChars(), character) >= 0;

    private static bool IsReservedDeviceName(string name)
    {
        if (name.Equals("CON", StringComparison.OrdinalIgnoreCase)
            || name.Equals("PRN", StringComparison.OrdinalIgnoreCase)
            || name.Equals("AUX", StringComparison.OrdinalIgnoreCase)
            || name.Equals("NUL", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        return name.Length == 4
            && (name.StartsWith("COM", StringComparison.OrdinalIgnoreCase) || name.StartsWith("LPT", StringComparison.OrdinalIgnoreCase))
            && char.IsAsciiDigit(name[3])
            && name[3] != '0';
    }

    private static void TryDeleteDirectory(string path)
    {
        try
        {
            if (Directory.Exists(path)) Directory.Delete(path, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private static WorldLock AcquireLockOrThrow(string worldDirectory)
    {
        WorldLock? worldLock;
        try
        {
            worldLock = WorldLock.TryAcquire(worldDirectory);
        }
        catch (DirectoryNotFoundException)
        {
            throw new DirectoryNotFoundException(L.T("Instances.Worlds.Missing", "世界目录不存在：{0}", worldDirectory));
        }

        if (worldLock is null)
        {
            throw new WorldLockedException(L.T("Instances.Worlds.Locked", "游戏运行中"));
        }

        return worldLock;
    }

    private static string NormalizeWorldDirectory(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        string fullPath = Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldDirectory));
        if (!Directory.Exists(fullPath))
        {
            throw new DirectoryNotFoundException(L.T("Instances.Worlds.Missing", "世界目录不存在：{0}", fullPath));
        }

        return fullPath;
    }

    /// <summary>比较两个已规范化的绝对路径时使用的比较方式（Windows / macOS 文件系统默认大小写不敏感）。</summary>
    private static StringComparison PathComparison => OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
        ? StringComparison.OrdinalIgnoreCase
        : StringComparison.Ordinal;

    /// <summary>
    /// 列出存档内要归档 / 复制的文件：一律排除存档根目录的 session.lock；
    /// 跳过符号链接 / 联接点等重解析点本身，不跟随到存档目录之外读取或复制外部文件（隐藏 / 系统文件照常包含）。
    /// </summary>
    private static IEnumerable<(string FullPath, string EntryName)> EnumerateWorldFiles(string source)
    {
        // 旧的 SearchOption.AllDirectories 重载会跟随目录联接点 / 符号链接，把存档外的文件也备份 / 导出 / 复制进来。
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            IgnoreInaccessible = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
        };
        foreach (string file in Directory.EnumerateFiles(source, "*", options))
        {
            string relative = Path.GetRelativePath(source, file);
            if (string.Equals(relative, SessionLockFileName, StringComparison.OrdinalIgnoreCase)) continue;
            yield return (file, relative.Replace('\\', '/'));
        }
    }

    private static void CopyWorldDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach ((string file, string entryName) in EnumerateWorldFiles(source))
        {
            string destination = Path.Combine(target, entryName.Replace('/', Path.DirectorySeparatorChar));
            string? destinationDirectory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destinationDirectory)) Directory.CreateDirectory(destinationDirectory);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static bool HasLevelData(string directory) =>
        File.Exists(Path.Combine(directory, WorldMetadata.LevelDatFileName))
        || File.Exists(Path.Combine(directory, WorldMetadata.SpecialLevelDatFileName));

    private static void ExtractZipSafely(string zipPath, string destination, WorldImportLimits limits)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        string fullZipPath = Path.GetFullPath(zipPath);
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(zipPath);

            // 第一遍只读中央目录：先做条目数 / 声明大小 / 压缩比 / 条目冲突检查，任何一字节都不落盘。
            if (archive.Entries.Count > limits.MaxEntryCount)
            {
                throw new WorldImportException(L.T("Instances.Worlds.Import.TooManyEntries",
                    "ZIP 条目数量过多（{0} 个，上限 {1} 个），已拒绝导入（疑似压缩炸弹）",
                    archive.Entries.Count, limits.MaxEntryCount));
            }

            long zipLength = new FileInfo(fullZipPath).Length;
            long declaredTotal = 0;
            HashSet<string> fileEntries = new(StringComparer.OrdinalIgnoreCase);
            HashSet<string> directoryEntries = new(StringComparer.OrdinalIgnoreCase);
            List<PlannedEntry> planned = [];

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (name.Length == 0) continue;
                bool isDirectory = name.EndsWith('/');
                string trimmed = name.TrimEnd('/');
                if (trimmed.Length == 0) continue;

                string[] segments = trimmed.Split('/');
                // 只接受相对路径：拒绝绝对路径、盘符 / ADS 冒号、空字符以及任何 .. / . 段。
                if (trimmed.StartsWith('/')
                    || trimmed.Contains(':')
                    || trimmed.Contains('\0')
                    || segments.Any(segment => segment is ".." or "."))
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.Unsafe",
                        "ZIP 包含不安全的路径（试图写到存档目录之外）：{0}", entry.FullName));
                }

                // Windows 会静默去掉路径段结尾的点与空格（"level.dat " 实际写到 level.dat），空段（a//b）同样会折叠成同一路径；
                // CON / NUL / COM1 等保留设备名也不是合法的存档文件名。这些别名一律按不安全文件名拒绝。
                if (segments.Any(segment => segment.Length == 0
                        || segment.EndsWith('.')
                        || segment.EndsWith(' ')
                        || segment.Any(IsInvalidFileNameChar)
                        || IsReservedDeviceName(segment.Split('.')[0].TrimEnd())))
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.UnsafeName",
                        "ZIP 包含不安全的文件名（以点或空格结尾，或为系统保留设备名）：「{0}」", entry.FullName));
                }

                if (IsSymbolicLink(entry)) continue;
                if (string.Equals(trimmed, SessionLockFileName, StringComparison.OrdinalIgnoreCase)) continue;

                string full = Path.GetFullPath(Path.Combine(root, trimmed.Replace('/', Path.DirectorySeparatorChar)));
                if (!full.StartsWith(root + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.Unsafe",
                        "ZIP 包含不安全的路径（试图写到存档目录之外）：{0}", entry.FullName));
                }

                if (isDirectory)
                {
                    // 显式目录条目同样不能和已出现的文件同名，也不能挂在某个文件路径下面（例如先有文件 region，再有目录 region/sub/）。
                    if (fileEntries.Contains(trimmed) || HasFileAncestor(fileEntries, trimmed))
                    {
                        throw ConflictException(entry.FullName);
                    }

                    AddDirectoryAncestors(directoryEntries, trimmed);
                    planned.Add(new PlannedEntry(entry, full, IsDirectory: true));
                    continue;
                }

                // 大小写不敏感的文件系统（Windows / macOS）上 "a.txt" 与 "A.TXT" 是同一个文件：
                // 重复条目（或同名文件 / 文件夹冲突）一律拒绝，避免后写覆盖先写、结果依赖条目顺序。
                if (fileEntries.Contains(trimmed) || directoryEntries.Contains(trimmed) || HasFileAncestor(fileEntries, trimmed))
                {
                    throw ConflictException(entry.FullName);
                }

                if (entry.Length > limits.MaxEntryUncompressedBytes)
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.EntryTooLarge",
                        "ZIP 条目「{0}」解压后过大（{1} 字节，上限 {2} 字节），已拒绝导入（疑似压缩炸弹）",
                        entry.FullName, entry.Length, limits.MaxEntryUncompressedBytes));
                }

                // .NET 只按中央目录声明的 Length 输出解压数据，所以这里按声明大小（含压缩比）预检即可拦截炸弹；
                // 声明大小被伪造得比实际小的归档，解压阶段还有按实际读出字节计的第二次限额。
                if (limits.MaxCompressionRatio > 0
                    && entry.Length >= limits.CompressionRatioMinEntryBytes
                    && IsCompressionRatioExceeded(entry.Length, entry.CompressedLength, limits.MaxCompressionRatio))
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.SuspiciousCompression",
                        "ZIP 压缩比异常（{0}：解压后 {1} 字节 / 压缩后 {2} 字节，上限 {3}:1），已拒绝导入（疑似压缩炸弹）",
                        entry.FullName, entry.Length, entry.CompressedLength, limits.MaxCompressionRatio));
                }

                fileEntries.Add(trimmed);
                AddDirectoryAncestors(directoryEntries, trimmed);
                declaredTotal = declaredTotal > long.MaxValue - entry.Length ? long.MaxValue : declaredTotal + entry.Length;
                planned.Add(new PlannedEntry(entry, full, IsDirectory: false));
            }

            if (declaredTotal > limits.MaxTotalUncompressedBytes)
            {
                throw new WorldImportException(L.T("Instances.Worlds.Import.TooLarge",
                    "ZIP 解压后的总大小过大（{0} 字节，上限 {1} 字节），已拒绝导入（疑似压缩炸弹）",
                    declaredTotal, limits.MaxTotalUncompressedBytes));
            }

            if (limits.MaxTotalCompressionRatio > 0
                && declaredTotal >= limits.CompressionRatioMinTotalBytes
                && IsCompressionRatioExceeded(declaredTotal, zipLength, limits.MaxTotalCompressionRatio))
            {
                throw new WorldImportException(L.T("Instances.Worlds.Import.SuspiciousCompression",
                    "ZIP 压缩比异常（{0}：解压后 {1} 字节 / 压缩后 {2} 字节，上限 {3}:1），已拒绝导入（疑似压缩炸弹）",
                    Path.GetFileName(zipPath), declaredTotal, zipLength, limits.MaxTotalCompressionRatio));
            }

            // 第二遍才真正解压：除预检外，再按实际读出的字节数记一次账，防御声明大小与实际解压不一致的归档。
            long writtenTotal = 0;
            foreach (PlannedEntry item in planned)
            {
                if (item.IsDirectory)
                {
                    Directory.CreateDirectory(item.FullPath);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(item.FullPath)!);
                if (File.Exists(item.FullPath))
                {
                    // 目录或文件已存在（例如 Windows 8.3 短名别名、大小写折叠等路径别名）：拒绝覆盖。
                    throw ConflictException(item.Entry.FullName);
                }

                long entryWritten;
                using (Stream input = item.Entry.Open())
                using (FileStream output = new(item.FullPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
                {
                    entryWritten = CopyEntryWithBudget(input, output, item.Entry.FullName, limits, writtenTotal);
                }

                writtenTotal += entryWritten;
                PreserveLastWriteTime(item.FullPath, item.Entry);
            }
        }
        catch (InvalidDataException e)
        {
            throw new WorldImportException(L.T("Instances.Worlds.Import.CorruptZip", "ZIP 文件已损坏或不是有效的压缩包：{0}", e.Message), e);
        }
    }

    private static WorldImportException ConflictException(string entryName) =>
        new(L.T("Instances.Worlds.Import.Conflict",
            "ZIP 内存在重复或冲突的条目（大小写不同，或同名文件与文件夹冲突）：「{0}」", entryName));

    private static void AddDirectoryAncestors(HashSet<string> directoryEntries, string relativePath)
    {
        int index = relativePath.LastIndexOf('/');
        while (index > 0)
        {
            directoryEntries.Add(relativePath[..index]);
            index = relativePath.LastIndexOf('/', index - 1);
        }
    }

    private static bool HasFileAncestor(HashSet<string> fileEntries, string relativePath)
    {
        int index = relativePath.LastIndexOf('/');
        while (index > 0)
        {
            if (fileEntries.Contains(relativePath[..index])) return true;
            index = relativePath.LastIndexOf('/', index - 1);
        }

        return false;
    }

    private static bool IsCompressionRatioExceeded(long uncompressedBytes, long compressedBytes, long maxRatio)
    {
        if (maxRatio <= 0 || uncompressedBytes <= 0) return false;
        if (compressedBytes <= 0) return true;
        return (decimal)uncompressedBytes > (decimal)compressedBytes * maxRatio;
    }

    /// <summary>测试接缝：按实际读出字节执行流式预算（生产路径由 <see cref="ExtractZipSafely"/> 调用）。</summary>
    internal static long CopyEntryWithBudget(
        Stream input,
        Stream output,
        string entryName,
        WorldImportLimits limits,
        long writtenBefore)
    {
        byte[] buffer = new byte[81920];
        long entryBytes = 0;
        int read;
        while ((read = input.Read(buffer, 0, buffer.Length)) > 0)
        {
            entryBytes += read;
            long totalAfter = writtenBefore + entryBytes;
            if (entryBytes > limits.MaxEntryUncompressedBytes)
            {
                throw new WorldImportException(L.T("Instances.Worlds.Import.EntryTooLarge",
                    "ZIP 条目「{0}」解压后过大（{1} 字节，上限 {2} 字节），已拒绝导入（疑似压缩炸弹）",
                    entryName, entryBytes, limits.MaxEntryUncompressedBytes));
            }

            if (totalAfter > limits.MaxTotalUncompressedBytes)
            {
                throw new WorldImportException(L.T("Instances.Worlds.Import.TooLarge",
                    "ZIP 解压后的总大小过大（{0} 字节，上限 {1} 字节），已拒绝导入（疑似压缩炸弹）",
                    totalAfter, limits.MaxTotalUncompressedBytes));
            }

            output.Write(buffer, 0, read);
        }

        return entryBytes;
    }

    private static void PreserveLastWriteTime(string path, ZipArchiveEntry entry)
    {
        try
        {
            // 与 ZipArchiveEntry.ExtractToFile 一致：保留条目里的修改时间（手动流式复制不会自动带上）。
            File.SetLastWriteTime(path, entry.LastWriteTime.DateTime);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentOutOfRangeException)
        {
        }
    }

    private readonly record struct PlannedEntry(ZipArchiveEntry Entry, string FullPath, bool IsDirectory);

    private static bool IsSymbolicLink(ZipArchiveEntry entry)
    {
        int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixMode == 0xA000;
    }
}
