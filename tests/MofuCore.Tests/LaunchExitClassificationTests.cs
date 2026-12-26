using MofuCore.Launch;
using MofuCore.Log;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 退出分类矩阵：逐条对照 HMCL ExitWaiter（ExitWaiter.java:43-62）。
/// 关键场景是 LaunchWrapper 吞掉异常后以 0 退出、JVM 初始化失败，以及 Unix SIGKILL(137)。
/// </summary>
public sealed class LaunchExitClassificationTests
{
    [Theory]
    [InlineData("Crash report saved to C:\\game\\crash-reports\\crash-1.txt")]
    [InlineData("Could not save crash report to crash-reports")]
    [InlineData("This crash report has been saved to: /tmp/crash")]
    [InlineData("Unable to launch")]
    [InlineData("An exception was thrown, the game will display an error screen and halt.")]
    public void Zero_exit_with_crash_marker_is_application_error(string logLine)
    {
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(0, logLine, unixLike: false));
        Assert.True(LaunchExitClassifier.IsAbnormal(LaunchExitKind.ApplicationError));
    }

    [Theory]
    [InlineData("Could not create the Java Virtual Machine.")]
    [InlineData("Error occurred during initialization of VM")]
    [InlineData("A fatal exception has occurred. Program will exit.")]
    public void Nonzero_exit_with_jvm_marker_is_jvm_error(string logLine)
    {
        Assert.Equal(LaunchExitKind.JvmError, LaunchExitClassifier.Classify(1, logLine));
        Assert.Equal(LaunchExitKind.JvmError, LaunchExitClassifier.Classify(-1, logLine));
    }

    [Theory]
    [InlineData("Could not create the Java Virtual Machine.")]
    [InlineData("Error occurred during initialization of VM")]
    [InlineData("A fatal exception has occurred. Program will exit.")]
    public void Zero_exit_with_only_jvm_marker_stays_normal_like_hmcl(string logLine)
    {
        // HMCL 的 JVM_ERROR 分支要求 exitCode != 0；退出码 0 的 JVM 标记交给通用日志分析处理，不按崩溃弹窗。
        Assert.Equal(LaunchExitKind.Normal, LaunchExitClassifier.Classify(0, logLine));
    }

    [Fact]
    public void Jvm_error_takes_priority_over_crash_markers_when_exit_is_nonzero()
    {
        const string log = "Crash report saved to crash-reports\nCould not create the Java Virtual Machine.";

        Assert.Equal(LaunchExitKind.JvmError, LaunchExitClassifier.Classify(1, log));
    }

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("正常结束")]
    public void Zero_exit_without_markers_is_normal(string logLine)
    {
        Assert.Equal(LaunchExitKind.Normal, LaunchExitClassifier.Classify(0, logLine));
        Assert.False(LaunchExitClassifier.IsAbnormal(LaunchExitKind.Normal));
    }

    [Fact]
    public void Null_output_is_handled()
    {
        Assert.Equal(LaunchExitKind.Normal, LaunchExitClassifier.Classify(0, (string?)null));
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(1, (string?)null));
    }

    [Fact]
    public void Generic_nonzero_exit_is_application_error()
    {
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(1, "at net.minecraft.client.Main.main(Main.java:1)"));
    }

    [Fact]
    public void Windows_native_crash_codes_are_application_errors()
    {
        // 0xC0000005 / 0xC0000409 以有符号 int 传入。
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(unchecked((int)0xC0000005), "hs_err_pid123.log"));
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(unchecked((int)0xC0000409), ""));
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(unchecked((int)0xC000013A), ""));
    }

    [Fact]
    public void Sigkill_is_only_killed_on_unix_like_platforms()
    {
        Assert.Equal(LaunchExitKind.Killed, LaunchExitClassifier.Classify(137, "", unixLike: true));
        Assert.Equal(LaunchExitKind.Killed, LaunchExitClassifier.Classify(137, "Killed", unixLike: true));
        Assert.Equal(LaunchExitKind.ApplicationError, LaunchExitClassifier.Classify(137, "", unixLike: false));
    }

    [Fact]
    public void Jvm_marker_wins_over_sigkill()
    {
        Assert.Equal(LaunchExitKind.JvmError, LaunchExitClassifier.Classify(137, "Error occurred during initialization of VM", unixLike: true));
    }

    [Fact]
    public void Line_overload_ignores_empty_entries_and_combines_remaining_lines()
    {
        string?[] lines = [null, "", "Error occurred during initialization of VM", "Could not create the Java Virtual Machine."];

        Assert.Equal(LaunchExitKind.JvmError, LaunchExitClassifier.Classify(1, lines));
        Assert.Equal(LaunchExitKind.Normal, LaunchExitClassifier.Classify(0, (IEnumerable<string?>?)null));
        Assert.True(LaunchExitClassifier.HasJvmErrorMarker("Error occurred during initialization of VM"));
        Assert.True(LaunchExitClassifier.HasApplicationErrorMarker("This crash report has been saved to: x"));
        Assert.False(LaunchExitClassifier.HasApplicationErrorMarker("just a normal line"));
    }

    [Theory]
    [InlineData(1, "")]
    [InlineData(137, "Killed")]
    [InlineData(0, "Crash report saved to crash-reports")]
    [InlineData(1, "Error occurred during initialization of VM")]
    public void Manual_stop_is_normal_even_with_nonzero_exit_code_or_crash_markers(int exitCode, string logLine)
    {
        // 用户在游戏运行中点击「停止游戏」会强制结束整棵进程树：Windows 上通常得到 exit 1，Unix 上可能得到 137，
        // 进程输出还可能残留崩溃/中断标记。这是用户主动操作，不是应用崩溃，不能归为 ApplicationError。
        Assert.Equal(LaunchExitKind.Normal, LaunchExitClassifier.Classify(exitCode, logLine, unixLike: true, stoppedManually: true));
        Assert.Equal(LaunchExitKind.Normal, LaunchExitClassifier.Classify(exitCode, new[] { logLine }, unixLike: false, stoppedManually: true));
        Assert.False(LaunchExitClassifier.IsAbnormal(LaunchExitKind.Normal));
    }

    [Fact]
    public void Log_analysis_reports_generic_jvm_init_failure_for_hmcl_markers()
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput
        {
            LogText = "Error occurred during initialization of VM\nCould not create the Java Virtual Machine.",
            ExitCode = 1,
        });

        LogAnalysisFinding? finding = result.Findings.FirstOrDefault(item => item.Category == "jvm.init");
        Assert.NotNull(finding);
        Assert.Equal(LogAnalysisSeverity.Critical, finding!.Severity);
        Assert.Contains("Java 8", string.Join('\n', finding.Decisions));
    }
}
