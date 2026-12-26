using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 原生库暂存目录改名回归测试：Windows 上以不共享删除的目录句柄模拟杀毒/索引软件短暂占用，
/// 验证有限退避重试能在占用释放后完成改名，持续占用时仍按原异常失败且不留下目标目录。
/// </summary>
public sealed class NativeStagingMoveTests : IDisposable
{
    private const string MarkerName = "marker.txt";
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "native-staging-move-" + Guid.NewGuid().ToString("N"));

    public NativeStagingMoveTests()
    {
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
    public async Task Transient_directory_lock_is_retried_until_staging_can_be_renamed()
    {
        if (!OperatingSystem.IsWindows()) return;
        string staging = Path.Combine(_root, "staging");
        string nativeDirectory = Path.Combine(_root, "natives");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, MarkerName), "ok");

        using SafeFileHandle hold = OpenDirectoryWithoutDeleteSharing(staging);
        Exception? blocked = Record.Exception(() => Directory.Move(staging, nativeDirectory));
        Assert.True(blocked is IOException or UnauthorizedAccessException,
            "测试前提不成立：目录句柄未阻止改名，实际异常：" + (blocked?.GetType().Name ?? "无"));

        Task release = Task.Run(() =>
        {
            Thread.Sleep(150);
            hold.Dispose();
        });
        try
        {
            LibraryResolver.MoveNativeStagingDirectory(
                staging, nativeDirectory, CancellationToken.None, maxAttempts: 10, retryDelayMilliseconds: 50);
        }
        finally
        {
            hold.Dispose();
            await release;
        }

        Assert.False(Directory.Exists(staging));
        Assert.Equal("ok", File.ReadAllText(Path.Combine(nativeDirectory, MarkerName)));
    }

    [Fact]
    public void Persistent_directory_lock_still_fails_after_bounded_retries()
    {
        if (!OperatingSystem.IsWindows()) return;
        string staging = Path.Combine(_root, "staging");
        string nativeDirectory = Path.Combine(_root, "natives");
        Directory.CreateDirectory(staging);
        File.WriteAllText(Path.Combine(staging, MarkerName), "ok");

        using SafeFileHandle hold = OpenDirectoryWithoutDeleteSharing(staging);
        Stopwatch stopwatch = Stopwatch.StartNew();
        Exception? failure = Record.Exception(() => LibraryResolver.MoveNativeStagingDirectory(
            staging, nativeDirectory, CancellationToken.None, maxAttempts: 3, retryDelayMilliseconds: 20));
        stopwatch.Stop();

        Assert.True(failure is IOException or UnauthorizedAccessException,
            "预期持续占用在有限重试后原样失败，实际：" + (failure?.GetType().Name ?? "无异常"));
        Assert.False(Directory.Exists(nativeDirectory));
        Assert.True(Directory.Exists(staging));
        Assert.True(stopwatch.ElapsedMilliseconds >= 50,
            $"预期至少重试两次（退避合计约 60ms），实际仅 {stopwatch.ElapsedMilliseconds}ms");
    }

    private static SafeFileHandle OpenDirectoryWithoutDeleteSharing(string path)
    {
        const uint genericRead = 0x80000000;
        const uint shareReadWrite = 0x1 | 0x2;
        const uint openExisting = 3;
        const uint backupSemantics = 0x02000000;
        SafeFileHandle handle = CreateFileW(path, genericRead, shareReadWrite, IntPtr.Zero,
            openExisting, backupSemantics, IntPtr.Zero);
        if (handle.IsInvalid)
        {
            int error = Marshal.GetLastWin32Error();
            handle.Dispose();
            throw new Win32Exception(error);
        }

        return handle;
    }

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    private static extern SafeFileHandle CreateFileW(
        string fileName,
        uint desiredAccess,
        uint shareMode,
        IntPtr securityAttributes,
        uint creationDisposition,
        uint flagsAndAttributes,
        IntPtr templateFile);
}
