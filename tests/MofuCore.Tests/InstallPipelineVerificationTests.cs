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
    public async Task Install_rejects_asset_index_objects_with_invalid_size_or_hash_and_missing_objects_table()
    {
        // 旧版索引对象可以只带 hash（缺 size 合法）；但显式给出的 size 必须是非负整数。
        byte[] badSizeIndex = Encoding.UTF8.GetBytes(
            "{\"objects\":{\"sound.ogg\":{\"hash\":\"" + new string('a', 40) + "\",\"size\":-1}}}");
        (byte[] metadataBadSize, string badSizeUrl) = AssetIndexMetadata("bad-size-index", badSizeIndex);

        UseHttp(request => request.RequestUri?.AbsoluteUri == badSizeUrl
            ? ByteResponse(badSizeIndex)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        InvalidOperationException badSize = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("bad-size-index", metadataBadSize));
        Assert.Contains("资源索引对象的 size 无效：sound.ogg", badSize.Message);

        byte[] noHashIndex = Encoding.UTF8.GetBytes("{\"objects\":{\"sound.ogg\":{\"size\":12}}}");
        (byte[] metadataNoHash, string noHashUrl) = AssetIndexMetadata("no-hash-index", noHashIndex);
        UseHttp(request => request.RequestUri?.AbsoluteUri == noHashUrl
            ? ByteResponse(noHashIndex)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        InvalidOperationException noHash = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("no-hash-index", metadataNoHash));
        Assert.Contains("资源索引对象缺少 hash：sound.ogg", noHash.Message);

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

    [Fact]
    public async Task Install_accepts_hash_only_asset_objects_and_validates_by_sha1()
    {
        byte[] clientBytes = Encoding.UTF8.GetBytes("hash-only client jar bytes");
        byte[] assetBytes = Encoding.UTF8.GetBytes("legacy hash-only asset payload");
        string assetSha1 = Convert.ToHexStringLower(SHA1.HashData(assetBytes));
        byte[] indexBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            objects = new Dictionary<string, object>
            {
                ["sounds/legacy.ogg"] = new { hash = assetSha1 },
            },
        }));
        (byte[] metadataBytes, string clientUrl, string indexUrl) =
            InstallMetadata("hash-only-assets", clientBytes, indexBytes);

        UseHttp(request =>
        {
            string full = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (full == clientUrl) return ByteResponse(clientBytes);
            if (full == indexUrl) return ByteResponse(indexBytes);
            if ((request.RequestUri?.AbsolutePath ?? string.Empty).EndsWith("/" + assetSha1, StringComparison.Ordinal))
                return ByteResponse(assetBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        MinecraftDownload download = new(_root);
        await download.InstallFromMetadataBytesAsync("hash-only-assets", metadataBytes);

        string assetPath = Path.Combine(_root, "assets", "objects", assetSha1[..2], assetSha1);
        Assert.Equal(assetBytes, await File.ReadAllBytesAsync(assetPath));
        Assert.Empty(await download.FindMissingOrInvalidInstallationFilesAsync("hash-only-assets"));

        // 没有 size 时，已有文件完全凭 SHA-1 判定：内容被替换（长度不同）即视为缺失，并能被修复。
        await File.WriteAllBytesAsync(assetPath, Encoding.UTF8.GetBytes("tampered!"));
        IReadOnlyList<string> missing = await download.FindMissingOrInvalidInstallationFilesAsync("hash-only-assets");
        Assert.Contains(assetPath, missing);
        Assert.Equal(1, await download.VerifyAndRepairAsync("hash-only-assets"));
        Assert.Equal(assetBytes, await File.ReadAllBytesAsync(assetPath));
        Assert.Empty(await download.FindMissingOrInvalidInstallationFilesAsync("hash-only-assets"));
    }

    [Fact]
    public async Task Install_rejects_hash_only_asset_when_downloaded_bytes_do_not_match_sha1()
    {
        byte[] clientBytes = Encoding.UTF8.GetBytes("mismatch client jar bytes");
        byte[] expectedAsset = Encoding.UTF8.GetBytes("expected asset payload");
        byte[] wrongAsset = Encoding.UTF8.GetBytes("tampered asset payload");
        string assetSha1 = Convert.ToHexStringLower(SHA1.HashData(expectedAsset));
        byte[] indexBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            objects = new Dictionary<string, object>
            {
                ["sounds/corrupt.ogg"] = new { hash = assetSha1 },
            },
        }));
        (byte[] metadataBytes, string clientUrl, string indexUrl) =
            InstallMetadata("hash-only-corrupt", clientBytes, indexBytes);

        UseHttp(request =>
        {
            string full = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (full == clientUrl) return ByteResponse(clientBytes);
            if (full == indexUrl) return ByteResponse(indexBytes);
            if ((request.RequestUri?.AbsolutePath ?? string.Empty).EndsWith("/" + assetSha1, StringComparison.Ordinal))
                return ByteResponse(wrongAsset);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("hash-only-corrupt", metadataBytes));
        Assert.Contains("下载失败", error.Message);
        // 无 size 时不再拿临时文件长度做判断，而是由下载器按 SHA-1 校验失败并丢弃半成品。
        Assert.Contains("下载文件校验失败", error.ToString());
        Assert.DoesNotContain("下载文件大小不匹配", error.ToString());

        string assetPath = Path.Combine(_root, "assets", "objects", assetSha1[..2], assetSha1);
        Assert.False(File.Exists(assetPath));
        Assert.Empty(Directory.GetFiles(_root, "*.mofu-download", SearchOption.AllDirectories));
    }

    [Fact]
    public async Task Install_rejects_asset_download_when_explicit_size_mismatches_payload()
    {
        byte[] clientBytes = Encoding.UTF8.GetBytes("sized client jar bytes");
        byte[] assetBytes = Encoding.UTF8.GetBytes("sized asset payload");
        string assetSha1 = Convert.ToHexStringLower(SHA1.HashData(assetBytes));
        byte[] indexBytes = Encoding.UTF8.GetBytes(JsonSerializer.Serialize(new
        {
            objects = new Dictionary<string, object>
            {
                // SHA-1 与真实内容一致，但显式 size 比实际字节数大：必须按长度不匹配拒绝。
                ["sounds/sized.ogg"] = new { hash = assetSha1, size = assetBytes.Length + 8 },
            },
        }));
        (byte[] metadataBytes, string clientUrl, string indexUrl) =
            InstallMetadata("sized-mismatch", clientBytes, indexBytes);

        UseHttp(request =>
        {
            string full = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (full == clientUrl) return ByteResponse(clientBytes);
            if (full == indexUrl) return ByteResponse(indexBytes);
            if ((request.RequestUri?.AbsolutePath ?? string.Empty).EndsWith("/" + assetSha1, StringComparison.Ordinal))
                return ByteResponse(assetBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        });

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync("sized-mismatch", metadataBytes));
        Assert.Contains("下载失败：sounds/sized.ogg", error.Message);
        Assert.Contains("大小不匹配", error.ToString());

        string assetPath = Path.Combine(_root, "assets", "objects", assetSha1[..2], assetSha1);
        Assert.False(File.Exists(assetPath));
    }

    [Fact]
    public async Task Install_does_not_publish_version_json_when_final_verification_fails()
    {
        const string version = "final-check";
        const string clientUrl = "https://piston-data.mojang.com/v1/objects/aa/final-check.jar";
        byte[] clientBytes = Encoding.UTF8.GetBytes("client jar bytes");
        byte[] metadata = JsonSerializer.SerializeToUtf8Bytes(new
        {
            id = version,
            mainClass = "net.minecraft.client.main.Main",
            downloads = new
            {
                client = new { url = clientUrl, size = clientBytes.Length },
            },
        });
        UseHttp(request => request.RequestUri?.AbsoluteUri == clientUrl
            ? ByteResponse(clientBytes)
            : new HttpResponseMessage(HttpStatusCode.NotFound));
        string directory = Path.Combine(_root, "versions", version);
        var progress = new InlineProgress<MinecraftInstallProgress>(state =>
        {
            if (state.StageIndex == 7)
            {
                File.Delete(Path.Combine(directory, version + ".jar"));
            }
        });

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            new MinecraftDownload(_root).InstallFromMetadataBytesAsync(version, metadata, progress));

        Assert.Contains("文件自检未通过", error.Message);
        Assert.False(File.Exists(Path.Combine(directory, version + ".json")));
    }

    [Fact]
    public async Task Install_merges_inherited_arguments_parent_then_child()
    {
        byte[] clientBytes = Encoding.UTF8.GetBytes("inherited client jar bytes");
        string clientSha1 = Convert.ToHexStringLower(SHA1.HashData(clientBytes));
        const string parentUrl = "https://piston-data.mojang.com/v1/objects/aa/inherited-parent.jar";
        string parentDirectory = Path.Combine(_root, "versions", "1.20.1");
        Directory.CreateDirectory(parentDirectory);
        string parentJson = JsonSerializer.Serialize(new
        {
            id = "1.20.1",
            mainClass = "net.minecraft.client.main.Main",
            arguments = new
            {
                game = new[] { "--username", "${auth_player_name}", "--gameDir", "${game_directory}" },
                jvm = new[] { "-Djava.library.path=${natives_directory}", "-cp", "${classpath}" },
            },
            downloads = new
            {
                client = new { url = parentUrl, sha1 = clientSha1, size = clientBytes.Length },
            },
            javaVersion = new { component = "custom-runtime", majorVersion = 21 },
            libraries = Array.Empty<object>(),
        });
        await File.WriteAllTextAsync(Path.Combine(parentDirectory, "1.20.1.json"), parentJson);

        byte[] childMetadata = Encoding.UTF8.GetBytes("""
        {
          "id": "child-loader",
          "inheritsFrom": "1.20.1",
          "mainClass": "net.fabricmc.loader.impl.launch.knot.KnotClient",
          "arguments": {
            "game": ["--child-game-arg"],
            "jvm": ["-Dloader.child=true"]
          },
          "libraries": []
        }
        """);

        UseHttp(request => request.RequestUri?.AbsoluteUri == parentUrl
            ? ByteResponse(clientBytes)
            : new HttpResponseMessage(HttpStatusCode.NotFound));

        await new MinecraftDownload(_root).InstallFromMetadataBytesAsync("child-loader", childMetadata);

        // 继承合并后写回的版本 JSON 必须保留父级（原版）参数，再追加子级（加载器）参数。
        string mergedPath = Path.Combine(_root, "versions", "child-loader", "child-loader.json");
        using JsonDocument merged = JsonDocument.Parse(await File.ReadAllBytesAsync(mergedPath));
        JsonElement root = merged.RootElement;
        Assert.Equal("net.fabricmc.loader.impl.launch.knot.KnotClient", root.GetProperty("mainClass").GetString());
        Assert.False(root.TryGetProperty("inheritsFrom", out _));
        Assert.Equal(21, root.GetProperty("javaVersion").GetProperty("majorVersion").GetInt32());
        var profile = await new MofuCore.Launch.VersionLoader().LoadAsync(_root, "child-loader");
        Assert.Equal(21, MofuCore.Launch.JavaCompatibility.GetMinimumJavaMajor(profile));

        string[] jvm = root.GetProperty("arguments").GetProperty("jvm")
            .EnumerateArray().Select(element => element.GetString() ?? string.Empty).ToArray();
        Assert.Equal(
            new[] { "-Djava.library.path=${natives_directory}", "-cp", "${classpath}", "-Dloader.child=true" },
            jvm);

        string[] game = root.GetProperty("arguments").GetProperty("game")
            .EnumerateArray().Select(element => element.GetString() ?? string.Empty).ToArray();
        Assert.Equal(
            new[] { "--username", "${auth_player_name}", "--gameDir", "${game_directory}", "--child-game-arg" },
            game);
    }

    private sealed class InlineProgress<T>(Action<T> report) : IProgress<T>
    {
        public void Report(T value) => report(value);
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

    private static (byte[] Metadata, string ClientUrl, string IndexUrl) InstallMetadata(
        string versionId, byte[] clientBytes, byte[] indexBytes)
    {
        string clientSha1 = Convert.ToHexStringLower(SHA1.HashData(clientBytes));
        string indexSha1 = Convert.ToHexStringLower(SHA1.HashData(indexBytes));
        string clientUrl = "https://piston-data.mojang.com/v1/objects/aa/" + versionId + "-client.jar";
        string indexUrl = "https://piston-meta.mojang.com/v1/packages/bb/" + versionId + "-index.json";
        string json = JsonSerializer.Serialize(new
        {
            id = versionId,
            mainClass = "net.minecraft.client.Main",
            libraries = Array.Empty<object>(),
            downloads = new
            {
                client = new { url = clientUrl, sha1 = clientSha1, size = clientBytes.Length },
            },
            assetIndex = new { id = versionId, url = indexUrl, sha1 = indexSha1, size = indexBytes.Length },
        });
        return (Encoding.UTF8.GetBytes(json), clientUrl, indexUrl);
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
