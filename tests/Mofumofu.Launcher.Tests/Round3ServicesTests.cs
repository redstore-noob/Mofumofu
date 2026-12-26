using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Music;
using Mofumofu.Launcher.Services.Rewind;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// Round 3 服务层审计回归：更新中心检查覆盖下载状态、实例目录回退到未登记默认目录、
/// 图标缓存 Clear 与在途加载竞态、本地音乐扫描对不可访问子目录的容错、
/// Rewind 跨进程锁保护回滚目标、主密钥临时不可读后的自愈重试。
/// </summary>
[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class Round3ServicesUpdateCenterTests : IDisposable
{
    private readonly string _root;
    private readonly string _oldDataRoot;
    private readonly bool _oldSuppress;
    private readonly string? _oldSkipped;
    private readonly string _oldChannel;
    private readonly string? _oldLastCheck;

    public Round3ServicesUpdateCenterTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-update-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldDataRoot = YamlRead.DataRoot;
        _oldSuppress = LocalSettings.SuppressPersistence;
        _oldSkipped = LocalSettings.Current.SkippedUpdateTag;
        _oldChannel = LocalSettings.Current.UpdateChannel;
        _oldLastCheck = LocalSettings.Current.LastUpdateCheckAt;

        YamlRead.DataRoot = _root;
        LocalSettings.SuppressPersistence = true;
        LocalSettings.Current.UpdateChannel = "stable";
        LocalSettings.Current.SkippedUpdateTag = null;
        LocalSettings.Current.LastUpdateCheckAt = null;
        UpdateCenter.ResetForTests();
    }

    public void Dispose()
    {
        UpdateCenter.ResetForTests();
        DownloadTaskService.ResetForTests();
        LocalSettings.Current.SkippedUpdateTag = _oldSkipped;
        LocalSettings.Current.UpdateChannel = _oldChannel;
        LocalSettings.Current.LastUpdateCheckAt = _oldLastCheck;
        LocalSettings.SuppressPersistence = _oldSuppress;
        YamlRead.DataRoot = _oldDataRoot;
        try { Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void RunOnUi(Func<Task> work)
    {
        HeadlessUi.Run(() =>
        {
            Task task = work();
            DateTime deadline = DateTime.UtcNow.AddSeconds(20);
            while (!task.IsCompleted)
            {
                if (DateTime.UtcNow > deadline) throw new TimeoutException("更新流程测试超时。");
                Dispatcher.UIThread.RunJobs();
                Thread.Sleep(5);
            }

            task.GetAwaiter().GetResult();
            Dispatcher.UIThread.RunJobs();
        });
    }

    private const string Payload = "mofumofu-update-payload";
    private static readonly string PayloadDigest = Convert.ToHexString(SHA256.HashData(System.Text.Encoding.UTF8.GetBytes(Payload))).ToLowerInvariant();

    private static GitHubUpdater.ReleaseInfo Release(string tag)
    {
        Assert.True(UpdateVersion.TryParse(tag, out UpdateVersion version));
        return new(tag, "Release " + tag, "notes",
            "https://github.com/redstore-noob/Mofumofu/releases/download/" + tag + "/Mofumofu-win-x64.exe",
            "Mofumofu-win-x64.exe", Payload.Length)
        {
            AssetDigest = "sha256:" + PayloadDigest,
            Version = version,
        };
    }

    private string Packages => Path.Combine(_root, "update");

    [Fact]
    public void Check_while_downloading_does_not_overwrite_downloading_stage() => RunOnUi(async () =>
    {
        GitHubUpdater.ReleaseInfo release = Release("v9.9.9");
        UpdateCenter.LatestProvider = (_, _) => Task.FromResult<GitHubUpdater.ReleaseInfo?>(release);
        UpdateCenter.PackageDirectoryOverride = Packages;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateCenter.DownloadProvider = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return string.Empty;
        };

        await UpdateCenter.CheckAsync();
        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
        Task download = UpdateCenter.DownloadAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStage.Downloading, UpdateCenter.Current.Stage);

        // 下载进行中再点「检查更新」：不得把 Downloading 改成 Checking / Available。
        await UpdateCenter.CheckAsync();
        Assert.Equal(UpdateStage.Downloading, UpdateCenter.Current.Stage);

        UpdateCenter.CancelDownload();
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
    });

    [Fact]
    public void Check_in_flight_cannot_overwrite_a_download_started_meanwhile() => RunOnUi(async () =>
    {
        GitHubUpdater.ReleaseInfo release = Release("v9.9.9");
        UpdateCenter.LatestProvider = (_, _) => Task.FromResult<GitHubUpdater.ReleaseInfo?>(release);
        UpdateCenter.PackageDirectoryOverride = Packages;
        await UpdateCenter.CheckAsync();
        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);

        var releaseCheck = new TaskCompletionSource<GitHubUpdater.ReleaseInfo?>(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateCenter.LatestProvider = (_, _) => releaseCheck.Task;
        var started = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
        UpdateCenter.DownloadProvider = async (_, _, token) =>
        {
            started.TrySetResult();
            await Task.Delay(Timeout.Infinite, token);
            return string.Empty;
        };

        Task check = UpdateCenter.CheckAsync();
        await WaitUntilAsync(() => UpdateCenter.Current.Stage == UpdateStage.Checking, TimeSpan.FromSeconds(5));

        // 检查还在路上时用户点了「立即更新」（沿用上次检查已知的 Release）。
        Task download = UpdateCenter.DownloadAsync();
        await started.Task.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStage.Downloading, UpdateCenter.Current.Stage);

        // 迟到的检查结果不能把正在下载的状态覆盖掉。
        releaseCheck.SetResult(release);
        await check.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStage.Downloading, UpdateCenter.Current.Stage);

        UpdateCenter.CancelDownload();
        await download.WaitAsync(TimeSpan.FromSeconds(5));
        Assert.Equal(UpdateStage.Available, UpdateCenter.Current.Stage);
    });

    private static async Task WaitUntilAsync(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待条件超时。");
            await Task.Delay(5);
        }
    }
}

