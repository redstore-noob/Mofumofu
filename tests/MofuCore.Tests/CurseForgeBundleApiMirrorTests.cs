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

/// <summary>整合包安装的 CurseForge 元数据也使用同一 API 镜像策略，且仅在真实官方根上启用；下载仍走已校验的 CDN 候选。</summary>
[Collection("ResourceApi")]
public sealed class CurseForgeBundleApiMirrorTests : IDisposable
{
    private const string OfficialRoot = "https://api.curseforge.com/v1";
    private const string MirrorRoot = "https://mirror.test/curseforge/v1";
    private const string FileHost = "https://93.184.216.34/files/";
    private const string ApiKey = "test-secret-key";
    private const string FileName = "mirror-mod.jar";
    private readonly string _root = Path.Combine(AppContext.BaseDirectory, "test-data", "curseforge-api-mirror-" + Guid.NewGuid().ToString("N"));
    private readonly RecordingHandler _handler = new();
    private readonly HttpClient _http;
    private readonly byte[] _payload = Encoding.UTF8.GetBytes("verified mod payload through mirror metadata");

    public CurseForgeBundleApiMirrorTests()
    {
        Directory.CreateDirectory(_root);
        _http = new HttpClient(_handler);
        FastDownloader.SetHttpForTests(_http);
        ModrinthApiClient.SetEndpoints("https://api.modrinth.test/v2", "https://mirror.test/modrinth/v2");
    }

