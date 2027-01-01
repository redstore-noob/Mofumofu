using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 实例目录刷新竞态回归：实例增删后调用 Invalidate / LaunchBarRefresh.Request 时，
/// 若上一轮后台扫描还没结束，失效后的下一次 ScanAsync 必须重新扫描并发布新快照，
/// 不能把失效前启动的旧扫描任务（其结果因代号过期而被丢弃、不会进缓存）直接返回给调用方。
/// </summary>
[Collection("AgentSettings")]
public sealed class InstanceCatalogRefreshTests : IDisposable
{
    private readonly string _rootA;
    private readonly string _rootB;
    private readonly string _previousDataRoot;
    private readonly Func<IReadOnlyList<string>>? _previousProvider;

    public InstanceCatalogRefreshTests()
    {
        _rootA = Path.Combine(AppContext.BaseDirectory, "test-data", "catalog-refresh-a-" + Guid.NewGuid().ToString("N"));
        _rootB = Path.Combine(AppContext.BaseDirectory, "test-data", "catalog-refresh-b-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_rootA);
        Directory.CreateDirectory(_rootB);
        _previousDataRoot = YamlRead.DataRoot;
        _previousProvider = InstanceCatalog.DirectoryProvider;
        YamlRead.DataRoot = _rootA;
        WriteInstance(_rootA, "base-instance");
        WriteInstance(_rootB, "base-instance");
        InstanceCatalog.DirectoryProvider = () => new[] { _rootA };
        InstanceCatalog.ClearCaches();
        InstanceCatalog.CacheLifetime = TimeSpan.FromMinutes(10);
    }

    public void Dispose()
    {
        InstanceCatalog.DirectoryProvider = _previousProvider;
        InstanceCatalog.ClearCaches();
        InstanceCatalog.CacheLifetime = TimeSpan.FromSeconds(20);
        YamlRead.DataRoot = _previousDataRoot;
        foreach (string root in new[] { _rootA, _rootB })
        {
            try
            {
                if (Directory.Exists(root)) Directory.Delete(root, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    private static void WriteInstance(string root, string id)
    {
        string directory = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, id + ".json"),
            "{\"id\":\"" + id + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
    }

    [Fact]
    public async Task Instances_with_the_same_id_keep_their_game_directory()
    {
        InstanceCatalog.DirectoryProvider = () => new[] { _rootA, _rootB };
        var items = await InstanceCatalog.ScanAsync(force: true);
        Assert.Equal(2, items.Count(item => item.Id == "base-instance"));
        Assert.Contains(items, item => item.Id == "base-instance" && item.GameDirectory == _rootA);
        Assert.Contains(items, item => item.Id == "base-instance" && item.GameDirectory == _rootB);
    }

    [Fact]
    public async Task Invalidate_while_a_scan_is_in_flight_does_not_hand_back_the_stale_result()
    {
        var entered = new ManualResetEventSlim(false);
        var release = new ManualResetEventSlim(false);
        int calls = 0;
        InstanceCatalog.DirectoryProvider = () =>
        {
            // 第一轮扫描卡在目录解析里：它看到的是旧根目录 A（只有 base-instance）。
            // 之后的扫描看到新根目录 B（用户刚导入了一个实例）。
            if (Interlocked.Increment(ref calls) == 1)
            {
                entered.Set();
                release.Wait(TimeSpan.FromSeconds(15));
                return new[] { _rootA };
            }
            return new[] { _rootB };
        };

        InstanceCatalog.Invalidate();
        Task<IReadOnlyList<InstanceSnapshot>> first = InstanceCatalog.ScanAsync(force: true);
        Assert.True(entered.Wait(TimeSpan.FromSeconds(10)), "第一轮扫描没有进入目录解析");

        // 第一轮扫描仍在途：用户导入实例（根目录 B 多出 added-after-scan-started）并触发失效刷新。
        WriteInstance(_rootB, "added-after-scan-started");
        InstanceCatalog.Invalidate();

        Task<IReadOnlyList<InstanceSnapshot>> second = InstanceCatalog.ScanAsync();
        // 修复后 second 是失效后新发起的扫描，它不依赖被卡住的 first，会在 release 之前完成并发布快照；
        // 若错误地复用了旧扫描，它会一直卡到 release 之后，且结果因代号过期不会被发布。
        bool completedBeforeRelease = second.Wait(TimeSpan.FromSeconds(5));
        release.Set();
        IReadOnlyList<InstanceSnapshot> after = await second;
        IReadOnlyList<InstanceSnapshot> stale = await first;

        Assert.True(completedBeforeRelease, "失效后的 ScanAsync 复用了失效前启动的旧扫描");
        Assert.Contains(after, item => item.Id == "added-after-scan-started");
        Assert.DoesNotContain(stale, item => item.Id == "added-after-scan-started");
        Assert.True(InstanceCatalog.HasSnapshot, "失效后的刷新结果必须发布进共享快照");
        Assert.Equal(2, InstanceCatalog.CachedCount);
        Assert.Contains(InstanceCatalog.Cached(), item => item.Id == "added-after-scan-started");
    }
}
