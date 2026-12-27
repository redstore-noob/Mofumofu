using System;
using System.Collections.Generic;
using System.IO;
using Mofumofu.Launcher.Services.Plugins;
using Xunit;

namespace Mofumofu.Launcher.Tests;

public sealed class PluginStoreIndexTests
{
    private static readonly PluginRepoRef RepoRef = new(PluginRepoHost.GitHub, "owner", "repo");

    [Fact]
    public void ParseIndexResult_reads_multiple_plugins_and_resolves_relative_urls()
    {
        const string json = """
        {
          "schemaVersion": 1,
          "name": "我的插件合集",
          "icon": "brand.png",
          "releaseTag": "plugins-latest",
          "plugins": [
            {
              "id": "com.example.clock",
              "name": "时钟",
              "version": "v1.2.0",
              "author": "me",
              "description": "桌面时钟",
              "downloadUrl": "clock.nekoex",
              "icon": "plugins/clock/icon.png",
              "sha256": "aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa",
              "tags": ["widget", "clock"]
            },
            {
              "id": "com.example.weather",
              "name": "天气",
              "version": "2.0.0",
              "downloadUrl": "https://github.com/owner/repo/releases/download/plugins-latest/weather.nekoex",
              "size": 2048
            },
            { "id": "bad id with spaces", "downloadUrl": "bad.nekoex" },
            { "id": "com.example.http", "downloadUrl": "http://github.com/x.nekoex" },
            { "id": "com.example.evil", "downloadUrl": "https://evil.example.com/x.nekoex" }
          ]
        }
        """;

        PluginSourceResult? result = PluginStore.TryBuildIndexResult(
            json, RepoRef.HomeUrl, RepoRef, "main", RepoRef.HomeUrl);

        Assert.NotNull(result);
        Assert.True(result!.IsIndex);
        Assert.Equal("我的插件合集", result.Title);
        Assert.Equal("https://raw.githubusercontent.com/owner/repo/main/brand.png", result.IconUrl);
        Assert.Equal(4, result.Entries.Count);

        PluginStoreEntry clock = result.Entries[0];
        Assert.Equal("com.example.clock", PluginStore.RepoId(clock));
        Assert.Equal("1.2.0", clock.Version);
        Assert.Equal("https://github.com/owner/repo/releases/download/plugins-latest/clock.nekoex", clock.AssetUrl);
        Assert.Equal("https://raw.githubusercontent.com/owner/repo/main/plugins/clock/icon.png", clock.IconUrl);
        Assert.StartsWith("sha256:", clock.AssetDigest);
        Assert.Equal(2, clock.Tags.Count);

        Assert.Equal(2048, result.Entries[1].AssetSize);
        Assert.Null(result.Entries[2].AssetUrl); // http 被拒绝
        Assert.Null(result.Entries[3].AssetUrl); // 非白名单域被拒绝
    }

    [Fact]
    public void ParseIndexResult_supports_bare_array_and_rejects_non_index()
    {
        PluginSourceResult? arrayResult = PluginStore.TryBuildIndexResult(
            """[{"id":"A.B","downloadUrl":"https://github.com/o/r/releases/download/v1/a.nekoex"}]""",
            RepoRef.HomeUrl, RepoRef, null, RepoRef.HomeUrl);
        Assert.NotNull(arrayResult);
        Assert.Single(arrayResult!.Entries);

        Assert.Null(PluginStore.TryBuildIndexResult("""{"tag_name":"v1"}""",
            RepoRef.HomeUrl, RepoRef, "main", RepoRef.HomeUrl));
    }

    [Fact]
    public void ParseIndexResult_resolves_repo_relative_packages_to_raw_root_when_no_release_tag()
    {
        PluginSourceResult? result = PluginStore.TryBuildIndexResult(
            """{"schemaVersion":1,"plugins":[{"id":"A.B","version":"1.0.0","downloadUrl":"packages/A.B-1.0.0.nekoex"}]}""",
            RepoRef.HomeUrl, RepoRef, "main", RepoRef.HomeUrl);

        Assert.NotNull(result);
        Assert.Equal("https://raw.githubusercontent.com/owner/repo/main/packages/A.B-1.0.0.nekoex", result!.Entries[0].AssetUrl);
    }

