using System;
using System.IO;
using MofuCore.Log;
using Xunit;

namespace Mofumofu.Launcher.Tests;

public sealed class LogRetentionTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public LogRetentionTests()
    {
        _previousDataRoot = LogWrite.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory,
            "log-retention-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(LogWriteDirectoryFor(_root));
        LogWrite.DataRoot = _root;
    }

    public void Dispose()
    {
        LogWrite.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    private static string LogWriteDirectoryFor(string root) =>
        Path.Combine(root, "Mofumofu", "log");

    [Fact]
    public void CleanupOldLogs_RemovesOldFilesButKeepsRecentAndCurrent()
    {
        string directory = LogWriteDirectoryFor(_root);
        string current = LogWrite.LogFilePath;
        string old = Path.Combine(directory, "old.txt");
        string recent = Path.Combine(directory, "recent.txt");

        File.WriteAllText(current, "current");
        File.WriteAllText(old, "old");
        File.WriteAllText(recent, "recent");
        File.SetLastWriteTimeUtc(old, DateTime.UtcNow.AddDays(-40));
        File.SetLastWriteTimeUtc(recent, DateTime.UtcNow.AddDays(-5));
        File.SetLastWriteTimeUtc(current, DateTime.UtcNow.AddDays(-60));

        int deleted = LogWrite.CleanupOldLogs(30);

        Assert.Equal(1, deleted);
        Assert.True(File.Exists(current));
        Assert.True(File.Exists(recent));
        Assert.False(File.Exists(old));
    }

    [Fact]
    public void ClearLogs_RemovesAllLogFiles()
    {
        string directory = LogWriteDirectoryFor(_root);
        File.WriteAllText(Path.Combine(directory, "a.txt"), "a");
        File.WriteAllText(Path.Combine(directory, "b.log"), "b");
        File.WriteAllText(LogWrite.LogFilePath, "current");

        int deleted = LogWrite.ClearLogs();

        Assert.Equal(3, deleted);
        Assert.Empty(Directory.EnumerateFiles(directory));
    }
}
