using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json.Nodes;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 本地版本元数据自愈：损坏 / 被篡改的版本 JSON（example.invalid 占位地址、全零 SHA-1、非法 JSON）
/// 在启动前从官方清单与 Fabric/Quilt Meta 重建；正常配置保持零网络零写盘；Forge 等给出可操作报错。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class VersionMetadataRepairTests : IDisposable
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
        {"id":"fabric-loader-0.16.9-1.21.4","inheritsFrom":"1.21.4","releaseTime":"2026-12-01T00:00:00+0000","time":"2026-12-01T00:00:00+0000","type":"release","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","arguments":{"game":[],"jvm":["-DFabricMcEmu= net.minecraft.client.main.Main "]},"libraries":[{"name":"org.ow2.asm:asm:9.7.1","url":"https://maven.fabricmc.net/","sha1":"eeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeeee","size":126093},{"name":"net.fabricmc:fabric-loader:0.16.9","url":"https://maven.fabricmc.net/","sha1":"ffffffffffffffffffffffffffffffffffffffff","size":1000}]}
        """;

    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "metadata-repair-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly string _previousMetadataDir = DownloadSettings.MetadataCacheDirectory;
    private readonly HttpClient _client;
    private Func<HttpRequestMessage, HttpResponseMessage> _responder;

    public VersionMetadataRepairTests()
    {
        Directory.CreateDirectory(_root);
        _responder = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        _client = new HttpClient(new DelegateHandler(request => _responder(request)));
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
            if (Directory.Exists(_root)) Directory.Delete(_root, true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private void Use(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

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

    private static string ReadVersion(string path) => File.ReadAllText(path);

    private void UseOfficialAndFabric()
    {
        Use(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url == PistonMeta + "/mc/game/version_manifest_v2.json") return Ok(ManifestBody);
            if (url == PistonMeta + "/v1/packages/aaaa/1.21.4.json") return Ok(OfficialVanillaBody);
            if (url == FabricMeta + "/v2/versions/loader/1.21.4/0.16.9/profile/json") return Ok(FabricProfileBody);
            if (url == FabricMeta + "/v2/versions/loader/1.21.4") return Ok("[{\"loader\":{\"version\":\"0.16.9\",\"stable\":false}}]");
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });
    }

    [Fact]
    public async Task Corrupt_fabric_alias_and_its_vanilla_parent_are_rebuilt_from_official_metadata()
    {
        WriteVersion("1.21.4-fabric", """
            {"id":"1.21.4-fabric","type":"release","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":1}},"mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[{"name":"net.fabricmc:fabric-loader:0.16.9"}]}
            """);
        WriteVersion("1.21.4", """
            {"id":"1.21.4","type":"release","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":1}},"mainClass":"net.minecraft.client.main.Main","libraries":[]}
            """);
        UseOfficialAndFabric();
        List<string> logs = [];

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "1.21.4-fabric", logs.Add);

        Assert.True(result.Repaired);
        Assert.Contains("1.21.4-fabric", result.RebuiltVersions);
        Assert.Contains("1.21.4", result.RebuiltVersions);
        Assert.Contains(logs, line => line.Contains("检测到本地版本配置损坏", StringComparison.Ordinal));
        Assert.Contains(logs, line => line.Contains("已从官方元数据重建版本配置", StringComparison.Ordinal));

        JsonNode leaf = JsonNode.Parse(ReadVersion(VersionPath("1.21.4-fabric")))!;
        Assert.Equal("1.21.4-fabric", leaf["id"]!.GetValue<string>());
        Assert.Equal("1.21.4", leaf["inheritsFrom"]!.GetValue<string>());
        Assert.Equal("net.fabricmc.loader.impl.launch.knot.KnotClient", leaf["mainClass"]!.GetValue<string>());
        Assert.DoesNotContain("example.invalid", ReadVersion(VersionPath("1.21.4-fabric")));
        Assert.Contains(leaf["libraries"]!.AsArray(), lib => lib!["name"]!.GetValue<string>().StartsWith("net.fabricmc:fabric-loader:", StringComparison.Ordinal));

        JsonNode parent = JsonNode.Parse(ReadVersion(VersionPath("1.21.4")))!;
        Assert.Equal("1.21.4", parent["id"]!.GetValue<string>());
        Assert.Equal("https://piston-data.mojang.com/v1/objects/aa/client.jar", parent["downloads"]!["client"]!["url"]!.GetValue<string>());
        Assert.DoesNotContain("example.invalid", ReadVersion(VersionPath("1.21.4")));
        Assert.True(File.Exists(VersionPath("1.21.4-fabric") + ".corrupt.bak"));
        Assert.True(File.Exists(VersionPath("1.21.4") + ".corrupt.bak"));
    }

    [Fact]
    public async Task Valid_local_metadata_is_left_untouched_without_any_network_request()
    {
        const string valid = """
            {"id":"26.3","type":"release","mainClass":"net.minecraft.client.main.Main","downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/aa/client.jar","sha1":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","size":41483720}},"libraries":[]}
            """;
        WriteVersion("26.3", valid);
        int requests = 0;
        Use(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "26.3");

        Assert.False(result.Repaired);
        Assert.Empty(result.RebuiltVersions);
        Assert.Equal(0, requests);
        Assert.Equal(valid, ReadVersion(VersionPath("26.3")));
        Assert.False(File.Exists(VersionPath("26.3") + ".corrupt.bak"));
        Assert.False(File.Exists(VersionPath("26.3") + ".corrupt.bak"));
    }

    [Fact]
    public async Task Missing_version_json_is_not_treated_as_corruption()
    {
        int requests = 0;
        Use(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "absent-version");

        Assert.False(result.Repaired);
        Assert.Equal(0, requests);
    }

    [Fact]
    public async Task All_zero_sha1_on_allowed_host_still_counts_as_placeholder_and_is_rebuilt()
    {
        WriteVersion("1.21.4", """
            {"id":"1.21.4","type":"release","mainClass":"net.minecraft.client.main.Main","downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/aa/client.jar","sha1":"0000000000000000000000000000000000000000","size":1}},"libraries":[]}
            """);
        UseOfficialAndFabric();

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "1.21.4");

        Assert.True(result.Repaired);
        Assert.Equal(["1.21.4"], result.RebuiltVersions);
        JsonNode parent = JsonNode.Parse(ReadVersion(VersionPath("1.21.4")))!;
        Assert.Equal("bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb", parent["downloads"]!["client"]!["sha1"]!.GetValue<string>());
    }

    [Fact]
    public async Task Fabric_alias_without_library_hint_picks_stable_loader_from_fabric_meta()
    {
        WriteVersion("1.21.4-fabric", """
            {"id":"1.21.4-fabric","type":"release","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":1}},"mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[]}
            """);
        UseOfficialAndFabric();

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "1.21.4-fabric");

        Assert.True(result.Repaired);
        Assert.Contains("1.21.4-fabric", result.RebuiltVersions);
        Assert.Contains("net.fabricmc:fabric-loader:0.16.9", ReadVersion(VersionPath("1.21.4-fabric")));
        // 重建后的配置声明继承 1.21.4，父版本缺失时被一并补回官方原版配置。
        Assert.Contains("1.21.4", result.RebuiltVersions);
        Assert.True(File.Exists(VersionPath("1.21.4")));
    }

    [Fact]
    public async Task Corrupt_forge_instance_reports_actionable_error_instead_of_allowlist_message()
    {
        WriteVersion("1.20.1-forge", """
            {"id":"1.20.1-forge","type":"release","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":1}},"mainClass":"cpw.mods.bootstraplauncher.BootstrapLauncher","libraries":[{"name":"net.minecraftforge:forge:1.20.1-47.2.0"}]}
            """);
        UseOfficialAndFabric();

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(
            () => VersionMetadataRepair.RepairAsync(_root, "1.20.1-forge"));

        Assert.Contains("本地版本配置 1.20.1-forge 已损坏", error.Message);
        Assert.Contains("Forge/NeoForge", error.Message);
        Assert.DoesNotContain("不在允许列表", error.Message);
        Assert.Contains("example.invalid", ReadVersion(VersionPath("1.20.1-forge")));
    }

    private const string LegacyFabricMaven = "https://maven.legacyfabric.net/";
    private const string LegacyFabricProfileUrl = "https://meta.legacyfabric.net/v2/versions/loader/1.12.2/0.20.1/profile/json";

    private const string ValidVanilla12 = """
        {"id":"1.12.2","type":"release","mainClass":"net.minecraft.client.main.Main","downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/aa/client.jar","sha1":"bbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbbb","size":1234}},"libraries":[]}
        """;

    // 真实 LegacyFabric Meta 的 profile 结构（libraries 的 net.legacyfabric:intermediary 指向 maven.legacyfabric.net）。
    private const string LegacyFabricProfileBody = """
        {"id":"fabric-loader-0.20.1-1.12.2","inheritsFrom":"1.12.2","type":"release","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","arguments":{"game":[],"jvm":[]},"libraries":[{"name":"org.ow2.asm:asm:9.10.1","url":"https://maven.fabricmc.net/"},{"name":"net.fabricmc:sponge-mixin:0.17.5+mixin.0.8.7","url":"https://maven.fabricmc.net/"},{"name":"net.legacyfabric:intermediary:1.12.2","url":"https://maven.legacyfabric.net/"},{"name":"net.fabricmc:fabric-loader:0.20.1","url":"https://maven.fabricmc.net/"}]}
        """;

    [Fact]
    public async Task Valid_legacy_fabric_profile_with_official_legacyfabric_maven_is_not_treated_as_corrupt()
    {
        WriteVersion("1.12.2", ValidVanilla12);
        WriteVersion("legacy-fabric-0.20.1-1.12.2", LegacyFabricProfileBody);
        int requests = 0;
        Use(_ =>
        {
            requests++;
            return new HttpResponseMessage(HttpStatusCode.InternalServerError);
        });

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "legacy-fabric-0.20.1-1.12.2");

        // maven.legacyfabric.net 是 LegacyFabric 官方仓库：不能把正常实例判成被篡改，更不能因此联网重建。
        Assert.False(result.Repaired);
        Assert.Empty(result.RebuiltVersions);
        Assert.Equal(0, requests);
        Assert.Equal(LegacyFabricProfileBody, ReadVersion(VersionPath("legacy-fabric-0.20.1-1.12.2")));
        Assert.False(File.Exists(VersionPath("legacy-fabric-0.20.1-1.12.2") + ".corrupt.bak"));
    }

    [Fact]
    public async Task Corrupt_legacy_fabric_alias_is_rebuilt_from_legacy_fabric_meta_not_fabric_meta()
    {
        const string corrupt = """
            {"id":"legacy-fabric-0.20.1-1.12.2","inheritsFrom":"1.12.2","type":"release","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","downloads":{"client":{"url":"https://example.invalid/client.jar","sha1":"0000000000000000000000000000000000000000","size":1}},"libraries":[{"name":"net.fabricmc:fabric-loader:0.20.1","url":"https://maven.fabricmc.net/"},{"name":"net.legacyfabric:intermediary:1.12.2","url":"https://maven.legacyfabric.net/"}]}
            """;
        WriteVersion("1.12.2", ValidVanilla12);
        WriteVersion("legacy-fabric-0.20.1-1.12.2", corrupt);
        List<string> requested = [];
        Use(request =>
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            requested.Add(url);
            if (url == PistonMeta + "/mc/game/version_manifest_v2.json") return Ok(ManifestBody);
            if (url == LegacyFabricProfileUrl) return Ok(LegacyFabricProfileBody);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        VersionMetadataRepairResult result = await VersionMetadataRepair.RepairAsync(_root, "legacy-fabric-0.20.1-1.12.2");

        Assert.True(result.Repaired);
        Assert.Contains("legacy-fabric-0.20.1-1.12.2", result.RebuiltVersions);
        // 校验通过且未缺失的 1.12.2 父版本不该被重写。
        Assert.DoesNotContain("1.12.2", result.RebuiltVersions);
        Assert.Contains(requested, url => url == LegacyFabricProfileUrl);
        // 旧检测把 LegacyFabric 主类（fabricmc）误判成普通 Fabric，会去请求不存在的 1.12.2 Fabric profile。
        Assert.DoesNotContain(requested, url => url.Contains("meta.fabricmc.net/v2/versions/loader/1.12.2", StringComparison.Ordinal));

        string rebuilt = ReadVersion(VersionPath("legacy-fabric-0.20.1-1.12.2"));
        Assert.DoesNotContain("example.invalid", rebuilt);
        JsonNode leaf = JsonNode.Parse(rebuilt)!;
        Assert.Equal("legacy-fabric-0.20.1-1.12.2", leaf["id"]!.GetValue<string>());
        Assert.Equal("1.12.2", leaf["inheritsFrom"]!.GetValue<string>());
        Assert.Contains(leaf["libraries"]!.AsArray(), lib => lib!["name"]!.GetValue<string>() == "net.legacyfabric:intermediary:1.12.2");
        Assert.Contains(leaf["libraries"]!.AsArray(), lib => lib!["name"]!.GetValue<string>() == "net.fabricmc:fabric-loader:0.20.1");
        Assert.True(File.Exists(VersionPath("legacy-fabric-0.20.1-1.12.2") + ".corrupt.bak"));
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(responder(request));
    }
}
