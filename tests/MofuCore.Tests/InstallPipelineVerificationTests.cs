using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download.Minecraft;
using Xunit;

namespace MofuCore.Tests;

/// <summary>安装完成后自检、资源索引严格校验，以及按清单查找/修复缺失启动文件。</summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class InstallPipelineVerificationTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "install-verification-" + Guid.NewGuid().ToString("N"));
    private readonly DownloadSource _previousActive = DownloadSourceProvider.Active;
    private readonly DownloadSource? _previousFallback = DownloadSourceProvider.Fallback;
    private readonly List<HttpClient> _clients = [];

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
    public async Task Install_rejects_asset_index_objects_without_size_or_objects_table()
    {
        byte[] noSizeIndex = Encoding.UTF8.GetBytes(
            "{\"objects\":{\"sound.ogg\":{\"hash\":\"" + new string('a', 40) + "\"}}}");
        (byte[] metadataNoSize, string noSizeUrl) = AssetIndexMetadata("no-size-index", noSizeIndex);

        UseHttp(request => request.RequestUri?.AbsoluteUri == noSizeUrl
            ? ByteResponse(noSizeIndex)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        InvalidOperationException noSize = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("no-size-index", metadataNoSize));
        Assert.Contains("资源索引对象缺少 size：sound.ogg", noSize.Message);

        byte[] noObjectsIndex = Encoding.UTF8.GetBytes("{\"objects\":[]}");
        (byte[] metadataNoObjects, string noObjectsUrl) = AssetIndexMetadata("no-objects-index", noObjectsIndex);
        UseHttp(request => request.RequestUri?.AbsoluteUri == noObjectsUrl
            ? ByteResponse(noObjectsIndex)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        InvalidOperationException noObjects = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("no-objects-index", metadataNoObjects));
        Assert.Contains("资源索引缺少 objects。", noObjects.Message);
    }

    [Fact]
    public async Task Install_rejects_logging_config_without_download_url()
    {
        byte[] metadata = Encoding.UTF8.GetBytes("""
        {"id":"bad-logging","mainClass":"net.minecraft.client.Main","libraries":[],
         "logging":{"client":{"file":{"id":"client-1.12.xml","sha1":"aaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaaa","size":1}}}}
        """);

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("bad-logging", metadata));
        Assert.Contains("日志配置缺少下载地址。", error.Message);
    }

    [Fact]
    public async Task Install_then_find_and_verify_repair_handles_asset_objects()
    {
        byte[] clientBytes = Encoding.UTF8.GetBytes("client jar bytes");
        byte[] libraryBytes = Encoding.UTF8.GetBytes("library jar bytes");
        byte[] logBytes = Encoding.UTF8.GetBytes("<configuration/>");
        byte[] assetBytes = Encoding.UTF8.GetBytes("asset payload");
        string clientSha1 = Convert.ToHexStringLower(SHA1.HashData(clientBytes));
        string librarySha1 = Convert.ToHexStringLower(SHA1.HashData(libraryBytes));
        string logSha1 = Convert.ToHexStringLower(SHA1.HashData(logBytes));
        string assetSha1 = Convert.ToHexStringLower(SHA1.HashData(assetBytes));
        string indexJson = JsonSerializer.Serialize(new
        {
            objects = new Dictionary<string, object>
            {
                ["sounds/test.ogg"] = new { hash = assetSha1, size = assetBytes.Length },
            },
        });
        byte[] indexBytes = Encoding.UTF8.GetBytes(indexJson);
        string indexSha1 = Convert.ToHexStringLower(SHA1.HashData(indexBytes));

        string metadataJson = JsonSerializer.Serialize(new
        {
            id = "verify-assets",
            mainClass = "net.minecraft.client.Main",
            libraries = new[]
            {
                new
                {
                    name = "org.example:lib:1.0",
                    downloads = new
                    {
                        artifact = new
                        {
                            path = "org/example/lib/1.0/lib-1.0.jar",
                            url = "https://libraries.minecraft.net/org/example/lib/1.0/lib-1.0.jar",
                            sha1 = librarySha1,
                            size = libraryBytes.Length,
                        },
                    },
                },
            },
            downloads = new
            {
                client = new
                {
                    url = "https://piston-data.mojang.com/v1/objects/aa/verify-assets.jar",
                    sha1 = clientSha1,
                    size = clientBytes.Length,
                },
            },
            assetIndex = new
            {
                id = "verify-17",
                url = "https://piston-meta.mojang.com/v1/packages/bb/verify-17.json",
                sha1 = indexSha1,
                size = indexBytes.Length,
            },
            logging = new
            {
                client = new
                {
                    file = new
                    {
                        id = "client-1.12.xml",
                        url = "https://piston-data.mojang.com/v1/objects/cc/client-1.12.xml",
                        sha1 = logSha1,
                        size = logBytes.Length,
                    },
                },
            },
        });
        byte[] metadataBytes = Encoding.UTF8.GetBytes(metadataJson);

        UseHttp(request =>
        {
            string path = request.RequestUri?.AbsolutePath ?? string.Empty;
            if (path.EndsWith("/verify-assets.jar", StringComparison.Ordinal)) return ByteResponse(clientBytes);
            if (path.EndsWith("/lib-1.0.jar", StringComparison.Ordinal)) return ByteResponse(libraryBytes);
            if (path.EndsWith("/verify-17.json", StringComparison.Ordinal)) return ByteResponse(indexBytes);
            if (path.EndsWith("/client-1.12.xml", StringComparison.Ordinal)) return ByteResponse(logBytes);
            if (path.EndsWith("/" + assetSha1, StringComparison.Ordinal)) return ByteResponse(assetBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        MinecraftDownload download = new(_root);
        await download.InstallFromMetadataBytesAsync("verify-assets", metadataBytes);
        Assert.Empty(await download.FindMissingOrInvalidInstallationFilesAsync("verify-assets"));

        string assetPath = Path.Combine(_root, "assets", "objects", assetSha1[..2], assetSha1);
        File.Delete(assetPath);
        IReadOnlyList<string> missing = await download.FindMissingOrInvalidInstallationFilesAsync("verify-assets");
        Assert.Contains(assetPath, missing);

        int repaired = await download.VerifyAndRepairAsync("verify-assets");
        Assert.Equal(1, repaired);
        Assert.Equal(assetBytes, await File.ReadAllBytesAsync(assetPath));
        Assert.Empty(await download.FindMissingOrInvalidInstallationFilesAsync("verify-assets"));
    }

    private (byte[] Metadata, string IndexUrl) AssetIndexMetadata(string versionId, byte[] indexBytes)
    {
        string indexSha1 = Convert.ToHexStringLower(SHA1.HashData(indexBytes));
        string url = "https://piston-meta.mojang.com/v1/packages/bb/" + versionId + ".json";
        string json = JsonSerializer.Serialize(new
        {
            id = versionId,
            mainClass = "net.minecraft.client.Main",
            libraries = Array.Empty<object>(),
            assetIndex = new { id = versionId, url, sha1 = indexSha1, size = indexBytes.Length },
        });
        return (Encoding.UTF8.GetBytes(json), url);
    }

    private void UseHttp(Func<HttpRequestMessage, HttpResponseMessage> responder)
    {
        HttpClient client = new(new DelegateHandler(responder));
        _clients.Add(client);
        DownloadSourceProvider.SetHttpForTests(client);
        DownloadSourceProvider.SetFallback(null);
    }

    private static HttpResponseMessage ByteResponse(byte[] bytes) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(bytes),
    };

    private sealed class DelegateHandler : HttpMessageHandler
    {
        private readonly Func<HttpRequestMessage, HttpResponseMessage> _responder;

        public DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> responder) => _responder = responder;

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(_responder(request));
    }
}