[Collection("AgentSettings")]
public sealed class Round3ServicesInstanceCatalogTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;
    private readonly Func<IReadOnlyList<string>>? _previousProvider;

    public Round3ServicesInstanceCatalogTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-catalog-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _previousDataRoot = YamlRead.DataRoot;
        _previousProvider = InstanceCatalog.DirectoryProvider;
        YamlRead.DataRoot = _root;
        InstanceCatalog.CacheLifetime = TimeSpan.FromMinutes(10);
    }

    public void Dispose()
    {
        InstanceCatalog.DirectoryProvider = _previousProvider;
        InstanceCatalog.ClearCaches();
        InstanceCatalog.CacheLifetime = TimeSpan.FromSeconds(20);
        YamlRead.DataRoot = _previousDataRoot;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void WriteInstance(string root, string id)
    {
        string directory = Path.Combine(root, "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, id + ".json"),
            "{\"id\":\"" + id + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
    }

    [Fact]
    public void Scan_does_not_fall_back_to_the_unregistered_default_game_directory()
    {
        // 默认主目录（DataRoot/.minecraft）里有一个实例，但 DirectoryProvider 只登记了一个空目录。
        WriteInstance(Path.Combine(_root, ".minecraft"), "default-unregistered");
        string empty = Path.Combine(_root, "registered-empty");
        Directory.CreateDirectory(empty);
        InstanceCatalog.DirectoryProvider = () => new[] { empty };
        InstanceCatalog.ClearCaches();

        IReadOnlyList<InstanceSnapshot> scanned = InstanceCatalog.Scan();

        Assert.Empty(scanned);
        Assert.Empty(InstanceCatalog.ScanDirectory(empty));

        // 提供器明确返回空列表时也不能去扫未登记的默认目录。
        InstanceCatalog.DirectoryProvider = () => Array.Empty<string>();
        InstanceCatalog.ClearCaches();
        Assert.Empty(InstanceCatalog.Scan());
    }
}

[Collection("AgentSettings")]
[Trait("Category", "UI")]
public sealed class Round3ServicesResourceIconCacheTests : IDisposable
{
    private const string PngA = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
    private readonly string _root;
    private readonly string? _oldDirectoryOverride;
    private readonly Func<string?, Task<byte[]?>>? _oldFetchProvider;

    public Round3ServicesResourceIconCacheTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-icons-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldDirectoryOverride = ResourceIconCache.CacheDirectoryOverride;
        _oldFetchProvider = ResourceIconCache.FetchProvider;
        ResourceIconCache.CacheDirectoryOverride = _root;
        ResourceIconCache.Clear();
    }

    public void Dispose()
    {
        ResourceIconCache.Clear();
        ResourceIconCache.FetchProvider = _oldFetchProvider;
        ResourceIconCache.CacheDirectoryOverride = _oldDirectoryOverride;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private static void WaitUntil(Func<bool> condition, TimeSpan timeout)
    {
        DateTime deadline = DateTime.UtcNow + timeout;
        while (!condition())
        {
            if (DateTime.UtcNow > deadline) throw new TimeoutException("等待条件超时。");
            Thread.Sleep(5);
        }
    }

    [Fact]
    public void Stale_in_flight_load_after_Clear_does_not_detach_the_new_in_flight_entry()
    {
        HeadlessUi.Run(() =>
        {
            byte[] png = Convert.FromBase64String(PngA);
            var first = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            var second = new TaskCompletionSource<byte[]?>(TaskCreationOptions.RunContinuationsAsynchronously);
            int calls = 0;
            ResourceIconCache.FetchProvider = _ =>
            {
                int call = Interlocked.Increment(ref calls);
                if (call == 1) return first.Task;
                if (call == 2) return second.Task;
                return Task.FromResult<byte[]?>(png);
            };

            const string source = "https://example.test/icon.png";
            const string key = "round3-icon-key";

            Task<Bitmap?> load1 = ResourceIconCache.LoadAsync(source, key);
            WaitUntil(() => Volatile.Read(ref calls) == 1, TimeSpan.FromSeconds(5));

            // 用户清空图标缓存（退出登录 / 切换账户）：旧加载变成过期代号。
            ResourceIconCache.Clear();

            Task<Bitmap?> load2 = ResourceIconCache.LoadAsync(source, key);
            WaitUntil(() => Volatile.Read(ref calls) == 2, TimeSpan.FromSeconds(5));

            // 旧加载此刻才返回：它的 finally 只能清理自己那一代的 InFlight，不能把新加载的条目删掉。
            first.SetResult(png);
            Assert.NotNull(load1.GetAwaiter().GetResult());

            // 清掉旧加载落盘的缓存文件，否则第三次会直接命中磁盘缓存，测不到 InFlight 去重。
            foreach (string file in Directory.EnumerateFiles(_root))
            {
                File.Delete(file);
            }

            Task<Bitmap?> load3 = ResourceIconCache.LoadAsync(source, key);
            Thread.Sleep(200);
            Assert.Equal(2, Volatile.Read(ref calls));

            second.SetResult(png);
            Assert.NotNull(load2.GetAwaiter().GetResult());
            Assert.NotNull(load3.GetAwaiter().GetResult());
        });
    }
}

[Collection("AgentSettings")]
public sealed class Round3ServicesLocalMusicTests : IDisposable
{
    private readonly string _root;
    private readonly Func<string, IEnumerable<string>>? _oldProvider;

    public Round3ServicesLocalMusicTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-music-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _oldProvider = LocalMusicLibrary.EnumerationProvider;
    }

    public void Dispose()
    {
        LocalMusicLibrary.EnumerationProvider = _oldProvider;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public async Task Scan_keeps_songs_found_before_an_inaccessible_subdirectory_failure()
    {
        string first = Path.Combine(_root, "library-a");
        string second = Path.Combine(_root, "library-b");
        Directory.CreateDirectory(first);
        Directory.CreateDirectory(second);
        string playable = Path.Combine(first, "keep.mp3");
        File.WriteAllBytes(playable, [1, 2, 3]);
        string other = Path.Combine(second, "other.flac");
        File.WriteAllBytes(other, [1, 2, 3]);

        LocalMusicLibrary.EnumerationProvider = folder =>
        {
            if (string.Equals(folder, first, StringComparison.OrdinalIgnoreCase))
            {
                return ThrowsAfterFirst(playable);
            }

            if (string.Equals(folder, second, StringComparison.OrdinalIgnoreCase))
            {
                throw new UnauthorizedAccessException("inaccessible library");
            }

            return Array.Empty<string>();
        };

        List<MusicItem> items = await LocalMusicLibrary.ScanAsync(new[] { first, second });

        MusicItem kept = Assert.Single(items);
        Assert.Equal("keep", kept.Title);
        Assert.Equal(playable, kept.LocalPath);
    }

    private static IEnumerable<string> ThrowsAfterFirst(string path)
    {
        yield return path;
        throw new IOException("子目录不可访问");
    }
}

[Collection("AgentSettings")]
public sealed class Round3ServicesRewindConcurrencyTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public Round3ServicesRewindConcurrencyTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-rewind-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private string LauncherRoot => Path.Combine(_root, "Mofumofu");

    private static void Diagnostic(string label, string detail)
    {
        Assert.Fail(label + ": " + detail);
    }

    [Fact]
    public void Prune_stops_after_a_failed_delete_instead_of_deleting_the_next_oldest_snapshot()
    {
        string configDir = Path.Combine(LauncherRoot, "config");
        Directory.CreateDirectory(configDir);
        string marker = Path.Combine(configDir, "marker.txt");

        List<LauncherRewindSnapshot> created = [];
        for (int i = 0; i < LauncherRewindService.DefaultMaximumSnapshots; i++)
        {
            File.WriteAllText(marker, "v" + i);
            LauncherRewindSnapshot? snapshot = LauncherRewindService.CreateSnapshot("s" + i);
            Assert.NotNull(snapshot);
            created.Add(snapshot!);
            Thread.Sleep(30);
        }

        Assert.Equal(LauncherRewindService.DefaultMaximumSnapshots, LauncherRewindService.ListSnapshots().Count);
        LauncherRewindSnapshot oldest = created[0];
        LauncherRewindSnapshot nextOldest = created[1];

        // 最旧的快照里有文件被别的进程占用：本轮清理删不掉它，但绝不能因此把下一份旧快照也删了。
        string lockedFile = Path.Combine(LauncherRewindService.RootDirectory, oldest.Id, "manifest.json");
        using (new FileStream(lockedFile, FileMode.Open, FileAccess.Read, FileShare.Read))
        {
            File.WriteAllText(marker, "v10");
            LauncherRewindSnapshot? newer = LauncherRewindService.CreateSnapshot("s10");
            Assert.NotNull(newer);

            IReadOnlyList<LauncherRewindSnapshot> during = LauncherRewindService.ListSnapshots();
            Assert.Contains(during, snapshot => snapshot.Id == nextOldest.Id);
            Assert.Contains(during, snapshot => snapshot.Reason == "s9");
        }

        // 占用解除后再打一份快照，积压的过期快照会被清回上限。
        File.WriteAllText(marker, "v11");
        Assert.NotNull(LauncherRewindService.CreateSnapshot("s11"));
        IReadOnlyList<LauncherRewindSnapshot> after = LauncherRewindService.ListSnapshots();
        Assert.Equal(LauncherRewindService.DefaultMaximumSnapshots, after.Count);
        Assert.DoesNotContain(after, snapshot => snapshot.Id == oldest.Id);
        Assert.DoesNotContain(after, snapshot => snapshot.Id == nextOldest.Id);
        Assert.Contains(after, snapshot => snapshot.Reason == "s11");
    }

    [Fact]
    public async Task Rollback_waits_for_another_process_snapshot_lock()
    {
        string configDir = Path.Combine(LauncherRoot, "config");
        Directory.CreateDirectory(configDir);
        string marker = Path.Combine(configDir, "marker.txt");

        for (int i = 0; i < LauncherRewindService.DefaultMaximumSnapshots; i++)
        {
            File.WriteAllText(marker, "v" + i);
            LauncherRewindSnapshot? created = LauncherRewindService.CreateSnapshot("s" + i);
            Assert.NotNull(created);
            Thread.Sleep(30);
        }

        IReadOnlyList<LauncherRewindSnapshot> before = LauncherRewindService.ListSnapshots();
        if (before.Count != LauncherRewindService.DefaultMaximumSnapshots)
        {
            string dirs = string.Join(", ", Directory.GetDirectories(LauncherRewindService.RootDirectory).Select(Path.GetFileName));
            Diagnostic("基线快照列表异常", $"count={before.Count}; dirs=[{dirs}]");
        }

        LauncherRewindSnapshot oldest = before[^1];
        Assert.Equal("s0", oldest.Reason);
        File.WriteAllText(marker, "live");

        // 模拟另一个启动器实例正在创建 / 清理快照：它独占快照锁。
        Directory.CreateDirectory(LauncherRewindService.RootDirectory);
        string lockPath = Path.Combine(LauncherRewindService.RootDirectory, ".rewind.lock");
        Task<(bool Ok, string Error)> rollback;
        using (var hold = new FileStream(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.None))
        {
            rollback = Task.Run(() =>
            {
                bool ok = LauncherRewindService.Rollback(oldest.Id, out string error);
                return (ok, error);
            });

            // 锁被其它实例占着时，本进程的回滚必须等待，不能直接开始（否则其它实例的清理可能先把目标快照删掉）。
            Task finished = await Task.WhenAny(rollback, Task.Delay(3000));
            if (ReferenceEquals(finished, rollback))
            {
                Diagnostic("回滚没有等待快照锁", "result=" + rollback.Result);
            }
        }

        (bool Ok, string Error) result = await rollback.WaitAsync(TimeSpan.FromSeconds(15));
        Assert.True(result.Ok, result.Error);
        Assert.Equal("v0", File.ReadAllText(marker));
        Assert.Contains(LauncherRewindService.ListSnapshots(), snapshot => snapshot.Id == oldest.Id);
    }

    [Fact]
    public void Rollback_succeeds_after_the_lock_is_released()
    {
        string configDir = Path.Combine(LauncherRoot, "config");
        Directory.CreateDirectory(configDir);
        string marker = Path.Combine(configDir, "marker.txt");
        File.WriteAllText(marker, "before");
        LauncherRewindSnapshot? snapshot = LauncherRewindService.CreateSnapshot("only");
        Assert.NotNull(snapshot);
        File.WriteAllText(marker, "after");

        bool ok = LauncherRewindService.Rollback(snapshot!.Id, out string error);

        Assert.True(ok, error);
        Assert.Equal("before", File.ReadAllText(marker));
    }
}

