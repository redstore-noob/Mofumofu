using System.Runtime.InteropServices;
using System.Text.Json;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>第二轮深度审查：启动参数脱敏、库去重版本比较、OS+架构组合规则。</summary>
public sealed class Round2LaunchDeepTests
{
    private static JsonElement Lib(string name) =>
        JsonDocument.Parse("{\"name\":\"" + name + "\"}").RootElement.Clone();

    private static LaunchProfile NewProfile(params JsonElement[] libraries) => new()
    {
        Id = "test",
        MainClass = "net.minecraft.client.main.Main",
        ClientJarVersionId = "1.20.1",
        Libraries = libraries,
    };

    private static string[] Names(LaunchProfile profile) =>
        profile.Libraries.Select(lib => lib.GetProperty("name").GetString() ?? string.Empty).ToArray();

    [Fact]
    public void Crash_diagnosis_redacts_compact_session_token()
    {
        const string token = "eyJhbGciOiJIUzI1NiJ9.eyJ4dWlkIjoiMTIzIn0.c2lnbmF0dXJl";
        string redacted = CrashDiagnosis.RedactSecrets("--session token:" + token + " --accessToken abc123");
        Assert.DoesNotContain(token, redacted);
        Assert.DoesNotContain("eyJhbGci", redacted);
        Assert.DoesNotContain("abc123", redacted);
        Assert.Contains("[REDACTED]", redacted);
    }

    [Fact]
    public void Crash_diagnosis_redacts_token_colon_value_inside_other_assignments()
    {
        string redacted = CrashDiagnosis.RedactSecrets("auth_session=token:secret-value:uuid --accessToken=abc");
        Assert.DoesNotContain("secret-value", redacted);
        Assert.DoesNotContain(":uuid", redacted);
        Assert.DoesNotContain("abc", redacted);
    }

    [Fact]
    public void Qualifier_release_beats_prerelease_for_same_coordinate()
    {
        LaunchProfile profile = NewProfile(Lib("g:a:2.0-alpha"), Lib("g:a:2.0"));
        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);
        Assert.Equal(["g:a:2.0"], Names(result));
    }

    [Fact]
    public void Qualifier_release_wins_regardless_of_input_order()
    {
        LaunchProfile profile = NewProfile(Lib("g:a:1.0"), Lib("g:a:1.0-rc1"));
        LaunchProfile result = LaunchManifestNormalizer.NormalizeLibraries(profile);
        Assert.Equal(["g:a:1.0"], Names(result));
    }

    [Fact]
    public void Higher_prerelease_number_wins_over_lower_for_same_coordinate()
    {
        Assert.Equal(["g:a:1.0-rc2"],
            Names(LaunchManifestNormalizer.NormalizeLibraries(NewProfile(Lib("g:a:1.0-rc2"), Lib("g:a:1.0-rc1")))));
        Assert.Equal(["g:a:1.0-rc2"],
            Names(LaunchManifestNormalizer.NormalizeLibraries(NewProfile(Lib("g:a:1.0-rc1"), Lib("g:a:1.0-rc2")))));
    }

    [Fact]
    public void Combined_os_arch_rule_rejects_wrong_arch_when_arch_name_contains_hyphen()
    {
        if (!OperatingSystem.IsWindows() || RuntimeInformation.ProcessArchitecture != Architecture.X64)
        {
            return;
        }

        using JsonDocument wrongArch = JsonDocument.Parse(
            """{"name":"g:a:1.0","rules":[{"action":"allow","os":{"name":"windows-x86-32"}}]}""");
        Assert.False(MinecraftRuleEvaluator.IsAllowed(
            wrongArch.RootElement, MinecraftRuleEvaluator.CreateDefaultFeatures(false), "10.0.19045.0"));

        using JsonDocument rightArch = JsonDocument.Parse(
            """{"name":"g:a:1.0","rules":[{"action":"allow","os":{"name":"windows-x86-64"}}]}""");
        Assert.True(MinecraftRuleEvaluator.IsAllowed(
            rightArch.RootElement, MinecraftRuleEvaluator.CreateDefaultFeatures(false), "10.0.19045.0"));
    }
}
