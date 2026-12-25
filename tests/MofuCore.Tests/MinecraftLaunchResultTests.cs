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
