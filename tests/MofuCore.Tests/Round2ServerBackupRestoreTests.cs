using System;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MofuCore.Server;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round2 回归测试与其它会改写 ServerManage.ServerRootDirectory / 全局 HTTP 客户端的测试互斥，
/// 避免并行执行时互相污染静态状态（DisableParallelization 让本集合不与任何其它集合并行）。
/// </summary>
[CollectionDefinition("Round2SharedState", DisableParallelization = true)]
public sealed class Round2SharedStateCollection
{
}

/// <summary>
/// 回归：恢复旧备份时，恢复前自动创建的安全备份会触发保留策略清理；
/// 旧实现会把「正在恢复的那个备份」当最旧备份删掉，随后 ZipFile.OpenRead 抛 FileNotFoundException，
/// 恢复没有发生且被选中的备份已经丢失。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round2ServerBackupRestoreTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalRoot;
    private readonly BackupSettings _originalSettings;
    private readonly string _serverDirectory;
    private readonly string _levelDat;

    public Round2ServerBackupRestoreTests()
    {
        _originalRoot = ServerManage.ServerRootDirectory;
        _originalSettings = Snapshot(ServerBackup.CurrentSettings());
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-server-restore-" + Guid.NewGuid().ToString("N"));
        _serverDirectory = Path.Combine(_root, "srv");
        Directory.CreateDirectory(Path.Combine(_serverDirectory, "world"));
        File.WriteAllText(Path.Combine(_serverDirectory, "server.json"), "{\"Id\":\"srv\",\"Name\":\"Srv\",\"Core\":\"vanilla\"}");
        _levelDat = Path.Combine(_serverDirectory, "world", "level.dat");
        File.WriteAllText(_levelDat, "world-v1");
        ServerManage.ServerRootDirectory = _root;
    }

    public void Dispose()
    {
        ServerBackup.SaveSettings(_originalSettings);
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

    private static BackupSettings Snapshot(BackupSettings source) => new()
    {
        Enabled = source.Enabled,
        IntervalHours = source.IntervalHours,
        KeepCount = source.KeepCount,
        KeepDays = source.KeepDays,
    };

    [Fact]
    public async Task Restore_old_backup_at_retention_limit_keeps_and_restores_it()
    {
        ServerBackup.SaveSettings(new BackupSettings { Enabled = false, IntervalHours = 6, KeepCount = 2, KeepDays = 0 });

        ServerBackupInfo oldBackup = await ServerBackup.CreateAsync("srv"); // 内含 world-v1
        await Task.Delay(30);
        File.WriteAllText(_levelDat, "world-v2");
        ServerBackupInfo newerBackup = await ServerBackup.CreateAsync("srv"); // 内含 world-v2
        await Task.Delay(30);
        File.WriteAllText(_levelDat, "world-current");

        // 固定 mtime，确保 oldBackup 是最旧的（不依赖文件系统时间戳精度）。
        File.SetLastWriteTimeUtc(oldBackup.Path, new DateTime(2020, 1, 1, 10, 0, 0, DateTimeKind.Utc));
        File.SetLastWriteTimeUtc(newerBackup.Path, new DateTime(2020, 1, 2, 10, 0, 0, DateTimeKind.Utc));

        await ServerBackup.RestoreAsync("srv", oldBackup.Name);

        Assert.Equal("world-v1", File.ReadAllText(_levelDat));
        Assert.True(File.Exists(oldBackup.Path), "正在恢复的备份不能被安全备份触发的清理策略删掉");
        Assert.True(File.Exists(newerBackup.Path));
        var remaining = ServerBackup.List("srv");
        Assert.Equal(3, remaining.Count); // old + newer + 恢复前自动创建的安全备份
        Assert.Contains(remaining, item => item.Name != oldBackup.Name && item.Name != newerBackup.Name);
    }
}
