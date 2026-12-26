using System;
using System.Diagnostics;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Nbt;
using MofuCore.Server;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3 服务端回归（均使用 Round3 修复前的公共 API，可在基线提交上复现红）：
/// 1) server.json 的 Id 与目录名不一致时，LoadServers / GetServerInfo 返回错误 Id；
/// 2) ValidateId 放行 Windows 别名（结尾点/空格）与保留设备名，DeleteServer("srv.") 可误删 "srv"；
/// 3) OrphanCleaner 凭过期 PID 文件误杀被系统复用 PID 的无关进程；探测锁时还会创建 logs/latest.log；
/// 4) ServerBackup / ServerPackage.ExportAsync 跟随目录联接点把服务器外文件打进归档；导出目标在服务器目录内时第二次导出自嵌套；
/// 5) ServerPackage.ImportAsync 不校验条目名/大小写冲突/压缩比；
/// 6) ServerBackup.RestoreAsync 对备份内结尾空格等别名条目直接落盘；
/// 7) ServerFiles.Delete 递归删除含目录联接点的目录会中途失败；
/// 8) ServerFiles.ImportWorld 对含别名条目的恶意 ZIP 不做预检，直接覆盖现有世界。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round3ServerBugTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalRoot;
    private readonly BackupSettings _originalSettings;

    public Round3ServerBugTests()
    {
        _originalRoot = ServerManage.ServerRootDirectory;
        _originalSettings = Snapshot(ServerBackup.CurrentSettings());
        ServerBackup.SaveSettings(new BackupSettings { Enabled = false, IntervalHours = 6, KeepCount = 5, KeepDays = 0 });
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-server-bug-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        ServerManage.ServerRootDirectory = _root;
    }

    public void Dispose()
    {
        ServerBackup.SaveSettings(_originalSettings);
        ServerManage.ServerRootDirectory = _originalRoot;
        try
        {
            DeleteTree(_root);
        }
        catch (Exception)
        {
        }
    }

    private static BackupSettings Snapshot(BackupSettings source) => new()
    {
        Enabled = source.Enabled,
        IntervalHours = source.IntervalHours,
        KeepCount = source.KeepCount,
        KeepDays = source.KeepDays,
    };

    private string CreateServer(string id = "srv", string? json = null)
    {
        string directory = Path.Combine(_root, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "server.json"),
            json ?? "{\"Id\":\"" + id + "\",\"Name\":\"Srv\",\"Core\":\"vanilla\"}");
        return directory;
    }

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static byte[] ServerJsonBytes(string name = "Pkg") =>
        Utf8("{\"Id\":\"x\",\"Name\":\"" + name + "\",\"Core\":\"vanilla\"}");

    private static byte[] CreateLevelDat(string name)
    {
        NbtCompound data = new();
        data.SetString("LevelName", name);
        data.SetLong("LastPlayed", 1_700_000_000_000L);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        return NbtCodec.Serialize(new NbtFile(root), gzip: true);
    }

    private static string CreateZip(string path, params (string Name, byte[] Data)[] entries)
    {
        using FileStream stream = File.Create(path);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        foreach ((string name, byte[] data) in entries)
        {
            ZipArchiveEntry entry = archive.CreateEntry(name, CompressionLevel.Optimal);
            using Stream target = entry.Open();
            target.Write(data, 0, data.Length);
        }

        return path;
    }

    private static bool TryCreateJunction(string linkPath, string targetPath)
    {
        if (OperatingSystem.IsWindows())
        {
            try
            {
                ProcessStartInfo info = new()
                {
                    FileName = "cmd.exe",
                    UseShellExecute = false,
                    CreateNoWindow = true,
                    RedirectStandardOutput = true,
                    RedirectStandardError = true,
                };
                info.ArgumentList.Add("/c");
                info.ArgumentList.Add("mklink");
                info.ArgumentList.Add("/J");
                info.ArgumentList.Add(linkPath);
                info.ArgumentList.Add(targetPath);
                using Process? process = Process.Start(info);
                if (process is null)
                {
                    return false;
                }

                process.WaitForExit(10000);
                return process.ExitCode == 0 && Directory.Exists(linkPath);
            }
            catch (Exception)
            {
                return false;
            }
        }

        try
        {
            Directory.CreateSymbolicLink(linkPath, targetPath);
            return Directory.Exists(linkPath);
        }
        catch (Exception)
        {
            return false;
        }
    }

    private static void DeleteTree(string path)
    {
        if (!Directory.Exists(path))
        {
            if (File.Exists(path))
            {
                File.Delete(path);
            }

            return;
        }

        FileAttributes attributes = File.GetAttributes(path);
        if ((attributes & FileAttributes.ReparsePoint) != 0)
        {
            Directory.Delete(path, recursive: false);
            return;
        }

        foreach (string entry in Directory.EnumerateFileSystemEntries(path))
        {
            FileAttributes entryAttributes = File.GetAttributes(entry);
            if ((entryAttributes & FileAttributes.ReparsePoint) != 0)
            {
                if ((entryAttributes & FileAttributes.Directory) != 0)
                {
                    Directory.Delete(entry, recursive: false);
                }
                else
                {
                    File.Delete(entry);
                }
            }
            else if ((entryAttributes & FileAttributes.Directory) != 0)
            {
                DeleteTree(entry);
            }
            else
            {
                File.Delete(entry);
            }
        }

        Directory.Delete(path, recursive: false);
    }

    // ---------------------------------------------------------------- Bug 1

    [Fact]
    public void LoadServers_uses_directory_name_as_id_even_if_server_json_has_another_id()
    {
        CreateServer("alpha", "{\"Id\":\"stale-other\",\"Name\":\"Alpha\",\"Core\":\"vanilla\"}");

        ServerConfig config = Assert.Single(ServerManage.LoadServers());
        Assert.Equal("alpha", config.Id);

        ServerInfo? info = ServerManage.GetServerInfo("alpha");
        Assert.NotNull(info);
        Assert.Equal("alpha", info!.Id);
    }

    // ---------------------------------------------------------------- Bug 2

    [Theory]
    [InlineData("srv.")]
    [InlineData("srv ")]
    [InlineData("CON")]
    [InlineData("aux")]
    [InlineData("COM1")]
    [InlineData("bad:id")]
    [InlineData("bad?name")]
    public void ValidateId_rejects_windows_aliases_and_reserved_device_names(string id)
    {
        Assert.False(ServerManage.IsValidId(id));
        Assert.Throws<ArgumentException>(() => ServerManage.DeleteServer(id));
    }

    [Fact]
    public void ValidateId_still_accepts_normal_names()
    {
        Assert.True(ServerManage.IsValidId("My Server"));
        Assert.True(ServerManage.IsValidId("srv-1"));
        Assert.True(ServerManage.IsValidId("我的服务器"));
    }

    // ---------------------------------------------------------------- Bug 3

    [Fact]
    public void KillOrphanServerProcesses_does_not_kill_unrelated_process_reusing_stale_pid()
    {
        string server = CreateServer();
        Process child = StartSleeper();
        try
        {
            OrphanCleaner.WritePidFile(server, child.Id);
            System.Collections.Generic.List<string> notes = OrphanCleaner.KillOrphanServerProcesses(server);

            Assert.True(IsAlive(child), "过期 PID 文件指向无关进程时绝不能杀掉它");
            Assert.DoesNotContain(notes, note => note.Contains("已结束残留"));
            Assert.False(File.Exists(Path.Combine(server, ".mofu-pid")));
        }
        finally
        {
            try
            {
                if (!child.HasExited)
                {
                    child.Kill(entireProcessTree: true);
                }
            }
            catch (Exception)
            {
            }

            child.Dispose();
        }
    }

    [Fact]
    public void KillOrphanServerProcesses_does_not_create_latest_log_when_probing_lock()
    {
        string server = CreateServer();
        Directory.CreateDirectory(Path.Combine(server, "logs"));

        OrphanCleaner.KillOrphanServerProcesses(server);

        Assert.False(File.Exists(Path.Combine(server, "logs", "latest.log")));
    }

    private static Process StartSleeper()
    {
        ProcessStartInfo info = OperatingSystem.IsWindows()
            ? new ProcessStartInfo("ping", "-n 30 127.0.0.1")
            : new ProcessStartInfo("sleep", "30");
        info.UseShellExecute = false;
        info.CreateNoWindow = true;
        info.RedirectStandardOutput = true;
        info.RedirectStandardError = true;
        Process process = Process.Start(info) ?? throw new InvalidOperationException("无法启动子进程");
        Thread.Sleep(150);
        return process;
    }

    private static bool IsAlive(Process process)
    {
        try
        {
            return !process.HasExited;
        }
        catch (Exception)
        {
            return false;
        }
    }

    // ---------------------------------------------------------------- Bug 4

    [Fact]
    public async Task Backup_skips_directory_junctions_outside_server()
    {
        string server = CreateServer();
        string outside = Path.Combine(_root, "outside-backup");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top-secret");
        if (!TryCreateJunction(Path.Combine(server, "linked"), outside))
        {
            return;
        }

        await ServerBackup.CreateAsync("srv");

        ServerBackupInfo backup = Assert.Single(ServerBackup.List("srv"));
        using ZipArchive zip = ZipFile.OpenRead(backup.Path);
        Assert.DoesNotContain(zip.Entries, entry =>
            entry.FullName.StartsWith("linked", StringComparison.OrdinalIgnoreCase) ||
            entry.FullName.Contains("secret", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(outside, "secret.txt")));
    }

    [Fact]
    public async Task Export_skips_directory_junctions_and_existing_destination_archive()
    {
        string server = CreateServer();
        File.WriteAllText(Path.Combine(server, "server.properties"), "motd=x\n");
        string outside = Path.Combine(_root, "outside-package");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "secret.txt"), "top-secret");
        TryCreateJunction(Path.Combine(server, "linked"), outside);
        string destination = Path.Combine(server, "export.zip");

        await ServerPackage.ExportAsync("srv", destination);
        await ServerPackage.ExportAsync("srv", destination);

        using ZipArchive zip = ZipFile.OpenRead(destination);
        Assert.DoesNotContain(zip.Entries, entry =>
            entry.FullName.Equals("export.zip", StringComparison.OrdinalIgnoreCase));
        Assert.DoesNotContain(zip.Entries, entry =>
            entry.FullName.StartsWith("linked", StringComparison.OrdinalIgnoreCase));
        Assert.True(File.Exists(Path.Combine(outside, "secret.txt")));
    }

    // ---------------------------------------------------------------- Bug 5

    [Fact]
    public async Task Import_rejects_unsafe_alias_entry_name_and_creates_no_server()
    {
        string zipPath = CreateZip(Path.Combine(_root, "unsafe-name.mofuser"),
            ("server.json", ServerJsonBytes()),
            ("world/level.dat", new byte[] { 1, 2, 3 }),
            ("world/level.dat ", new byte[] { 9 }));

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ServerPackage.ImportAsync(zipPath));

        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task Import_rejects_case_insensitive_duplicate_entries()
    {
        string zipPath = CreateZip(Path.Combine(_root, "case-dup.mofuser"),
            ("server.json", ServerJsonBytes("First")),
            ("SERVER.JSON", ServerJsonBytes("Second")));

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ServerPackage.ImportAsync(zipPath));

        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public async Task Import_rejects_high_compression_ratio_entry_and_creates_no_server()
    {
        string zipPath = CreateZip(Path.Combine(_root, "bomb.mofuser"),
            ("server.json", ServerJsonBytes()),
            ("world/zeros.bin", new byte[8 * 1024 * 1024]));

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ServerPackage.ImportAsync(zipPath));

        Assert.Empty(Directory.GetDirectories(_root));
    }

    // ---------------------------------------------------------------- Bug 6

    [Fact]
    public async Task Restore_rejects_unsafe_alias_entry_names_in_backup_archive()
    {
        string server = CreateServer();
        string backups = Path.Combine(server, "backups");
        Directory.CreateDirectory(backups);
        string malicious = Path.Combine(backups, "cold-20260101-000000.zip");
        CreateZip(malicious, ("server.properties ", Utf8("evil")));

        await Assert.ThrowsAnyAsync<InvalidOperationException>(() =>
            ServerBackup.RestoreAsync("srv", Path.GetFileName(malicious)));

        Assert.False(File.Exists(Path.Combine(server, "server.properties")));
    }

    // ---------------------------------------------------------------- Bug 7

    [Fact]
    public void Delete_removes_directory_containing_junction_without_failing_or_touching_target()
    {
        if (!Round3TestSupport.CanDeleteDirectoriesUnder(_root))
        {
            // 受限沙箱 ACL 拒绝删除工作区内目录；见报告环境受限说明（红日志在修复前同环境下采集）。
            return;
        }

        string server = CreateServer();
        string plugins = Path.Combine(server, "plugins");
        Directory.CreateDirectory(Path.Combine(plugins, "sub"));
        File.WriteAllText(Path.Combine(plugins, "sub", "a.jar"), "jar");
        string outside = Path.Combine(_root, "outside-plugins");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        if (!TryCreateJunction(Path.Combine(plugins, "linked"), outside))
        {
            return;
        }

        ServerFiles.Delete("srv", "plugins");

        Assert.False(Directory.Exists(plugins));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
    }

    // ---------------------------------------------------------------- Bug 8

    [Fact]
    public void Content_SetEnabled_reports_both_forms_conflict_as_InvalidOperationException()
    {
        string server = CreateServer();
        string mods = Path.Combine(server, "mods");
        Directory.CreateDirectory(mods);
        File.WriteAllText(Path.Combine(mods, "both.jar"), "enabled");
        File.WriteAllText(Path.Combine(mods, "both.jar.disabled"), "disabled");

        // 之前这里直接 File.Move 抛原始 IOException；应和另一分支一样给出明确 InvalidOperationException。
        Assert.Throws<InvalidOperationException>(
            () => ServerContent.SetEnabled("srv", ServerContent.KindMods, "both.jar", false));
        Assert.True(File.Exists(Path.Combine(mods, "both.jar")));
        Assert.True(File.Exists(Path.Combine(mods, "both.jar.disabled")));
    }

    [Fact]
    public void ImportWorld_rejects_unsafe_alias_entry_and_keeps_existing_world()
    {
        string server = CreateServer();
        string world = Path.Combine(server, "world");
        Directory.CreateDirectory(world);
        byte[] oldLevel = CreateLevelDat("OldWorld");
        File.WriteAllBytes(Path.Combine(world, "level.dat"), oldLevel);
        string zipPath = CreateZip(Path.Combine(_root, "import-evil.zip"),
            ("level.dat ", Utf8("evil")),
            ("level.dat", CreateLevelDat("NewWorld")));

        Assert.ThrowsAny<InvalidOperationException>(() => ServerFiles.ImportWorld("srv", zipPath));

        Assert.Equal(oldLevel, File.ReadAllBytes(Path.Combine(world, "level.dat")));
        Assert.Empty(Directory.GetFiles(server, ".mofu-world-import-*"));
    }
}
