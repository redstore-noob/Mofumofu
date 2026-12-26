using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MofuCore.Nbt;
using MofuCore.Worlds;
using Mofumofu.Launcher.Services.Worlds;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>存档相关的测试夹具：用 NbtCodec 写出真实可读的 level.dat（含内嵌 Data.Player）。</summary>
internal static class WorldTestData
{
    /// <summary>1×1 透明 PNG，用于验证 icon.png 能被识别与解码。</summary>
    public static readonly byte[] TinyPng = Convert.FromBase64String(
        "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");

    public static long UnixMs(int year, int month, int day, int hour, int minute)
    {
        return new DateTimeOffset(year, month, day, hour, minute, 0, TimeSpan.Zero).ToUnixTimeMilliseconds();
    }

    public static string ExpectedLocalTime(long unixMs)
    {
        return DateTimeOffset.FromUnixTimeMilliseconds(unixMs).LocalDateTime.ToString("yyyy-MM-dd HH:mm");
    }

    /// <summary>在 savesRoot/&lt;folder&gt; 写一个 1.20.1 经典布局的有效存档（level.dat 内嵌 Data.Player）。</summary>
    public static string WriteWorld(
        string savesRoot,
        string folder,
        string levelName,
        string version = "1.20.1",
        long? lastPlayedMs = null,
        WorldDifficulty difficulty = WorldDifficulty.Normal,
        bool hardcore = false,
        bool cheats = true,
        int playerGameMode = 1,
        bool withPlayer = true,
        byte[]? icon = null)
    {
        string directory = Path.Combine(savesRoot, folder);
        Directory.CreateDirectory(directory);
        NbtCompound data = new();
        data.SetString("LevelName", levelName);
        if (lastPlayedMs is not null) data.SetLong("LastPlayed", lastPlayedMs.Value);
        data.SetLong("Time", 24_000L);
        data.SetByte("hardcore", (sbyte)(hardcore ? 1 : 0));
        data.SetByte("Difficulty", (sbyte)(int)difficulty);
        data.SetByte("DifficultyLocked", 0);
        data.SetByte("allowCommands", (sbyte)(cheats ? 1 : 0));
        data.SetByte("MapFeatures", 1);
        data.SetInt("SpawnX", 8);
        data.SetInt("SpawnY", 64);
        data.SetInt("SpawnZ", 8);
        NbtCompound versionTag = new();
        versionTag.SetString("Name", version);
        versionTag.SetInt("Id", 3465);
        data.SetCompound("Version", versionTag);
        if (withPlayer)
        {
            NbtCompound player = new();
            player.SetInt("playerGameType", playerGameMode);
            player.SetFloat("Health", 20f);
            player.SetInt("foodLevel", 20);
            player.SetFloat("foodSaturationLevel", 5f);
            player.SetInt("XpLevel", 3);
            data.SetCompound("Player", player);
        }

        NbtCompound root = new();
        root.SetCompound("Data", data);
        NbtCodec.WriteFile(Path.Combine(directory, "level.dat"), new NbtFile(root), gzip: true);
        if (icon is not null) File.WriteAllBytes(Path.Combine(directory, "icon.png"), icon);
        return directory;
    }

    /// <summary>不是有效存档的目录：level.dat 不是 NBT（应被列表暴露为损坏而不是隐藏）。</summary>
    public static string WriteBrokenWorld(string savesRoot, string folder)
    {
        string directory = Path.Combine(savesRoot, folder);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "level.dat"), "this is not nbt");
        return directory;
    }

    public static string WriteRegion(string worldDirectory)
    {
        string region = Path.Combine(worldDirectory, "region", "r.0.0.mca");
        Directory.CreateDirectory(Path.GetDirectoryName(region)!);
        File.WriteAllBytes(region, [1, 2, 3, 4, 5, 6, 7, 8]);
        return region;
    }

    public static void WriteSessionLock(string worldDirectory, string content = "stale-lock-bytes")
    {
        File.WriteAllText(Path.Combine(worldDirectory, "session.lock"), content);
    }
}

/// <summary>
/// 存档安全操作的服务层用例：真实元数据扫描（损坏 / 占用 / 去重 / 排序）、备份与导出排除 session.lock、
/// 被游戏占用时拒绝写入、导入 ZIP 的路径安全与格式校验、元数据编辑的 *_old 备份与按需写回。
/// </summary>
public sealed class WorldManagementServiceTests : IDisposable
{
    private readonly string _root;

