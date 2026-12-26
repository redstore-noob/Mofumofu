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
/// 第三轮 CurseForge 安装回归：清单里两个文件条目解析到同一目标路径（同名文件）时，
/// 不能并发写同一个暂存文件并都宣称下载成功；只允许一个条目占用该路径，其余条目告警跳过。
/// </summary>
[Collection("MinecraftDownloadSharedState")]
public sealed class Round3DownloadInstallTests : IDisposable
{
    private const string ApiRoot = "https://api.curseforge.test/v1";
    private const string ApiKey = "test-api-key";
    private const string FileHost = "https://93.184.216.34/files/";

    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-download-install-" + Guid.NewGuid().ToString("N"));

    private readonly StubHandler _handler = new();
    private readonly HttpClient _http;

    public Round3DownloadInstallTests()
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
    public async Task Install_skips_duplicate_manifest_file_resolving_to_same_target_path()
    {
        byte[] payloadA = Encoding.UTF8.GetBytes("payload from project 100");
        byte[] payloadB = Encoding.UTF8.GetBytes("payload from project 101 -- different bytes");
        var files = new[]
        {
            new StubFile(100, 1001, 6, "dup.jar", payloadA),
            new StubFile(101, 1011, 6, "dup.jar", payloadB),
        };
        ConfigureApi(files);

        string packagePath = CreatePackage(files);
        string gameDirectory = Path.Combine(_root, "game");

        ModpackInstallResult result = await CurseForgeBundleInstall.InstallForTestsAsync(
            packagePath, gameDirectory, ApiKey, _http, ApiRoot,
            options: new ModpackInstallOptions { InstallLoader = false });

        Assert.Empty(result.Errors);
        Assert.Equal(1, result.DownloadedFiles);
        Assert.Equal(0, result.ReusedFiles);
        string warning = Assert.Single(result.Warnings);
        Assert.Contains("mods/dup.jar", warning.Replace('\\', '/'));
        Assert.True(warning.Contains("1001") || warning.Contains("1011"), "警告应指出被跳过的重复条目：" + warning);

        // 只应发生一次文件 CDN 下载，避免两个条目并发覆盖同一个暂存目标。
        Assert.Single(_handler.Requests, request => request.Uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal));
        string target = Path.Combine(gameDirectory, "mods", "dup.jar");
        byte[] actual = await File.ReadAllBytesAsync(target);
        Assert.True(actual.SequenceEqual(payloadA) || actual.SequenceEqual(payloadB), "落盘内容必须是其中一个条目的完整文件");
        Assert.Empty(Directory.GetFiles(Path.Combine(gameDirectory, "mods"), "*.mofu-download*"));
    }

    private sealed record StubFile(int ModId, int FileId, int? ClassId, string FileName, byte[] Content)
    {
        public string DownloadUrl => FileHost + $"{ModId}-{FileId}-{FileName}";
    }

    private void ConfigureApi(IReadOnlyList<StubFile> files)
    {
        Dictionary<int, StubFile> byMod = files.ToDictionary(file => file.ModId);
        Dictionary<(int ModId, int FileId), StubFile> byFile = files.ToDictionary(file => (file.ModId, file.FileId));
        Dictionary<string, StubFile> byUrl = files.ToDictionary(file => file.DownloadUrl, StringComparer.Ordinal);

        _handler.Responder = request =>
        {
            Uri uri = request.RequestUri!;
            if (uri.AbsoluteUri.StartsWith(FileHost, StringComparison.Ordinal))
            {
                return byUrl.TryGetValue(uri.AbsoluteUri, out StubFile? served)
                    ? Bytes(served.Content)
                    : new HttpResponseMessage(HttpStatusCode.NotFound);
            }

            string[] segments = uri.AbsolutePath.Split('/', StringSplitOptions.RemoveEmptyEntries);
            if (segments.Length == 5 && segments[1] == "mods" && segments[3] == "files" &&
                int.TryParse(segments[2], out int modId) && int.TryParse(segments[4], out int fileId) &&
                byFile.TryGetValue((modId, fileId), out StubFile? file))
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
                            new { value = Convert.ToHexStringLower(SHA1.HashData(file.Content)), algo = 1 },
                        },
                    },
                });
            }

            if (segments.Length == 3 && segments[1] == "mods" && int.TryParse(segments[2], out int classModId) &&
                byMod.TryGetValue(classModId, out StubFile? mod) && mod.ClassId is not null)
            {
                return Json(HttpStatusCode.OK, new { data = new { id = mod.ModId, classId = mod.ClassId.Value } });
            }

            return Json(HttpStatusCode.NotFound, new { });
        };
    }

    private string CreatePackage(IReadOnlyList<StubFile> files)
    {
        string packagePath = Path.Combine(_root, "packages", Guid.NewGuid().ToString("N") + ".zip");
        Directory.CreateDirectory(Path.GetDirectoryName(packagePath)!);
        var manifest = new
        {
            manifestType = "minecraftModpack",
            manifestVersion = 1,
            name = "Duplicate Target Pack",
            version = "1.0.0",
            author = "tests",
            files = files.Select(file => new Dictionary<string, object>
            {
                ["projectID"] = file.ModId,
                ["fileID"] = file.FileId,
                ["required"] = true,
            }).ToArray(),
            overrides = "overrides",
        };

        using FileStream stream = new(packagePath, FileMode.Create, FileAccess.Write);
        using ZipArchive archive = new(stream, ZipArchiveMode.Create);
        ZipArchiveEntry entry = archive.CreateEntry("manifest.json");
        using Stream entryStream = entry.Open();
        entryStream.Write(JsonSerializer.SerializeToUtf8Bytes(manifest));
        return packagePath;
    }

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
