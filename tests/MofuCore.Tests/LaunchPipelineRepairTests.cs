using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using MofuCore.Download.Minecraft;
using MofuCore.Launch;
using Xunit;

namespace MofuCore.Tests;

/// <summary>启动前补全：父版本配置、哈希校验、资源索引/日志配置/资源对象，以及损坏索引的明确报错。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class LaunchPipelineRepairTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "launch-pipeline-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive;
    private readonly DownloadSource? _previousFallback;
    private readonly List<HttpClient> _clients = [];

    public LaunchPipelineRepairTests()
    {
        _previousActive = DownloadSourceProvider.Active;
        _previousFallback = DownloadSourceProvider.Fallback;
    }

    public void Dispose()
    {
        DownloadSourceProvider.SetHttpForTests(null);
        DownloadSourceProvider.SetFallback(_previousFallback);
        DownloadSourceProvider.SetActive(_previousActive);
        foreach (HttpClient client in _clients) client.Dispose();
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

    [Fact]
    public async Task EnsureVersionChainJson_restores_missing_parent_before_profile_load()
    {
        const string parentUrl = "https://piston-meta.mojang.com/v1/packages/aaaa/1.21.4.json";
        byte[] parentBytes = Encoding.UTF8.GetBytes("""
        {"id":"1.21.4","type":"release","assets":"17","time":"2024-12-03T12:00:00+00:00","releaseTime":"2024-12-03T12:00:00+00:00","mainClass":"net.minecraft.client.Main","libraries":[]}
        """);
        WriteVersion("fabric-test", """
        {"id":"fabric-test","inheritsFrom":"1.21.4","mainClass":"net.fabricmc.loader.impl.launch.knot.KnotClient","libraries":[]}
        """);
        string manifestJson = """
        {"latest":{"release":"1.21.4","snapshot":"24w49a"},"versions":[{"id":"1.21.4","type":"release","url":"__PARENT_URL__","time":"2024-12-03T12:00:00+00:00","releaseTime":"2024-12-03T12:00:00+00:00"}]}
        """.Replace("__PARENT_URL__", parentUrl);

        UseTestManifestSource();
        UseHttp(request =>
        {
            string uri = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (uri.Contains("version_manifest_v2.json", StringComparison.Ordinal)) return JsonResponse(manifestJson);
            if (uri == parentUrl) return ByteResponse(parentBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        MinecraftDownload download = new(_root);
        int first = await download.EnsureVersionChainJsonAsync("fabric-test");

        Assert.Equal(1, first);
        Assert.Equal(parentBytes, await File.ReadAllBytesAsync(
            Path.Combine(_root, "versions", "1.21.4", "1.21.4.json")));
        Assert.Equal(0, await download.EnsureVersionChainJsonAsync("fabric-test"));
        MinecraftVersionJson loaded = await download.LoadVersionJsonAsync("fabric-test");
        Assert.Equal("fabric-test", loaded.Id);
        Assert.Equal("net.fabricmc.loader.impl.launch.knot.KnotClient", loaded.MainClass);
        Assert.Equal("17", loaded.Assets);
    }

    [Fact]
    public async Task EnsureVersionChainJson_rejects_inheritance_cycles_and_excessive_depth()
    {
        WriteVersion("loop-a", """
        {"id":"loop-a","inheritsFrom":"loop-b"}
        """);
        WriteVersion("loop-b", """
        {"id":"loop-b","inheritsFrom":"loop-a"}
        """);
        InvalidOperationException cycle = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).EnsureVersionChainJsonAsync("loop-a"));
        Assert.Contains("版本继承出现循环", cycle.Message);

        for (int i = 0; i < 10; i++)
        {
            string id = "deep-" + i;
            string inherits = i < 9 ? ",\"inheritsFrom\":\"deep-" + (i + 1) + "\"" : string.Empty;
            WriteVersion(id, "{\"id\":\"" + id + "\"" + inherits + "}");
        }

        InvalidOperationException depth = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).EnsureVersionChainJsonAsync("deep-0"));
        Assert.Contains("版本继承层级过深", depth.Message);
    }

    [Fact]
    public async Task Explicit_jar_provider_controls_both_validation_and_repair()
    {
        const string parentUrl = "https://piston-data.mojang.com/v1/objects/aa/parent-client.jar";
        const string providerUrl = "https://piston-data.mojang.com/v1/objects/bb/provider-client.jar";
        byte[] parentBytes = Encoding.UTF8.GetBytes("parent bytes");
        byte[] providerBytes = Encoding.UTF8.GetBytes("provider bytes");
        WriteVersion("parent", ClientMetadata("parent", parentUrl, parentBytes));
        WriteVersion("provider", ClientMetadata("provider", providerUrl, providerBytes));
        WriteVersion("child", """
            {"id":"child","inheritsFrom":"parent","jar":"provider","libraries":[]}
            """);
        string jarPath = Path.Combine(_root, "versions", "provider", "provider.jar");
        WriteFile(jarPath, providerBytes);
        int requests = 0;
        UseHttp(request =>
        {
            Interlocked.Increment(ref requests);
            return request.RequestUri?.AbsoluteUri == providerUrl
                ? ByteResponse(providerBytes)
                : new HttpResponseMessage(HttpStatusCode.NotFound);
        });
        MinecraftDownload download = new(_root);
        var features = MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true);

        Assert.Empty(await download.FindMissingOrInvalidInstallationFilesAsync("child"));
        Assert.Equal(0, await download.RepairMissingLaunchFilesAsync("child", "provider", features));
        Assert.Equal(0, requests);

        File.Delete(jarPath);
        Assert.Equal(jarPath, Assert.Single(await download.FindMissingOrInvalidInstallationFilesAsync("child")));
        Assert.Equal(1, await download.RepairMissingLaunchFilesAsync("child", "provider", features));
        Assert.Equal(providerBytes, await File.ReadAllBytesAsync(jarPath));
        Assert.True(requests > 0);

        byte[] childMetadata = await File.ReadAllBytesAsync(Path.Combine(_root, "versions", "child", "child.json"));
        await download.InstallFromMetadataBytesAsync("child", childMetadata);
        var flattened = await new VersionLoader().LoadAsync(_root, "child");
        Assert.Equal("child", flattened.ClientJarVersionId);
        Assert.Equal(providerBytes, await File.ReadAllBytesAsync(flattened.ClientJarPath));
    }

    private static string ClientMetadata(string id, string url, byte[] bytes) =>
        System.Text.Json.JsonSerializer.Serialize(new
        {
            id,
            mainClass = "net.minecraft.client.main.Main",
            downloads = new
            {
                client = new { url, size = bytes.Length, sha1 = Convert.ToHexStringLower(SHA1.HashData(bytes)) },
            },
        });

    [Fact]
    public async Task Repair_rewrites_same_size_file_with_wrong_sha1()
    {
        byte[] libraryBytes = Encoding.UTF8.GetBytes("library");
        string librarySha1 = Convert.ToHexStringLower(SHA1.HashData(libraryBytes));
        string libraryPath = Path.Combine(_root, "libraries", "org", "example", "lib", "1.0", "lib-1.0.jar");
        WriteFile(libraryPath, Encoding.UTF8.GetBytes("LIBRARY"));

        WriteVersion("badsha", """
        {"id":"badsha","mainClass":"net.minecraft.client.Main","libraries":[{"name":"org.example:lib:1.0","downloads":{"artifact":{"path":"org/example/lib/1.0/lib-1.0.jar","url":"https://libraries.minecraft.net/org/example/lib/1.0/lib-1.0.jar","sha1":"__SHA1__","size":__SIZE__}}}]}
        """
            .Replace("__SHA1__", librarySha1)
            .Replace("__SIZE__", libraryBytes.Length.ToString()));

        UseHttp(request => request.RequestUri?.AbsolutePath.EndsWith("/lib-1.0.jar", StringComparison.Ordinal) == true
            ? ByteResponse(libraryBytes)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        int repaired = await new MinecraftDownload(_root).RepairMissingLaunchFilesAsync(
            "badsha", "badsha", MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true));

        Assert.Equal(1, repaired);
        Assert.Equal(libraryBytes, await File.ReadAllBytesAsync(libraryPath));
    }

    [Fact]
    public async Task Repair_restores_asset_index_logging_and_asset_objects()
    {
        byte[] clientBytes = Encoding.UTF8.GetBytes("client jar bytes");
        byte[] logBytes = Encoding.UTF8.GetBytes("<configuration/>");
        byte[] assetBytes = Encoding.UTF8.GetBytes("asset payload");
        string clientSha1 = Convert.ToHexStringLower(SHA1.HashData(clientBytes));
        string logSha1 = Convert.ToHexStringLower(SHA1.HashData(logBytes));
        string assetSha1 = Convert.ToHexStringLower(SHA1.HashData(assetBytes));
        byte[] indexBytes = Encoding.UTF8.GetBytes("""
        {"objects":{"sounds/test.ogg":{"hash":"__ASSET_SHA1__","size":__ASSET_SIZE__}}}
        """.Replace("__ASSET_SHA1__", assetSha1).Replace("__ASSET_SIZE__", assetBytes.Length.ToString()));
        string indexSha1 = Convert.ToHexStringLower(SHA1.HashData(indexBytes));

        WriteVersion("instance", """
        {"id":"instance","mainClass":"net.minecraft.client.Main","libraries":[],
         "downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/aa/instance.jar","sha1":"__CLIENT_SHA1__","size":__CLIENT_SIZE__}},
         "assetIndex":{"id":"17","url":"https://piston-meta.mojang.com/v1/packages/bb/17.json","sha1":"__INDEX_SHA1__","size":__INDEX_SIZE__},
         "logging":{"client":{"file":{"id":"client-1.12.xml","url":"https://piston-data.mojang.com/v1/objects/cc/client-1.12.xml","sha1":"__LOG_SHA1__","size":__LOG_SIZE__}}}}
        """
            .Replace("__CLIENT_SHA1__", clientSha1)
            .Replace("__CLIENT_SIZE__", clientBytes.Length.ToString())
            .Replace("__INDEX_SHA1__", indexSha1)
            .Replace("__INDEX_SIZE__", indexBytes.Length.ToString())
            .Replace("__LOG_SHA1__", logSha1)
            .Replace("__LOG_SIZE__", logBytes.Length.ToString()));

        UseHttp(request =>
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/instance.jar", StringComparison.Ordinal)) return ByteResponse(clientBytes);
            if (path.EndsWith("/17.json", StringComparison.Ordinal)) return ByteResponse(indexBytes);
            if (path.EndsWith("/client-1.12.xml", StringComparison.Ordinal)) return ByteResponse(logBytes);
            if (path.EndsWith("/" + assetSha1, StringComparison.Ordinal)) return ByteResponse(assetBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        int repaired = await new MinecraftDownload(_root).RepairMissingLaunchFilesAsync(
            "instance", "instance", MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true));

        Assert.Equal(4, repaired);
        Assert.Equal(clientBytes, await File.ReadAllBytesAsync(
            Path.Combine(_root, "versions", "instance", "instance.jar")));
        Assert.Equal(indexBytes, await File.ReadAllBytesAsync(
            Path.Combine(_root, "assets", "indexes", "17.json")));
        Assert.Equal(logBytes, await File.ReadAllBytesAsync(
            Path.Combine(_root, "assets", "log_configs", "client-1.12.xml")));
        Assert.Equal(assetBytes, await File.ReadAllBytesAsync(
            Path.Combine(_root, "assets", "objects", assetSha1[..2], assetSha1)));
    }

    [Fact]
    public async Task Repair_asset_index_without_object_hash_is_rejected()
    {
        byte[] badIndexBytes = Encoding.UTF8.GetBytes("""
        {"objects":{"bad.png":{"size":1}}}
        """);
        string badIndexSha1 = Convert.ToHexStringLower(SHA1.HashData(badIndexBytes));
        WriteFile(Path.Combine(_root, "assets", "indexes", "bad17.json"), badIndexBytes);
        WriteVersion("badindex", """
        {"id":"badindex","mainClass":"net.minecraft.client.Main","libraries":[],
         "assetIndex":{"id":"bad17","url":"https://piston-meta.mojang.com/v1/packages/bb/bad17.json","sha1":"__INDEX_SHA1__","size":__INDEX_SIZE__}}
        """
            .Replace("__INDEX_SHA1__", badIndexSha1)
            .Replace("__INDEX_SIZE__", badIndexBytes.Length.ToString()));

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).RepairMissingLaunchFilesAsync(
                "badindex", "badindex", MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true)));

        Assert.Contains("资源索引对象缺少 hash：bad.png", error.Message);
    }

    [Fact]
    public async Task Valid_local_library_without_download_url_passes_verification()
    {
        byte[] libraryBytes = Encoding.UTF8.GetBytes("local-only library");
        string librarySha1 = Convert.ToHexStringLower(SHA1.HashData(libraryBytes));
        byte[] clientBytes = Encoding.UTF8.GetBytes("local client jar");
        string clientSha1 = Convert.ToHexStringLower(SHA1.HashData(clientBytes));
        WriteFile(Path.Combine(
            _root, "libraries", "org", "example", "local", "1.0", "local-1.0.jar"), libraryBytes);
        WriteFile(Path.Combine(_root, "versions", "local-url", "local-url.jar"), clientBytes);
        WriteVersion("local-url", """
        {"id":"local-url","mainClass":"net.minecraft.client.Main","libraries":[{"name":"org.example:local:1.0","downloads":{"artifact":{"path":"org/example/local/1.0/local-1.0.jar","sha1":"__SHA1__","size":__SIZE__}}}],
         "downloads":{"client":{"url":"https://piston-data.mojang.com/v1/objects/aa/local-url.jar","sha1":"__CLIENT_SHA1__","size":__CLIENT_SIZE__}}}
        """
            .Replace("__SHA1__", librarySha1)
            .Replace("__SIZE__", libraryBytes.Length.ToString())
            .Replace("__CLIENT_SHA1__", clientSha1)
            .Replace("__CLIENT_SIZE__", clientBytes.Length.ToString()));

        MinecraftDownload download = new(_root);
        IReadOnlyList<string> missing = await download.FindMissingOrInvalidInstallationFilesAsync(
            "local-url", true, "local-url");
        Assert.Empty(missing);
        Assert.Equal(0, await download.VerifyAndRepairAsync("local-url"));

        // 同一份有效本地文件也不能因为缺少 url 被补全流程拒绝。
        Assert.Equal(0, await download.RepairMissingLaunchFilesAsync(
            "local-url", "local-url", MofuCore.Launch.MinecraftRuleEvaluator.CreateDefaultFeatures(true)));
    }

    private void UseTestManifestSource()
    {
        DownloadSource official = DownloadSources.Official;
        DownloadSourceProvider.SetActive(new DownloadSource
        {
            Name = official.Name,
            LauncherMeta = official.LauncherMeta + "?test=" + Guid.NewGuid().ToString("N"),
            Meta = official.Meta,
            Data = official.Data,
            FabricMeta = official.FabricMeta,
            Libraries = official.Libraries,
            Resources = official.Resources,
            Maven = official.Maven,
        });
        DownloadSourceProvider.SetFallback(null);
    }

    private void UseHttp(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        HttpClient client = new(new DelegateHandler(responder));
        _clients.Add(client);
        DownloadSourceProvider.SetHttpForTests(client);
    }

    private static HttpResponseMessage JsonResponse(string json) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage ByteResponse(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    private string WriteVersion(string versionId, string json)
    {
        string path = Path.Combine(_root, "versions", versionId, versionId + ".json");
        WriteFile(path, Encoding.UTF8.GetBytes(json));
        return path;
    }

    private static void WriteFile(string path, byte[] bytes)
    {
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        File.WriteAllBytes(path, bytes);
    }

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