    [Fact]
    public void GitCode_index_uses_api_raw_urls_and_preserves_ref_query_for_relative_paths()
    {
        var gitCodeRef = new PluginRepoRef(PluginRepoHost.GitCode, "owner", "repo");
        string rawBase = gitCodeRef.RawFileUrl("main", string.Empty);
        Assert.Equal("https://api.gitcode.com/api/v5/repos/owner/repo/raw/?ref=main", rawBase);

        PluginSourceResult? result = PluginStore.TryBuildIndexResult(
            """{"schemaVersion":1,"plugins":[{"id":"A.B","downloadUrl":"packages/a.nekoex","icon":"icons/a.png"}]}""",
            gitCodeRef.HomeUrl, gitCodeRef, "main", gitCodeRef.HomeUrl);

        Assert.NotNull(result);
        Assert.Equal("https://api.gitcode.com/api/v5/repos/owner/repo/raw/packages/a.nekoex?ref=main", result!.Entries[0].AssetUrl);
        Assert.Equal("https://api.gitcode.com/api/v5/repos/owner/repo/raw/icons/a.png?ref=main", result.Entries[0].IconUrl);
    }

    [Fact]
    public void ParseRepo_and_direct_index_url_rules()
    {
        Assert.Equal("owner/repo", PluginStore.NormalizeRepo("https://github.com/owner/repo.git"));
        Assert.Equal("owner/repo", PluginStore.NormalizeRepo("github.com/owner/repo/releases"));
        Assert.True(PluginStore.IsDirectIndexUrl("https://raw.githubusercontent.com/o/r/main/mofumofu-plugins.json"));
        Assert.False(PluginStore.IsDirectIndexUrl("http://raw.githubusercontent.com/o/r/main/a.json"));
        Assert.False(PluginStore.IsDirectIndexUrl("https://github.com/o/r"));

        Assert.True(PluginStore.IsTrustedAssetUrl("https://raw.githubusercontent.com/o/r/main/a.png"));
        Assert.False(PluginStore.IsTrustedAssetUrl("https://evil.example.com/a.nekoex"));
    }

    [Fact]
    public void PluginSourceTemplate_export_writes_complete_repo_skeleton()
    {
        string tempDir = Path.Combine(AppContext.BaseDirectory, "test-data", "mofu-template-test-" + Guid.NewGuid().ToString("N"));
        try
        {
            IReadOnlyList<string> written = PluginSourceTemplateExporter.ExportTo(tempDir);
            Assert.True(written.Count >= 5, string.Join(",", written));
            Assert.True(File.Exists(Path.Combine(tempDir, ".github/workflows/build-source.yml")));
            Assert.True(File.Exists(Path.Combine(tempDir, "scripts/build_source.py")));
            Assert.True(File.Exists(Path.Combine(tempDir, "Directory.Build.props")));
            Assert.True(File.Exists(Path.Combine(tempDir, ".gitignore")));
            Assert.True(File.Exists(Path.Combine(tempDir, "README.md")));

            // 已存在镜像源文件的目录拒绝覆盖。
            Assert.Throws<InvalidOperationException>(() => PluginSourceTemplateExporter.ExportTo(tempDir));
        }
        finally
        {
            if (Directory.Exists(tempDir)) Directory.Delete(tempDir, recursive: true);
        }
    }

    [Fact]
    public void DescribeError_unwraps_inner_exceptions_for_diagnostics()
    {
        var inner = new InvalidOperationException("HTTP 403 Forbidden");
        var outer = new InvalidOperationException("下载失败：C:\\temp\\a.nekoex", inner);
        string text = PluginStore.DescribeError(outer);
        Assert.Contains("a.nekoex", text);
        Assert.Contains("HTTP 403 Forbidden", text);
    }

    [Fact]
    public void CompareVersions_ignores_v_prefix_and_prerelease_suffix()
    {
        Assert.True(PluginStore.CompareVersions("1.0.0", "v1.1.0") < 0);
        Assert.True(PluginStore.CompareVersions("1.2.0-beta", "1.2.0") == 0);
        Assert.True(PluginStore.CompareVersions("2.0.0", "1.9.9") > 0);
    }
}
