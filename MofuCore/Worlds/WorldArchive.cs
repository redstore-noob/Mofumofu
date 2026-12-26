using System.Buffers.Binary;
using System.IO.Compression;

namespace MofuCore.Worlds;

/// <summary>存档归档（导出 / 导入）失败：不是有效存档、路径不安全、超出资源上限或磁盘空间不足。</summary>
public sealed class WorldArchiveException : InvalidOperationException
{
    public WorldArchiveException(string message)
        : base(message)
    {
    }

    public WorldArchiveException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>测试可注入的归档导入上限；生产固定使用 <see cref="Default"/>。</summary>
internal sealed record WorldArchiveLimits
{
    public static WorldArchiveLimits Default { get; } = new();

    public int MaxEntryCount { get; init; } = WorldArchive.MaxEntryCount;

    public long MaxTotalUncompressedBytes { get; init; } = WorldArchive.MaxTotalUncompressedBytes;

    public long MaxEntryUncompressedBytes { get; init; } = WorldArchive.MaxEntryUncompressedBytes;

    public long MaxEntryCompressionRatio { get; init; } = WorldArchive.MaxEntryCompressionRatio;

    public long MaxArchiveCompressionRatio { get; init; } = WorldArchive.MaxArchiveCompressionRatio;

    public long EntryCompressionRatioMinBytes { get; init; } = WorldArchive.EntryCompressionRatioMinBytes;

    public long ArchiveCompressionRatioMinBytes { get; init; } = WorldArchive.ArchiveCompressionRatioMinBytes;

    public long FreeSpaceReserveBytes { get; init; } = WorldArchive.FreeSpaceReserveBytes;

    /// <summary>测试注入的可用空间查询（返回目标目录可用字节数）；为 null 时用 <see cref="DriveInfo"/>。</summary>
    public Func<string, long?>? FreeSpaceProvider { get; init; }
}

/// <summary>
/// MofuCore 的世界归档：把存档目录导出为根布局 ZIP、把 ZIP 安全导入 saves 目录。
/// <para>
/// 导入在写盘前完成全部预检：
/// <list type="bullet">
/// <item>打开 ZIP 前先从 EOCD / ZIP64 EOCD 读取声明条目数（<see cref="MaxEntryCount"/>），
/// 避免 <see cref="ZipFile.OpenRead"/> 为超大中央目录分配内存；</item>
/// <item>条目名安全校验（拒绝绝对路径、盘符、<c>..</c>、空路径段、结尾点/空格、非法字符、Windows 保留设备名、
/// 大小写重复与文件/目录冲突），Unix 符号链接条目跳过；</item>
/// <item>声明解压体积与压缩比上限（单条目 32 GiB / 200:1，整体 64 GiB / 30:1；单条目阈值 4 KiB、整体阈值 8 MiB，
/// 比启动器侧旧的 16 KiB / 256 MiB / 50:1 启发式更严格，缩小「大量 &lt;16 KiB 小条目」绕过空间）；</item>
/// <item>磁盘可用空间预检：声明解压总量 + 余量必须小于目标卷可用空间，否则不写一个字节；</item>
/// <item>解压阶段按实际读出字节再次限流，写入前用 <see cref="FileMode.CreateNew"/> 防止别名覆盖；</item>
/// <item>全部条目先解压到 saves 下的临时暂存目录，校验 <see cref="WorldMetadata.TryLoad"/> 通过后才原子重命名为目标存档目录，
/// 失败时暂存目录整体清理，已有存档与 saves 目录不受影响。</item>
/// </list>
/// 导出与导入 ZIP 都排除 <c>session.lock</c>，且不跟随存档内的目录联接 / 符号链接。
/// </para>
/// </summary>
public static class WorldArchive
{
    public const string SessionLockFileName = WorldLock.SessionLockFileName;

    /// <summary>允许的最大条目数（含目录 / 符号链接条目）。</summary>
    public const int MaxEntryCount = 100_000;

    /// <summary>所有条目声明解压后总字节数上限（64 GiB）。</summary>
    public const long MaxTotalUncompressedBytes = 64L << 30;