    public WorldManagementServiceTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "world-service-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string Saves(string name = "saves")
    {
        string path = Path.Combine(_root, name);
        Directory.CreateDirectory(path);
        return path;
    }

    [Fact]
    public void ScanUsesRealMetadataSurfacesBrokenSavesAndPrefersIsolatedDirectory()
    {
        string isolated = Saves("isolated");
        string shared = Saves("shared");
        long oldMs = WorldTestData.UnixMs(2026, 11, 1, 8, 0);
        long newMs = WorldTestData.UnixMs(2026, 12, 20, 9, 30);
        string alpha = WorldTestData.WriteWorld(shared, "folder-alpha", "§aAlpha World", "1.20.1", oldMs, icon: WorldTestData.TinyPng);
        WorldTestData.WriteWorld(isolated, "folder-beta", "Beta World", "1.21", newMs);
        WorldTestData.WriteWorld(isolated, "dupe", "Isolated Wins", "1.20.4", oldMs);
        WorldTestData.WriteWorld(shared, "dupe", "Shared Loses", "1.20.4", newMs);
        string broken = WorldTestData.WriteBrokenWorld(shared, "BrokenFolder");

        IReadOnlyList<WorldCatalogEntry> entries = WorldManagement.Scan(isolated, shared);
        Assert.Equal(4, entries.Count);
        Assert.Equal(["folder-beta", "dupe", "folder-alpha", "BrokenFolder"], entries.Select(entry => entry.FolderName).ToArray());
        Assert.Equal("Isolated Wins", entries.Single(entry => entry.FolderName == "dupe").Metadata!.DisplayName);
        Assert.False(entries[^1].IsValid);
        Assert.False(string.IsNullOrWhiteSpace(entries[^1].Error));

        List<WorldRow> rows = WorldRowFactory.Create(entries);
        Assert.Equal("Beta World", rows[0].Name);
        Assert.Equal("Isolated Wins", rows[1].Name);
        Assert.Equal("Alpha World", rows[2].Name);
        Assert.Equal("BrokenFolder", rows[3].Name);
        Assert.True(rows[3].IsBroken);
        Assert.False(rows[3].IsValid);
        Assert.Equal(entries[^1].Error, rows[3].ToolTipText);
        Assert.Contains(WorldTestData.ExpectedLocalTime(newMs), rows[0].Version);
        Assert.Contains("1.21", rows[0].Version);
        Assert.Contains("1.20.1", rows[2].Version);
        Assert.Contains(WorldTestData.ExpectedLocalTime(oldMs), rows[2].Version);
        Assert.Equal(alpha + Path.DirectorySeparatorChar + "icon.png", Path.Combine(rows[2].FilePath, "icon.png"));
        Assert.Equal(Path.Combine(alpha, "icon.png"), rows[2].IconPath);
        Assert.True(File.Exists(rows[2].IconPath));
        Assert.Null(rows[1].IconPath);
        Assert.Contains(File.GetLastWriteTime(Path.Combine(broken, "level.dat")).ToString("yyyy-MM-dd"), rows[3].Version);
        Assert.Equal(entries[^1].Error, rows[3].Error);
    }

    [Fact]
    public void ScanMarksWorldHeldByAGameAsLocked()
    {
        string saves = Saves();
        string world = WorldTestData.WriteWorld(saves, "LockedWorld", "Locked World");
        using (WorldLock held = WorldLock.TryAcquire(world) ?? throw new InvalidOperationException("测试应能持有存档锁"))
        {
            List<WorldRow> rows = WorldRowFactory.Create(WorldManagement.Scan(saves));
            WorldRow row = Assert.Single(rows);
            Assert.True(row.IsLocked);
            Assert.Contains(Mofumofu.Launcher.Localization.Localization.T("Instances.Worlds.Locked", "游戏运行中"), row.Version);
        }

        Assert.False(WorldRowFactory.Create(WorldManagement.Scan(saves)).Single().IsLocked);
    }

