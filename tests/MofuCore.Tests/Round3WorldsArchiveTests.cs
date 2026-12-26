using System;
using System.Collections.Generic;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Worlds;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3：MofuCore.Worlds.WorldArchive 世界归档 API（导出 / 导入）。
/// 覆盖：根布局与单顶层文件夹布局、时间戳保留、session.lock / 联接点 / 符号链接排除、
/// 打开 ZIP 前的 EOCD 条目数预检、磁盘空间预检、单条目与整体压缩比守卫（含 &lt;4 KiB 小条目绕过）、
/// 不安全条目名 / 大小写重复 / 文件目录冲突 / 多顶层目录拒绝、暂存目录清理与已有存档不被触碰、异步与取消。
/// </summary>
public sealed class Round3WorldsArchiveTests : IDisposable
{
    private readonly string _root;

    public Round3WorldsArchiveTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-worlds-archive-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            Round3TestSupport.DeleteTree(_root);
        }
        catch (Exception)
        {
        }
    }

    private static void AssertNoStaging(string savesRoot)
    {
        Assert.Empty(Directory.GetDirectories(savesRoot, ".mofumofu-import-*"));
    }

    [Fact]
    public void Export_and_import_roundtrip_preserves_layout_timestamps_and_strips_session_lock()
    {
        string savesA = Path.Combine(_root, "savesA");
        string world = Round3TestSupport.CreateWorld(savesA, "MyWorld");
        File.WriteAllText(Path.Combine(world, "session.lock"), "\u2603");
        string regionFile = Path.Combine(world, "region", "r.0.0.mca");
        DateTime stamp = new(2024, 5, 6, 7, 8, 8, DateTimeKind.Utc);
        File.SetLastWriteTimeUtc(regionFile, stamp);
        string zip = Path.Combine(_root, "out", "MyWorld.zip");

        WorldArchive.ExportZip(world, zip);

        string[] names = Round3TestSupport.ReadEntryNames(zip);
        Assert.Contains("level.dat", names);
        Assert.Contains("region/r.0.0.mca", names);
        Assert.Contains("data/note.txt", names);
        Assert.DoesNotContain("session.lock", names);

        string savesB = Path.Combine(_root, "savesB");
        string imported = WorldArchive.ImportZip(zip, savesB);
        Assert.Equal(Path.Combine(savesB, "MyWorld"), imported);
        Assert.Equal(File.ReadAllBytes(Path.Combine(world, "level.dat")), File.ReadAllBytes(Path.Combine(imported, "level.dat")));
        Assert.Equal(File.ReadAllBytes(regionFile), File.ReadAllBytes(Path.Combine(imported, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(imported, "session.lock")));
        Assert.True(WorldMetadata.TryLoad(imported, out _, out _));
        Assert.True(Math.Abs((File.GetLastWriteTimeUtc(Path.Combine(imported, "region", "r.0.0.mca")) - stamp).TotalSeconds) <= 2);
        AssertNoStaging(savesB);

        // 同名已存在时自动追加序号，不覆盖。
        string second = WorldArchive.ImportZip(zip, savesB);
        Assert.Equal(Path.Combine(savesB, "MyWorld (2)"), second);
        Assert.True(File.Exists(Path.Combine(imported, "level.dat")));
        AssertNoStaging(savesB);

        // 显式文件夹名：不存在时使用，已存在时拒绝且不覆盖。
        string explicitDir = WorldArchive.ImportZip(zip, savesB, "CustomName");
        Assert.Equal(Path.Combine(savesB, "CustomName"), explicitDir);
        Assert.Throws<WorldArchiveException>(() => WorldArchive.ImportZip(zip, savesB, "CustomName"));
        Assert.Throws<WorldArchiveException>(() => WorldArchive.ImportZip(zip, savesB, "bad:name"));
    }

    [Fact]
    public void Export_does_not_embed_previous_archive_or_junction_targets()
    {
        string saves = Path.Combine(_root, "saves");
        string world = Round3TestSupport.CreateWorld(saves, "JunctionWorld");
        string outside = Path.Combine(_root, "outside");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top-secret");
        bool linked = Round3TestSupport.TryCreateJunction(Path.Combine(world, "linked"), outside);
        string zipInside = Path.Combine(world, "backup.zip");

        WorldArchive.ExportZip(world, zipInside);
        WorldArchive.ExportZip(world, zipInside);

        string[] names = Round3TestSupport.ReadEntryNames(zipInside);
        Assert.DoesNotContain("backup.zip", names);
        Assert.DoesNotContain(names, name => name.StartsWith("linked", StringComparison.OrdinalIgnoreCase));
        Assert.Contains("level.dat", names);
        Assert.True(File.Exists(Path.Combine(outside, "secret.txt")));
        if (linked)
        {
            Assert.True(Directory.Exists(Path.Combine(world, "linked")));
        }
    }

    [Fact]
    public void Export_refuses_locked_world_and_missing_world()
    {
        string saves = Path.Combine(_root, "saves");
        string world = Round3TestSupport.CreateWorld(saves, "Locked");
        string zip = Path.Combine(_root, "locked.zip");
        Assert.Throws<WorldArchiveException>(() => WorldArchive.ExportZip(Path.Combine(saves, "missing"), zip));

        if (!OperatingSystem.IsWindows())
        {
            // 非 Windows 无法在单测进程内模拟另一进程的 fcntl 锁；锁语义由 WorldMetadataTests / WorldLock 覆盖。
            WorldArchive.ExportZip(world, zip);
            Assert.True(File.Exists(zip));
            return;
        }

        string lockPath = Path.Combine(world, "session.lock");
        using (FileStream external = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite))
        {
            external.Lock(0, 1);
            try
            {
                Assert.Throws<WorldLockedException>(() => WorldArchive.ExportZip(world, zip));
                Assert.False(File.Exists(zip));
                Assert.Empty(Directory.GetFiles(world, "*.mofu-tmp-*"));
            }
            finally
            {
                external.Unlock(0, 1);
            }
        }

        WorldArchive.ExportZip(world, zip);
        Assert.True(File.Exists(zip));
    }

    [Fact]
    public void Import_accepts_single_top_level_folder_skips_noise_and_symlink_entries()
    {
        byte[] level = Round3TestSupport.LevelDat("Packed");
        const int symlinkAttributes = unchecked((int)(0xA1FFu << 16));
        string zip = Round3TestSupport.CreateZipWithAttributes(Path.Combine(_root, "nested.zip"), new[]
        {
            ("Packed/level.dat", level, 0),
            ("Packed/region/r.0.0.mca", new byte[] { 1, 2, 3 }, 0),
            ("Packed/link", Encoding.UTF8.GetBytes("/etc/passwd"), symlinkAttributes),
            ("__MACOSX/Packed/._level.dat", new byte[] { 0 }, 0),
            ("readme.txt", Encoding.UTF8.GetBytes("noise"), 0),
        });
        string saves = Path.Combine(_root, "saves");

        string imported = WorldArchive.ImportZip(zip, saves);

        Assert.Equal(Path.Combine(saves, "Packed"), imported);
        Assert.True(File.Exists(Path.Combine(imported, "level.dat")));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(imported, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(imported, "link")));
        Assert.False(File.Exists(Path.Combine(imported, "readme.txt")));
        Assert.False(Directory.Exists(Path.Combine(imported, "__MACOSX")));
        AssertNoStaging(saves);
    }

    [Fact]
    public void Import_rejects_unsafe_names_duplicates_conflicts_ambiguous_roots_and_non_worlds()
    {
        byte[] level = Round3TestSupport.LevelDat("World");
        var cases = new (string Case, (string Name, byte[] Data)[] Entries)[]
        {
            ("trailing-space", new[] { ("level.dat", level), ("region/r.0.0.mca ", new byte[] { 1 }) }),
            ("parent-segment", new[] { ("level.dat", level), ("region/../evil.txt", new byte[] { 1 }) }),
            ("absolute", new[] { ("level.dat", level), ("/evil.txt", new byte[] { 1 }) }),
            ("drive", new[] { ("level.dat", level), ("C:/evil.txt", new byte[] { 1 }) }),
            ("reserved-device", new[] { ("level.dat", level), ("data/NUL", new byte[] { 1 }) }),
            ("empty-segment", new[] { ("level.dat", level), ("data//x.bin", new byte[] { 1 }) }),
            ("case-duplicate", new[] { ("level.dat", level), ("data/notes.txt", new byte[] { 1 }), ("DATA/NOTES.TXT", new byte[] { 2 }) }),
            ("level-case-duplicate", new[] { ("level.dat", level), ("Level.dat", level) }),
            ("file-as-dir", new[] { ("level.dat", level), ("region", new byte[] { 1 }), ("region/r.0.0.mca", new byte[] { 2 }) }),
            ("dir-as-file", new[] { ("level.dat", level), ("data/x/", Array.Empty<byte>()), ("data/x", new byte[] { 2 }) }),
            ("ambiguous", new[] { ("A/level.dat", level), ("B/level.dat", level) }),
            ("not-a-world", new[] { ("readme.txt", new byte[] { 1 }) }),
        };

        string saves = Path.Combine(_root, "saves");
        string sentinel = Round3TestSupport.CreateWorld(saves, "Existing");
        byte[] sentinelLevel = File.ReadAllBytes(Path.Combine(sentinel, "level.dat"));

        foreach ((string name, (string Name, byte[] Data)[] entries) in cases)
        {
            string zip = Round3TestSupport.CreateZip(Path.Combine(_root, "case-" + name + ".zip"), entries);
            WorldArchiveException error = Assert.Throws<WorldArchiveException>(() => WorldArchive.ImportZip(zip, saves));
            Assert.False(string.IsNullOrWhiteSpace(error.Message), name);
            Assert.Equal(sentinelLevel, File.ReadAllBytes(Path.Combine(sentinel, "level.dat")));
            Assert.Equal(new[] { "Existing" }, Directory.GetDirectories(saves).Select(Path.GetFileName).ToArray());
            AssertNoStaging(saves);
        }

        // 非 ZIP 文件也给出 WorldArchiveException。
        string notZip = Path.Combine(_root, "not-a.zip");
        File.WriteAllText(notZip, "this is not a zip");
        Assert.Throws<WorldArchiveException>(() => WorldArchive.ImportZip(notZip, saves));
    }

    [Fact]
    public void Import_preflights_entry_count_from_eocd_before_opening_central_directory()
    {
        byte[] level = Round3TestSupport.LevelDat("Counted");
        string zip = Round3TestSupport.CreateZip(Path.Combine(_root, "three-entries.zip"),
            ("level.dat", level),
            ("a.txt", new byte[] { 1 }),
            ("b.txt", new byte[] { 2 }));

        // 破坏中央目录（ZipFile.OpenRead 会抛 InvalidDataException），但保留 EOCD 里的条目数 = 3。
        byte[] bytes = File.ReadAllBytes(zip);
        int eocd = bytes.Length - 22;
        Assert.Equal(0x50, bytes[eocd]);
        Assert.Equal(0x06, bytes[eocd + 3]);
        int centralOffset = BitConverter.ToInt32(bytes, eocd + 16);
        for (int i = 0; i < 16; i++)
        {
            bytes[centralOffset + i] = 0xFF;
        }

        File.WriteAllBytes(zip, bytes);
        string saves = Path.Combine(_root, "saves");
        WorldArchiveLimits limits = new() { MaxEntryCount = 2 };

        WorldArchiveException error = Assert.Throws<WorldArchiveException>(
            () => WorldArchive.ImportZip(zip, saves, null, limits));
        Assert.Contains("条目数量过多", error.Message);
        AssertNoStaging(saves);
    }

    [Fact]
    public void Import_preflights_free_disk_space_before_creating_staging()
    {
        byte[] level = Round3TestSupport.LevelDat("Space");
        string zip = Round3TestSupport.CreateZip(Path.Combine(_root, "space.zip"),
            ("level.dat", level),
            ("region/r.0.0.mca", new byte[4096]));
        string saves = Path.Combine(_root, "saves");
        Round3TestSupport.CreateWorld(saves, "Keep");

        WorldArchiveLimits limits = new()
        {
            FreeSpaceProvider = _ => 1024,
            FreeSpaceReserveBytes = 0,
        };

        WorldArchiveException error = Assert.Throws<WorldArchiveException>(
            () => WorldArchive.ImportZip(zip, saves, null, limits));
        Assert.Contains("磁盘可用空间不足", error.Message);
        Assert.Equal(new[] { "Keep" }, Directory.GetDirectories(saves).Select(Path.GetFileName).ToArray());
        AssertNoStaging(saves);

        // 注入的可用空间充足时可正常导入（同时验证默认提供者不会误报：这里用充足注入值）。
        WorldArchiveLimits enough = new() { FreeSpaceProvider = _ => long.MaxValue };
        string imported = WorldArchive.ImportZip(zip, saves, null, enough);
        Assert.True(WorldMetadata.TryLoad(imported, out _, out _));
    }

    [Fact]
    public void Import_rejects_high_compression_entry_and_total_limits_before_writing()
    {
        string saves = Path.Combine(_root, "saves");
        Directory.CreateDirectory(saves);

        // 8 MiB 全零条目：真实压缩比约 1000:1 > 200:1。
        string bomb = Round3TestSupport.CreateZip(Path.Combine(_root, "bomb.zip"),
            ("level.dat", Round3TestSupport.LevelDat("Bomb")),
            ("zeros.bin", new byte[8 * 1024 * 1024]));
        WorldArchiveException ratioError = Assert.Throws<WorldArchiveException>(() => WorldArchive.ImportZip(bomb, saves));
        Assert.Contains("压缩比异常", ratioError.Message);
        Assert.Empty(Directory.GetDirectories(saves));
        AssertNoStaging(saves);

        // 注入的服务端总体积上限：单条目都合法，但合计超过 MaxTotalUncompressedBytes。
        string twoFiles = Round3TestSupport.CreateZip(Path.Combine(_root, "two.zip"),
            ("level.dat", Round3TestSupport.LevelDat("Two")),
            ("a.bin", new byte[200]),
            ("b.bin", new byte[200]));
        WorldArchiveLimits limits = new()
        {
            MaxEntryUncompressedBytes = 1024,
            MaxTotalUncompressedBytes = 450,
            MaxEntryCompressionRatio = 0,
            MaxArchiveCompressionRatio = 0,
        };
        WorldArchiveException totalError = Assert.Throws<WorldArchiveException>(
            () => WorldArchive.ImportZip(twoFiles, saves, null, limits));
        Assert.Contains("总大小过大", totalError.Message);
        Assert.Empty(Directory.GetDirectories(saves));
        AssertNoStaging(saves);

        // 注入的单条目上限。
        WorldArchiveLimits entryLimits = limits with { MaxTotalUncompressedBytes = 1 << 20, MaxEntryUncompressedBytes = 150 };
        WorldArchiveException entryError = Assert.Throws<WorldArchiveException>(
            () => WorldArchive.ImportZip(twoFiles, saves, null, entryLimits));
        Assert.Contains("解压后过大", entryError.Message);
    }

    [Fact]
    public void Import_rejects_archive_wide_ratio_from_many_sub4k_entries_by_default()
    {
        // 每个条目 4095 字节全零（略低于单条目压缩比阈值 4 KiB，跳过单条目检查），
        // 累计约 9 MiB ≥ 8 MiB 整体阈值；计入 ZIP 头开销后整体比约 34:1 > 30:1，必须被整体压缩比拦下。
        List<(string Name, byte[] Data)> entries = [("level.dat", Round3TestSupport.LevelDat("ManySmall"))];
        byte[] zeros = new byte[4095];
        for (int index = 0; index < 2200; index++)
        {
            entries.Add(($"d/{index:x5}.bin", zeros));
        }

        string zip = Round3TestSupport.CreateZip(Path.Combine(_root, "many-small.zip"), entries.ToArray());
        long zipLength = new FileInfo(zip).Length;
        Assert.True(zipLength < 450_000, "zip 实际体积应远小于声明解压总量");
        string saves = Path.Combine(_root, "saves");

        WorldArchiveException error = Assert.Throws<WorldArchiveException>(() => WorldArchive.ImportZip(zip, saves));
        Assert.Contains("压缩比异常", error.Message);
        Assert.Contains("声明解压总量", error.Message);
        AssertNoStaging(saves);
    }

    [Fact]
    public async Task Async_export_and_import_roundtrip_and_honor_cancellation()
    {
        string saves = Path.Combine(_root, "saves");
        string world = Round3TestSupport.CreateWorld(saves, "AsyncWorld");
        string zip = Path.Combine(_root, "AsyncWorld.zip");

        await WorldArchive.ExportZipAsync(world, zip);
        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorldArchive.ExportZipAsync(world, zip, canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorldArchive.ImportZipAsync(zip, Path.Combine(_root, "saves2"), null, canceled.Token));

        string targetSaves = Path.Combine(_root, "saves2");
        string imported = await WorldArchive.ImportZipAsync(zip, targetSaves);
        Assert.Equal(Path.Combine(targetSaves, "AsyncWorld"), imported);
        Assert.True(WorldMetadata.TryLoad(imported, out _, out _));
    }

    [Fact]
    public async Task WorldCatalog_ScanAsync_matches_sync_and_honors_cancellation()
    {
        string saves = Path.Combine(_root, "saves");
        Round3TestSupport.CreateWorld(saves, "Older", lastPlayed: 1_000);
        Round3TestSupport.CreateWorld(saves, "Newer", lastPlayed: 2_000);
        string broken = Path.Combine(saves, "Broken");
        Directory.CreateDirectory(broken);
        File.WriteAllText(Path.Combine(broken, "level.dat"), "garbage");

        IReadOnlyList<WorldCatalogEntry> sync = WorldCatalog.Scan(saves);
        IReadOnlyList<WorldCatalogEntry> asyncScan = await WorldCatalog.ScanAsync(saves);
        Assert.Equal(sync.Select(entry => entry.FolderName), asyncScan.Select(entry => entry.FolderName));
        Assert.Equal(new[] { "Newer", "Older", "Broken" }, asyncScan.Select(entry => entry.FolderName).ToArray());

        IReadOnlyList<WorldCatalogEntry> all = await WorldCatalog.ScanAllAsync([Path.Combine(_root, "missing"), saves]);
        Assert.Equal(3, all.Count);
        Assert.Empty(await WorldCatalog.ScanAsync(Path.Combine(_root, "missing")));

        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorldCatalog.ScanAsync(saves, canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => WorldCatalog.ScanAllAsync([saves], canceled.Token));
    }
}
