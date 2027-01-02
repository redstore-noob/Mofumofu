using System.Net;
using System.Net.Http;
using MofuCore.Download;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>验证资源 CDN 的选源规则，以及模组更新时保留原始文件的行为。</summary>
[Collection("ResourceApi")]
public sealed class CdnDownloadMirrorTests : IDisposable
{
    private const string OfficialRoot = "https://official.test/v2";
    private const string MirrorRoot = "https://mirror.test/v2";
    private const string ModrinthCdn = "https://cdn.modrinth.com/data/abc/versions/1.jar?raw=1";
    private const string StubModFileUrl = "https://93.184.216.34/data/mod.jar";
    private const string CurseForgeCdn = "https://edge.forgecdn.net/files/1234/567/mod.jar?token=a";
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "cdn-mirror-" + Guid.NewGuid().ToString("N"));
    private readonly StubHttpHandler _handler = new();
    private readonly HttpClient _client;

    public CdnDownloadMirrorTests()
    {
        Directory.CreateDirectory(_root);
        _client = new HttpClient(_handler);
        ModrinthApiClient.SetHttpForTests(_client);
        FastDownloader.SetHttpForTests(_client);
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
        _client.Dispose();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    [Theory]
    [InlineData(ModrinthCdn, "https://mirror.test/data/abc/versions/1.jar?raw=1")]
    [InlineData(CurseForgeCdn, "https://mirror.test/files/1234/567/mod.jar?token=a")]
    public void Official_primary_falls_back_to_mirror_with_the_same_path_and_query(string official, string mirrored)
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);

        Assert.Equal([official, mirrored], ModrinthApiClient.ResolveDownloadUrls(official));
    }

    [Theory]
    [InlineData(ModrinthCdn)]
    [InlineData(CurseForgeCdn)]
    public void Mirror_preferred_keeps_official_as_a_verified_fallback(string official)
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthApiClient.SetMirrorPolicy(allowMirror: true, preferMirror: true);

        IReadOnlyList<string> sources = ModrinthApiClient.ResolveDownloadUrls(official);

        Assert.Equal(2, sources.Count);
        Assert.StartsWith("https://mirror.test/", sources[0]);
        Assert.Equal(official, sources[1]);
    }

    [Fact]
    public async Task Mod_update_preserves_destination_created_during_download()
    {
        string original = Path.Combine(_root, "old.jar");
        string destination = Path.Combine(_root, "new.jar");
        await File.WriteAllTextAsync(original, "original");
        _handler.Responder = _ =>
        {
            Assert.Equal("original", File.ReadAllText(original));
            File.WriteAllText(destination, "unrelated mod");
            return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("update") };
        };
        ModrinthUpdateCandidate update = new()
        {
            FilePath = original,
            FileName = "old.jar",
            LatestFileName = "new.jar",
            DownloadUrl = StubModFileUrl,
        };

        await Assert.ThrowsAnyAsync<IOException>(() => ModrinthUpdateChecker.ApplyUpdateAsync(update, _root));

        Assert.Equal("original", await File.ReadAllTextAsync(original));
        Assert.Equal("unrelated mod", await File.ReadAllTextAsync(destination));
    }

    [Fact]
    public async Task Mod_update_replaces_same_filename_and_keeps_backup()
    {
        string original = Path.Combine(_root, "mod.jar");
        await File.WriteAllTextAsync(original, "original");
        _handler.Responder = _ =>
            new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("update") };
        ModrinthUpdateCandidate update = new()
        {
            FilePath = original,
            FileName = "mod.jar",
            LatestFileName = "mod.jar",
            DownloadUrl = StubModFileUrl,
        };

        Assert.Equal(original, await ModrinthUpdateChecker.ApplyUpdateAsync(update, _root));

        Assert.Equal("update", await File.ReadAllTextAsync(original));
        string backup = Assert.Single(Directory.GetFiles(Path.Combine(_root, ".mofu-backup"),
            "mod.jar", SearchOption.AllDirectories));
        Assert.Equal("original", await File.ReadAllTextAsync(backup));
    }

    [Fact]
    public void Disabled_mirror_policy_never_adds_the_CDN_mirror()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthApiClient.SetMirrorPolicy(allowMirror: false, preferMirror: true);

        Assert.Equal([ModrinthCdn], ModrinthApiClient.ResolveDownloadUrls(ModrinthCdn));
        Assert.Equal([CurseForgeCdn], ModrinthApiClient.ResolveDownloadUrls(CurseForgeCdn));
    }

    [Fact]
    public void No_configured_mirror_keeps_the_official_file_only()
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, null);

        Assert.Equal([ModrinthCdn], ModrinthApiClient.ResolveDownloadUrls(ModrinthCdn));
    }

    [Theory]
    [InlineData("https://cdn.modrinth.com.evil.test/data/x.jar")]
    [InlineData("https://edge.forgecdn.net.evil.test/files/x.jar")]
    [InlineData("https://files.example.test/data/x.jar")]
    [InlineData("https://api.modrinth.com/v2/project/x")]
    [InlineData("https://cdn.modrinth.com:8443/data/x.jar")]
    [InlineData("https://user:pass@cdn.modrinth.com/data/x.jar")]
    [InlineData("https://cdn.modrinth.com@evil.test/data/x.jar")]
    public void Unrelated_lookalike_or_credential_bearing_urls_are_never_rewritten(string official)
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);
        ModrinthApiClient.SetMirrorPolicy(allowMirror: true, preferMirror: true);

        Assert.Equal([official], ModrinthApiClient.ResolveDownloadUrls(official));
    }

    [Theory]
    [InlineData("http://cdn.modrinth.com/data/x.jar")]
    [InlineData("ftp://edge.forgecdn.net/files/x.jar")]
    [InlineData("https://127.0.0.1/data/x.jar")]
    [InlineData("https://localhost/data/x.jar")]
    public void Unsafe_or_non_https_source_urls_are_rejected_before_routing(string official)
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, MirrorRoot);

        Assert.Throws<InvalidOperationException>(() => ModrinthApiClient.ResolveDownloadUrls(official));
    }

    [Theory]
    [InlineData("http://mirror.test/v2")]
    [InlineData("https://user:pass@mirror.test/v2")]
    [InlineData("https://127.0.0.1/v2")]
    [InlineData("not-a-url")]
    public void Unsafe_mirror_configuration_is_ignored_without_downgrading_the_official_source(string mirror)
    {
        ModrinthApiClient.SetEndpoints(OfficialRoot, mirror);

        Assert.Equal([ModrinthCdn], ModrinthApiClient.ResolveDownloadUrls(ModrinthCdn));
    }
}
