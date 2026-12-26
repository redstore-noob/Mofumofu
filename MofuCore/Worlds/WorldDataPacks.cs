using System.IO.Compression;
using System.Text;
using System.Text.Json;

namespace MofuCore.Worlds;

/// <summary>存档 datapacks 目录下的一个数据包（目录形式或 zip 形式，启用或禁用）。</summary>
public sealed class WorldDataPack
{
    /// <summary>数据包显示名：目录形式为文件夹名，zip 形式为去掉 <c>.zip</c> / <c>.disabled</c> 的文件名。</summary>
    public required string Id { get; init; }

    /// <summary>磁盘上的实际名称（目录名或包含 <c>.disabled</c> 的 zip 文件名）。</summary>
    public required string FileName { get; init; }

    /// <summary>数据包目录 / zip 文件的绝对路径。</summary>
    public required string FullPath { get; init; }

    public bool IsDirectory { get; init; }

    public bool Enabled { get; init; }

    /// <summary><c>pack.mcmeta</c> 中 <c>pack.description</c> 的纯文本（字符串或文本组件）；无法解析时为 null。</summary>
    public string? Description { get; init; }

    /// <summary><c>pack.mcmeta</c> 中 <c>pack.pack_format</c>；缺失或无法解析时为 null。</summary>
    public int? PackFormat { get; init; }

    /// <summary>是否包含图标 <c>pack.png</c>（目录内文件或 zip 根条目）。</summary>
    public bool HasIcon { get; init; }
}

/// <summary>
/// 世界数据包管理（对齐 HMCL <c>DataPack</c> / <c>DataPackListPage</c>）：
/// <list type="bullet">
/// <item>目录形式：启用 = 存在 <c>pack.mcmeta</c>，禁用 = 改名为 <c>pack.mcmeta.disabled</c>；</item>
/// <item>zip 形式：启用 = <c>name.zip</c>，禁用 = <c>name.zip.disabled</c>；</item>
/// <item>添加支持单包 zip（根目录含 <c>pack.mcmeta</c>，原样复制 zip）与整合包形式的 zip（含 <c>datapacks/</c> 目录，安全解压其中的数据包）；</item>
/// <item>所有写操作先检查 <see cref="WorldLock"/>：存档被游戏占用时抛 <see cref="WorldLockedException"/>；</item>
/// <item>解压与删除不跟随符号链接 / 联接点，条目名、解压体积与压缩比复用 <see cref="WorldArchive"/> 的守卫。</item>
/// </list>
/// </summary>
public static class WorldDataPacks
{
    public const string FolderName = "datapacks";
    public const string McMetaFileName = "pack.mcmeta";
    public const string DisabledMcMetaFileName = "pack.mcmeta.disabled";
    public const string DisabledSuffix = ".disabled";
    public const string ZipExtension = ".zip";
    public const string IconFileName = "pack.png";

    /// <summary>pack.mcmeta 允许读取的最大字节数（1 MiB）。</summary>
    public const int MaxMcMetaBytes = 1 << 20;

    /// <summary>单个数据包 zip 文件允许的最大体积（512 MiB）。</summary>
    public const long MaxDataPackZipBytes = 512L << 20;

    private static readonly Encoding StrictUtf8 = new UTF8Encoding(encoderShouldEmitUTF8Identifier: false, throwOnInvalidBytes: false);

    // ---------------------------------------------------------------- 列举

