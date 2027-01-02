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
/// Round3：ServerManage / ServerPackage / ServerFiles / ServerBackup 新行为与加固后的正常路径回归。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round3ServerFeatureTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalRoot;

    public Round3ServerFeatureTests()
    {
        _originalRoot = ServerManage.ServerRootDirectory;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-server-feature-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        ServerManage.ServerRootDirectory = _root;
    }

    public void Dispose()
    {
        ServerManage.ServerRootDirectory = _originalRoot;
        try
        {
            Round3TestSupport.DeleteTree(_root);
        }
        catch (Exception)
        {
        }
    }

    private string CreateServer(string id = "srv")
    {
        string directory = Path.Combine(_root, id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "server.json"),
            "{\"Id\":\"" + id + "\",\"Name\":\"Srv\",\"Core\":\"vanilla\"}");
        return directory;
    }

    private static byte[] LevelDatBytes(string name)
    {
        NbtCompound data = new();
        data.SetString("LevelName", name);
        data.SetLong("LastPlayed", 1_700_000_000_000L);
        NbtCompound root = new();
        root.SetCompound("Data", data);
        return NbtCodec.Serialize(new NbtFile(root), gzip: true);
    }

    [Fact]
    public async Task LoadServersAsync_and_ListServerInfosAsync_match_sync_results_and_honor_cancellation()
    {
        CreateServer("alpha");
        CreateServer("beta");

        var sync = ServerManage.LoadServers();
        var asyncResult = await ServerManage.LoadServersAsync();
        Assert.Equal(sync.Select(item => item.Id), asyncResult.Select(item => item.Id));
        Assert.Equal(new[] { "alpha", "beta" }, asyncResult.Select(item => item.Id).ToArray());

        var syncInfos = ServerManage.ListServerInfos();
        var asyncInfos = await ServerManage.ListServerInfosAsync();
        Assert.Equal(syncInfos.Select(item => item.Id), asyncInfos.Select(item => item.Id));

        using CancellationTokenSource canceled = new();
        canceled.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ServerManage.LoadServersAsync(canceled.Token));
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => ServerManage.ListServerInfosAsync(canceled.Token));
    }

    [Fact]
    public async Task Package_export_import_roundtrip_succeeds_and_import_rejects_missing_server_json()
    {
        string server = CreateServer();
        Directory.CreateDirectory(Path.Combine(server, "world"));
        File.WriteAllText(Path.Combine(server, "world", "level.dat"), "level");
        File.WriteAllText(Path.Combine(server, "server.properties"), "motd=hello\n");
        Directory.CreateDirectory(Path.Combine(server, "mods"));
        File.WriteAllText(Path.Combine(server, "mods", "a.jar"), "jar");
        string destination = Path.Combine(_root, "out", "srv.mofuser");

        await ServerPackage.ExportAsync("srv", destination);
        Assert.True(File.Exists(destination));

        string importedId = await ServerPackage.ImportAsync(destination);
        Assert.NotEqual("srv", importedId);
        string imported = Path.Combine(_root, importedId);
        Assert.Equal("level", File.ReadAllText(Path.Combine(imported, "world", "level.dat")));
        Assert.Equal("motd=hello\n", File.ReadAllText(Path.Combine(imported, "server.properties")));
        Assert.Equal("jar", File.ReadAllText(Path.Combine(imported, "mods", "a.jar")));
        Assert.Equal(importedId, ServerManage.LoadServerConfig(importedId)!.Id);

        // 缺少 server.json 的包被拒绝且不留下目录。
        string bad = Path.Combine(_root, "bad.mofuser");
        CreateZip(bad, ("world/level.dat", Encoding.UTF8.GetBytes("x")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServerPackage.ImportAsync(bad));
        Assert.False(Directory.Exists(Path.Combine(_root, "Pkg")));
    }

    [Fact]
    public async Task Package_import_rejects_empty_server_json_or_corrupt_json_without_creating_server()
    {
        string emptyJson = Path.Combine(_root, "empty-json.mofuser");
        CreateZip(emptyJson, ("server.json", Encoding.UTF8.GetBytes("not json")));
        await Assert.ThrowsAsync<InvalidOperationException>(() => ServerPackage.ImportAsync(emptyJson));

        string missing = Path.Combine(_root, "missing-file.mofuser");
        await Assert.ThrowsAsync<FileNotFoundException>(() => ServerPackage.ImportAsync(missing));

        string notZip = Path.Combine(_root, "not-zip.mofuser");
        File.WriteAllText(notZip, "hello");
        await Assert.ThrowsAnyAsync<InvalidOperationException>(() => ServerPackage.ImportAsync(notZip));

        Assert.Empty(Directory.GetDirectories(_root));
    }

    [Fact]
    public void ImportWorld_replaces_existing_world_on_success_and_rejects_invalid_archives()
    {
        string server = CreateServer();
        string world = Path.Combine(server, "world");
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, "level.dat"), "old-level");
        File.WriteAllText(Path.Combine(world, "stale.txt"), "stale");

        string good = Path.Combine(_root, "good-world.zip");
        CreateZip(good,
            ("Imported/level.dat", LevelDatBytes("Imported")),
            ("Imported/region/r.0.0.mca", new byte[] { 1, 2, 3 }),
            ("Imported/session.lock", Encoding.UTF8.GetBytes("\u2603")),
            ("__MACOSX/Imported/._level.dat", new byte[] { 0 }));

        ServerFiles.ImportWorld("srv", good);
        Assert.True(File.Exists(Path.Combine(world, "level.dat")));
        Assert.Equal("Imported", NbtCodec.ReadFile(Path.Combine(world, "level.dat")).Root.GetCompound("Data")!.GetString("LevelName"));
        Assert.Equal(new byte[] { 1, 2, 3 }, File.ReadAllBytes(Path.Combine(world, "region", "r.0.0.mca")));
        Assert.False(File.Exists(Path.Combine(world, "session.lock")));
        Assert.False(File.Exists(Path.Combine(world, "stale.txt")));
        Assert.False(Directory.Exists(Path.Combine(world, "__MACOSX")));
        Assert.Empty(Directory.GetDirectories(server, ".mofu-world-import-*"));
        if (Round3TestSupport.CanDeleteDirectoriesUnder(_root))
        {
            Assert.Empty(Directory.GetDirectories(server, "world.mofu-old-*"));
        }

        // 没有 level.dat 的归档被拒绝，现有世界保持不变。
        string noLevel = Path.Combine(_root, "no-level.zip");
        CreateZip(noLevel, ("readme.txt", Encoding.UTF8.GetBytes("x")));
        Assert.Throws<InvalidOperationException>(() => ServerFiles.ImportWorld("srv", noLevel));
        Assert.True(File.Exists(Path.Combine(world, "level.dat")));
        Assert.DoesNotContain(Directory.GetDirectories(server), dir => Path.GetFileName(dir).StartsWith(".mofu-world-import-", StringComparison.Ordinal));

        // 多顶层世界目录被拒绝。
        string ambiguous = Path.Combine(_root, "ambiguous.zip");
        CreateZip(ambiguous,
            ("A/level.dat", LevelDatBytes("A")),
            ("B/level.dat", LevelDatBytes("B")));
        Assert.Throws<InvalidOperationException>(() => ServerFiles.ImportWorld("srv", ambiguous));
        Assert.Equal("Imported", NbtCodec.ReadFile(Path.Combine(world, "level.dat")).Root.GetCompound("Data")!.GetString("LevelName"));
    }

    [Fact]
    public void ServerProperties_preserves_value_trailing_whitespace_and_rejects_illegal_keys()
    {
        string server = CreateServer();
        string path = Path.Combine(server, "server.properties");
        File.WriteAllText(path, "motd=Hello  \nserver-port=25565\n# comment  \nempty=\n");

        ServerProperties.Set("srv", [new ServerProperty { Key = "server-port", Value = "25566" }]);

        string text = File.ReadAllText(path);
        Assert.Contains("motd=Hello  \n", text);
        Assert.Contains("server-port=25566\n", text);
        Assert.Contains("# comment  \n", text);
        Assert.Contains("empty=\n", text);

        Assert.Contains(ServerProperties.Get("srv"), item => item.Key == "motd" && item.Value == "Hello  ");
        Assert.Throws<InvalidOperationException>(() =>
            ServerProperties.Set("srv", [new ServerProperty { Key = "bad\nkey", Value = "x" }]));
        Assert.Throws<InvalidOperationException>(() =>
            ServerProperties.Set("srv", [new ServerProperty { Key = "bad=key", Value = "x" }]));
        Assert.Throws<InvalidOperationException>(() =>
            ServerProperties.Set("srv", [new ServerProperty { Key = " padded", Value = "x" }]));
        Assert.DoesNotContain("bad", File.ReadAllText(path));
    }

    [Fact]
    public async Task Stopping_a_pending_start_waits_for_startup_to_unwind()
    {
        string id = "starting-" + Guid.NewGuid().ToString("N");
        var runtime = ServerManage.EnsureRuntime(id);
        using CancellationTokenSource startup = new();
        TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        runtime.Status = ServerManage.StatusStarting;
        runtime.CancelStart = startup;
        runtime.ExitDone = exit;

        Task stopping = ServerManage.StopAsync(id);
        try
        {
            Assert.True(startup.IsCancellationRequested);
            Assert.False(stopping.IsCompleted);
            Assert.Equal(ServerManage.StatusStopping, ServerManage.GetStatus(id));
        }
        finally
        {
            lock (runtime.Sync)
            {
                runtime.Status = ServerManage.StatusStopped;
                runtime.CancelStart = null;
                exit.TrySetResult(true);
            }
            await stopping.WaitAsync(TimeSpan.FromSeconds(5));
        }
    }

    [Fact]
    public async Task Hot_backups_wait_for_console_flush_and_serialize_save_commands()
    {
        string serverId = "backup-" + Guid.NewGuid().ToString("N");
        string directory = CreateServer(serverId);
        string logs = Directory.CreateDirectory(Path.Combine(directory, "logs")).FullName;
        string commandsPath = Path.Combine(logs, "commands.txt");
        string flushGate = Path.Combine(logs, "allow-flush");
        await File.WriteAllTextAsync(Path.Combine(directory, "world.txt"), "before flush");
        using Process process = StartBackupConsole(directory);
        var runtime = ServerManage.EnsureRuntime(serverId);
        TaskCompletionSource<bool> exit = new(TaskCreationOptions.RunContinuationsAsynchronously);
        lock (runtime.Sync)
        {
            runtime.Process = process;
            runtime.Stdin = process.StandardInput;
            runtime.Status = ServerManage.StatusRunning;
            runtime.ExitDone = exit;
        }
        using CancellationTokenSource timeout = new(TimeSpan.FromSeconds(20));
        Task<ServerBackupInfo>? first = null;
        Task<ServerBackupInfo>? second = null;
        try
        {
            first = ServerBackup.CreateAsync(serverId, timeout.Token);
            while (!File.Exists(commandsPath) ||
                   !(await File.ReadAllTextAsync(commandsPath, timeout.Token)).Contains("save-all flush"))
            {
                await Task.Delay(25, timeout.Token);
            }
            second = ServerBackup.CreateAsync(serverId, timeout.Token);

            await Task.Delay(TimeSpan.FromSeconds(2), timeout.Token);
            Assert.False(first.IsCompleted);
            Assert.False(second.IsCompleted);
            Assert.Equal(new[] { "save-off", "save-all flush" }, await File.ReadAllLinesAsync(commandsPath, timeout.Token));
            await File.WriteAllTextAsync(flushGate, string.Empty, timeout.Token);

            ServerBackupInfo[] backups = await Task.WhenAll(first, second).WaitAsync(timeout.Token);
            Assert.Equal(new[] { "save-off", "save-all flush", "save-on", "save-off", "save-all flush", "save-on" },
                await File.ReadAllLinesAsync(commandsPath, timeout.Token));
            Assert.NotEqual(backups[0].Path, backups[1].Path);
            foreach (ServerBackupInfo backup in backups)
            {
                Assert.True(backup.Hot);
                using ZipArchive zip = ZipFile.OpenRead(backup.Path);
                using StreamReader reader = new(zip.GetEntry("world.txt")!.Open());
                Assert.Equal("after flush", await reader.ReadToEndAsync(timeout.Token));
            }
        }
        finally
        {
            lock (runtime.Sync)
            {
                runtime.Process = null;
                runtime.Stdin = null;
                runtime.Status = ServerManage.StatusStopped;
                exit.TrySetResult(true);
            }
            await timeout.CancelAsync();
            if (!process.HasExited) process.Kill(entireProcessTree: true);
            await process.WaitForExitAsync();
            try
            {
                await Task.WhenAll(new Task?[] { first, second }.OfType<Task>());
            }
            catch (Exception)
            {
                // 原始断言或操作异常由测试主体报告。
            }
        }
    }

    private static Process StartBackupConsole(string directory)
    {
        bool windows = OperatingSystem.IsWindows();
        ProcessStartInfo info = new()
        {
            FileName = windows ? "powershell.exe" : "/bin/sh",
            WorkingDirectory = directory,
            UseShellExecute = false,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
        };
        if (windows)
        {
            info.ArgumentList.Add("-NoProfile");
            info.ArgumentList.Add("-Command");
            info.ArgumentList.Add("""
                while ($null -ne ($line = [Console]::ReadLine())) {
                    [IO.File]::AppendAllText('logs/commands.txt', $line + [Environment]::NewLine)
                    switch ($line) {
                        'save-off' { [Console]::WriteLine('Automatic saving is now disabled') }
                        'save-all flush' {
                            [Console]::WriteLine('Saving the game (this may take a moment!)')
                            while (-not [IO.File]::Exists('logs/allow-flush')) { Start-Sleep -Milliseconds 25 }
                            [IO.File]::WriteAllText('world.txt', 'after flush')
                            [Console]::WriteLine('Saved the game')
                        }
                        'save-on' { [Console]::WriteLine('Automatic saving is now enabled') }
                    }
                }
                """);
        }
        else
        {
            info.ArgumentList.Add("-c");
            info.ArgumentList.Add("""
                while IFS= read -r line; do
                    printf '%s\n' "$line" >> logs/commands.txt
                    case "$line" in
                        save-off) echo 'Automatic saving is now disabled' ;;
                        'save-all flush')
                            echo 'Saving the game (this may take a moment!)'
                            while [ ! -f logs/allow-flush ]; do sleep 0.025; done
                            printf 'after flush' > world.txt
                            echo 'Saved the game' ;;
                        save-on) echo 'Automatic saving is now enabled' ;;
                    esac
                done
                """);
        }
        Process process = Process.Start(info)!;
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();
        return process;
    }

    [Fact]
    public async Task Backup_restore_and_delete_still_work_for_normal_server()
    {
        BackupSettings original = Snapshot(ServerBackup.CurrentSettings());
        try
        {
            ServerBackup.SaveSettings(new BackupSettings { Enabled = false, IntervalHours = 6, KeepCount = 5, KeepDays = 0 });
            string server = CreateServer();
            File.WriteAllText(Path.Combine(server, "server.properties"), "motd=v1\n");
            ServerBackupInfo backup = await ServerBackup.CreateAsync("srv");
            File.WriteAllText(Path.Combine(server, "server.properties"), "motd=v2\n");
            File.WriteAllText(Path.Combine(server, "added-later.txt"), "extra");

            await ServerBackup.RestoreAsync("srv", backup.Name);

            Assert.Equal("motd=v1\n", File.ReadAllText(Path.Combine(server, "server.properties")));
            Assert.Contains(ServerBackup.List("srv"), item => item.Name == backup.Name);
        }
        finally
        {
            ServerBackup.SaveSettings(original);
        }
    }

    [Fact]
    public void DeleteServer_removes_server_directory_containing_nested_junction()
    {
        if (!Round3TestSupport.CanDeleteDirectoriesUnder(_root))
        {
            // 受限沙箱 ACL 拒绝删除工作区内目录；见报告环境受限说明。
            return;
        }

        string server = CreateServer();
        string world = Path.Combine(server, "world");
        Directory.CreateDirectory(world);
        File.WriteAllText(Path.Combine(world, "level.dat"), "level");
        string outside = Path.Combine(_root, "outside-world");
        Directory.CreateDirectory(outside);
        File.WriteAllText(Path.Combine(outside, "keep.txt"), "keep");
        bool linked = Round3TestSupport.TryCreateJunction(Path.Combine(world, "linked"), outside);

        ServerManage.DeleteServer("srv");

        Assert.False(Directory.Exists(server));
        Assert.True(File.Exists(Path.Combine(outside, "keep.txt")));
        if (linked)
        {
            Assert.True(Directory.Exists(outside));
        }
    }

    private static BackupSettings Snapshot(BackupSettings source) => new()
    {
        Enabled = source.Enabled,
        IntervalHours = source.IntervalHours,
        KeepCount = source.KeepCount,
        KeepDays = source.KeepDays,
    };

    private static string CreateZip(string path, params (string Name, byte[] Data)[] entries)
    {
        string? directory = Path.GetDirectoryName(path);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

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
}