    [Fact]
    public void BackupCopiesDatedSiblingWithoutSessionLockAndRefusesWhileLocked()
    {
        string saves = Saves();
        string world = WorldTestData.WriteWorld(saves, "MyWorld", "My World");
        string region = WorldTestData.WriteRegion(world);
        WorldTestData.WriteSessionLock(world);
        byte[] levelBefore = File.ReadAllBytes(Path.Combine(world, "level.dat"));

        string backup = WorldManagement.Backup(world);
        Assert.True(Directory.Exists(backup));
        Assert.Equal(saves, Path.GetDirectoryName(backup));
        Assert.StartsWith("MyWorld copy ", Path.GetFileName(backup));
        Assert.True(File.Exists(Path.Combine(backup, "level.dat")));
        Assert.True(File.Exists(Path.Combine(backup, "region", "r.0.0.mca")));
        Assert.Equal(File.ReadAllBytes(region), File.ReadAllBytes(Path.Combine(backup, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(backup, "session.lock")), "备份不应包含 session.lock");
        Assert.True(File.Exists(Path.Combine(world, "session.lock")), "原存档的 session.lock 应保留");
        Assert.Equal(levelBefore, File.ReadAllBytes(Path.Combine(world, "level.dat")));

        // 再备份一次：同一天内自动追加序号，不覆盖已有副本。
        string second = WorldManagement.Backup(world);
        Assert.NotEqual(backup, second);
        Assert.True(Directory.Exists(second));
        Assert.False(File.Exists(Path.Combine(second, "session.lock")));

        // 被占用时拒绝，且不创建新副本。
        int copiesBefore = Directory.GetDirectories(saves).Length;
        using (WorldLock held = WorldLock.TryAcquire(world) ?? throw new InvalidOperationException("测试应能持有存档锁"))
        {
            Assert.Throws<WorldLockedException>(() => WorldManagement.Backup(world));
        }

        Assert.Equal(copiesBefore, Directory.GetDirectories(saves).Length);
    }

    [Fact]
    public void ExportZipExcludesSessionLockWritesRootLayoutAndRefusesWhileLocked()
    {
        string saves = Saves();
        string world = WorldTestData.WriteWorld(saves, "ExportWorld", "Export World");
        WorldTestData.WriteRegion(world);
        WorldTestData.WriteSessionLock(world);
        string zipPath = Path.Combine(_root, "export", "ExportWorld.zip");

        WorldManagement.ExportZip(world, zipPath);
        Assert.True(File.Exists(zipPath));
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            string[] names = archive.Entries.Select(entry => entry.FullName).OrderBy(name => name, StringComparer.Ordinal).ToArray();
            Assert.Contains("level.dat", names);
            Assert.Contains("region/r.0.0.mca", names);
            Assert.DoesNotContain(names, name => name.EndsWith("session.lock", StringComparison.OrdinalIgnoreCase));
            Assert.DoesNotContain(names, name => name.StartsWith("ExportWorld/", StringComparison.OrdinalIgnoreCase));
            Assert.All(names, name => Assert.DoesNotContain("\\", name));
        }

        // 目标已存在时原子覆盖为有效压缩包。
        string overwrite = Path.Combine(_root, "export", "overwrite.zip");
        File.WriteAllText(overwrite, "old-content");
        WorldManagement.ExportZip(world, overwrite);
        using (ZipArchive archive = ZipFile.OpenRead(overwrite))
        {
            Assert.Contains(archive.Entries, entry => entry.FullName == "level.dat");
        }

        string lockedZip = Path.Combine(_root, "export", "locked.zip");
        using (WorldLock held = WorldLock.TryAcquire(world) ?? throw new InvalidOperationException("测试应能持有存档锁"))
        {
            Assert.Throws<WorldLockedException>(() => WorldManagement.ExportZip(world, lockedZip));
        }

        Assert.False(File.Exists(lockedZip));
        Assert.False(File.Exists(lockedZip + ".tmp-"));
        Assert.Empty(Directory.GetFiles(Path.GetDirectoryName(lockedZip)!, "locked.zip.tmp-*"));
    }