    /// <summary>
    /// 列举存档 <c>datapacks</c> 目录下的数据包（按 Id 忽略大小写排序，Id 相同按文件名）。
    /// 目录不存在时返回空列表；忽略不是数据包的条目、符号链接 / 联接点与无法读取的条目。
    /// </summary>
    public static IReadOnlyList<WorldDataPack> List(string worldDirectory)
    {
        string world = NormalizeWorld(worldDirectory);
        string directory = Path.Combine(world, FolderName);
        List<WorldDataPack> packs = [];
        if (!Directory.Exists(directory))
        {
            return packs;
        }

        string[] entries;
        try
        {
            entries = Directory.GetFileSystemEntries(directory);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return packs;
        }

        foreach (string entryPath in entries)
        {
            FileAttributes attributes;
            try
            {
                attributes = File.GetAttributes(entryPath);
            }
            catch (Exception e) when (e is IOException or UnauthorizedAccessException)
            {
                continue;
            }

            if ((attributes & FileAttributes.ReparsePoint) != 0)
            {
                continue;
            }

            string name = Path.GetFileName(entryPath);
            if ((attributes & FileAttributes.Directory) != 0)
            {
                LoadDirectoryPack(entryPath, name, packs);
            }
            else
            {
                LoadZipPack(entryPath, name, packs);
            }
        }

        packs.Sort((left, right) =>
        {
            int byId = StringComparer.OrdinalIgnoreCase.Compare(left.Id, right.Id);
            return byId != 0 ? byId : StringComparer.Ordinal.Compare(left.FileName, right.FileName);
        });
        return packs;
    }

    private static void LoadDirectoryPack(string path, string name, List<WorldDataPack> packs)
    {
        string enabledMeta = Path.Combine(path, McMetaFileName);
        string disabledMeta = Path.Combine(path, DisabledMcMetaFileName);
        bool enabled = File.Exists(enabledMeta);
        string? metaPath = enabled ? enabledMeta : File.Exists(disabledMeta) ? disabledMeta : null;
        if (metaPath is null)
        {
            return;
        }

        (string? description, int? format) = ReadPackMetaFile(metaPath);
        packs.Add(new WorldDataPack
        {
            Id = name,
            FileName = name,
            FullPath = path,
            IsDirectory = true,
            Enabled = enabled,
            Description = description,
            PackFormat = format,
            HasIcon = IsRegularFile(Path.Combine(path, IconFileName)),
        });
    }

    private static void LoadZipPack(string path, string name, List<WorldDataPack> packs)
    {
        bool disabled = name.EndsWith(ZipExtension + DisabledSuffix, StringComparison.OrdinalIgnoreCase);
        bool enabled = name.EndsWith(ZipExtension, StringComparison.OrdinalIgnoreCase);
        if (!disabled && !enabled)
        {
            return;
        }

        string id = disabled
            ? name[..^(ZipExtension.Length + DisabledSuffix.Length)]
            : name[..^ZipExtension.Length];
        if (id.Length == 0)
        {
            return;
        }

        ZipPackInfo info;
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(path);
            ZipArchiveEntry? metaEntry = FindRootEntry(archive, McMetaFileName);
            if (metaEntry is null)
            {
                return;
            }

            long metaLength = metaEntry.Length;
            if (metaLength < 0 || metaLength > MaxMcMetaBytes)
            {
                info = new ZipPackInfo(null, null, FindRootEntry(archive, IconFileName) is not null);
            }
            else
            {
                byte[] bytes = ReadEntryBytes(metaEntry, MaxMcMetaBytes, out bool overflow);
                (string? description, int? format) = overflow
                    ? (null, null)
                    : ParsePackMeta(StrictUtf8.GetString(bytes));
                info = new ZipPackInfo(description, format, FindRootEntry(archive, IconFileName) is not null);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or InvalidDataException)
        {
            return;
        }

        packs.Add(new WorldDataPack
        {
            Id = id,
            FileName = name,
            FullPath = path,
            IsDirectory = false,
            Enabled = !disabled,
            Description = info.Description,
            PackFormat = info.PackFormat,
            HasIcon = info.HasIcon,
        });
    }

    private readonly record struct ZipPackInfo(string? Description, int? PackFormat, bool HasIcon);

    // ---------------------------------------------------------------- 启用 / 禁用

