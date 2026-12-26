using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第二轮深度审查：本机版本 JSON 的 inheritsFrom 是外部数据，必须像实例 id 一样通过版本 id 白名单，
/// 否则自愈流程会沿穿越路径读取甚至在 root 之外写回“重建”后的配置。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round2LaunchMetadataTests : IDisposable
{
    private const string PistonMeta = "https://piston-meta.mojang.com";
    private const string PistonData = "https://piston-data.mojang.com";
    private const string FabricMeta = "https://meta.fabricmc.net";
    private const string ManifestBody = """
        {"latest":{"release":"1.21.4","snapshot":"1.21.4"},"versions":[{"id":"1.21.4","type":"release","url":"https://piston-meta.mojang.com/v1/packages/aaaa/1.21.4.json","time":"2026-12-01T00:00:00+00:00","releaseTime":"2026-12-01T00:00:00+00:00"}]}
        """;
    private const string OfficialVanillaBody = """
        {"id":"1.21.4","type":"release","mainClass":"net.minecraft.client.main.Main","arguments":{"game":[],"jvm":[]},"libraries":[{"name":"org.example:lib:1.0","downloads":{"artifact":{"path":"org/example/lib/1.0/lib-1.0.jar","url":"https://libraries.minecraft.net/org/example/lib/1.0/lib-1.0.jar","sha1":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":12}}}],"downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/aa/client.jar","sha1":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","size":1234}},"assetIndex":{"id":"17","url":"https://piston-meta.mojang.com/v1/packages/bb/index.json","sha1":"cccccccccccccccccccccccccccccccccccccccc","size":100},"logging":{"client":{"file":{"id":"client","url":"https://piston-data.mojang.com/v1/objects/log.xml","sha1":"dddddddddddddddddddddddddddddddddddddddd","size":10}}}}
        """;
    private const string FabricProfileBody = """
        {"id":"fabric-loader-0.16.9-1.21.4","inheritsFrom":"1.21.4","releaseTime":"2026-12-01T00:00:00+0000","time":"2026-12-01T00:00:00+0000","type":"release","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","arguments":{"game":[],"jvm":[]},"libraries":[{"name":"net.fabricmc:fabric-loader:0.16.9","url":"https://maven.fabricmc.net/"}]}
        """;

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "metadata-repair-round2-" + Guid.NewGuid().ToString("N"));
    private readonly string _escapeName = "escape-" + Guid.NewGuid().ToString("N")[..8];
    private readonly string _externalPath;
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly string _previousMetadataDir = DownloadSettings.MetadataCacheDirectory;
    private readonly HttpClient _client;

    public Round2LaunchMetadataTests()
    {
        Directory.CreateDirectory(_root);
        _externalPath = Path.Combine(Path.GetDirectoryName(_root)!, _escapeName, "x.json");
        _client = new HttpClient(new DelegateHandler(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == PistonMeta + "/mc/game/version_manifest_v2.json") return Ok(ManifestBody);
            if (url == PistonMeta + "/v1/packages/aaaa/1.21.4.json") return Ok(OfficialVanillaBody);
            if (url == FabricMeta + "/v2/versions/loader/1.21.4/0.16.9/profile/json") return Ok(FabricProfileBody);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        }));
        DownloadSettings.MetadataCacheDirectory = Path.Combine(_root, "metadata-cache");
        DownloadSourceProvider.SetHttpForTests(_client);
        DownloadSourceProvider.SetActive(DownloadSources.Official);
        DownloadSourceProvider.SetFallback(null);
        MinecraftDownload.ResetManifestCacheForTests();
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetActive(_previousActive);
        DownloadSourceProvider.SetFallback(_previousFallback);
        DownloadSettings.MetadataCacheDirectory = _previousMetadataDir;
        MinecraftDownload.ResetManifestCacheForTests();
        _client.Dispose();
        try
        {
            string? escapeDirectory = Path.GetDirectoryName(_externalPath);
            if (File.Exists(_externalPath)) File.Delete(_externalPath);
            if (escapeDirectory is not null && Directory.Exists(escapeDirectory)) Directory.Delete(escapeDirectory, true);
        }
        catch (IOException)
        {
        }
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

    private static HttpResponseMessage Ok(string body) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(body, Encoding.UTF8, "application/json"),
    };

    private void WriteVersion(string id, string json)
    {
        string directory = Path.Combine(_root, "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(Path.Combine(directory, id + ".json"), json, new UTF8Encoding(false));
    }

    private string VersionPath(string id) => Path.Combine(_root, "versions", id, id + ".json");

    [Fact]
    public async Task Inherits_from_path_traversal_is_treated_as_corruption_and_never_writes_outside_root()
    {
        const string aliasId = "1.21.4-fabric-alias";
        string traversal = "..\\..\\" + _escapeName + "\\x";
        string aliasJson = "{\"id\":\"" + aliasId + "\",\"inheritsFrom\":\"" + traversal.Replace("\\", "\\\\") +
            "\",\"type\":\"release\",\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
            "\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.9\"}]}";
        WriteVersion(aliasId, aliasJson);

        const string externalBody =
            "{\"id\":\"x\",\"type\":\"release\",\"inheritsFrom\":\"1.21.4\"," +
            "\"mainClass\":\"net.fabricmc.loader.impl.launch.knot.KnotClient\"," +
            "\"libraries\":[{\"name\":\"net.fabricmc:fabric-loader:0.16.9\"}]," +
            "\"downloads\":{\"client\":{\"url\":\"https://example.invalid/client.jar\",\"sha1\":\"0000000000000000000000000000000000000000\",\"size\":1}}}";
        Directory.CreateDirectory(Path.GetDirectoryName(_externalPath)!);
        File.WriteAllText(_externalPath, externalBody, new UTF8Encoding(false));

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, aliasId);

        // 根目录之外的诱饵文件绝不能成为读写对象。
        Assert.Equal(externalBody, File.ReadAllText(_externalPath));
        // 本地配置被当作损坏配置，按其真实来源（Fabric + 1.21.4）重建为合法 inheritsFrom。
        Assert.True(result.Repaired);
        Assert.Contains(aliasId, result.RebuiltVersions);
        JsonNode rebuilt = JsonNode.Parse(File.ReadAllText(VersionPath(aliasId)))!;
        Assert.Equal("1.21.4", rebuilt["inheritsFrom"]?.GetValue<string>());
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
