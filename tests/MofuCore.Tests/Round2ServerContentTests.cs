using System;
using System.IO;
using MofuCore.Server;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 回归：ServerContent.SetEnabled 在「传入的名字不存在、但对应的启用/禁用形式存在」这个分支里把条件写反了：
/// 请求启用时直接返回不启用；请求禁用时反而把 .disabled 文件改成启用名。根因是当前实际启用状态应等于 disabled 而不是 !disabled。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round2ServerContentTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalRoot;
    private readonly string _serverDirectory;
    private readonly string _modsDirectory;

    public Round2ServerContentTests()
    {
        _originalRoot = ServerManage.ServerRootDirectory;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-server-content-" + Guid.NewGuid().ToString("N"));
        _serverDirectory = Path.Combine(_root, "srv");
        _modsDirectory = Path.Combine(_serverDirectory, "mods");
        Directory.CreateDirectory(_modsDirectory);
        File.WriteAllText(Path.Combine(_serverDirectory, "server.json"), "{\"Id\":\"srv\",\"Name\":\"Srv\",\"Core\":\"fabric\"}");
        ServerManage.ServerRootDirectory = _root;
    }

    public void Dispose()
    {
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

    [Fact]
    public void SetEnabled_stale_enabled_name_actually_enables_the_disabled_file()
    {
        string actual = Path.Combine(_modsDirectory, "only-disabled.jar.disabled");
        File.WriteAllText(actual, "jar");

        ServerContent.SetEnabled("srv", ServerContent.KindMods, "only-disabled.jar", true);

        Assert.True(File.Exists(Path.Combine(_modsDirectory, "only-disabled.jar")));
        Assert.False(File.Exists(actual));
        ServerContentEntry entry = Assert.Single(ServerContent.List("srv", ServerContent.KindMods));
        Assert.True(entry.Enabled);
        Assert.Equal("only-disabled.jar", entry.FileName);
    }

    [Fact]
    public void SetEnabled_stale_disabled_name_keeps_the_enabled_file_disabled()
    {
        File.WriteAllText(Path.Combine(_modsDirectory, "dual.jar"), "jar");

        ServerContent.SetEnabled("srv", ServerContent.KindMods, "dual.jar.disabled", false);

        Assert.True(File.Exists(Path.Combine(_modsDirectory, "dual.jar.disabled")));
        Assert.False(File.Exists(Path.Combine(_modsDirectory, "dual.jar")));
        ServerContentEntry entry = Assert.Single(ServerContent.List("srv", ServerContent.KindMods));
        Assert.False(entry.Enabled);
    }

    [Fact]
    public void SetEnabled_round_trips_existing_names()
    {
        File.WriteAllText(Path.Combine(_modsDirectory, "normal.jar"), "jar");

        ServerContent.SetEnabled("srv", ServerContent.KindMods, "normal.jar", false);
        Assert.True(File.Exists(Path.Combine(_modsDirectory, "normal.jar.disabled")));
        Assert.False(File.Exists(Path.Combine(_modsDirectory, "normal.jar")));

        ServerContent.SetEnabled("srv", ServerContent.KindMods, "normal.jar.disabled", true);
        Assert.True(File.Exists(Path.Combine(_modsDirectory, "normal.jar")));
        Assert.False(File.Exists(Path.Combine(_modsDirectory, "normal.jar.disabled")));
    }
}
