using System.Diagnostics;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 进程退出分类的端到端验证：真实子进程的 stdout/stderr 由 <see cref="MinecraftLaunchResult"/>
/// 捕获后参与分类，尤其覆盖“退出码 0 + 崩溃标记”的 LaunchWrapper 场景。
/// </summary>
public sealed class MinecraftLaunchResultTests
{
    [Fact]
    public async Task Normal_zero_exit_is_classified_as_normal_and_output_is_captured()
    {
        MinecraftLaunchResult result = Start("echo hello-from-minecraft");

        int exitCode = await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.Equal(LaunchExitKind.Normal, result.ExitKind);
        Assert.Contains("hello-from-minecraft", result.CapturedOutput);
    }

    [Fact]
    public async Task Zero_exit_with_crash_marker_is_classified_as_application_error()
    {
        MinecraftLaunchResult result = Start(OperatingSystem.IsWindows()
            ? "echo Crash report saved to crash-reports & exit 0"
            : "echo 'Crash report saved to crash-reports'; exit 0");

        int exitCode = await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(0, exitCode);
        Assert.Equal(LaunchExitKind.ApplicationError, result.ExitKind);
        Assert.Contains("Crash report saved to", result.CapturedOutput);
    }

    [Fact]
    public async Task Nonzero_exit_with_jvm_marker_on_stderr_is_classified_as_jvm_error()
    {
        MinecraftLaunchResult result = Start(OperatingSystem.IsWindows()
            ? "echo Error occurred during initialization of VM 1>&2 & exit 1"
            : "echo 'Error occurred during initialization of VM' >&2; exit 1");

        int exitCode = await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(15));

        Assert.Equal(1, exitCode);
        Assert.Equal(LaunchExitKind.JvmError, result.ExitKind);
        Assert.Contains("Error occurred during initialization of VM", result.CapturedOutput);
    }

    [Fact]
    public async Task Manual_stop_is_classified_as_normal_not_application_error()
    {
        // 真实子进程先输出崩溃标记并保持运行，再模拟用户点击「停止游戏」强制结束进程树。
        // 即使退出码非零且输出里有崩溃标记，StoppedManually 也必须把它归为 Normal。
        MinecraftLaunchResult result = Start(OperatingSystem.IsWindows()
            ? "echo Crash report saved to crash-reports & ping -n 30 127.0.0.1 >nul & exit /b 1"
            : "echo 'Crash report saved to crash-reports'; sleep 30; exit 1");
        DateTime deadline = DateTime.UtcNow.AddSeconds(10);
        while (!result.CapturedOutput.Contains("Crash report saved to", StringComparison.Ordinal) && DateTime.UtcNow < deadline)
        {
            await Task.Delay(50);
        }
        Assert.Contains("Crash report saved to", result.CapturedOutput);
        Assert.True(result.IsRunning);

        result.Kill();
        int exitCode = await result.WaitForExitAsync().WaitAsync(TimeSpan.FromSeconds(20));

        Assert.True(result.StoppedManually);
        Assert.Equal(LaunchExitKind.Normal, result.ExitKind);
        Assert.False(LaunchExitClassifier.IsAbnormal(result.ExitKind));
        // 非零退出码仍如实保留供诊断/日志使用，只是不再被当成应用崩溃。
        if (OperatingSystem.IsWindows())
        {
            Assert.NotEqual(0, exitCode);
        }
    }

    private static MinecraftLaunchResult Start(string command)
    {
        ProcessStartInfo startInfo = new(OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh")
        {
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
        };
        if (OperatingSystem.IsWindows())
        {
            startInfo.ArgumentList.Add("/d");
            startInfo.ArgumentList.Add("/s");
            startInfo.ArgumentList.Add("/c");
        }
        else
        {
            startInfo.ArgumentList.Add("-c");
        }

        startInfo.ArgumentList.Add(command);
        Process process = Process.Start(startInfo) ?? throw new InvalidOperationException("无法启动测试子进程。");
        MinecraftLaunchResult result = new(process, "test-version", "tester", 21, string.Empty);
        result.AttachOutput(null);
        result.StartExitMonitor();
        return result;
    }
}
