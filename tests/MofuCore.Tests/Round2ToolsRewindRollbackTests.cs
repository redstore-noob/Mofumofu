using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading.Tasks;
using MofuCore.Tools;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 回归：RewindSystem.RollbackAsync 先创建「回滚前自动快照」，创建时按默认保留策略清理旧快照。
/// 旧实现没有保护本次要恢复的目标快照：当目标是自动快照且已达到自动快照上限（默认 10 份）时，
/// 目标清单会被 PruneLocked 删除、数据块被 GC，随后恢复必然以「快照数据块缺失」失败，且用户选择的恢复点已经丢失。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round2ToolsRewindRollbackTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalDataRoot;
    private readonly string _dataRoot;
    private readonly string _saveDirectory;

    public Round2ToolsRewindRollbackTests()
    {
        _originalDataRoot = RewindSystem.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-rewind-" + Guid.NewGuid().ToString("N"));
        _dataRoot = Path.Combine(_root, "data");
        _saveDirectory = Path.Combine(_root, "world");
        Directory.CreateDirectory(_saveDirectory);
        RewindSystem.DataRoot = _dataRoot;
    }

    public void Dispose()
    {
        RewindSystem.DataRoot = _originalDataRoot;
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
    public async Task Rollback_to_oldest_of_ten_auto_snapshots_keeps_target_and_restores_data()
    {
        string levelDat = Path.Combine(_saveDirectory, "level.dat");
        List<string> snapshotIds = [];
        for (int index = 1; index <= RewindSystem.DefaultMaximumAutoSnapshots; index++)
        {
            File.WriteAllText(levelDat, "world-v" + index);
            RewindSnapshot snapshot = await RewindSystem.CreateScheduledSnapshotAsync(_saveDirectory);
            snapshotIds.Add(snapshot.Id);
            await Task.Delay(25); // 保证 CreatedAt 严格递增，排序稳定
        }

        string targetId = snapshotIds[0]; // 最旧的自动快照，内容 world-v1
        Assert.Equal("world-v" + RewindSystem.DefaultMaximumAutoSnapshots, File.ReadAllText(levelDat));

        RewindRollbackResult result = await RewindSystem.RollbackAsync(_saveDirectory, targetId);

        Assert.Equal(targetId, result.RestoredSnapshot.Id);
        Assert.Equal("world-v1", File.ReadAllText(levelDat));
        IReadOnlyList<RewindSnapshot> remaining = RewindSystem.ListSnapshots(_saveDirectory);
        Assert.Contains(remaining, snapshot => snapshot.Id == targetId);
        Assert.Contains(remaining, snapshot => snapshot.Id == result.SafetySnapshot.Id);
    }
}