[Collection("AgentSettings")]
public sealed class Round3ServicesSecretProtectorTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public Round3ServicesSecretProtectorTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-secret-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = _root;
    }

    public void Dispose()
    {
        // 必须在覆盖列表仍然生效时删密钥，绝不碰真实用户的主密钥目录。
        AgentSecretProtector.ResetKey();
        AgentSecretProtector.OverrideKeyDirectories(null);
        AgentSecretProtector.ResetFlags();
        YamlRead.DataRoot = _previousDataRoot;
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch { }
    }

    [Fact]
    public void Transient_key_error_retries_after_a_short_backoff_instead_of_staying_broken_until_restart()
    {
        if (!OperatingSystem.IsWindows()) return; // 依赖 Windows 的共享锁语义让密钥文件临时不可读

        string directory = Path.Combine(_root, "keydir");
        AgentSecretProtector.OverrideKeyDirectories(new[] { directory });
        string cipher = AgentSecretProtector.Protect("original-secret");
        string keyPath = Path.Combine(directory, "secret.key");
        Assert.True(File.Exists(keyPath));

        // 清掉内存里的密钥缓存（相当于刚启动、还没读过主密钥），同时保留磁盘上的原密钥。
        AgentSecretProtector.OverrideKeyDirectories(new[] { directory });

        Assert.Throws<CryptographicException>(() =>
        {
            using var hold = new FileStream(keyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None);
            AgentSecretProtector.Protect("during-lock");
        });

        // 锁只是一瞬间（杀毒 / 备份占用）：等过退避窗口后再次读取应自愈，而不是一直沿用缓存的失败。
        Thread.Sleep(900);
        Assert.Equal("original-secret", AgentSecretProtector.Unprotect(cipher));
        string fresh = AgentSecretProtector.Protect("after-lock");
        Assert.Equal("after-lock", AgentSecretProtector.Unprotect(fresh));
    }
}
