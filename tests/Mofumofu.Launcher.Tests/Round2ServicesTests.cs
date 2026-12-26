using System;
using System.Collections.Generic;
using System.IO;
using System.Security.Cryptography;
using System.Threading;
using Avalonia.Media.Imaging;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Agent;
using Mofumofu.Launcher.Services.Music;
using Mofumofu.Launcher.Services.Rewind;
using Mofumofu.Launcher.Services.Servers;
using Mofumofu.Launcher.Services.Wallpaper;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// Round 2 服务层审计回归：启动器回滚（Rewind）路径穿越与保留策略、远程服务器存储容错、
/// 壁纸缩略图缓存失效、LRC 歌词方括号文本、主密钥临时不可读时的 fail-closed。
/// 每个用例自己搭建并清理临时目录，不触碰真实用户数据。
/// </summary>
[Collection("AgentSettings")]
public sealed class Round2ServicesRewindTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public Round2ServicesRewindTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-rewind-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void DeleteSnapshot_rejects_ids_that_escape_the_snapshot_root()
    {
        string victim = Path.Combine(LauncherRoot, "config", "keep-me");
        Directory.CreateDirectory(victim);
        string sentinel = Path.Combine(victim, "settings.yaml");
        File.WriteAllText(sentinel, "important");

        bool deleted = LauncherRewindService.DeleteSnapshot(@"..\config\keep-me");

        Assert.False(deleted, "越出快照根目录的 id 必须被拒绝");
        Assert.True(File.Exists(sentinel), "快照根目录之外的目录不能被删除");
    }

    [Fact]
    public void Rollback_rejects_snapshot_ids_that_point_outside_the_snapshot_root()
    {
        string fakeSnapshot = Path.Combine(LauncherRoot, "plugins", "fake-snapshot");
        Directory.CreateDirectory(Path.Combine(fakeSnapshot, "payload", "config"));
        File.WriteAllText(Path.Combine(fakeSnapshot, "payload", "config", "injected.txt"), "pwned");
        string liveTarget = Path.Combine(LauncherRoot, "config", "injected.txt");

        bool ok = LauncherRewindService.Rollback(@"..\plugins\fake-snapshot", out string error);

        Assert.False(ok, "快照根目录之外的 payload 不能用于回滚");
        Assert.NotEmpty(error);
        Assert.False(File.Exists(liveTarget), "回滚不得把快照根目录外的文件写进启动器数据目录");
    }

    [Fact]
    public void Rollback_restores_snapshot_files_and_removes_newer_ones()
    {
        string configDir = Path.Combine(LauncherRoot, "config");
        Directory.CreateDirectory(configDir);
        string kept = Path.Combine(configDir, "settings.yaml");
        string removed = Path.Combine(configDir, "added-later.txt");
        File.WriteAllText(kept, "before");

        LauncherRewindSnapshot? snapshot = LauncherRewindService.CreateSnapshot("manual");
        Assert.NotNull(snapshot);

        File.WriteAllText(kept, "changed");
        File.WriteAllText(removed, "extra");
        Directory.CreateDirectory(Path.Combine(LauncherRoot, "plugins", "new-plugin"));
        string plugin = Path.Combine(LauncherRoot, "plugins", "new-plugin", "plugin.yaml");
        File.WriteAllText(plugin, "id: new-plugin");

        bool ok = LauncherRewindService.Rollback(snapshot!.Id, out string error);

        Assert.True(ok, error);
        Assert.Equal("before", File.ReadAllText(kept));
        Assert.False(File.Exists(removed));
        Assert.False(File.Exists(plugin));
    }

    [Fact]
    public void Rollback_to_the_oldest_snapshot_at_capacity_does_not_delete_the_target_first()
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
        Assert.Equal(LauncherRewindService.DefaultMaximumSnapshots, before.Count);
        LauncherRewindSnapshot oldest = before[^1];
        Assert.Equal("s0", oldest.Reason);

        File.WriteAllText(marker, "live");

        bool ok = LauncherRewindService.Rollback(oldest.Id, out string error);

        Assert.True(ok, error);
        Assert.Equal("v0", File.ReadAllText(marker));
        IReadOnlyList<LauncherRewindSnapshot> after = LauncherRewindService.ListSnapshots();
        Assert.Equal(LauncherRewindService.DefaultMaximumSnapshots, after.Count);
        Assert.Contains(after, snapshot => snapshot.Id == oldest.Id);

        // 新打的安全快照必须留下且内容正确；被清理的是「除目标外最旧」的那份（s1），不是最新快照。
        LauncherRewindSnapshot safety = after[0];
        Assert.Equal("before-rollback", safety.Reason);
        Assert.Equal("live", File.ReadAllText(Path.Combine(LauncherRewindService.RootDirectory, safety.Id, "payload", "config", "marker.txt")));
        Assert.DoesNotContain(after, snapshot => snapshot.Id == before[^2].Id);
        Assert.Contains(after, snapshot => snapshot.Id == before[0].Id);
    }

    [Fact]
    public void Creating_a_snapshot_at_capacity_keeps_the_newest_ten_and_prunes_the_oldest()
    {
        string configDir = Path.Combine(LauncherRoot, "config");
        Directory.CreateDirectory(configDir);
        string marker = Path.Combine(configDir, "marker.txt");

        List<LauncherRewindSnapshot> created = [];
        for (int i = 0; i <= LauncherRewindService.DefaultMaximumSnapshots; i++)
        {
            File.WriteAllText(marker, "v" + i);
            LauncherRewindSnapshot? snapshot = LauncherRewindService.CreateSnapshot("s" + i);
            Assert.NotNull(snapshot);
            created.Add(snapshot!);
            Thread.Sleep(30);
        }

        IReadOnlyList<LauncherRewindSnapshot> after = LauncherRewindService.ListSnapshots();
        Assert.Equal(LauncherRewindService.DefaultMaximumSnapshots, after.Count);
        Assert.DoesNotContain(after, snapshot => snapshot.Id == created[0].Id);
        Assert.Contains(after, snapshot => snapshot.Id == created[^1].Id);
        Assert.Equal(created[^1].Id, after[0].Id);
    }
}

