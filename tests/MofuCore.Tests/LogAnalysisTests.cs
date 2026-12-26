using System;
using System.Linq;
using MofuCore.Log;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// LogAnalysis 回归：按 Fabric Loader / Forge 真实日志格式解析依赖问题与退出码。
/// 这些日志行直接取自加载器实际输出（"Mod 'Name' (id) version requires ..." 与 "Mod ID: ..."）。
/// </summary>
public sealed class LogAnalysisTests
{
    private const string FabricWrongVersionLog =
        "[12:00:00] [main/INFO]: Loading Minecraft 1.20.1 with Fabric Loader 0.16.9\n" +
        "[12:00:05] [main/ERROR]: Incompatible mods found!\n" +
        "net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!\n" +
        "A potential solution has been determined, this may resolve your problem:\n" +
        "\t - Install version 0.5.9 or later of mod 'Sodium' (sodium), or use an alternative.\n" +
        "More details:\n" +
        "\t - Mod 'Sodium Extra' (sodium-extra) 0.5.4+mc1.20.1 requires version 0.5.9 of mod 'Sodium' (sodium), but only the wrong version is present: 0.5.8+mc1.20.1!\n" +
        "\t - Mod 'Iris' (iris) 1.6.5+mc1.20.1 requires any version of mod 'Fabric API' (fabric-api), which is missing!\n";

    private const string ForgeDependencyLog =
        "[12:00:00] [main/INFO]: Loading Minecraft 1.20.1 with Forge 47.2.0\n" +
        "[12:00:06] [main/ERROR] [net.minecraftforge.fml.loading.moddiscovery.ModValidator/]: Missing or unsupported mandatory dependencies:\n" +
        "\tMod ID: 'jei', Requested by: 'farmersdelight', Expected range: '[9.3.0,)', Actual version: 'null'\n" +
        "\tMod ID: 'geckolib', Requested by: 'farmersdelight', Expected range: '[4.4.0,)', Actual version: '[4.3.0]'\n";

    [Fact]
    public void Fabric_real_wrong_version_line_is_reported_as_version_mismatch()
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = FabricWrongVersionLog });

        ModDependencyIssue issue = Assert.Single(result.ModIssues, item => item.Dependency == "sodium");
        Assert.Equal("sodium-extra", issue.SourceMod);
        Assert.Equal(ModIssueKind.VersionMismatch, issue.Kind);
        Assert.Equal("0.5.9", issue.RequiredVersion);
        Assert.Equal("0.5.8+mc1.20.1", issue.ActualVersion);
        Assert.Equal("fabric", issue.Loader);
        Assert.Contains(issue, result.ModIssues);
        Assert.NotEmpty(issue.EvidenceLine);
    }

    [Fact]
    public void Fabric_real_missing_dependency_line_is_reported()
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = FabricWrongVersionLog });

        ModDependencyIssue issue = Assert.Single(result.ModIssues, item => item.Dependency == "fabric-api");
        Assert.Equal("iris", issue.SourceMod);
        Assert.Equal(ModIssueKind.MissingDependency, issue.Kind);
        Assert.Equal(string.Empty, issue.ActualVersion);
        Assert.DoesNotContain("version", issue.RequiredVersion, StringComparison.OrdinalIgnoreCase);
        Assert.Equal("fabric", issue.Loader);
    }

    [Fact]
    public void Fabric_dependency_issues_produce_a_critical_mod_finding()
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = FabricWrongVersionLog });

        LogAnalysisFinding finding = Assert.Single(result.Findings, item => item.Category == "mod.dependencies");
        Assert.Equal(LogAnalysisSeverity.Critical, finding.Severity);
        Assert.Contains("2", finding.Title);
        Assert.Contains("fabric", finding.Title);
    }

    [Fact]
    public void Forge_real_dependency_block_is_parsed_as_missing_and_mismatch()
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = ForgeDependencyLog });

        ModDependencyIssue missing = Assert.Single(result.ModIssues, item => item.Dependency == "jei");
        Assert.Equal("farmersdelight", missing.SourceMod);
        Assert.Equal(ModIssueKind.MissingDependency, missing.Kind);
        Assert.Equal("[9.3.0,)", missing.RequiredVersion);
        Assert.Equal(string.Empty, missing.ActualVersion);
        Assert.Equal("forge", missing.Loader);

        ModDependencyIssue mismatch = Assert.Single(result.ModIssues, item => item.Dependency == "geckolib");
        Assert.Equal("farmersdelight", mismatch.SourceMod);
        Assert.Equal(ModIssueKind.VersionMismatch, mismatch.Kind);
        Assert.Equal("[4.4.0,)", mismatch.RequiredVersion);
        Assert.Equal("4.3.0", mismatch.ActualVersion);
        Assert.Equal("forge", mismatch.Loader);

        Assert.Contains(result.Findings, item => item.Category == "mod.dependencies");
    }

    [Theory]
    [InlineData(139, "SIGSEGV")]
    [InlineData(134, "SIGABRT")]
    public void Unix_native_crash_exit_codes_emit_process_finding(int exitCode, string signal)
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = string.Empty, ExitCode = exitCode });

        LogAnalysisFinding finding = Assert.Single(result.Findings, item => item.Category == "process.exitcode");
        Assert.Equal(LogAnalysisSeverity.Critical, finding.Severity);
        Assert.Contains(signal, finding.Title);
        Assert.NotEmpty(finding.Decisions);
        Assert.NotEmpty(result.ExitCodeMeaning);
    }

    [Fact]
    public void Normal_exit_code_does_not_emit_a_finding()
    {
        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = string.Empty, ExitCode = 0 });
        Assert.DoesNotContain(result.Findings, item => item.Category == "process.exitcode");
    }

    [Fact]
    public void Fabric_display_names_containing_apostrophes_are_still_parsed()
    {
        const string log =
            "net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!\n" +
            "More details:\n" +
            "\t - Mod 'Yung's Better Mineshafts' (bettermineshafts) 1.20-1.20.1 requires version 1.20.1 of mod 'Yung's Better Dungeons' (betterdungeons), which is missing!\n";

        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = log });

        ModDependencyIssue issue = Assert.Single(result.ModIssues);
        Assert.Equal("bettermineshafts", issue.SourceMod);
        Assert.Equal("betterdungeons", issue.Dependency);
        Assert.Equal(ModIssueKind.MissingDependency, issue.Kind);
    }

    [Fact]
    public void Fabric_minecraft_version_mismatch_is_reported_as_game_incompatible()
    {
        const string log =
            "net.fabricmc.loader.impl.FormattedException: Some of your mods are incompatible with the game or each other!\n" +
            "More details:\n" +
            "\t - Mod 'Sodium Extra' (sodium-extra) 0.5.4+mc1.20.1 requires version 1.20.1 of minecraft (minecraft), but only the wrong version is present: 1.20.4!\n";

        LogAnalysisResult result = LogAnalysis.Analyze(new LogAnalysisInput { LogText = log });

        ModDependencyIssue issue = Assert.Single(result.ModIssues);
        Assert.Equal("sodium-extra", issue.SourceMod);
        Assert.Equal("minecraft", issue.Dependency);
        Assert.Equal(ModIssueKind.GameIncompatible, issue.Kind);
        Assert.Equal("1.20.1", issue.RequiredVersion);
        Assert.Equal("1.20.4", issue.ActualVersion);
    }
}
