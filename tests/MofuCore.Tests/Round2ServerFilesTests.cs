using System;
using System.IO;
using MofuCore.Server;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 回归：ServerFiles.Rename 未像 Delete / CreateTextFile 一样拒绝服务器根目录。
/// relativePath 为 ""、"." 或 "plugins/.." 时 ResolvePath 返回根目录本身，Rename 会把整个服务器目录搬到服务器根目录下的另一个名字。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round2ServerFilesTests : IDisposable
{
    private readonly string _root;
    private readonly string _originalRoot;
    private readonly string _serverDirectory;

    public Round2ServerFilesTests()
    {
        _originalRoot = ServerManage.ServerRootDirectory;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-server-files-" + Guid.NewGuid().ToString("N"));
        _serverDirectory = Path.Combine(_root, "srv");
        Directory.CreateDirectory(Path.Combine(_serverDirectory, "plugins"));
        File.WriteAllText(Path.Combine(_serverDirectory, "server.json"), "{\"Id\":\"srv\",\"Name\":\"Srv\"}");
        File.WriteAllText(Path.Combine(_serverDirectory, "plugins", "a.jar"), "data");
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

    [Theory]
    [InlineData("")]
    [InlineData(".")]
    [InlineData("plugins/..")]
    public void Rename_rejects_root_directory_and_does_not_move_server(string relativePath)
    {
        Assert.Throws<InvalidOperationException>(() => ServerFiles.Rename("srv", relativePath, "moved-server"));

        Assert.True(Directory.Exists(_serverDirectory), "服务器根目录不能被改名搬走");
        Assert.False(Directory.Exists(Path.Combine(_root, "moved-server")));
        Assert.True(File.Exists(Path.Combine(_serverDirectory, "server.json")));
    }

    [Fact]
    public void Rename_still_renames_regular_files_and_directories_inside_server()
    {
        string renamed = ServerFiles.Rename("srv", "plugins/a.jar", "b.jar");
        Assert.Equal(Path.Combine("plugins", "b.jar"), renamed);
        Assert.True(File.Exists(Path.Combine(_serverDirectory, "plugins", "b.jar")));
        Assert.False(File.Exists(Path.Combine(_serverDirectory, "plugins", "a.jar")));

        string directoryRenamed = ServerFiles.Rename("srv", "plugins", "plugins2");
        Assert.Equal("plugins2", directoryRenamed);
        Assert.True(Directory.Exists(Path.Combine(_serverDirectory, "plugins2")));
    }
}