    /// <summary>单个条目声明解压后字节数上限（32 GiB）。</summary>
    public const long MaxEntryUncompressedBytes = 32L << 30;

    /// <summary>单条目允许的最大压缩比（解压后 : 压缩后）；只对声明解压体积 ≥ <see cref="EntryCompressionRatioMinBytes"/> 的条目生效。</summary>
    public const long MaxEntryCompressionRatio = 200;

    /// <summary>
    /// 整份归档允许的最大压缩比（声明解压总量 : ZIP 文件体积）；只对声明解压总量 ≥ <see cref="ArchiveCompressionRatioMinBytes"/> 生效。
    /// 取 30:1：仍是正常存档（主体为已压缩的 region 数据，通常 1~3:1）的 10 倍以上余量，
    /// 但能拦下「数千个略小于单条目阈值（4 KiB）的全零条目」——计入 ZIP 头开销后这类归档实际约 33~40:1。
    /// </summary>
    public const long MaxArchiveCompressionRatio = 30;

    /// <summary>单条目压缩比检查的最小声明解压体积（4 KiB）。</summary>
    public const long EntryCompressionRatioMinBytes = 4L << 10;

    /// <summary>整体压缩比检查的最小声明解压总量（8 MiB）。</summary>
    public const long ArchiveCompressionRatioMinBytes = 8L << 20;

    /// <summary>导入前为暂存与文件系统开销预留的磁盘空间余量（64 MiB）。</summary>
    public const long FreeSpaceReserveBytes = 64L << 20;

    private static readonly StringComparison PathComparison =
        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
            ? StringComparison.OrdinalIgnoreCase
            : StringComparison.Ordinal;

    private static readonly StringComparer ZipNameComparer = StringComparer.OrdinalIgnoreCase;

    // ---------------------------------------------------------------- 导出

    /// <summary>
    /// 把存档目录导出为 ZIP（条目位于压缩包根目录，可直接重新导入）。
    /// 导出期间持有 <see cref="WorldLock"/>；存档被其他进程占用时抛 <see cref="WorldLockedException"/>。
    /// 自动排除 <c>session.lock</c>、符号链接 / 联接点目录与目标 ZIP 自身（目标位于存档目录内时）。
    /// </summary>
    public static void ExportZip(string worldDirectory, string zipPath)
    {
        ExportZipCore(worldDirectory, zipPath, CancellationToken.None);
    }

    public static Task ExportZipAsync(string worldDirectory, string zipPath, CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled(cancellationToken);
        }

        return Task.Run(() => ExportZipCore(worldDirectory, zipPath, cancellationToken), cancellationToken);
    }

    internal static void ExportZipCore(string worldDirectory, string zipPath, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        string source = NormalizeDirectory(worldDirectory);
        if (!Directory.Exists(source))
        {
            throw new WorldArchiveException("存档目录不存在：" + source);
        }

        string fullZip = Path.GetFullPath(zipPath);
        if (string.Equals(source, fullZip, PathComparison))
        {
            throw new WorldArchiveException("导出目标不能是存档目录本身：" + fullZip);
        }

        string? zipDirectory = Path.GetDirectoryName(fullZip);
        if (!string.IsNullOrEmpty(zipDirectory))
        {
            Directory.CreateDirectory(zipDirectory);
        }

        using WorldLock? held = WorldLock.TryAcquire(source)
            ?? throw new WorldLockedException("存档正被游戏或其他进程占用（session.lock 已锁定），无法导出：" + source);

        // 先列条目再创建临时文件：目标位于存档目录内时既不会把临时文件打进包里，也不会把上一次导出的旧归档再打包进去。
        List<(string FullPath, string EntryName)> files = [];
        foreach (string file in EnumerateWorldFiles(source, fullZip))
        {
            cancellationToken.ThrowIfCancellationRequested();
            files.Add((file, Path.GetRelativePath(source, file).Replace('\\', '/')));
        }

        string temporaryPath = fullZip + ".mofu-tmp-" + Guid.NewGuid().ToString("N");
        try
        {
            using (FileStream stream = new(temporaryPath, FileMode.CreateNew, FileAccess.Write, FileShare.None))
            using (ZipArchive archive = new(stream, ZipArchiveMode.Create))
            {
                foreach ((string file, string entryName) in files)
                {
                    cancellationToken.ThrowIfCancellationRequested();
                    archive.CreateEntryFromFile(file, entryName, CompressionLevel.Optimal);
                }
            }

            File.Move(temporaryPath, fullZip, overwrite: true);
        }
        catch
        {
            TryDeleteFile(temporaryPath);
            throw;
        }
    }