    [Fact]
    public void ImportZipHandlesRootAndFolderLayoutsSkipsLockAndDeduplicatesNames()
    {
        string sourceRoot = Path.Combine(_root, "source");
        string sourceWorld = WorldTestData.WriteWorld(sourceRoot, "Original", "Imported Display Name", "1.20.1", WorldTestData.UnixMs(2026, 12, 1, 10, 0));
        WorldTestData.WriteRegion(sourceWorld);
        WorldTestData.WriteSessionLock(sourceWorld);
        string rootZip = Path.Combine(_root, "ImportedRoot.zip");
        ZipFile.CreateFromDirectory(sourceWorld, rootZip, CompressionLevel.Optimal, includeBaseDirectory: false);

        string saves = Saves("imported");
        string first = WorldManagement.ImportZip(rootZip, saves);
        Assert.Equal("ImportedRoot", first);
        string firstDir = Path.Combine(saves, first);
        Assert.Equal("Imported Display Name", WorldMetadata.Load(firstDir).DisplayName);
        Assert.True(File.Exists(Path.Combine(firstDir, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(firstDir, "session.lock")), "导入不应带入压缩包里的 session.lock");

        string second = WorldManagement.ImportZip(rootZip, saves);
        Assert.Equal("ImportedRoot (2)", second);
        Assert.True(Directory.Exists(Path.Combine(saves, second)));

        // 文件夹布局：整个世界在压缩包顶层文件夹里，文件夹名成为存档文件夹名。
        string staging = Path.Combine(_root, "staging");
        string folderWorld = WorldTestData.WriteWorld(staging, "Folder World", "Folder Display");
        string folderZip = Path.Combine(_root, "folder-layout.zip");
        // includeBaseDirectory 把世界文件夹名 "Folder World" 作为压缩包里的顶层目录。
        ZipFile.CreateFromDirectory(folderWorld, folderZip, CompressionLevel.Optimal, includeBaseDirectory: true);
        string importedFolder = WorldManagement.ImportZip(folderZip, saves);
        Assert.Equal("Folder World", importedFolder);
        Assert.Equal("Folder Display", WorldMetadata.Load(Path.Combine(saves, importedFolder)).DisplayName);
    }

    [Fact]
    public void ImportZipRejectsZipSlipCorruptArchiveCorruptLevelAndMissingLevel()
    {
        string saves = Path.Combine(_root, "unsafe", "saves");
        Directory.CreateDirectory(saves);

        // 1) ../ 越界条目
        string slipZip = Path.Combine(_root, "slip.zip");
        using (ZipArchive archive = ZipFile.Open(slipZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("../escaped.txt");
            using StreamWriter writer = new(entry.Open());
            writer.Write("evil");
        }

        Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(slipZip, saves));
        Assert.False(File.Exists(Path.Combine(_root, "unsafe", "escaped.txt")));
        Assert.False(File.Exists(Path.Combine(saves, "escaped.txt")));
        Assert.Empty(Directory.GetDirectories(saves));

        // 2) 根路径 / 盘符条目
        string absoluteZip = Path.Combine(_root, "absolute.zip");
        using (ZipArchive archive = ZipFile.Open(absoluteZip, ZipArchiveMode.Create))
        {
            ZipArchiveEntry entry = archive.CreateEntry("/abs.txt");
            using StreamWriter writer = new(entry.Open());
            writer.Write("evil");
        }

        Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(absoluteZip, saves));
        Assert.Empty(Directory.GetDirectories(saves));

        // 3) 不是 ZIP
        string notZip = Path.Combine(_root, "not-a-zip.zip");
        File.WriteAllText(notZip, "definitely not a zip");
        Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(notZip, saves));

