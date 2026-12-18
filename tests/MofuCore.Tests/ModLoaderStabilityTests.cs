using System.Linq;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 加载器「测试版」误标回归：Fabric Meta 的 stable 字段只标记「最新稳定推荐版」
/// （全站仅一条 true），其余正式发布的版本全是 false。
/// 曾把它当成「是否测试版」，导致几乎每个 Fabric 版本都被打上（测试版）。
/// 现在必须按版本号里的预发布标记判断。
/// </summary>
public sealed class ModLoaderStabilityTests
{
    // 真实 Fabric Meta 返回结构：只有最新一条 stable=true，旧正式版全是 false
    private const string FabricMetaJson = """
    [
      { "loader": { "version": "0.20.1", "stable": true }, "intermediary": { "version": "1.21.1" } },
      { "loader": { "version": "0.20.0", "stable": false }, "intermediary": { "version": "1.21.1" } },
      { "loader": { "version": "0.16.14", "stable": false }, "intermediary": { "version": "1.21.1" } },
      { "loader": { "version": "0.15.11", "stable": false }, "intermediary": { "version": "1.21.1" } }
    ]
    """;

    // Quilt Meta 没有 stable 字段，预发布直接体现在版本号里
    private const string QuiltMetaJson = """
    [
      { "loader": { "version": "0.31.0-beta.8" } },
      { "loader": { "version": "0.30.2" } },
      { "loader": { "version": "0.30.1" } }
    ]
    """;

    [Fact]
    public void Fabric_older_releases_are_not_test_builds()
    {
        var versions = FabricDownload.ParseLoaderList(FabricMetaJson, "1.21.1");

        Assert.Equal(4, versions.Count);
        Assert.All(versions, version => Assert.True(version.IsStable));
        // 最新稳定版仍排在最前（默认选中项不变）
        Assert.Equal("0.20.1", versions[0].LoaderVersion);
    }

    [Fact]
    public void Fabric_prerelease_version_is_marked_unstable()
    {
        const string json = """
        [
          { "loader": { "version": "0.21.0-beta.1", "stable": false } },
          { "loader": { "version": "0.20.1", "stable": true } }
        ]
        """;

        var versions = FabricDownload.ParseLoaderList(json, "1.21.1");

        var beta = versions.Single(v => v.LoaderVersion == "0.21.0-beta.1");
        Assert.False(beta.IsStable);
        // 稳定版优先于预发布版
        Assert.Equal("0.20.1", versions[0].LoaderVersion);
    }

    [Fact]
    public void Quilt_beta_is_unstable_and_releases_are_stable()
    {
        var versions = QuiltLoaderDownload.ParseLoaderList(QuiltMetaJson, "1.21.1");

        Assert.Equal(3, versions.Count);
        Assert.False(versions.Single(v => v.LoaderVersion == "0.31.0-beta.8").IsStable);
        Assert.True(versions.Single(v => v.LoaderVersion == "0.30.2").IsStable);
        Assert.True(versions.Single(v => v.LoaderVersion == "0.30.1").IsStable);
        Assert.Equal("0.30.2", versions[0].LoaderVersion);
    }

    [Theory]
    [InlineData("0.16.14", false)]
    [InlineData("0.20.1", false)]
    [InlineData("0.10.6+build.214", false)] // 早期正式版的 build 后缀不是预发布
    [InlineData("0.31.0-beta.8", true)]
    [InlineData("0.16.0-pre.1", true)]
    [InlineData("0.16.0-rc.1", true)]
    [InlineData("0.16.0-alpha.1", true)]
    public void Prerelease_detection_follows_version_markers(string version, bool expected)
    {
        Assert.Equal(expected, ModLoaderInstaller.IsPrereleaseLoaderVersion(version));
    }

    [Fact]
    public void CreateVersion_keeps_stability_consistent_with_parsing()
    {
        var release = ModLoaderInstaller.CreateVersion(ModLoaderKind.Fabric, "1.21.1", "0.16.14");
        Assert.True(release.IsStable);

        var beta = ModLoaderInstaller.CreateVersion(ModLoaderKind.Quilt, "1.21.1", "0.31.0-beta.8");
        Assert.False(beta.IsStable);
    }
}