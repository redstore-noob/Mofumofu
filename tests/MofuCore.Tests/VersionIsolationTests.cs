using System;
using System.IO;
using System.Linq;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 版本隔离回归：隔离开启时实例用自己的游戏目录，关掉时共用根目录。
///
/// 这块逻辑原本在启动器里有三份拷贝，容易各自跑偏；这里盯住唯一那份实现。
/// </summary>
public sealed class VersionIsolationTests : IDisposable
{
    [Fact]
    public void Isolation_failure_does_not_silently_use_shared_directory()
    {
        string version = Path.Combine(_root, "versions", "blocked");
        Directory.CreateDirectory(version);
        File.WriteAllText(Path.Combine(version, "mods"), "not a directory");
        Assert.Throws<MinecraftLaunchException>(() => VersionIsolation.ResolveGameDirectory(_root, "blocked", true));
    }

    private readonly string _root;

    public VersionIsolationTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", Guid.NewGuid().ToString("N"));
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
    public void Isolation_on_uses_instance_directory_and_precreates_subfolders()
    {
        string resolved = VersionIsolation.ResolveGameDirectory(_root, "fabric-1.20.1", enabled: true);

        string expected = Path.Combine(_root, "versions", "fabric-1.20.1");
        Assert.Equal(expected, resolved);
        Assert.True(Directory.Exists(expected));

        // 游戏启动时会去这些目录里找东西，少建一个就等于装不上。
        foreach (string sub in VersionIsolation.IsolatedSubdirectories)
        {
            Assert.True(Directory.Exists(Path.Combine(expected, sub)), $"缺少预建目录 {sub}");
        }

        Assert.Contains("shaderpacks", VersionIsolation.IsolatedSubdirectories);
    }

    [Fact]
    public void Isolation_off_keeps_shared_root()
    {
        string resolved = VersionIsolation.ResolveGameDirectory(_root, "fabric-1.20.1", enabled: false);

        Assert.Equal(_root, resolved);
        Assert.False(Directory.Exists(Path.Combine(_root, "versions")));
    }

    [Fact]
    public void Content_directory_follows_isolation_even_before_first_launch()
    {
        // 隔离目录还没建出来时也必须指向隔离目录：
        // 否则界面显示的模组数会和游戏实际加载的不一致。
        string isolated = VersionIsolation.ResolveContentDirectory(_root, "fabric-1.20.1", "mods", enabled: true);
        Assert.Equal(Path.Combine(_root, "versions", "fabric-1.20.1", "mods"), isolated);

        string shared = VersionIsolation.ResolveContentDirectory(_root, "fabric-1.20.1", "mods", enabled: false);
        Assert.Equal(Path.Combine(_root, "mods"), shared);
    }

    [Fact]
    public void Content_directory_falls_back_to_root_for_invalid_instance_id()
    {
        string resolved = VersionIsolation.ResolveContentDirectory(_root, "../escape", "mods", enabled: true);

        // 越界的实例 id 不能拼进路径，必须退回共享根目录。
        Assert.Equal(Path.Combine(_root, "mods"), resolved);
        Assert.DoesNotContain("escape", resolved, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Isolation_helpers_agree_on_the_same_instance()
    {
        string gameDirectory = VersionIsolation.ResolveGameDirectory(_root, "1.21.1", enabled: true);
        string modsDirectory = VersionIsolation.ResolveContentDirectory(_root, "1.21.1", "mods", enabled: true);

        // 隔离模式下 mods 必须在实例自己的游戏目录下面。
        Assert.StartsWith(gameDirectory, modsDirectory, StringComparison.OrdinalIgnoreCase);
    }

    [Fact]
    public void Isolated_subdirectories_cover_what_the_game_reads()
    {
        // 少了任何一个，对应的内容就装不进实例。
        Assert.Contains("mods", VersionIsolation.IsolatedSubdirectories);
        Assert.Contains("saves", VersionIsolation.IsolatedSubdirectories);
        Assert.Contains("resourcepacks", VersionIsolation.IsolatedSubdirectories);
        Assert.Contains("shaderpacks", VersionIsolation.IsolatedSubdirectories);
        Assert.Contains("config", VersionIsolation.IsolatedSubdirectories);
        Assert.Equal(
            VersionIsolation.IsolatedSubdirectories.Distinct().Count(),
            VersionIsolation.IsolatedSubdirectories.Length);
    }
}
