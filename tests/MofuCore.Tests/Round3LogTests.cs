using MofuCore.Log;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第三轮审查：日志脱敏对 camelCase / -D 属性的覆盖，以及退出码 137/143 文案区分。</summary>
public sealed class Round3LogTests
{
    [Theory]
    [InlineData("-Dhttp.proxyPassword=s3cret-pass")]
    [InlineData("-Dhttps.proxyPassword=s3cret-pass")]
    [InlineData("-DaccessToken=s3cret-pass")]
    [InlineData("-DrefreshToken=s3cret-pass")]
    [InlineData("proxyPassword=s3cret-pass")]
    [InlineData("-DsocksProxyPassword=s3cret-pass")]
    [InlineData("--accessToken=s3cret-pass")]
    [InlineData("accessToken=s3cret-pass")]
    [InlineData("clientSecret=s3cret-pass")]
    [InlineData("apiKey=s3cret-pass")]
    public void Sanitize_redacts_camel_case_and_dash_d_credentials(string line)
    {
        string sanitized = LogWrite.SanitizeLogText(line);

        Assert.DoesNotContain("s3cret-pass", sanitized);
        Assert.Contains("***", sanitized);
    }

    [Theory]
    [InlineData("--accessToken abc123", "abc123")]
    [InlineData("access_token=abc123", "abc123")]
    [InlineData("Authorization: Bearer abc.def.ghi", "abc.def.ghi")]
    [InlineData("password: hunter2", "hunter2")]
    [InlineData("auth_session=token:secret-value:uuid", "secret-value")]
    public void Sanitize_still_redacts_previously_covered_forms(string line, string secret)
    {
        string sanitized = LogWrite.SanitizeLogText(line);

        Assert.DoesNotContain(secret, sanitized);
        Assert.Contains("***", sanitized);
    }

    [Fact]
    public void Sanitize_leaves_ordinary_log_text_intact()
    {
        const string plain = "Loading 1.20.1 with Fabric Loader 0.16.9 (-Djava.library.path=C:\\natives)";
        Assert.Equal(plain, LogWrite.SanitizeLogText(plain));
    }

    [Fact]
    public void Exit_143_is_not_reported_as_oom_killer_while_137_is()
    {
        LogAnalysisResult killed = LogAnalysis.Analyze(new LogAnalysisInput { ExitCode = 137 });
        LogAnalysisFinding killedFinding = Assert.Single(killed.Findings, item => item.Category == "process.exitcode");
        Assert.Contains(killedFinding.Decisions, text => text.Contains("OOM", StringComparison.OrdinalIgnoreCase));

        LogAnalysisResult terminated = LogAnalysis.Analyze(new LogAnalysisInput { ExitCode = 143 });
        LogAnalysisFinding terminatedFinding = Assert.Single(terminated.Findings, item => item.Category == "process.exitcode");
        Assert.DoesNotContain(terminatedFinding.Decisions, text => text.Contains("OOM", StringComparison.OrdinalIgnoreCase));
        Assert.Contains(terminatedFinding.Decisions, text => text.Contains("SIGTERM", StringComparison.Ordinal));
    }
}
