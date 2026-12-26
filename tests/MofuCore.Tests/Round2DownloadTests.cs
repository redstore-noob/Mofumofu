using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download;
using MofuCore.Download.Modrinth;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第二轮下载深审回归：Modrinth 资源及其依赖下载时，不同项目可能给出相同文件名；
/// 必须为后下载的文件分配不冲突的落盘名，不能静默覆盖先前已下载的文件。
/// 离线：桩 HttpClient 同时充当 Modrinth API 与文件主机。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round2DownloadTests : IDisposable
{
    private const string ApiRoot = "https://api.modrinth.test/v2";
    private const string FileHost = "https://93.184.216.34/files/";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round2-download-" + Guid.NewGuid().ToString("N"));

    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;

    public Round2DownloadTests()
    {
        Directory.CreateDirectory(_root);
        _http = new HttpClient(_handler);
        ModrinthApiClient.SetEndpoints(ApiRoot, null);
        ModrinthApiClient.SetHttpForTests(_http);
        FastDownloader.SetHttpForTests(_http);
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
        ModrinthApiClient.SetHttpForTests(null);
        ModrinthApiClient.ResetEndpoints();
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
    public async Task DownloadWithDependencies_keeps_root_and_dependency_files_when_names_collide()
    {
        byte[] rootBytes = Encoding.UTF8.GetBytes("root mod payload -- must survive");
        byte[] dependencyBytes = Encoding.UTF8.GetBytes("dependency payload -- must not overwrite root");

        var rootVersion = new
        {
            id = "root-ver",
            project_id = "proj-root",
            name = "Root Mod",
            version_number = "1.0.0",
            game_versions = new[] { "1.21.1" },
            loaders = new[] { "fabric" },
            date_published = "2026-01-01T00:00:00Z",
            version_type = "release",
            files = new[]
            {
                new
                {
                    url = FileHost + "root.jar",
                    filename = "shared-name.jar",
                    size = rootBytes.Length,
                    primary = true,
                    hashes = new Dictionary<string, string> { ["sha1"] = Sha1(rootBytes) },
                },
            },
            dependencies = new[]
            {
                new { project_id = "proj-dep", version_id = "dep-ver", dependency_type = "required" },
            },
        };
        var dependencyVersion = new
        {
            id = "dep-ver",
            project_id = "proj-dep",
            name = "Dependency Mod",
            version_number = "2.0.0",
            game_versions = new[] { "1.21.1" },
            loaders = new[] { "fabric" },
            date_published = "2026-01-02T00:00:00Z",
            version_type = "release",
            files = new[]
            {
                new
                {
                    url = FileHost + "dep.jar",
                    filename = "shared-name.jar",
                    size = dependencyBytes.Length,
                    primary = true,
                    hashes = new Dictionary<string, string> { ["sha1"] = Sha1(dependencyBytes) },
                },
            },
            dependencies = Array.Empty<object>(),
        };

        _handler.Responder = request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            if (url == ApiRoot + "/version/root-ver") return Json(rootVersion);
            if (url == ApiRoot + "/version/dep-ver") return Json(dependencyVersion);
            if (url == FileHost + "root.jar") return Bytes(rootBytes);
            if (url == FileHost + "dep.jar") return Bytes(dependencyBytes);
            return new HttpResponseMessage(HttpStatusCode.NotFound);
        };

        string targetDirectory = Path.Combine(_root, "mods");
        Directory.CreateDirectory(targetDirectory);

        ModrinthDownloadResult result = await ModrinthResourceDownload.DownloadWithDependenciesAsync(
            "root-ver", targetDirectory, includeDependencies: true, gameVersion: "1.21.1", loader: "fabric");

        Assert.Equal(2, result.Files.Count);
        ModrinthDownloadedFile rootFile = Assert.Single(result.Files, file => file.ProjectId == "proj-root");
        ModrinthDownloadedFile dependencyFile = Assert.Single(result.Files, file => file.ProjectId == "proj-dep");

        // 两个项目都叫 shared-name.jar：落盘路径必须互不相同，且各自内容完整保留。
        Assert.NotEqual(Path.GetFullPath(rootFile.FilePath), Path.GetFullPath(dependencyFile.FilePath), StringComparer.OrdinalIgnoreCase);
        Assert.True(File.Exists(rootFile.FilePath));
        Assert.True(File.Exists(dependencyFile.FilePath));
        Assert.Equal(rootBytes, await File.ReadAllBytesAsync(rootFile.FilePath));
        Assert.Equal(dependencyBytes, await File.ReadAllBytesAsync(dependencyFile.FilePath));
        Assert.NotEqual(rootFile.Filename, dependencyFile.Filename);
        Assert.EndsWith(".jar", rootFile.Filename, StringComparison.Ordinal);
        Assert.EndsWith(".jar", dependencyFile.Filename, StringComparison.Ordinal);
        Assert.Equal(2, Directory.GetFiles(targetDirectory).Length);
    }

    private static string Sha1(byte[] content) => Convert.ToHexStringLower(SHA1.HashData(content));

    private static HttpResponseMessage Json(object payload) => new(HttpStatusCode.OK)
    {
        Content = new StringContent(JsonSerializer.Serialize(payload), Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Bytes(byte[] payload) => new(HttpStatusCode.OK)
    {
        Content = new ByteArrayContent(payload),
    };

    private sealed class StubHandler : HttpMessageHandler
    {
        public Func<HttpRequestMessage, HttpResponseMessage>? Responder { get; set; }

        protected override Task<HttpResponseMessage> SendAsync(
            HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(Responder?.Invoke(request) ?? new HttpResponseMessage(HttpStatusCode.NotFound));
    }
}
