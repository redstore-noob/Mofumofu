using System.IO.Compression;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using MofuCore.Download;
using MofuCore.Download.CurseForge;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// CurseForge 整合包安装的网络契约测试：
/// 资源按 classId 路由到 mods / resourcepacks / shaderpacks（HMCL CurseCompletionTask 口径）、
/// 复用已存在文件前校验长度与 SHA 哈希、下载后按 API 哈希校验、无文件条目时允许无 API Key 安装。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class CurseForgeBundleInstallTests : IDisposable
{
    private const string ApiRoot = "https://api.curseforge.test/v1";
    private const string ApiKey = "test-api-key";
    private const string FileHost = "https://93.184.216.34/files/";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "curseforge-bundle-" + Guid.NewGuid().ToString("N"));

    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;

    public CurseForgeBundleInstallTests()
    {
        Directory.CreateDirectory(_root);
        _http = new HttpClient(_handler);
        FastDownloader.SetHttpForTests(_http);
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        _http.Dispose();
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch
        {
        }
    }

    [Fact]
    public async Task Install_routes_curseforge_files_by_class_id()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod jar payload");
        var resourcePackBytes = Encoding.UTF8.GetBytes("resource pack payload");
        var shaderPackBytes = Encoding.UTF8.GetBytes("shader pack payload");
        var dataPackBytes = Encoding.UTF8.GetBytes("data pack payload");
        var unknownBytes = Encoding.UTF8.GetBytes("unknown class payload");

        var files = new[]
        {
            new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes),
            new CurseForgeStubFile(101, 1011, 12, "example-resourcepack.zip", resourcePackBytes),
            new CurseForgeStubFile(102, 1021, 6552, "example-shaderpack.zip", shaderPackBytes),
            new CurseForgeStubFile(103, 1031, 6945, "example-datapack.zip", dataPackBytes),
            new CurseForgeStubFile(104, 1041, null, "unknown-class.jar", unknownBytes),
        };
        ConfigureApi(files);

        string packagePath = CreatePackage(files);
        string gameDirectory = Path.Combine(_root, "game");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            packagePath, gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(files.Length, result.DownloadedFiles);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(modBytes, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.Equal(resourcePackBytes, await File.ReadAllBytesAsync(
            Path.Combine(gameDirectory, "resourcepacks", "example-resourcepack.zip")));
        Assert.Equal(shaderPackBytes, await File.ReadAllBytesAsync(
            Path.Combine(gameDirectory, "shaderpacks", "example-shaderpack.zip")));
        // 6945（数据包）与 HMCL 一致落在 resourcepacks/。
        Assert.Equal(dataPackBytes, await File.ReadAllBytesAsync(
            Path.Combine(gameDirectory, "resourcepacks", "example-datapack.zip")));
        // 未知 classId 回退到 mods/，不丢文件。
        Assert.Equal(unknownBytes, await File.ReadAllBytesAsync(
            Path.Combine(gameDirectory, "mods", "unknown-class.jar")));
        Assert.False(Directory.Exists(Path.Combine(gameDirectory, "resourcepacks", "example-mod.jar")));
    }

    [Fact]
    public async Task Install_sends_api_key_on_every_curseforge_api_request()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod jar payload");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes) };
        ConfigureApi(files);

        await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), Path.Combine(_root, "game"), ApiKey, _http, ApiRoot);

        string[] apiRequests = _handler.Requests
            .Where(request => request.Uri.AbsoluteUri.StartsWith(ApiRoot, StringComparison.Ordinal))
            .Select(request => request.Uri.AbsolutePath)
            .ToArray();
        // 文件详情 + 资源详情（classId）至少各一次；downloadUrl 已在详情里给出时不再请求 download-url。
        Assert.Contains("/v1/mods/100/files/1001", apiRequests);
        Assert.Contains("/v1/mods/100", apiRequests);
        Assert.All(_handler.Requests.Where(request => request.Uri.AbsoluteUri.StartsWith(ApiRoot, StringComparison.Ordinal)),
            request => Assert.Equal(ApiKey, request.ApiKey));
    }

    [Fact]
    public async Task Install_reuses_existing_mod_when_size_and_sha1_match()
    {
        var modBytes = Encoding.UTF8.GetBytes("already installed mod payload");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes) };
        ConfigureApi(files);

        string gameDirectory = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "mods"));
        string target = Path.Combine(gameDirectory, "mods", "example-mod.jar");
        await File.WriteAllBytesAsync(target, modBytes);

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.ReusedFiles);
        Assert.Equal(0, result.DownloadedFiles);
        // 校验通过时不得访问文件 CDN。
        Assert.DoesNotContain(_handler.Requests, request => request.Uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.Equal(modBytes, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task Install_redownloads_existing_mod_when_content_hash_is_stale()
    {
        var expectedBytes = Encoding.UTF8.GetBytes("fresh mod payload from cdn");
        var staleBytes = Encoding.UTF8.GetBytes("stale mod payload from cdn"); // 与期望长度相同但内容不同
        Assert.Equal(expectedBytes.Length, staleBytes.Length);
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", expectedBytes) };
        ConfigureApi(files);

        string gameDirectory = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "mods"));
        string target = Path.Combine(gameDirectory, "mods", "example-mod.jar");
        await File.WriteAllBytesAsync(target, staleBytes);

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(target));
        Assert.Empty(Directory.GetFiles(Path.Combine(gameDirectory, "mods"), "*.mofu-download*"));
    }

    [Fact]
    public async Task Install_redownloads_existing_mod_when_size_is_stale()
    {
        var expectedBytes = Encoding.UTF8.GetBytes("fresh mod payload from cdn");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", expectedBytes) };
        ConfigureApi(files);

        string gameDirectory = Path.Combine(_root, "game");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "mods"));
        string target = Path.Combine(gameDirectory, "mods", "example-mod.jar");
        await File.WriteAllBytesAsync(target, Encoding.UTF8.GetBytes("bad"));

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(target));
    }

    [Fact]
    public async Task Install_reports_error_and_keeps_no_target_when_download_fails_metadata_hash()
    {
        var servedBytes = Encoding.UTF8.GetBytes("tampered payload served by cdn");
        var expectedBytes = Encoding.UTF8.GetBytes("payload described by curseforge api");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "tampered.jar", expectedBytes) };
        ConfigureApi(files, servedOverride: servedBytes);

        string gameDirectory = Path.Combine(_root, "game");
        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        string error = Assert.Single(result.Errors);
        Assert.Contains("100 / 文件 1001", error);
        Assert.Contains("下载失败", error);
        Assert.Equal(0, result.DownloadedFiles);
        string modsDirectory = Path.Combine(gameDirectory, "mods");
        Assert.False(File.Exists(Path.Combine(modsDirectory, "tampered.jar")));
        if (Directory.Exists(modsDirectory))
        {
            Assert.Empty(Directory.GetFiles(modsDirectory, "*.mofu-download*"));
        }
    }

    [Fact]
    public async Task Install_allows_keyless_overrides_only_package_without_touching_api()
    {
        var files = Array.Empty<CurseForgeStubFile>();
        ConfigureApi(files);

        string packagePath = CreatePackage(files, new Dictionary<string, byte[]>
        {
            ["config/example.cfg"] = Encoding.UTF8.GetBytes("enabled=true"),
        });
        string gameDirectory = Path.Combine(_root, "game-keyless");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            packagePath, gameDirectory, apiKey: "", _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.Equal("enabled=true", await File.ReadAllTextAsync(Path.Combine(gameDirectory, "config", "example.cfg")));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Install_rejects_keyless_package_with_files_before_creating_game_directory()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod jar payload");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes) };
        string packagePath = CreatePackage(files, new Dictionary<string, byte[]>
        {
            ["config/example.cfg"] = Encoding.UTF8.GetBytes("enabled=true"),
        });
        string gameDirectory = Path.Combine(_root, "game-keyless-with-files");

        InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
            CurseForgeBundleInstall.InstallForTestsAsync(
                packagePath, gameDirectory, apiKey: "", _http, ApiRoot));

        Assert.Contains("API Key", error.Message);
        Assert.False(Directory.Exists(gameDirectory));
        Assert.Empty(_handler.Requests);
    }

    [Fact]
    public async Task Install_uses_embedded_manifest_metadata_and_writes_completed_manifest()
    {
        var modBytes = Encoding.UTF8.GetBytes("embedded metadata mod payload");
        var files = new[]
        {
            new CurseForgeStubFile(100, 1001, 6, "embedded-mod.jar", modBytes)
            {
                EmbeddedFileName = "embedded-mod.jar",
                EmbeddedUrl = FileHost + "embedded-mod.jar",
                EmbeddedHashes = new Dictionary<string, string?>
                {
                    ["sha1"] = Sha1(modBytes),
                    ["sha256"] = Sha256(modBytes),
                    ["sha512"] = Sha512(modBytes),
                    ["md5"] = Md5(modBytes),
                },
            },
        };
        ConfigureApi(files);
        string packagePath = CreatePackage(files);
        string gameDirectory = Path.Combine(_root, "game-embedded");

        ModpackInstallResult first = await CurseForgeBundleInstall.InstallForTestsAsync(
            packagePath, gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(first.Errors);
        Assert.Equal(1, first.DownloadedFiles);
        Assert.Equal(0, first.ReusedFiles);
        Assert.Equal(modBytes, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "embedded-mod.jar")));
        // 内嵌 fileName + url 完整时不应调用文件详情接口，但 classId 仍需向 API 查询。
        Assert.DoesNotContain(_handler.Requests, request => request.Uri.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal));
        Assert.Contains(_handler.Requests, request => request.Uri.AbsolutePath == "/v1/mods/100");

        // 与 HMCL CurseCompletionTask 对齐：解析完成的元数据写回实例根目录 manifest.json（写入暂存区并随事务提交）。
        string manifestPath = Path.Combine(gameDirectory, "manifest.json");
        Assert.True(File.Exists(manifestPath));
        using (JsonDocument document = JsonDocument.Parse(await File.ReadAllTextAsync(manifestPath)))
        {
            JsonElement written = Assert.Single(document.RootElement.GetProperty("files").EnumerateArray());
            Assert.Equal("embedded-mod.jar", written.GetProperty("fileName").GetString());
            Assert.Equal(FileHost + "embedded-mod.jar", written.GetProperty("url").GetString());
            Assert.False(written.TryGetProperty("downloadUrl", out _));
            Assert.Equal(100, written.GetProperty("projectID").GetInt32());
            Assert.Equal(1001, written.GetProperty("fileID").GetInt32());
            JsonElement hashes = written.GetProperty("hashes");
            Assert.Equal(Sha1(modBytes), hashes.GetProperty("sha1").GetString());
            Assert.Equal(Sha256(modBytes), hashes.GetProperty("sha256").GetString());
            Assert.Equal(Sha512(modBytes), hashes.GetProperty("sha512").GetString());
            Assert.Equal(Md5(modBytes), hashes.GetProperty("md5").GetString());
        }

        // 再次安装：内嵌元数据已完整，不请求文件详情，已有文件经哈希校验后直接复用，不访问 CDN。
        int requestCountBeforeSecondInstall = _handler.Requests.Count;
        ModpackInstallResult second = await CurseForgeBundleInstall.InstallForTestsAsync(
            packagePath, gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(second.Errors);
        Assert.Equal(0, second.DownloadedFiles);
        Assert.Equal(1, second.ReusedFiles);
        (Uri Uri, string? ApiKey)[] newRequests = _handler.Requests.Skip(requestCountBeforeSecondInstall).ToArray();
        Assert.DoesNotContain(newRequests, request =>
            request.Uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal) ||
            request.Uri.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal));
        Assert.Contains(newRequests, request => request.Uri.AbsolutePath == "/v1/mods/100");
    }

    [Fact]
    public async Task Install_queries_file_info_when_embedded_manifest_metadata_is_incomplete()
    {
        var modBytes = Encoding.UTF8.GetBytes("api-resolved mod payload");
        var files = new[]
        {
            new CurseForgeStubFile(100, 1001, 6, "api-name.jar", modBytes)
            {
                // 只有 fileName，没有 URL：不满足内嵌完整条件，必须查询文件详情接口补全。
                EmbeddedFileName = "embedded-name.jar",
                EmbeddedHashes = new Dictionary<string, string?> { ["sha256"] = Sha256(modBytes) },
            },
        };
        ConfigureApi(files);
        string gameDirectory = Path.Combine(_root, "game-incomplete");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Contains(_handler.Requests, request => request.Uri.AbsolutePath == "/v1/mods/100/files/1001");
        Assert.Equal(modBytes, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "api-name.jar")));
        using JsonDocument document = JsonDocument.Parse(
            await File.ReadAllTextAsync(Path.Combine(gameDirectory, "manifest.json")));
        JsonElement written = Assert.Single(document.RootElement.GetProperty("files").EnumerateArray());
        Assert.Equal("api-name.jar", written.GetProperty("fileName").GetString());
        Assert.Equal(FileHost + "api-name.jar", written.GetProperty("url").GetString());
    }

    [Fact]
    public async Task Install_redownloads_existing_mod_when_embedded_sha256_is_stale()
    {
        var expectedBytes = Encoding.UTF8.GetBytes("fresh embedded payload");
        var staleBytes = Encoding.UTF8.GetBytes("stale embedded payload"); // 长度相同、内容不同
        Assert.Equal(expectedBytes.Length, staleBytes.Length);
        var files = new[]
        {
            new CurseForgeStubFile(100, 1001, 6, "embedded-mod.jar", expectedBytes)
            {
                EmbeddedFileName = "embedded-mod.jar",
                EmbeddedUrl = FileHost + "embedded-mod.jar",
                EmbeddedHashes = new Dictionary<string, string?> { ["sha256"] = Sha256(expectedBytes) },
            },
        };
        ConfigureApi(files);
        string gameDirectory = Path.Combine(_root, "game-embedded-stale");
        Directory.CreateDirectory(Path.Combine(gameDirectory, "mods"));
        string target = Path.Combine(gameDirectory, "mods", "embedded-mod.jar");
        await File.WriteAllBytesAsync(target, staleBytes);

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(0, result.ReusedFiles);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(expectedBytes, await File.ReadAllBytesAsync(target));
        Assert.DoesNotContain(_handler.Requests, request => request.Uri.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal));
    }

    [Fact]
    public async Task Install_reports_md5_error_and_rolls_back_when_embedded_md5_is_wrong()
    {
        var modBytes = Encoding.UTF8.GetBytes("embedded md5 mismatch payload");
        var files = new[]
        {
            new CurseForgeStubFile(100, 1001, 6, "embedded-mod.jar", modBytes)
            {
                EmbeddedFileName = "embedded-mod.jar",
                EmbeddedUrl = FileHost + "embedded-mod.jar",
                EmbeddedHashes = new Dictionary<string, string?>
                {
                    ["sha1"] = Sha1(modBytes),
                    ["md5"] = new string('0', 32),
                },
            },
        };
        ConfigureApi(files);
        string gameDirectory = Path.Combine(_root, "game-embedded-md5");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        string error = Assert.Single(result.Errors);
        Assert.Contains("MD5 校验失败", error);
        Assert.Equal(0, result.DownloadedFiles);
        // SHA-1 已通过并由 CDN 返回内容，MD5 复核失败后临时文件与暂存内容都必须回滚。
        Assert.Contains(_handler.Requests, request => request.Uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "mods", "embedded-mod.jar")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "manifest.json")));
    }

    [Fact]
    public async Task Install_retries_rate_limited_and_transient_metadata_failures()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod payload behind transient API failures");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "recovered-mod.jar", modBytes) };
        ConfigureApi(files);
        var original = _handler.Responder!;
        int fileInfoCalls = 0;
        int classCalls = 0;
        _handler.Responder = request =>
        {
            string path = request.RequestUri!.AbsolutePath;
            if (path.EndsWith("/files/1001", StringComparison.Ordinal))
            {
                int call = Interlocked.Increment(ref fileInfoCalls);
                if (call == 1) return Json(HttpStatusCode.TooManyRequests, new { });
                if (call == 2) return Json(HttpStatusCode.ServiceUnavailable, new { });
            }
            else if (path == "/v1/mods/100")
            {
                if (Interlocked.Increment(ref classCalls) == 1)
                    return Json(HttpStatusCode.BadGateway, new { });
            }

            return original(request);
        };
        string gameDirectory = Path.Combine(_root, "game-retry-success");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.DoesNotContain(result.Warnings, warning => warning.Contains("无法获取可用的下载地址", StringComparison.Ordinal));
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(3, fileInfoCalls);
        Assert.Equal(2, classCalls);
        Assert.Equal(modBytes, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "recovered-mod.jar")));
        Assert.Equal(3, _handler.Requests.Count(request =>
            request.Uri.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal)));
        Assert.All(_handler.Requests.Where(request =>
                request.Uri.AbsoluteUri.StartsWith(ApiRoot, StringComparison.Ordinal)),
            request => Assert.Equal(ApiKey, request.ApiKey));
    }

    [Fact]
    public async Task Install_retries_corrupt_metadata_json_before_downloading()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod payload behind corrupt JSON");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "json-recovered.jar", modBytes) };
        ConfigureApi(files);
        var original = _handler.Responder!;
        int fileInfoCalls = 0;
        _handler.Responder = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal) &&
                Interlocked.Increment(ref fileInfoCalls) == 1)
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"data\": [truncated", Encoding.UTF8, "application/json"),
                };
            }

            return original(request);
        };
        string gameDirectory = Path.Combine(_root, "game-retry-json");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(2, fileInfoCalls);
        Assert.Equal(modBytes, await File.ReadAllBytesAsync(Path.Combine(gameDirectory, "mods", "json-recovered.jar")));
        Assert.True(File.Exists(Path.Combine(gameDirectory, "manifest.json")));
    }

    [Fact]
    public async Task Install_rolls_back_when_transient_metadata_failure_persists()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod payload that must not commit");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes) };
        ConfigureApi(files);
        var original = _handler.Responder!;
        int fileInfoCalls = 0;
        _handler.Responder = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref fileInfoCalls);
                return Json(HttpStatusCode.ServiceUnavailable, new { });
            }

            return original(request);
        };
        string gameDirectory = Path.Combine(_root, "game-retry-exhausted");
        string packagePath = CreatePackage(files, new Dictionary<string, byte[]>
        {
            ["config/example.cfg"] = Encoding.UTF8.GetBytes("enabled=true"),
        });

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            packagePath, gameDirectory, ApiKey, _http, ApiRoot);

        string error = Assert.Single(result.Errors);
        Assert.Contains("503", error);
        Assert.Contains("共尝试 3 次", error);
        Assert.Equal(3, fileInfoCalls);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.DoesNotContain(_handler.Requests, request =>
            request.Uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "config", "example.cfg")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "manifest.json")));
    }

    [Fact]
    public async Task Install_rolls_back_when_metadata_requests_keep_timing_out()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod payload behind timeouts");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes) };
        ConfigureApi(files);
        var original = _handler.Responder!;
        int fileInfoCalls = 0;
        _handler.Responder = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref fileInfoCalls);
                throw new TaskCanceledException("simulated HTTP client timeout");
            }

            return original(request);
        };
        string gameDirectory = Path.Combine(_root, "game-retry-timeout");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        string error = Assert.Single(result.Errors);
        Assert.Contains("请求超时", error);
        Assert.Contains("共尝试 3 次", error);
        Assert.Equal(3, fileInfoCalls);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.DoesNotContain(_handler.Requests, request =>
            request.Uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "manifest.json")));
    }

    [Fact]
    public async Task Install_fails_without_retrying_when_metadata_access_is_forbidden()
    {
        var modBytes = Encoding.UTF8.GetBytes("mod payload behind forbidden API");
        var files = new[] { new CurseForgeStubFile(100, 1001, 6, "example-mod.jar", modBytes) };
        ConfigureApi(files);
        var original = _handler.Responder!;
        int fileInfoCalls = 0;
        _handler.Responder = request =>
        {
            if (request.RequestUri!.AbsolutePath.EndsWith("/files/1001", StringComparison.Ordinal))
            {
                Interlocked.Increment(ref fileInfoCalls);
                return Json(HttpStatusCode.Forbidden, new { });
            }

            return original(request);
        };
        string gameDirectory = Path.Combine(_root, "game-api-forbidden");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            CreatePackage(files), gameDirectory, ApiKey, _http, ApiRoot);

        string error = Assert.Single(result.Errors);
        Assert.Contains("403", error);
        Assert.DoesNotContain("共尝试", error);
        Assert.Equal(1, fileInfoCalls);
        Assert.Equal(0, result.DownloadedFiles);
        Assert.False(File.Exists(Path.Combine(gameDirectory, "mods", "example-mod.jar")));
        Assert.False(File.Exists(Path.Combine(gameDirectory, "manifest.json")));
    }

    // ---- helpers ----

    private sealed record CurseForgeStubFile(int ModId, int FileId, int? ClassId, string FileName, byte[] Content)
    {
        public string DownloadUrl => FileHost + FileName;
        public string? EmbeddedFileName { get; init; }
        public string? EmbeddedUrl { get; init; }
        public Dictionary<string, string?>? EmbeddedHashes { get; init; }
    }

    private void ConfigureApi(IReadOnlyList<CurseForgeStubFile> files, byte[]? servedOverride = null)
    {
        Dictionary<int, CurseForgeStubFile> byMod = files.ToDictionary(file => file.ModId);
        Dictionary<(int ModId, int FileId), CurseForgeStubFile> byFile = files.ToDictionary(file => (file.ModId, file.FileId));

        _handler.Responder = request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal))
            {
                string name = uri.AbsolutePath.TrimStart('/');
                CurseForgeStubFile? served = files.FirstOrDefault(file =>
                    string.Equals("files/" + file.FileName, name, StringComparison.Ordinal));
                if (served is null) return Json(HttpStatusCode.NotFound, new { });
                return Bytes(servedOverride ?? served.Content);
            }

            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            // /v1/mods/{modId}/files/{fileId}
            if (segments.Length == 5 && segments[1] == "mods" && segments[3] == "files" &&
                int.TryParse(segments[2], out int modId) && int.TryParse(segments[4], out int fileId) &&
                byFile.TryGetValue((modId, fileId), out CurseForgeStubFile? file))
            {
                return Json(HttpStatusCode.OK, new
                {
                    data = new
                    {
                        id = file.FileId,
                        modId = file.ModId,
                        fileName = file.FileName,
                        fileLength = file.Content.Length,
                        downloadUrl = file.DownloadUrl,
                        hashes = new[]
                        {
                            new { value = Sha1(file.Content), algo = 1 },
                            new { value = Md5(file.Content), algo = 2 },
                        },
                    },
                });
            }

            // /v1/mods/{modId}
            if (segments.Length == 3 && segments[1] == "mods" && int.TryParse(segments[2], out int modId2) &&
                byMod.TryGetValue(modId2, out CurseForgeStubFile? mod))
            {
                if (mod.ClassId is null) return Json(HttpStatusCode.NotFound, new { });
                return Json(HttpStatusCode.OK, new { data = new { id = mod.ModId, classId = mod.ClassId.Value } });
            }

            return Json(HttpStatusCode.NotFound, new { });
        };
    }

    private string CreatePackage(IReadOnlyList<CurseForgeStubFile> files, Dictionary<string, byte[]>? overrides = null)
    {
        string packagesDirectory = Path.Combine(_root, "packages");
        Directory.CreateDirectory(packagesDirectory);
        string packagePath = Path.Combine(packagesDirectory, Guid.NewGuid().ToString("N") + ".zip");

        var manifest = new
        {
            manifestType = "minecraftModpack",
            manifestVersion = 1,
            name = "Test Pack",
            version = "1.0.0",
            author = "tests",
            files = files.Select(file =>
            {
                var entry = new Dictionary<string, object?>
                {
                    ["projectID"] = file.ModId,
                    ["fileID"] = file.FileId,
                    ["required"] = true,
                };
                if (file.EmbeddedFileName is not null) entry["fileName"] = file.EmbeddedFileName;
                if (file.EmbeddedUrl is not null) entry["url"] = file.EmbeddedUrl;
                if (file.EmbeddedHashes is not null) entry["hashes"] = file.EmbeddedHashes;
                return entry;
            }).ToArray(),
            overrides = "overrides",
        };

        using FileStream stream = new(packagePath, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        WriteEntry(archive, "manifest.json", JsonSerializer.SerializeToUtf8Bytes(manifest));
        if (overrides is not null)
        {
            foreach ((string path, byte[] content) in overrides)
            {
                WriteEntry(archive, "overrides/" + path, content);
            }
        }

        return packagePath;
    }

    private static void WriteEntry(ZipArchive archive, string name, byte[] content)
    {
        ZipArchiveEntry entry = archive.CreateEntry(name);
        using Stream entryStream = entry.Open();
        entryStream.Write(content);
    }

    private static string Sha1(byte[] content) => Convert.ToHexStringLower(SHA1.HashData(content));

    private static string Sha256(byte[] content) => Convert.ToHexStringLower(SHA256.HashData(content));

    private static string Sha512(byte[] content) => Convert.ToHexStringLower(SHA512.HashData(content));

    private static string Md5(byte[] content) => Convert.ToHexStringLower(MD5.HashData(content));

    private static HttpResponseMessage Json(HttpStatusCode status, object payload) => new(status)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Bytes(byte[] payload) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(payload),
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        private readonly object _gate = new();

        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

        public List<(Uri Uri, string? ApiKey)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? apiKey = request.Headers.TryGetValues("x-api-key", out IEnumerable<string>? values)
                ? values.FirstOrDefault()
                : null;
            lock (_gate)
            {
                Requests.Add((request.RequestUri!, apiKey));
            }

            return Task.FromResult(Responder?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
        }
    }
}