    /// <summary>
    /// 启用或禁用数据包。目录包改 <c>pack.mcmeta</c> ↔ <c>pack.mcmeta.disabled</c>，
    /// zip 包改 <c>name.zip</c> ↔ <c>name.zip.disabled</c>。
    /// <paramref name="idOrFileName"/> 可以是完整文件名（含扩展名与 .disabled）或 Id（必须唯一匹配）。
    /// </summary>
    public static void SetEnabled(string worldDirectory, string idOrFileName, bool enabled)
    {
        string world = NormalizeWorld(worldDirectory);
        EnsureWorldExists(world);
        WorldIcon.ThrowIfLockedByOtherProcess(world);
        WorldDataPack pack = ResolvePack(world, idOrFileName);
        if (pack.Enabled == enabled)
        {
            return;
        }

        if (pack.IsDirectory)
        {
            string enabledMeta = Path.Combine(pack.FullPath, McMetaFileName);
            string disabledMeta = Path.Combine(pack.FullPath, DisabledMcMetaFileName);
            string source = enabled ? disabledMeta : enabledMeta;
            string target = enabled ? enabledMeta : disabledMeta;
            if (File.Exists(target))
            {
                throw new WorldEditException("数据包状态文件冲突，目标已存在：" + Path.GetFileName(target));
            }

            if (!File.Exists(source))
            {
                throw new WorldEditException("数据包缺少状态文件：" + Path.GetFileName(source));
            }

            File.Move(source, target);
            return;
        }

        string directory = Path.Combine(world, FolderName);
        string targetName = enabled
            ? pack.FileName[..^DisabledSuffix.Length]
            : pack.FileName + DisabledSuffix;
        string targetPath = Path.Combine(directory, targetName);
        if (WorldArchive.PathsEqual(Path.GetFullPath(targetPath), Path.GetFullPath(pack.FullPath)))
        {
            return;
        }

        if (File.Exists(targetPath) || Directory.Exists(targetPath))
        {
            throw new WorldEditException("目标文件已存在：" + targetName);
        }

        File.Move(pack.FullPath, targetPath);
    }

    // ---------------------------------------------------------------- 删除

    /// <summary>删除数据包（目录或 zip，启用或禁用均可）。</summary>
    public static void Delete(string worldDirectory, string idOrFileName)
    {
        string world = NormalizeWorld(worldDirectory);
        EnsureWorldExists(world);
        WorldIcon.ThrowIfLockedByOtherProcess(world);
        WorldDataPack pack = ResolvePack(world, idOrFileName);
        if (pack.IsDirectory)
        {
            SafeFileSystem.DeleteDirectoryTree(pack.FullPath);
        }
        else
        {
            File.Delete(pack.FullPath);
        }
    }

    // ---------------------------------------------------------------- 添加

    /// <summary>
    /// 从 zip 添加数据包，返回本次新增的数据包列表。
    /// <list type="bullet">
    /// <item>单包 zip：根目录有 <c>pack.mcmeta</c>；校验 pack.mcmeta 后把 zip 复制为 <c>datapacks/&lt;zip 文件名&gt;</c>。</item>
    /// <item>整合包 zip：包含 <c>datapacks/</c> 目录；把其中内容安全解压到 <c>datapacks/</c>（跳过符号链接与目录外条目）。</item>
    /// </list>
    /// <paramref name="overwrite"/> 为 false 时遇到同名数据包（按 Id 忽略大小写）抛 <see cref="WorldEditException"/> 且不落盘；
    /// 为 true 时先完整暂存 / 校验成功后才删除旧包并换入新包。
    /// </summary>
    public static IReadOnlyList<WorldDataPack> Add(string worldDirectory, string zipPath, bool overwrite = false)
    {
        string world = NormalizeWorld(worldDirectory);
        EnsureWorldExists(world);
        ArgumentException.ThrowIfNullOrWhiteSpace(zipPath);
        string sourceZip = Path.GetFullPath(zipPath);
        if (!File.Exists(sourceZip))
        {
            throw new FileNotFoundException("要添加的数据包 ZIP 不存在：" + sourceZip, sourceZip);
        }

        WorldIcon.ThrowIfLockedByOtherProcess(world);
        long zipLength = new FileInfo(sourceZip).Length;
        if (zipLength > MaxDataPackZipBytes)
        {
            throw new WorldArchiveException($"数据包 ZIP 过大（{zipLength} 字节，上限 {MaxDataPackZipBytes} 字节）：{sourceZip}");
        }

        WorldArchive.ZipPreflight.Read(sourceZip, WorldArchive.MaxEntryCount);

        string datapacksDirectory = Path.Combine(world, FolderName);
        Directory.CreateDirectory(datapacksDirectory);

        using ZipArchive archive = OpenZip(sourceZip);
        if (archive.Entries.Count > WorldArchive.MaxEntryCount)
        {
            throw new WorldArchiveException(
                $"ZIP 条目数量过多（{archive.Entries.Count} 个，上限 {WorldArchive.MaxEntryCount} 个），已拒绝添加（疑似压缩炸弹）");
        }

        HashSet<string> files = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> directories = new(StringComparer.OrdinalIgnoreCase);
        List<PlannedPackEntry> planned = [];
        bool hasRootMeta = false;
        bool hasDataPacksFolder = false;
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            string normalized = WorldArchive.NormalizeEntryName(entry.FullName, out bool isDirectory);
            if (WorldArchive.IsSymbolicLink(entry))
            {
                continue;
            }

            if (isDirectory)
            {
                WorldArchive.RegisterDirectory(normalized, directories, files, entry.FullName);
                planned.Add(new PlannedPackEntry(entry, normalized, true));
                continue;
            }

            WorldArchive.RegisterFile(normalized, files, directories, entry.FullName);
            if (normalized == McMetaFileName)
            {
                hasRootMeta = true;
            }

            if (normalized == FolderName || normalized.StartsWith(FolderName + "/", StringComparison.Ordinal))
            {
                hasDataPacksFolder = true;
            }

            planned.Add(new PlannedPackEntry(entry, normalized, false));
        }