    public void Dispose()
    {
        FastDownloader.SetHttpForTests(null);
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
    public async Task Official_outage_recovers_mod_metadata_from_mirror_and_routes_class_id_with_api_key()
    {
        _handler.Responder = request => IsOfficialApi(request) ? Empty(HttpStatusCode.ServiceUnavailable)
            : IsMirrorApi(request) ? ApiResponse(request)
            : IsFile(request) ? Bytes()
            : Empty(HttpStatusCode.NotFound);
        string game = Path.Combine(_root, "game-official-outage");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(Package(), game, ApiKey, _http, OfficialRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(_payload, await File.ReadAllBytesAsync(Path.Combine(game, "mods", FileName)));
        string officialFile = OfficialRoot + "/mods/100/files/1001";
        string mirrorFile = MirrorRoot + "/mods/100/files/1001";
        string mirrorMod = MirrorRoot + "/mods/100";
        Assert.Equal([officialFile, officialFile, officialFile, mirrorFile, mirrorMod], ApiRequests().Select(call => call.Url));
        Assert.All(ApiRequests(), call => Assert.Equal(ApiKey, call.ApiKey));
        Assert.Contains(_handler.Requests, call => call.Url == FileHost + FileName && call.ApiKey is null);
        Assert.True(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Mirror_preferred_404_is_not_treated_as_missing_and_official_is_used()
    {
        ModrinthApiClient.SetMirrorPolicy(true, true);
        _handler.Responder = request => IsOfficialApi(request) ? ApiResponse(request)
            : IsMirrorApi(request) ? Empty(HttpStatusCode.NotFound)
            : IsFile(request) ? Bytes()
            : Empty(HttpStatusCode.NotFound);
        string game = Path.Combine(_root, "game-mirror-404");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(Package(), game, ApiKey, _http, OfficialRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(_payload, await File.ReadAllBytesAsync(Path.Combine(game, "mods", FileName)));
        Assert.Equal([MirrorRoot + "/mods/100/files/1001", OfficialRoot + "/mods/100/files/1001", OfficialRoot + "/mods/100"], ApiRequests().Select(call => call.Url));
        Assert.All(ApiRequests(), call => Assert.Equal(ApiKey, call.ApiKey));
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Mirror_preferred_corrupt_metadata_falls_back_to_official_after_bounded_retries()
    {
        ModrinthApiClient.SetMirrorPolicy(true, true);
        _handler.Responder = request => IsOfficialApi(request) ? ApiResponse(request)
            : IsMirrorApi(request) ? RawJson("<html>not-json</html>")
            : IsFile(request) ? Bytes()
            : Empty(HttpStatusCode.NotFound);
        string game = Path.Combine(_root, "game-mirror-corrupt");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(Package(), game, ApiKey, _http, OfficialRoot);

        Assert.Empty(result.Errors);
        Assert.Equal(_payload, await File.ReadAllBytesAsync(Path.Combine(game, "mods", FileName)));
        string mirrorFile = MirrorRoot + "/mods/100/files/1001";
        Assert.Equal([mirrorFile, mirrorFile, mirrorFile, OfficialRoot + "/mods/100/files/1001", OfficialRoot + "/mods/100"], ApiRequests().Select(call => call.Url));
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Disabled_mirror_keeps_metadata_on_official_and_rolls_back_when_official_stays_unavailable()
    {
        ModrinthApiClient.SetMirrorPolicy(false, false);
        _handler.Responder = request => IsOfficialApi(request) ? Empty(HttpStatusCode.ServiceUnavailable)
            : IsMirrorApi(request) ? ApiResponse(request)
            : IsFile(request) ? Bytes()
            : Empty(HttpStatusCode.NotFound);
        string game = Path.Combine(_root, "game-disabled");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(Package(), game, ApiKey, _http, OfficialRoot);

        Assert.NotEmpty(result.Errors);
        Assert.Contains("503", string.Join(" ", result.Errors));
        Assert.Equal(0, result.DownloadedFiles);
        Assert.False(File.Exists(Path.Combine(game, "mods", FileName)));
        string officialFile = OfficialRoot + "/mods/100/files/1001";
        Assert.Equal([officialFile, officialFile, officialFile], ApiRequests().Select(call => call.Url));
        Assert.DoesNotContain(_handler.Requests, call => call.Url.StartsWith(MirrorRoot, StringComparison.Ordinal));
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    [Fact]
    public async Task Mirror_business_failure_never_masks_the_official_transient_error_or_commits_partial_pack()
    {
        _handler.Responder = request => IsOfficialApi(request) ? Empty(HttpStatusCode.ServiceUnavailable)
            : IsMirrorApi(request) ? Empty(HttpStatusCode.Forbidden)
            : IsFile(request) ? Bytes()
            : Empty(HttpStatusCode.NotFound);
        string game = Path.Combine(_root, "game-both-fail");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(Package(), game, ApiKey, _http, OfficialRoot);

        Assert.NotEmpty(result.Errors);
        Assert.Contains("503", string.Join(" ", result.Errors));
        Assert.DoesNotContain("403", string.Join(" ", result.Errors));
        Assert.False(File.Exists(Path.Combine(game, "mods", FileName)));
        string officialFile = OfficialRoot + "/mods/100/files/1001";
        Assert.Equal([officialFile, officialFile, officialFile, MirrorRoot + "/mods/100/files/1001"], ApiRequests().Select(call => call.Url));
        Assert.False(ModrinthResourceSearch.MirrorPreferred);
    }

    private List<(string Url, string? ApiKey)> ApiRequests()
        => _handler.Requests.Where(call => IsApiUrl(call.Url)).ToList();

    private static bool IsApiUrl(string url) => url.StartsWith(OfficialRoot + "/", StringComparison.Ordinal) || url.StartsWith(MirrorRoot + "/", StringComparison.Ordinal);
    private static bool IsOfficialApi(HttpRequestMessage request) => request.RequestUri!.ToString().StartsWith(OfficialRoot + "/", StringComparison.Ordinal);
    private static bool IsMirrorApi(HttpRequestMessage request) => request.RequestUri!.ToString().StartsWith(MirrorRoot + "/", StringComparison.Ordinal);
    private static bool IsFile(HttpRequestMessage request) => request.RequestUri!.ToString() == FileHost + FileName;

    private HttpResponseMessage ApiResponse(HttpRequestMessage request)
    {
        string url = request.RequestUri!.ToString();
        if (url.EndsWith("/mods/100/files/1001", StringComparison.Ordinal))
        {
            return Json(new
            {
                data = new
                {
                    id = 1001,
                    modId = 100,
                    fileName = FileName,
                    fileLength = _payload.Length,
                    downloadUrl = FileHost + FileName,
                    hashes = new[] { new { value = Convert.ToHexStringLower(SHA1.HashData(_payload)), algo = 1 } },
                },
            });
        }
        if (url.EndsWith("/mods/100", StringComparison.Ordinal)) return Json(new { data = new { id = 100, classId = 6 } });
        return new HttpResponseMessage(HttpStatusCode.NotFound);
    }

    private HttpResponseMessage Bytes() => new(HttpStatusCode.OK) { Content = new ByteArrayContent(_payload) };
    private static HttpResponseMessage RawJson(string json) => new(HttpStatusCode.OK) { Content = new StringContent(json, Encoding.UTF8, "application/json") };
    private static HttpResponseMessage Empty(HttpStatusCode status) => new(status);
    private static HttpResponseMessage Json(object payload) => RawJson(JsonSerializer.Serialize(payload));

    private string Package()
    {
        string path = Path.Combine(_root, Guid.NewGuid().ToString("N") + ".zip");
        var manifest = new
        {
            manifestType = "minecraftModpack",
            manifestVersion = 1,
            name = "Mirror Metadata Test",
            version = "1.0.0",
            author = "tests",
            files = new[] { new { projectID = 100, fileID = 1001, required = true } },
            overrides = "overrides",
        };
        using FileStream stream = new(path, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("manifest.json");
        using Stream entryStream = entry.Open();
        entryStream.Write(JsonSerializer.SerializeToUtf8Bytes(manifest));
        return path;
    }

    private sealed class RecordingHandler : HttpMessageHandler
    {
        private readonly object _gate = new();
        public Func<HttpRequestMessage, HttpResponseMessage> Responder { get; set; } = _ => new HttpResponseMessage(HttpStatusCode.NotFound);
        public List<(string Url, string? ApiKey)> Requests { get; } = [];

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string? key = request.Headers.TryGetValues("x-api-key", out IEnumerable<string>? values) ? values.FirstOrDefault() : null;
            lock (_gate) Requests.Add((request.RequestUri!.ToString(), key));
            return Task.FromResult(Responder(request));
        }
    }
}
