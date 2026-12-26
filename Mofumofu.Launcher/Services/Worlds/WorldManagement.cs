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
/// 存档页的文件级操作（对齐 HMCL 的世界备份 / 导出 / 导入 / 元数据编辑）：
/// 所有会读写的操作都先通过 <see cref="WorldLock"/> 尝试独占存档目录——存档被运行中的游戏占用时
/// 抛 <see cref="WorldLockedException"/> 拒绝写入；备份与导出始终排除 <c>session.lock</c>；
/// 导入按条目安全解压（拒绝绝对路径 / 盘符 / <c>..</c> / 符号链接），并在落盘前用
/// <see cref="WorldMetadata.TryLoad"/> 校验包内确实是可读存档。
/// </summary>
public static class WorldManagement
{
    /// <summary>存档根目录里的锁文件名（与游戏 / <see cref="WorldLock"/> 一致）。</summary>
    public const string SessionLockFileName = WorldLock.SessionLockFileName;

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
        for (int suffix = 2; Directory.Exists(target); suffix++)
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
        // 先列出条目再创建临时文件：即使目标恰好位于存档目录内也不会把临时包写进归档。
        List<(string FullPath, string EntryName)> files = EnumerateWorldFiles(source).ToList();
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
    public static string ImportZip(string zipPath, string savesRoot)
    {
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
            ExtractZipSafely(zipPath, temporary);

            string worldRoot;
            string folderName;
            if (HasLevelData(temporary))
            {
                worldRoot = temporary;
                folderName = Path.GetFileNameWithoutExtension(zipPath);
            }
            else
            {
                string? candidate = Directory.GetDirectories(temporary)
                    .OrderBy(directory => directory, StringComparer.OrdinalIgnoreCase)
                    .FirstOrDefault(HasLevelData);
                if (candidate is null)
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.NoLevel",
                        "ZIP 里没有找到 level.dat（需要放在压缩包根目录或唯一子文件夹内）"));
                }

                worldRoot = candidate;
                folderName = Path.GetFileName(candidate);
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
            for (int suffix = 2; Directory.Exists(target); suffix++)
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
        char[] invalid = Path.GetInvalidFileNameChars();
        string cleaned = string.Concat(raw.Select(character => invalid.Contains(character) ? '_' : character)).Trim().TrimEnd('.', ' ');
        if (cleaned is "." or "..") return string.Empty;
        // Windows 设备名（CON、NUL、COM1…）不能作为文件夹名：加下划线前缀，避免导入或导出时创建失败。
        string stem = cleaned.Split('.')[0].TrimEnd();
        return IsReservedDeviceName(stem) ? "_" + cleaned : cleaned;
    }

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

    /// <summary>列出存档内要归档 / 复制的文件：一律排除存档根目录的 session.lock。</summary>
    private static IEnumerable<(string FullPath, string EntryName)> EnumerateWorldFiles(string source)
    {
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (string.Equals(relative, SessionLockFileName, StringComparison.OrdinalIgnoreCase)) continue;
            yield return (file, relative.Replace('\\', '/'));
        }
    }

    private static void CopyWorldDirectory(string source, string target)
    {
        Directory.CreateDirectory(target);
        foreach (string file in Directory.EnumerateFiles(source, "*", SearchOption.AllDirectories))
        {
            string relative = Path.GetRelativePath(source, file);
            if (string.Equals(relative, SessionLockFileName, StringComparison.OrdinalIgnoreCase)) continue;
            string destination = Path.Combine(target, relative);
            string? destinationDirectory = Path.GetDirectoryName(destination);
            if (!string.IsNullOrEmpty(destinationDirectory)) Directory.CreateDirectory(destinationDirectory);
            File.Copy(file, destination, overwrite: true);
        }
    }

    private static bool HasLevelData(string directory) =>
        File.Exists(Path.Combine(directory, WorldMetadata.LevelDatFileName))
        || File.Exists(Path.Combine(directory, WorldMetadata.SpecialLevelDatFileName));

    private static void ExtractZipSafely(string zipPath, string destination)
    {
        string root = Path.TrimEndingDirectorySeparator(Path.GetFullPath(destination));
        try
        {
            using ZipArchive archive = ZipFile.OpenRead(zipPath);
            foreach (ZipArchiveEntry entry in archive.Entries)
            {
                string name = entry.FullName.Replace('\\', '/');
                if (name.Length == 0) continue;
                bool isDirectory = name.EndsWith('/');
                string trimmed = name.TrimEnd('/');
                if (trimmed.Length == 0) continue;

                // 只接受相对路径：拒绝绝对路径、盘符 / ADS 冒号、空字符以及任何 .. 段。
                if (trimmed.StartsWith('/')
                    || trimmed.Contains(':')
                    || trimmed.Contains('\0')
                    || trimmed.Split('/').Any(segment => segment is ".." or "."))
                {
                    throw new WorldImportException(L.T("Instances.Worlds.Import.Unsafe",
                        "ZIP 包含不安全的路径（试图写到存档目录之外）：{0}", entry.FullName));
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
                    Directory.CreateDirectory(full);
                    continue;
                }

                Directory.CreateDirectory(Path.GetDirectoryName(full)!);
                entry.ExtractToFile(full, overwrite: true);
            }
        }
        catch (InvalidDataException e)
        {
            throw new WorldImportException(L.T("Instances.Worlds.Import.CorruptZip", "ZIP 文件已损坏或不是有效的压缩包：{0}", e.Message), e);
        }
    }

    private static bool IsSymbolicLink(ZipArchiveEntry entry)
    {
        int unixMode = (entry.ExternalAttributes >> 16) & 0xF000;
        return unixMode == 0xA000;
    }
}
