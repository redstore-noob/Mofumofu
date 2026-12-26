using MofuCore.Log;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第二轮深度审查：崩溃报告路径解析不能依赖该行位于日志末尾。</summary>
public sealed class Round2LogDeepTests
{
    [Fact]
    public void Crash_report_path_is_found_when_other_log_lines_follow_the_saved_to_line()
    {
        string root = Path.Combine(AppContext.BaseDirectory, "test-data", "log-round2-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(Path.Combine(root, "crash-reports"));
        string reportPath = Path.Combine(root, "crash-reports", "crash-2026-12-26_10.00.00-client.txt");
        File.WriteAllText(reportPath,
            "---- Minecraft Crash Report ----\n" +
            "Description: Ticking entity\n\n" +
            "Java Version: 21.0.1, vendor: Eclipse Adoptium\n" +
            "Memory: 123456 bytes (1234 MiB) / 4294967296 bytes (4096 MiB) up to 4294967296 bytes (4096 MiB)\n" +
            "Is Modded: Definitely not\n");
        try
        {
            string log =
                "Some earlier output\n" +
                "This crash report has been saved to: crash-reports\\crash-2026-12-26_10.00.00-client.txt\n" +
                "some trailing log line after the crash report path\n";
            LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput
            {
                LogText = log,
                GameDirectory = root,
            });

            Assert.EndsWith("crash-2026-12-26_10.00.00-client.txt", result.CrashReportPath);
            Assert.Equal("Ticking entity", result.CrashDescription);
            Assert.Equal("Definitely not", result.IsModdedLine);
        }
        finally
        {
            try { Directory.Delete(root, true); } catch { }
        }
    }
}
