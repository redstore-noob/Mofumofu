using System;
using System.IO;
using System.Linq;
using MofuCore.Server;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// ServerBackup 回归：备份列表必须按创建时间（而非文件名前缀）排序。
/// 热备份前缀 hot- 字典序大于冷备份 cold-，旧实现会让所有热备份永远排在更新的冷备份前面，
/// Prune 按列表下标保留最新 N 个时就会把真正最新的冷备份删掉。
/// </summary>
public sealed class ServerBackupTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalRoot;
    private readonly string _serverDirectory;
    private readonly string _backupsDirectory;

    public ServerBackupTests()
    {
        _originalRoot = ServerManage.ServerRootDirectory;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "server-backup-" + Guid.NewGuid().ToString("N"));
        _serverDirectory = Path.Combine(_root, "srv");
        _backupsDirectory = Path.Combine(_serverDirectory, "backups");
        Directory.CreateDirectory(_backupsDirectory);
        ServerManage.ServerRootDirectory = _root;
    }

    public void Dispose()
    {
        try
        {
            ServerBackup.SaveSettings(new BackupSettings { Enabled = false, IntervalHours = 6, KeepCount = 5, KeepDays = 0 });
        }
        catch (Exception)
        {
        }
        ServerManage.ServerRootDirectory = _originalRoot;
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

    private string CreateBackup(string name, DateTime utcCreatedAt)
    {
        string path = Path.Combine(_backupsDirectory, name);
        File.WriteAllBytes(path, new byte[] { 0x50, 0x4B, 0x05, 0x06, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0, 0 });
        File.SetLastWriteTimeUtc(path, utcCreatedAt);
        return path;
    }

    [Fact]
    public void List_orders_by_creation_time_across_hot_and_cold_prefixes()
    {
        string hot = CreateBackup("hot-20260101-100000.zip", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));
        string cold = CreateBackup("cold-20260102-090000.zip", new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc));

        var backups = ServerBackup.List("srv");

        Assert.Equal(2, backups.Count);
        Assert.Equal(Path.GetFileName(cold), backups[0].Name);
        Assert.Equal(Path.GetFileName(hot), backups[1].Name);
        Assert.False(backups[0].Hot);
        Assert.True(backups[1].Hot);
    }

    [Fact]
    public void Prune_keeps_the_newest_backup_even_when_it_is_a_cold_backup()
    {
        string newerHot = CreateBackup("hot-20260101-160000.zip", new DateTime(2026, 1, 1, 16, 0, 0, DateTimeKind.Utc));
        string olderHot = CreateBackup("hot-20260101-100000.zip", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));
        string newestCold = CreateBackup("cold-20260102-090000.zip", new DateTime(2026, 1, 2, 9, 0, 0, DateTimeKind.Utc));
        ServerBackup.SaveSettings(new BackupSettings { Enabled = false, IntervalHours = 6, KeepCount = 1, KeepDays = 0 });

        int removed = ServerBackup.Prune("srv");

        Assert.Equal(2, removed);
        Assert.True(File.Exists(newestCold), "最新的冷备份必须保留");
        Assert.False(File.Exists(newerHot));
        Assert.False(File.Exists(olderHot));
    }

    [Fact]
    public void Prune_respects_keep_count_mixed_across_prefixes()
    {
        string hotNewest = CreateBackup("hot-20260103-100000.zip", new DateTime(2026, 1, 3, 10, 0, 0, DateTimeKind.Utc));
        string coldMiddle = CreateBackup("cold-20260102-100000.zip", new DateTime(2026, 1, 2, 10, 0, 0, DateTimeKind.Utc));
        string hotOldest = CreateBackup("hot-20260101-100000.zip", new DateTime(2026, 1, 1, 10, 0, 0, DateTimeKind.Utc));
        ServerBackup.SaveSettings(new BackupSettings { Enabled = false, IntervalHours = 6, KeepCount = 2, KeepDays = 0 });

        int removed = ServerBackup.Prune("srv");

        Assert.Equal(1, removed);
        Assert.True(File.Exists(hotNewest));
        Assert.True(File.Exists(coldMiddle));
        Assert.False(File.Exists(hotOldest));
    }

    [Fact]
    public void Dot_server_id_is_rejected_and_DeleteServer_cannot_wipe_the_server_root()
    {
        string alpha = Path.Combine(_root, "alpha");
        string beta = Path.Combine(_root, "beta");
        Directory.CreateDirectory(alpha);
        Directory.CreateDirectory(beta);
        File.WriteAllText(Path.Combine(alpha, "server.json"), "{\"Id\":\"alpha\",\"Name\":\"Alpha\"}");
        File.WriteAllText(Path.Combine(beta, "server.json"), "{\"Id\":\"beta\",\"Name\":\"Beta\"}");

        // "." 会让 ServerDirectory(".") 解析回服务器根目录，旧实现下 DeleteServer(".") 会删掉整个 mc-servers。
        Assert.False(ServerManage.IsValidId("."));
        Assert.False(ServerManage.IsValidId(" "));
        Assert.True(ServerManage.IsValidId("My Server"));
        Assert.Throws<ArgumentException>(() => ServerManage.DeleteServer("."));

        Assert.True(Directory.Exists(alpha), "其他服务器目录绝不能被误删");
        Assert.True(Directory.Exists(beta));
        Assert.Equal(new[] { "alpha", "beta" }, ServerManage.LoadServers().Select(item => item.Id).OrderBy(id => id).ToArray());

        // 正常 id 的删除不受影响，只删目标服务器。
        ServerManage.DeleteServer("alpha");
        Assert.False(Directory.Exists(alpha));
        Assert.True(Directory.Exists(beta));
    }
}
