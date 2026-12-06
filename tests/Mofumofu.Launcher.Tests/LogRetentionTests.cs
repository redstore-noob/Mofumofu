using System;
using System.IO;
using MofuCore.Log;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>日志保留策略：过期文件清理与整体清空。</summary>
public sealed class LogRetentionTests : IDisposable
{
    private readonly string _root;
    private readonly string _previousDataRoot;

    public LogRetentionTests()
    {
        _previousDataRoot = LogWrite.DataRoot;
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "logs-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(LogDirectory);
        LogWrite.DataRoot = _root;
    }

    public void Dispose()
    {
        LogWrite.DataRoot = _previousDataRoot;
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

    private string LogDirectory => Path.Combine(_root, "Mofumofu", "log");

    [Fact]
    public void CleanupOldLogs_removes_expired_files_only()
    {
        string current = LogWrite.LogFilePath;
        string expired = Path.Combine(LogDirectory, "expired.txt");
        string fresh = Path.Combine(LogDirectory, "fresh.txt");

        File.WriteAllText(current, "current");
        File.WriteAllText(expired, "expired");
        File.WriteAllText(fresh, "fresh");
        File.SetLastWriteTimeUtc(expired, DateTime.UtcNow.AddDays(-45));
        File.SetLastWriteTimeUtc(fresh, DateTime.UtcNow.AddDays(-2));
        File.SetLastWriteTimeUtc(current, DateTime.UtcNow.AddDays(-90));

        int deleted = LogWrite.CleanupOldLogs(30);

        Assert.Equal(1, deleted);
        Assert.False(File.Exists(expired));
        Assert.True(File.Exists(fresh));
        Assert.True(File.Exists(current));
    }

    [Fact]
    public void CleanupOldLogs_keeps_everything_when_retention_is_generous()
    {
        File.WriteAllText(Path.Combine(LogDirectory, "a.txt"), "a");
        File.WriteAllText(Path.Combine(LogDirectory, "b.txt"), "b");
        File.SetLastWriteTimeUtc(Path.Combine(LogDirectory, "a.txt"), DateTime.UtcNow.AddDays(-10));

        Assert.Equal(0, LogWrite.CleanupOldLogs(365));
        Assert.Equal(2, Directory.GetFiles(LogDirectory).Length);
    }

    [Fact]
    public void ClearLogs_removes_every_log_file()
    {
        File.WriteAllText(Path.Combine(LogDirectory, "a.txt"), "a");
        File.WriteAllText(Path.Combine(LogDirectory, "b.log"), "b");
        File.WriteAllText(LogWrite.LogFilePath, "current");

        int deleted = LogWrite.ClearLogs();

        Assert.Equal(3, deleted);
        Assert.Empty(Directory.GetFiles(LogDirectory));
    }

    [Fact]
    public void ClearLogs_is_safe_on_an_empty_directory()
    {
        Assert.Equal(0, LogWrite.ClearLogs());
    }
}