        if (!planned.Any(item => !item.IsDirectory))
        {
            throw new WorldArchiveException("ZIP 为空，无法作为数据包添加");
        }

        if (hasDataPacksFolder)
        {
            return AddBundle(world, datapacksDirectory, planned, overwrite, zipLength);
        }

        if (!hasRootMeta)
        {
            throw new WorldArchiveException("不是有效的数据包 ZIP：缺少 pack.mcmeta（整合包需包含 datapacks/ 目录）");
        }

        ZipArchiveEntry metaEntry = planned.First(item => !item.IsDirectory && item.RelativePath == McMetaFileName).Entry;
        if (!IsValidPackMeta(metaEntry))
        {
            throw new WorldArchiveException("不是有效的数据包：pack.mcmeta 不是合法 JSON 或缺少 pack 对象");
        }

        WorldArchiveLimits limits = WorldArchiveLimits.Default;
        long declaredTotal = 0;
        foreach (PlannedPackEntry item in planned)
        {
            if (item.IsDirectory)
            {
                continue;
            }

            WorldArchive.ValidateEntrySize(item.Entry, limits);
            long length = item.Entry.Length;
            if (length > limits.MaxTotalUncompressedBytes || declaredTotal > limits.MaxTotalUncompressedBytes - length)
            {
                throw new WorldArchiveException("数据包解压后的总大小超过上限，已拒绝添加（疑似压缩炸弹）");
            }

            declaredTotal += length;
        }

        WorldArchive.ValidateArchiveRatio(declaredTotal, zipLength, limits);

        string stem = Path.GetFileNameWithoutExtension(sourceZip);
        if (!SafeNames.IsValidSegment(stem))
        {
            throw new WorldArchiveException("数据包文件名不合法（含非法字符、结尾点/空格或保留设备名）：" + Path.GetFileName(sourceZip));
        }