        // 4) ZIP 里没有 level.dat
        string noLevelStaging = Path.Combine(_root, "no-level-src");
        Directory.CreateDirectory(noLevelStaging);
        File.WriteAllText(Path.Combine(noLevelStaging, "readme.txt"), "hi");
        string noLevelZip = Path.Combine(_root, "no-level.zip");
        ZipFile.CreateFromDirectory(noLevelStaging, noLevelZip, CompressionLevel.Optimal, includeBaseDirectory: false);
        Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(noLevelZip, saves));

        // 5) level.dat 损坏：落盘前校验失败，不留下半成品目录
        string corruptStaging = Path.Combine(_root, "corrupt-src");
        Directory.CreateDirectory(corruptStaging);
        File.WriteAllText(Path.Combine(corruptStaging, "level.dat"), "garbage");
        File.WriteAllText(Path.Combine(corruptStaging, "data.bin"), "x");
        string corruptZip = Path.Combine(_root, "corrupt.zip");
        ZipFile.CreateFromDirectory(corruptStaging, corruptZip, CompressionLevel.Optimal, includeBaseDirectory: false);
        WorldImportException corrupt = Assert.Throws<WorldImportException>(() => WorldManagement.ImportZip(corruptZip, saves));
        Assert.Contains("level.dat", corrupt.Message);
        Assert.Empty(Directory.GetDirectories(saves));
    }

    [Fact]
    public void SaveEditsWritesOnlyChangedFieldsWithOldBackupAndRefusesWhileLocked()
    {
        string saves = Saves();
        string world = WorldTestData.WriteWorld(saves, "EditWorld", "Old Name", "1.20.1", WorldTestData.UnixMs(2026, 12, 1, 10, 0),
            WorldDifficulty.Normal, hardcore: false, cheats: true, playerGameMode: 1);
        string levelPath = Path.Combine(world, "level.dat");
        byte[] originalLevel = File.ReadAllBytes(levelPath);

        // 没有任何修改：不写盘、不产生备份。
        WorldSaveResult none = WorldManagement.SaveEdits(world, _ => { });
        Assert.False(none.Changed);
        Assert.Empty(none.WrittenFiles);
        Assert.False(File.Exists(levelPath + "_old"));
        Assert.Equal(originalLevel, File.ReadAllBytes(levelPath));

        WorldSaveResult result = WorldManagement.SaveEdits(world, metadata =>
        {
            metadata.SetLevelName("New Name");
            metadata.SetDifficulty(WorldDifficulty.Hard);
            metadata.SetHardcore(true);
            metadata.SetAllowCommands(false);
            metadata.SetPlayerGameMode(WorldGameMode.Survival);
        });
        Assert.True(result.Changed);
        Assert.Contains(levelPath, result.WrittenFiles);
        Assert.Contains(levelPath + "_old", result.BackupFiles);
        Assert.True(File.Exists(levelPath + "_old"));
        Assert.Equal(originalLevel, File.ReadAllBytes(levelPath + "_old"));

        WorldMetadata reloaded = WorldMetadata.Load(world);
        Assert.Equal("New Name", reloaded.LevelName);
        Assert.Equal(WorldDifficulty.Hard, reloaded.Difficulty);
        Assert.True(reloaded.Hardcore);
        Assert.False(reloaded.AllowCommands);
        Assert.Equal(WorldGameMode.Survival, reloaded.Player!.GameMode);
        Assert.Equal("1.20.1", reloaded.VersionName);

        // 被游戏占用：拒绝写入，内容与备份保持不变。
        byte[] afterSave = File.ReadAllBytes(levelPath);
        byte[] backupBefore = File.ReadAllBytes(levelPath + "_old");
        using (WorldLock held = WorldLock.TryAcquire(world) ?? throw new InvalidOperationException("测试应能持有存档锁"))
        {
            Assert.Throws<WorldLockedException>(() => WorldManagement.SaveEdits(world, metadata => metadata.SetLevelName("Should Not Apply")));
        }

        Assert.Equal(afterSave, File.ReadAllBytes(levelPath));
        Assert.Equal(backupBefore, File.ReadAllBytes(levelPath + "_old"));
        Assert.Equal("New Name", WorldMetadata.Load(world).LevelName);

        Assert.Throws<DirectoryNotFoundException>(() => WorldManagement.SaveEdits(Path.Combine(saves, "missing"), _ => { }));
    }

    [Fact]
    public void SanitizeFolderNameStripsInvalidCharactersTrailingDotsAndReservedDeviceNames()
    {
        Assert.Equal("world", WorldManagement.SanitizeFolderName("  world  "));
        Assert.Equal(string.Empty, WorldManagement.SanitizeFolderName(".."));
        Assert.Equal(string.Empty, WorldManagement.SanitizeFolderName("   "));
        Assert.Equal("a_b", WorldManagement.SanitizeFolderName("a/b"));
        if (OperatingSystem.IsWindows())
        {
            Assert.Equal("a_b", WorldManagement.SanitizeFolderName("a:b"));
            Assert.Equal("a_b", WorldManagement.SanitizeFolderName("a?b"));
        }

        Assert.Equal("My World", WorldManagement.SanitizeFolderName("My World."));
        Assert.Equal("_CON", WorldManagement.SanitizeFolderName("CON"));
        Assert.Equal("_con.txt", WorldManagement.SanitizeFolderName("con.txt"));
        Assert.Equal("_COM1", WorldManagement.SanitizeFolderName("COM1"));
        Assert.Equal("COM0", WorldManagement.SanitizeFolderName("COM0"));
        Assert.Equal("COM10", WorldManagement.SanitizeFolderName("COM10"));
        Assert.Equal("console", WorldManagement.SanitizeFolderName("console"));
    }
}
