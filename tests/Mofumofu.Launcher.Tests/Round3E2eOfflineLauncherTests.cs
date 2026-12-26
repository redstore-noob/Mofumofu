using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using MofuCore.Nbt;
using MofuCore.Worlds;
using Mofumofu.Launcher.Services.Worlds;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 第三轮端到端集成（无网络）：真实存档目录 → 真实 level.dat / region / icon →
/// <see cref="WorldManagement"/> 导出 ZIP、备份、再导入到新的 saves 根目录，
/// 验证导入后的世界可被 <see cref="WorldCatalog"/> 与 <see cref="WorldMetadata"/> 重新读取。
/// </summary>
public sealed class Round3E2eOfflineLauncherTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-world-" + Guid.NewGuid().ToString("N"));

    public Round3E2eOfflineLauncherTests()
    {
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Fact]
    public void World_export_zip_backup_and_import_roundtrip_preserves_metadata_and_files()
    {
        string savesRoot = Path.Combine(_root, "minecraft", "saves");
        string worldDirectory = CreateWorld(savesRoot, "MyWorld", "我的世界 §a端到端");
        string regionFile = Path.Combine(worldDirectory, "region", "r.0.0.mca");
        Directory.CreateDirectory(Path.GetDirectoryName(regionFile)!);
        byte[] regionBytes = Enumerable.Range(0, 512).Select(index => (byte)(index % 251)).ToArray();
        File.WriteAllBytes(regionFile, regionBytes);
        byte[] iconBytes = Convert.FromBase64String(
            "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==");
        File.WriteAllBytes(Path.Combine(worldDirectory, "icon.png"), iconBytes);
        File.WriteAllText(Path.Combine(worldDirectory, "session.lock"), "stale-lock");

        // 导出 ZIP：真实写入磁盘，session.lock 必须排除。
        string zipPath = Path.Combine(_root, "exports", "MyWorld.zip");
        WorldManagement.ExportZip(worldDirectory, zipPath);
        Assert.True(File.Exists(zipPath));
        using (ZipArchive archive = ZipFile.OpenRead(zipPath))
        {
            string[] entries = archive.Entries.Select(entry => entry.FullName.Replace('\\', '/')).ToArray();
            Assert.Contains("level.dat", entries);
            Assert.Contains("region/r.0.0.mca", entries);
            Assert.Contains("icon.png", entries);
            Assert.DoesNotContain(entries, entry => entry.Contains("session.lock", StringComparison.OrdinalIgnoreCase));
        }
        Assert.DoesNotContain(Directory.GetFiles(Path.Combine(_root, "exports")),
            file => file.EndsWith(".tmp", StringComparison.OrdinalIgnoreCase) ||
                    Path.GetFileName(file).Contains(".tmp-", StringComparison.OrdinalIgnoreCase));

        // 备份：同目录副本，排除 session.lock，可独立读取元数据。
        string backupDirectory = WorldManagement.Backup(worldDirectory);
        Assert.True(Directory.Exists(backupDirectory));
        Assert.False(File.Exists(Path.Combine(backupDirectory, "session.lock")));
        Assert.Equal(regionBytes, File.ReadAllBytes(Path.Combine(backupDirectory, "region", "r.0.0.mca")));
        WorldMetadata backupMetadata = WorldMetadata.Load(backupDirectory);
        Assert.Equal("我的世界 §a端到端", backupMetadata.LevelName);
        Assert.Equal("我的世界 端到端", backupMetadata.DisplayName);

        // 导入到全新的 saves 根目录：目录名取归档名，元数据与文件内容一致。
        string targetSaves = Path.Combine(_root, "imported", "saves");
        string importedFolder = WorldManagement.ImportZip(zipPath, targetSaves);
        Assert.Equal("MyWorld", importedFolder);
        string importedDirectory = Path.Combine(targetSaves, importedFolder);
        Assert.True(Directory.Exists(importedDirectory));
        Assert.False(File.Exists(Path.Combine(importedDirectory, "session.lock")));
        Assert.Equal(regionBytes, File.ReadAllBytes(Path.Combine(importedDirectory, "region", "r.0.0.mca")));
        Assert.Equal(iconBytes, File.ReadAllBytes(Path.Combine(importedDirectory, "icon.png")));

        WorldMetadata imported = WorldMetadata.Load(importedDirectory);
        Assert.Equal("我的世界 §a端到端", imported.LevelName);
        Assert.Equal("我的世界 端到端", imported.DisplayName);
        Assert.Equal("1.21.4", imported.VersionName);
        Assert.Equal(640L, imported.Seed);
        Assert.True(imported.HasIcon);

        WorldCatalogEntry entry = Assert.Single(WorldCatalog.Scan(targetSaves));
        Assert.Equal("MyWorld", entry.FolderName);
        Assert.True(entry.IsValid);
        Assert.Equal("我的世界 §a端到端", entry.Metadata!.LevelName);
        Assert.Equal("我的世界 端到端", entry.Metadata!.DisplayName);

        // 同一个 ZIP 再导入一次：自动追加序号，不覆盖既有世界。
        string duplicateFolder = WorldManagement.ImportZip(zipPath, targetSaves);
        Assert.Equal("MyWorld (2)", duplicateFolder);
        Assert.Equal(2, Directory.GetDirectories(targetSaves).Length);
        WorldMetadata duplicateMetadata = WorldMetadata.Load(Path.Combine(targetSaves, duplicateFolder));
        Assert.Equal("我的世界 §a端到端", duplicateMetadata.LevelName);
    }

    private static string CreateWorld(string savesRoot, string folder, string levelName)
    {
        string directory = Path.Combine(savesRoot, folder);
        Directory.CreateDirectory(directory);
        NbtCompound data = new();
        data.SetString("LevelName", levelName);
        data.SetLong("LastPlayed", 1_766_000_000_000L);
        data.SetLong("Time", 24_000L);
        data.SetLong("DayTime", 6_000L);
        data.SetLong("RandomSeed", 640L);
        data.SetInt("GameType", 0);
        data.SetByte("hardcore", 0);
        data.SetByte("Difficulty", 2);
        data.SetByte("DifficultyLocked", 0);
        data.SetByte("allowCommands", 1);
        data.SetByte("MapFeatures", 1);
        data.SetInt("SpawnX", 8);
        data.SetInt("SpawnY", 64);
        data.SetInt("SpawnZ", 8);
        NbtCompound version = new();
        version.SetString("Name", "1.21.4");
        version.SetInt("Id", 4189);
        version.SetByte("Snapshot", 0);
        data.SetCompound("Version", version);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        NbtCodec.WriteFile(Path.Combine(directory, "level.dat"), new NbtFile(root), gzip: true);
        return directory;
    }
}