[Collection("AgentSettings")]
public sealed class Round2ServicesRemoteStoreTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public Round2ServicesRemoteStoreTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-remote-" + Guid.NewGuid().ToString("N"));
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

    [Fact]
    public void List_and_Delete_survive_a_corrupt_remote_store_file()
    {
        string directory = YamlRead.ConfigDirectory;
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, "remote-servers.json"), "{ this is not valid json");

        Exception? listError = Record.Exception(() => RemoteServerStore.List());
        Assert.Null(listError);
        Assert.Empty(RemoteServerStore.List());

        Exception? deleteError = Record.Exception(() => RemoteServerStore.Delete("missing"));
        Assert.Null(deleteError);
    }
}

[Collection("AgentSettings")]
public sealed class Round2ServicesMusicLyricsTests
{
    [Fact]
    public void Parse_keeps_bracketed_text_inside_lyric_lines()
    {
        IReadOnlyList<LyricLine> lines = MusicLyrics.Parse("[00:10.00]Hello [world]\n[00:20.00][Chorus] singing");

        Assert.Equal(2, lines.Count);
        Assert.Equal("Hello [world]", lines[0].Text);
        Assert.Equal("[Chorus] singing", lines[1].Text);
    }
}

[Collection("AgentSettings")]
public sealed class Round2ServicesWallpaperThumbnailTests : IDisposable
{
    private const string PngA = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAYAAAAfFcSJAAAADUlEQVR42mP8z8BQDwAEhQGAhKmMIQAAAABJRU5ErkJggg==";
    private const string PngB = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNkYAAAAAYAAjCB0C8AAAAASUVORK5CYII=";
    private readonly string _root;

    public Round2ServicesWallpaperThumbnailTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-thumbs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        WallpaperThumbnails.Clear();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    [Fact]
    public void Thumbnail_is_reloaded_after_the_image_file_changes()
    {
        HeadlessUi.Run(() =>
        {
            string path = Path.Combine(_root, "wallpaper.png");
            DateTime stamp = new(2026, 1, 1, 0, 0, 0, DateTimeKind.Utc);
            File.WriteAllBytes(path, Convert.FromBase64String(PngA));
            File.SetLastWriteTimeUtc(path, stamp);

            Bitmap? first = WallpaperThumbnails.Load(path, 64);
            Assert.NotNull(first);

            File.WriteAllBytes(path, Convert.FromBase64String(PngB));
            File.SetLastWriteTimeUtc(path, stamp.AddMinutes(5));

            Bitmap? second = WallpaperThumbnails.Load(path, 64);
            Assert.NotNull(second);
            Assert.NotSame(first, second);
            Assert.Same(second, WallpaperThumbnails.Load(path, 64));
        });
    }
}

[Collection("AgentSettings")]
public sealed class Round2ServicesSecretProtectorTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public Round2ServicesSecretProtectorTests()
    {
        _previousDataRoot = YamlRead.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-secret-" + Guid.NewGuid().ToString("N"));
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
    public void Unreadable_existing_key_fails_closed_instead_of_rotating_the_master_key()
    {
        if (!OperatingSystem.IsWindows()) return; // 依赖 Windows 的共享锁语义让密钥文件临时不可读

        string first = Path.Combine(_root, "first");
        string second = Path.Combine(_root, "second");
        AgentSecretProtector.OverrideKeyDirectories(new[] { first });
        string original = AgentSecretProtector.Protect("old-secret");
        string keyPath = Path.Combine(first, "secret.key");
        Assert.True(File.Exists(keyPath));

        AgentSecretProtector.OverrideKeyDirectories(new[] { first, second });

        using (var hold = new FileStream(keyPath, FileMode.Open, FileAccess.ReadWrite, FileShare.None))
        {
            Assert.Throws<CryptographicException>(() => AgentSecretProtector.Protect("new-secret"));
        }

        Assert.False(File.Exists(Path.Combine(second, "secret.key")), "已有主密钥读不出来时不得在备用目录另起新密钥");

        // 锁释放后原密钥仍可解出旧密文，新写入也继续使用同一把密钥。
        AgentSecretProtector.OverrideKeyDirectories(new[] { first, second });
        Assert.Equal("old-secret", AgentSecretProtector.Unprotect(original));
        string fresh = AgentSecretProtector.Protect("new-secret");
        Assert.Equal("new-secret", AgentSecretProtector.Unprotect(fresh));
    }
}