    // ---------------------------------------------------------------- 导入

    /// <summary>把 ZIP 导入 <paramref name="savesDirectory"/>，返回新建的存档目录绝对路径。</summary>
    public static string ImportZip(string zipPath, string savesDirectory)
    {
        return ImportZipCore(zipPath, savesDirectory, folderName: null, WorldArchiveLimits.Default, CancellationToken.None);
    }

    /// <summary>
    /// 把 ZIP 导入 <paramref name="savesDirectory"/>，使用指定的存档文件夹名（不能已存在；不合法时抛 <see cref="WorldArchiveException"/>）。
    /// </summary>
    public static string ImportZip(string zipPath, string savesDirectory, string? folderName)
    {
        return ImportZipCore(zipPath, savesDirectory, folderName, WorldArchiveLimits.Default, CancellationToken.None);
    }

    public static Task<string> ImportZipAsync(string zipPath, string savesDirectory, string? folderName = null,
        CancellationToken cancellationToken = default)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(cancellationToken);
        }

        return Task.Run(
            () => ImportZipCore(zipPath, savesDirectory, folderName, WorldArchiveLimits.Default, cancellationToken),
            cancellationToken);
    }

    internal static string ImportZip(string zipPath, string savesDirectory, string? folderName, WorldArchiveLimits limits)
    {
        return ImportZipCore(zipPath, savesDirectory, folderName, limits, CancellationToken.None);
    }

    internal static Task<string> ImportZipAsync(string zipPath, string savesDirectory, string? folderName,
        WorldArchiveLimits limits, CancellationToken cancellationToken)
    {
        if (cancellationToken.IsCancellationRequested)
        {
            return Task.FromCanceled<string>(cancellationToken);
        }

        return Task.Run(() => ImportZipCore(zipPath, savesDirectory, folderName, limits, cancellationToken), cancellationToken);
    }

    internal static string ImportZipCore(string zipPath, string savesDirectory, string? folderName,
        WorldArchiveLimits limits, CancellationToken cancellationToken)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        ArgumentException.ThrowIfNullOrWhiteSpace(savesDirectory);
        ArgumentNullException.ThrowIfNull(limits);

        string archivePath = Path.GetFullPath(zipPath);
        if (!File.Exists(archivePath))
        {
            throw new FileNotFoundException("要导入的 ZIP 不存在：" + archivePath, archivePath);
        }

        string savesRoot = Path.GetFullPath(savesDirectory);
        Directory.CreateDirectory(savesRoot);

        // 0) 打开 ZIP 前先读 EOCD / ZIP64 EOCD 的声明条目数，避免 ZipArchive 解析超大中央目录。
        ZipPreflight preflight = ZipPreflight.Read(archivePath, limits.MaxEntryCount);

        HashSet<string> files = new(ZipNameComparer);
        HashSet<string> directories = new(ZipNameComparer);
        HashSet<string> rootCandidates = new(ZipNameComparer);
        bool rootHasLevel = false;
        long declaredTotal = 0;
        List<PlannedEntry> planned = [];

        using ZipArchive archive = OpenArchive(archivePath);
            if (archive.Entries.Count > limits.MaxEntryCount)
            {
                throw TooManyEntries(archive.Entries.Count, limits.MaxEntryCount);
            }

            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string normalized = NormalizeEntryName(entry.FullName, out bool isDirectory);
                if (IsSymbolicLink(entry))
                {
                    // 符号链接条目只做名称校验后跳过：不解压，避免借链接写到存档外。
                    continue;
                }

                if (isDirectory)
                {
                    RegisterDirectory(normalized, directories, files, entry.FullName);
                    planned.Add(new PlannedEntry(entry, normalized, true));
                    continue;
                }

                RegisterFile(normalized, files, directories, entry.FullName);
                ValidateEntrySize(entry, limits);
                long length = entry.Length;
                if (length > limits.MaxTotalUncompressedBytes ||
                    declaredTotal > limits.MaxTotalUncompressedBytes - length)
                {
                    throw new WorldArchiveException(
                        $"ZIP 解压后的总大小过大（上限 {limits.MaxTotalUncompressedBytes} 字节），已拒绝导入（疑似压缩炸弹）");
                }

                declaredTotal += length;

                if (normalized is "level.dat" or "special_level.dat")
                {
                    rootHasLevel = true;
                }
                else
                {
                    int slash = normalized.IndexOf('/');
                    if (slash > 0)
                    {
                        string rest = normalized[(slash + 1)..];
                        if (rest is "level.dat" or "special_level.dat")
                        {
                            rootCandidates.Add(normalized[..slash]);
                        }
                    }
                }

                planned.Add(new PlannedEntry(entry, normalized, false));
            }

        if (files.Count == 0)
        {
            throw new WorldArchiveException("ZIP 内没有任何文件，不是有效的存档归档");
        }

        string prefix;
        if (rootHasLevel)
        {
            prefix = string.Empty;
        }
        else if (rootCandidates.Count == 1)
        {
            prefix = rootCandidates.First() + "/";
        }
        else if (rootCandidates.Count > 1)
        {
            throw new WorldArchiveException(
                "ZIP 内包含多个顶层存档文件夹（" + string.Join(", ", rootCandidates.Order(StringComparer.OrdinalIgnoreCase)) +
                "），无法确定要导入哪一个");
        }
        else
        {
            throw new WorldArchiveException("ZIP 内不是有效的存档（缺少 level.dat / special_level.dat）");
        }

        ValidateArchiveRatio(declaredTotal, preflight.FileLength, limits);

        // 磁盘空间预检：声明解压总量 + 余量必须小于目标卷可用空间。
        EnsureFreeSpace(savesRoot, declaredTotal, limits.FreeSpaceReserveBytes, limits.FreeSpaceProvider);

        string target = ResolveTargetDirectory(savesRoot, archivePath, prefix, folderName);

        string staging = Path.Combine(savesRoot, ".mofumofu-import-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            string stagingFull = Path.GetFullPath(staging);
            long writtenTotal = 0;
            foreach (PlannedEntry item in planned)
            {
                cancellationToken.ThrowIfCancellationRequested();
                string relative = item.RelativePath;
                if (prefix.Length > 0)
                {
                    if (!relative.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                    {
                        // 单个世界文件夹旁边的 __MACOSX / 说明文件等噪音不导入。
                        continue;
                    }

                    relative = relative[prefix.Length..];
                }

                if (relative.Length == 0)
                {
                    continue;
                }

                string destination = Path.GetFullPath(Path.Combine(stagingFull, relative.Replace('/', Path.DirectorySeparatorChar)));
                if (!destination.StartsWith(stagingFull + Path.DirectorySeparatorChar, PathComparison))
                {
                    throw new WorldArchiveException("ZIP 内路径越出目标目录：「" + item.Entry.FullName + "」");
                }

                if (item.IsDirectory)
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                if (string.Equals(relative, SessionLockFileName, StringComparison.OrdinalIgnoreCase))
                {
                    // 锁文件不导入：避免把其他机器的残留锁带进新存档。
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    throw new WorldArchiveException("ZIP 内存在重复或冲突的条目（大小写不同，或同名文件与文件夹冲突）：「" +
                                                    item.Entry.FullName + "」");
                }

                CopyEntryWithBudget(item.Entry, destination, limits, ref writtenTotal, cancellationToken);
            }

            if (!WorldMetadata.TryLoad(staging, out _, out string? error))
            {
                throw new WorldArchiveException("导入的文件不是可读取的存档：" + error);
            }

            Directory.Move(staging, target);
        }
        finally
        {
            if (Directory.Exists(staging))
            {
                try
                {
                    SafeFileSystem.DeleteDirectoryTree(staging);
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException)
                {
                }
            }
        }

        return target;
    }

    // ---------------------------------------------------------------- 共享校验（数据包 / 服务器复用）

    /// <summary>
    /// 校验并规范化 ZIP 条目名：统一为 <c>/</c> 分隔、去掉目录条目结尾的 <c>/</c>。
    /// 拒绝空名、绝对路径、盘符、<c>.</c>/<c>..</c>、空路径段、结尾点或空格、非法字符与保留设备名。
    /// </summary>
    internal static string NormalizeEntryName(string? rawName, out bool isDirectory)
    {
        isDirectory = false;
        string name = (rawName ?? string.Empty).Replace('\\', '/');
        if (name.Length == 0)
        {
            throw new WorldArchiveException("ZIP 包含空的条目名");
        }

        if (name.StartsWith('/'))
        {
            throw new WorldArchiveException("ZIP 包含绝对路径条目：「" + rawName + "」");
        }

        if (name.Length > 1 && name[1] == ':')
        {
            throw new WorldArchiveException("ZIP 条目包含盘符：「" + rawName + "」");
        }

        if (name.EndsWith('/'))
        {
            isDirectory = true;
            name = name[..^1];
        }

        if (name.Length == 0)
        {
            throw new WorldArchiveException("ZIP 包含非法条目名：「" + rawName + "」");
        }

        string[] segments = name.Split('/');
        foreach (string segment in segments)
        {
            if (segment is "." or "..")
            {
                throw new WorldArchiveException("ZIP 包含不安全的相对路径（. 或 ..）：「" + rawName + "」");
            }

            string? problem = SafeNames.GetSegmentProblem(segment);
            if (problem is not null)
            {
                throw new WorldArchiveException("ZIP 条目名不安全（" + problem + "）：「" + rawName + "」");
            }
        }

        return string.Join('/', segments);
    }

    internal static bool IsSymbolicLink(ZipArchiveEntry entry)
    {
        const int unixFileTypeMask = 0xF000;
        const int unixSymlink = 0xA000;
        int mode = (entry.ExternalAttributes >> 16) & unixFileTypeMask;
        return mode == unixSymlink;
    }

    internal static void ValidateEntrySize(ZipArchiveEntry entry, WorldArchiveLimits limits)
    {
        long length = entry.Length;
        if (length > limits.MaxEntryUncompressedBytes)
        {
            throw new WorldArchiveException(
                $"ZIP 条目「{entry.FullName}」解压后过大（{length} 字节，上限 {limits.MaxEntryUncompressedBytes} 字节），已拒绝导入（疑似压缩炸弹）");
        }

        if (limits.MaxEntryCompressionRatio <= 0 || length < limits.EntryCompressionRatioMinBytes)
        {
            return;
        }

        long compressed = entry.CompressedLength;
        if (compressed <= 0)
        {
            compressed = 1;
        }

        if (length / limits.MaxEntryCompressionRatio > compressed)
        {
            throw new WorldArchiveException(
                $"ZIP 条目「{entry.FullName}」压缩比异常（解压后 {length} 字节 / 压缩后 {compressed} 字节，上限 {limits.MaxEntryCompressionRatio}:1），已拒绝导入（疑似压缩炸弹）");
        }
    }

    internal static void ValidateArchiveRatio(long declaredTotal, long archiveLength, WorldArchiveLimits limits)
    {
        if (limits.MaxArchiveCompressionRatio <= 0 || declaredTotal < limits.ArchiveCompressionRatioMinBytes)
        {
            return;
        }

        long archiveBytes = archiveLength > 0 ? archiveLength : 1;
        if (declaredTotal / limits.MaxArchiveCompressionRatio > archiveBytes)
        {
            throw new WorldArchiveException(
                $"ZIP 压缩比异常（声明解压总量 {declaredTotal} 字节 / ZIP 体积 {archiveBytes} 字节，上限 {limits.MaxArchiveCompressionRatio}:1），已拒绝导入（疑似压缩炸弹）");
        }
    }

    /// <summary>磁盘可用空间预检：不满足时抛 <see cref="WorldArchiveException"/>。</summary>
    internal static void EnsureFreeSpace(string targetDirectory, long declaredBytes, long reserveBytes,
        Func<string, long?>? freeSpaceProvider)
    {
        if (declaredBytes < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(declaredBytes));
        }

        long required = reserveBytes > 0 && declaredBytes > long.MaxValue - reserveBytes
            ? long.MaxValue
            : declaredBytes + Math.Max(0, reserveBytes);
        long? available = freeSpaceProvider is not null
            ? freeSpaceProvider(targetDirectory)
            : GetAvailableFreeSpace(targetDirectory);
        if (available is { } free && free < required)
        {
            throw new WorldArchiveException(
                $"磁盘可用空间不足（需要约 {required} 字节，目标卷剩余 {free} 字节）：{targetDirectory}");
        }
    }

    internal static long? GetAvailableFreeSpace(string path)
    {
        try
        {
            string? root = Path.GetPathRoot(Path.GetFullPath(path));
            if (string.IsNullOrEmpty(root))
            {
                return null;
            }

            // Unix 上挂载点未必等于 "/" 或卷根，逐级向上找最接近的已存在目录对应的挂载卷。
            DriveInfo? best = null;
            foreach (DriveInfo drive in DriveInfo.GetDrives())
            {
                try
                {
                    if (!drive.IsReady)
                    {
                        continue;
                    }

                    string name = Path.GetFullPath(drive.Name);
                    if (!Path.GetFullPath(path).StartsWith(name, PathComparison))
                    {
                        continue;
                    }

                    if (best is null || name.Length > Path.GetFullPath(best.Name).Length)
                    {
                        best = drive;
                    }
                }
                catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException)
                {
                }
            }

            if (best is not null)
            {
                return best.AvailableFreeSpace;
            }

            return null;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or ArgumentException or NotSupportedException)
        {
            return null;
        }
    }

    internal static bool PathsEqual(string left, string right) => string.Equals(left, right, PathComparison);

    internal static void TryDeleteFile(string path)
    {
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

    // ---------------------------------------------------------------- 内部实现

    private readonly record struct PlannedEntry(ZipArchiveEntry Entry, string RelativePath, bool IsDirectory);

    private static IEnumerable<string> EnumerateWorldFiles(string worldDirectory, string? excludedFullPath)
    {
        EnumerationOptions options = new()
        {
            RecurseSubdirectories = true,
            AttributesToSkip = FileAttributes.ReparsePoint,
            IgnoreInaccessible = false,
            ReturnSpecialDirectories = false,
        };
        foreach (string file in Directory.EnumerateFiles(worldDirectory, "*", options))
        {
            string relative = Path.GetRelativePath(worldDirectory, file);
            if (string.Equals(relative, SessionLockFileName, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (excludedFullPath is not null && PathsEqual(Path.GetFullPath(file), excludedFullPath))
            {
                continue;
            }

            yield return file;
        }
    }

    private static ZipArchive OpenArchive(string archivePath)
    {
        try
        {
            return ZipFile.OpenRead(archivePath);
        }
        catch (InvalidDataException e)
        {
            throw new WorldArchiveException("无法打开 ZIP：" + e.Message, e);
        }
    }

    internal static void RegisterDirectory(string path, HashSet<string> directories, HashSet<string> files, string rawName)
    {
        string current = path;
        while (current.Length > 0)
        {
            if (files.Contains(current))
            {
                throw Conflict(rawName);
            }

            directories.Add(current);
            int slash = current.LastIndexOf('/');
            if (slash < 0)
            {
                break;
            }

            current = current[..slash];
        }
    }

    internal static void RegisterFile(string path, HashSet<string> files, HashSet<string> directories, string rawName)
    {
        if (directories.Contains(path) || !files.Add(path))
        {
            throw Conflict(rawName);
        }

        int slash = path.LastIndexOf('/');
        string current = slash > 0 ? path[..slash] : string.Empty;
        while (current.Length > 0)
        {
            if (files.Contains(current))
            {
                throw Conflict(rawName);
            }

            directories.Add(current);
            slash = current.LastIndexOf('/');
            if (slash < 0)
            {
                break;
            }

            current = current[..slash];
        }
    }

    private static WorldArchiveException Conflict(string rawName)
    {
        return new WorldArchiveException(
            "ZIP 内存在重复或冲突的条目（大小写不同，或同名文件与文件夹冲突）：「" + rawName + "」");
    }

    private static WorldArchiveException TooManyEntries(long count, int limit)
    {
        return new WorldArchiveException($"ZIP 条目数量过多（{count} 个，上限 {limit} 个），已拒绝导入（疑似压缩炸弹）");
    }

    private static string ResolveTargetDirectory(string savesRoot, string archivePath, string prefix, string? folderName)
    {
        if (folderName is not null)
        {
            string trimmed = folderName.Trim();
            if (!SafeNames.IsValidSegment(trimmed))
            {
                throw new WorldArchiveException("存档文件夹名不合法：" + folderName);
            }

            string explicitTarget = Path.Combine(savesRoot, trimmed);
            if (Directory.Exists(explicitTarget) || File.Exists(explicitTarget))
            {
                throw new WorldArchiveException("目标存档文件夹已存在：" + explicitTarget);
            }

            return explicitTarget;
        }

        string raw = prefix.Length > 0 ? prefix[..^1] : Path.GetFileNameWithoutExtension(archivePath);
        string baseName = SafeNames.ToSafeSegment(raw, "ImportedWorld");
        string target = Path.Combine(savesRoot, baseName);
        for (int suffix = 2; Directory.Exists(target) || File.Exists(target); suffix++)
        {
            target = Path.Combine(savesRoot, $"{baseName} ({suffix})");
        }

        return target;
    }

    internal static void CopyEntryWithBudget(ZipArchiveEntry entry, string destination, WorldArchiveLimits limits,
        ref long writtenTotal, CancellationToken cancellationToken)
    {
        using Stream source = entry.Open();
        DateTime lastWriteTime = DateTime.MinValue;
        try
        {
            lastWriteTime = entry.LastWriteTime.LocalDateTime;
        }
        catch (ArgumentOutOfRangeException)
        {
        }

        using (FileStream target = new(destination, FileMode.CreateNew, FileAccess.Write, FileShare.None))
        {
            byte[] buffer = new byte[81920];
            long entryWritten = 0;
            int read;
            while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
            {
                cancellationToken.ThrowIfCancellationRequested();
                entryWritten += read;
                writtenTotal += read;
                if (entryWritten > limits.MaxEntryUncompressedBytes)
                {
                    throw new WorldArchiveException(
                        $"ZIP 条目「{entry.FullName}」实际解压大小超过上限 {limits.MaxEntryUncompressedBytes} 字节，已拒绝导入（疑似压缩炸弹）");
                }

                if (writtenTotal > limits.MaxTotalUncompressedBytes)
                {
                    throw new WorldArchiveException(
                        $"ZIP 实际解压总大小超过上限 {limits.MaxTotalUncompressedBytes} 字节，已拒绝导入（疑似压缩炸弹）");
                }

                target.Write(buffer, 0, read);
            }
        }

        if (lastWriteTime != DateTime.MinValue)
        {
            try
            {
                File.SetLastWriteTime(destination, lastWriteTime);
            }
            catch (Exception e) when (e is ArgumentOutOfRangeException or IOException or UnauthorizedAccessException)
            {
            }
        }
    }

    private static string NormalizeDirectory(string directory)
    {
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(directory));
    }

    /// <summary>打开 ZIP 前的轻量预检：只读文件尾部 EOCD / ZIP64 定位记录，不解析中央目录。</summary>
    internal readonly record struct ZipPreflight(long EntryCount, long CentralDirectoryOffset, long CentralDirectorySize, long FileLength)
    {
        public static ZipPreflight Read(string archivePath, long maxEntryCount)
        {
            FileInfo info = new(archivePath);
            long fileLength = info.Length;
            if (fileLength < 22)
            {
                throw new WorldArchiveException("不是有效的 ZIP 文件（文件过小）");
            }

            int tailLength = (int)Math.Min(fileLength, 22 + ushort.MaxValue);
            byte[] tail = new byte[tailLength];
            using (FileStream stream = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read))
            {
                stream.Seek(fileLength - tailLength, SeekOrigin.Begin);
                ReadExactly(stream, tail);
            }

            int eocdIndex = -1;
            for (int i = tailLength - 22; i >= 0; i--)
            {
                if (tail[i] == 0x50 && tail[i + 1] == 0x4B && tail[i + 2] == 0x05 && tail[i + 3] == 0x06)
                {
                    int commentLength = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(i + 20, 2));
                    if (i + 22 + commentLength == tailLength)
                    {
                        eocdIndex = i;
                        break;
                    }
                }
            }

            if (eocdIndex < 0)
            {
                throw new WorldArchiveException("不是有效的 ZIP 文件（找不到中央目录结束记录）");
            }

            long entries = BinaryPrimitives.ReadUInt16LittleEndian(tail.AsSpan(eocdIndex + 10, 2));
            long cdSize = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdIndex + 12, 4));
            long cdOffset = BinaryPrimitives.ReadUInt32LittleEndian(tail.AsSpan(eocdIndex + 16, 4));
            long eocdFileOffset = fileLength - tailLength + eocdIndex;

            bool needsZip64 = entries == ushort.MaxValue || cdSize == uint.MaxValue || cdOffset == uint.MaxValue;
            if (needsZip64)
            {
                TryReadZip64(archivePath, fileLength, eocdFileOffset, ref entries, ref cdSize, ref cdOffset);
            }

            if (entries < 0 || cdSize < 0 || cdOffset < 0)
            {
                throw new WorldArchiveException("不是有效的 ZIP 文件（中央目录字段损坏）");
            }

            if (entries > maxEntryCount)
            {
                throw TooManyEntries(entries, (int)Math.Min(maxEntryCount, int.MaxValue));
            }

            if (cdSize > fileLength || cdOffset > fileLength)
            {
                throw new WorldArchiveException("不是有效的 ZIP 文件（中央目录越出文件范围）");
            }

            return new ZipPreflight(entries, cdOffset, cdSize, fileLength);
        }

        private static void TryReadZip64(string archivePath, long fileLength, long eocdFileOffset,
            ref long entries, ref long cdSize, ref long cdOffset)
        {
            if (eocdFileOffset < 20)
            {
                return;
            }

            byte[] locator = new byte[20];
            byte[] record = new byte[56];
            using FileStream stream = new(archivePath, FileMode.Open, FileAccess.Read, FileShare.Read);
            stream.Seek(eocdFileOffset - 20, SeekOrigin.Begin);
            ReadExactly(stream, locator);
            if (locator[0] != 0x50 || locator[1] != 0x4B || locator[2] != 0x06 || locator[3] != 0x07)
            {
                return;
            }

            long recordOffset = BinaryPrimitives.ReadInt64LittleEndian(locator.AsSpan(8, 8));
            if (recordOffset < 0 || recordOffset > fileLength - 56)
            {
                return;
            }

            stream.Seek(recordOffset, SeekOrigin.Begin);
            ReadExactly(stream, record);
            if (record[0] != 0x50 || record[1] != 0x4B || record[2] != 0x06 || record[3] != 0x06)
            {
                return;
            }

            entries = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(32, 8));
            cdSize = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(40, 8));
            cdOffset = BinaryPrimitives.ReadInt64LittleEndian(record.AsSpan(48, 8));
        }

        private static void ReadExactly(Stream stream, byte[] buffer)
        {
            int offset = 0;
            while (offset < buffer.Length)
            {
                int read = stream.Read(buffer, offset, buffer.Length - offset);
                if (read <= 0)
                {
                    throw new WorldArchiveException("不是有效的 ZIP 文件（读取中央目录结束记录时意外结束）");
                }

                offset += read;
            }
        }
    }
}