        string targetName = stem + ZipExtension;
        string targetPath = Path.Combine(datapacksDirectory, targetName);
        List<WorldDataPack> existing = List(world)
            .Where(pack => string.Equals(pack.Id, stem, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (existing.Count > 0 && !overwrite)
        {
            throw new WorldEditException("同名数据包已存在：" + stem);
        }

        if (existing.Count == 0 && (File.Exists(targetPath) || Directory.Exists(targetPath)))
        {
            throw new WorldEditException("目标数据包已存在：" + targetName);
        }

        string temporaryPath = Path.Combine(datapacksDirectory, ".mofu-tmp-" + Guid.NewGuid().ToString("N"));
        File.Copy(sourceZip, temporaryPath, overwrite: false);
        try
        {
            foreach (WorldDataPack old in existing)
            {
                DeletePackFile(old);
            }

            File.Move(temporaryPath, targetPath);
        }
        catch
        {
            WorldArchive.TryDeleteFile(temporaryPath);
            throw;
        }

        return List(world)
            .Where(pack => string.Equals(pack.FileName, targetName, StringComparison.OrdinalIgnoreCase))
            .ToList();
    }

    private static IReadOnlyList<WorldDataPack> AddBundle(string world, string datapacksDirectory,
        List<PlannedPackEntry> planned, bool overwrite, long zipLength)
    {
        // 只取 datapacks/ 下的条目，去掉前缀后作为目标相对路径。
        List<(ZipArchiveEntry Entry, string Relative, bool IsDirectory)> items = [];
        List<PlannedPackEntry> relativeFiles = [];
        foreach (PlannedPackEntry item in planned)
        {
            if (item.RelativePath == FolderName)
            {
                continue;
            }

            if (!item.RelativePath.StartsWith(FolderName + "/", StringComparison.Ordinal))
            {
                continue;
            }

            string relative = item.RelativePath[(FolderName.Length + 1)..];
            if (relative.Length == 0)
            {
                continue;
            }

            items.Add((item.Entry, relative, item.IsDirectory));
            relativeFiles.Add(new PlannedPackEntry(item.Entry, relative, item.IsDirectory));
        }

        if (!relativeFiles.Any(item => !item.IsDirectory))
        {
            throw new WorldArchiveException("整合包 ZIP 的 datapacks/ 目录为空");
        }

        WorldArchiveLimits limits = WorldArchiveLimits.Default;
        long declaredTotal = 0;
        foreach (PlannedPackEntry item in relativeFiles)
        {
            if (item.IsDirectory)
            {
                continue;
            }

            WorldArchive.ValidateEntrySize(item.Entry, limits);
            long length = item.Entry.Length;
            if (length > limits.MaxTotalUncompressedBytes || declaredTotal > limits.MaxTotalUncompressedBytes - length)
            {
                throw new WorldArchiveException("数据包解压后的总大小超过上限，已拒绝添加（疑似压缩炸弹）");
            }

            declaredTotal += length;
        }

        WorldArchive.ValidateArchiveRatio(declaredTotal, zipLength, limits);
        WorldArchive.EnsureFreeSpace(world, declaredTotal, limits.FreeSpaceReserveBytes, null);

        HashSet<string> topNames = new(StringComparer.OrdinalIgnoreCase);
        HashSet<string> topIds = new(StringComparer.OrdinalIgnoreCase);
        foreach (var item in items)
        {
            string relative = item.Relative;
            int slash = relative.IndexOf('/');
            string top = slash > 0 ? relative[..slash] : relative;
            if (!topNames.Add(top))
            {
                continue;
            }

            topIds.Add(DerivePackId(top));
        }

        List<WorldDataPack> existing = List(world).ToList();
        List<WorldDataPack> collisions = existing
            .Where(pack => topIds.Contains(pack.Id) || topNames.Contains(pack.FileName))
            .ToList();
        if (collisions.Count > 0 && !overwrite)
        {
            throw new WorldEditException("同名数据包已存在：" + string.Join("、", collisions.Select(pack => pack.Id)));
        }

        string staging = Path.Combine(world, ".mofu-datapack-tmp-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(staging);
        try
        {
            long writtenTotal = 0;
            foreach ((ZipArchiveEntry entry, string relative, bool isDirectory) in items)
            {
                string destination = Path.GetFullPath(Path.Combine(staging, relative.Replace('/', Path.DirectorySeparatorChar)));
                string stagingFull = Path.GetFullPath(staging);
                if (!destination.StartsWith(stagingFull + Path.DirectorySeparatorChar,
                        OperatingSystem.IsWindows() || OperatingSystem.IsMacOS()
                            ? StringComparison.OrdinalIgnoreCase
                            : StringComparison.Ordinal))
                {
                    throw new WorldArchiveException("ZIP 内路径越出目标目录：「" + entry.FullName + "」");
                }

                if (isDirectory)
                {
                    Directory.CreateDirectory(destination);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(destination)!);
                if (File.Exists(destination) || Directory.Exists(destination))
                {
                    throw new WorldArchiveException("ZIP 内存在重复或冲突的条目：「" + entry.FullName + "」");
                }

                WorldArchive.CopyEntryWithBudget(entry, destination, limits, ref writtenTotal, CancellationToken.None);
            }

            if (collisions.Count > 0)
            {
                foreach (WorldDataPack old in collisions)
                {
                    DeletePackFile(old);
                }
            }

            HashSet<string> movedNames = new(StringComparer.OrdinalIgnoreCase);
            foreach (string staged in Directory.GetFileSystemEntries(staging))
            {
                string name = Path.GetFileName(staged);
                string target = Path.Combine(datapacksDirectory, name);
                if (File.Exists(target) || Directory.Exists(target))
                {
                    throw new WorldArchiveException("目标数据包已存在：" + name);
                }

                if (Directory.Exists(staged))
                {
                    Directory.Move(staged, target);
                }
                else
                {
                    File.Move(staged, target);
                }

                movedNames.Add(name);
            }

            return List(world)
                .Where(pack => movedNames.Contains(pack.FileName) || topIds.Contains(pack.Id))
                .ToList();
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
    }

    // ---------------------------------------------------------------- 解析与校验

    private readonly record struct PlannedPackEntry(ZipArchiveEntry Entry, string RelativePath, bool IsDirectory);

    private static WorldDataPack ResolvePack(string world, string idOrFileName)
    {
        if (string.IsNullOrWhiteSpace(idOrFileName))
        {
            throw new WorldEditException("数据包标识为空");
        }

        string key = idOrFileName.Trim();
        IReadOnlyList<WorldDataPack> packs = List(world);
        WorldDataPack? byFileName = packs.FirstOrDefault(pack =>
            string.Equals(pack.FileName, key, StringComparison.OrdinalIgnoreCase));
        if (byFileName is not null)
        {
            return byFileName;
        }

        List<WorldDataPack> byId = packs
            .Where(pack => string.Equals(pack.Id, key, StringComparison.OrdinalIgnoreCase))
            .ToList();
        if (byId.Count == 1)
        {
            return byId[0];
        }

        if (byId.Count > 1)
        {
            throw new WorldEditException("存在多个同名数据包，请使用完整文件名：" + key);
        }

        throw new WorldEditException("数据包不存在：" + key);
    }

    private static string DerivePackId(string itemName)
    {
        if (itemName.EndsWith(ZipExtension + DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return itemName[..^(ZipExtension.Length + DisabledSuffix.Length)];
        }

        if (itemName.EndsWith(ZipExtension, StringComparison.OrdinalIgnoreCase))
        {
            return itemName[..^ZipExtension.Length];
        }

        if (itemName.EndsWith(DisabledSuffix, StringComparison.OrdinalIgnoreCase))
        {
            return itemName[..^DisabledSuffix.Length];
        }

        return itemName;
    }

    private static void DeletePackFile(WorldDataPack pack)
    {
        if (pack.IsDirectory)
        {
            SafeFileSystem.DeleteDirectoryTree(pack.FullPath);
        }
        else
        {
            File.Delete(pack.FullPath);
        }
    }

    private static ZipArchive OpenZip(string path)
    {
        try
        {
            return ZipFile.OpenRead(path);
        }
        catch (InvalidDataException e)
        {
            throw new WorldArchiveException("不是有效的 ZIP 文件：" + e.Message, e);
        }
    }

    private static ZipArchiveEntry? FindRootEntry(ZipArchive archive, string entryName)
    {
        foreach (ZipArchiveEntry entry in archive.Entries)
        {
            if (entry.FullName == entryName && !entry.FullName.EndsWith('/'))
            {
                return entry;
            }
        }

        return null;
    }

    private static byte[] ReadEntryBytes(ZipArchiveEntry entry, int maxBytes, out bool overflow)
    {
        overflow = false;
        using Stream source = entry.Open();
        using MemoryStream output = new();
        byte[] buffer = new byte[81920];
        int read;
        while ((read = source.Read(buffer, 0, buffer.Length)) > 0)
        {
            if (output.Length + read > maxBytes)
            {
                overflow = true;
                return [];
            }

            output.Write(buffer, 0, read);
        }

        return output.ToArray();
    }

    private static bool IsValidPackMeta(ZipArchiveEntry entry)
    {
        if (entry.Length < 0 || entry.Length > MaxMcMetaBytes)
        {
            return false;
        }

        try
        {
            byte[] bytes = ReadEntryBytes(entry, MaxMcMetaBytes, out bool overflow);
            if (overflow)
            {
                return false;
            }

            using JsonDocument document = JsonDocument.Parse(StrictUtf8.GetString(bytes));
            return document.RootElement.ValueKind == JsonValueKind.Object
                   && document.RootElement.TryGetProperty("pack", out JsonElement pack)
                   && pack.ValueKind == JsonValueKind.Object;
        }
        catch (Exception e) when (e is IOException or InvalidDataException or UnauthorizedAccessException or JsonException)
        {
            return false;
        }
    }

    private static (string? Description, int? PackFormat) ReadPackMetaFile(string path)
    {
        try
        {
            FileInfo info = new(path);
            if (info.Length < 0 || info.Length > MaxMcMetaBytes)
            {
                return (null, null);
            }

            return ParsePackMeta(File.ReadAllText(path, StrictUtf8));
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException or JsonException)
        {
            return (null, null);
        }
    }

    private static (string? Description, int? PackFormat) ParsePackMeta(string json)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(json);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object ||
                !root.TryGetProperty("pack", out JsonElement pack) ||
                pack.ValueKind != JsonValueKind.Object)
            {
                return (null, null);
            }

            int? format = null;
            if (pack.TryGetProperty("pack_format", out JsonElement formatElement) &&
                formatElement.ValueKind == JsonValueKind.Number &&
                formatElement.TryGetInt32(out int parsedFormat))
            {
                format = parsedFormat;
            }

            string? description = null;
            if (pack.TryGetProperty("description", out JsonElement descriptionElement))
            {
                description = ExtractTextComponent(descriptionElement);
                if (description is { Length: > 1024 })
                {
                    description = description[..1024];
                }
            }

            return (description, format);
        }
        catch (JsonException)
        {
            return (null, null);
        }
    }

    private static string? ExtractTextComponent(JsonElement element)
    {
        switch (element.ValueKind)
        {
            case JsonValueKind.String:
                return element.GetString();
            case JsonValueKind.Number:
            case JsonValueKind.True:
            case JsonValueKind.False:
                return element.GetRawText();
            case JsonValueKind.Array:
                {
                    StringBuilder builder = new();
                    foreach (JsonElement child in element.EnumerateArray())
                    {
                        builder.Append(ExtractTextComponent(child));
                    }

                    return builder.ToString();
                }
            case JsonValueKind.Object:
                {
                    StringBuilder builder = new();
                    if (element.TryGetProperty("text", out JsonElement text))
                    {
                        builder.Append(ExtractTextComponent(text));
                    }

                    if (element.TryGetProperty("extra", out JsonElement extra) && extra.ValueKind == JsonValueKind.Array)
                    {
                        foreach (JsonElement child in extra.EnumerateArray())
                        {
                            builder.Append(ExtractTextComponent(child));
                        }
                    }

                    return builder.Length > 0 ? builder.ToString() : null;
                }
            default:
                return null;
        }
    }

    private static bool IsRegularFile(string path)
    {
        try
        {
            FileInfo info = new(path);
            return info.Exists && (info.Attributes & FileAttributes.ReparsePoint) == 0;
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            return false;
        }
    }

    private static void EnsureWorldExists(string world)
    {
        if (!Directory.Exists(world))
        {
            throw new DirectoryNotFoundException("存档目录不存在：" + world);
        }
    }

    private static string NormalizeWorld(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldDirectory));
    }
}
