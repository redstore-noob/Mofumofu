using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Download;
using MofuCore.Server;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 回归：
/// 1) ServerDownload.NeoForgeVersionPrefix 对两位 MC 版本（1.21）只生成 "21."，会匹配到 1.21.1 / 1.21.4 等其它版本的构建；
///    对 1.20.1 生成 "20.1."，而 NeoForge 1.20.1 的版本号是 47.x，导致自动选择版本/列表全部失配。
/// 2) ServerDownload.DownloadFileAsync 只校验了初始 URL，随后交给 FastDownloader 时没有开启 GuardRedirects / MaxBytes，
///    302 会被自动跟随到内网/回环地址，流式下载也没有体积上限（FastDownloadItem 默认 GuardRedirects=false、MaxBytes=0）。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round2ServerDownloadTests
{
    [Theory]
    [InlineData("1.21.4", "21.4.")]
    [InlineData("1.20.2", "20.2.")]
    [InlineData("1.21.1", "21.1.")]
    [InlineData("1.21", "21.0.")]
    [InlineData("1.20.1", "47.")]
    [InlineData("26.1", "26.1.")]
    public void NeoForgeVersionPrefix_maps_minecraft_version_to_neoforge_maven_line(string minecraftVersion, string expectedPrefix)
    {
        Assert.Equal(expectedPrefix, ServerDownload.NeoForgeVersionPrefix(minecraftVersion));
    }

    [Fact]
    public void NeoForge_prefix_for_one_point_twenty_one_does_not_match_other_minecraft_versions()
    {
        string prefix = ServerDownload.NeoForgeVersionPrefix("1.21");

        Assert.StartsWith(prefix, "21.0.167", StringComparison.Ordinal);
        Assert.False("21.1.123".StartsWith(prefix, StringComparison.Ordinal), "1.21 的前缀不能匹配 1.21.1 的构建");
        Assert.False("21.4.120".StartsWith(prefix, StringComparison.Ordinal), "1.21 的前缀不能匹配 1.21.4 的构建");
    }

    [Theory]
    [InlineData("47.1.106", "1.20.1")]
    [InlineData("21.0.167", "1.21")]
    [InlineData("21.1.123", "1.21.1")]
    [InlineData("21.4.120", "1.21.4")]
    [InlineData("20.2.88", "1.20.2")]
    [InlineData("26.1.0.0", "26.1")]
    [InlineData("garbage", "")]
    [InlineData("21", "")]
    public void NeoForge_maven_version_maps_back_to_the_matching_minecraft_version(string neoForgeVersion, string expectedMinecraftVersion)
    {
        Assert.Equal(expectedMinecraftVersion, ServerDownload.NeoForgeMinecraftVersion(neoForgeVersion));
    }

    [Fact]
    public async Task NeoForge_server_versions_fall_back_to_forgecdn_api()
    {
        List<string> requests = [];
        using HttpClient client = new(new DelegateHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requests.Add(url);
            if (url.Contains("neoforged.forgecdn.net", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new StringContent("{\"isSnapshot\":false,\"versions\":[\"21.0.167\",\"21.1.1\"]}")
                };
            }
            throw new HttpRequestException("official endpoint unreachable");
        }));
        ServerDownload.SetHttpForTests(client);
        try
        {
            IReadOnlyList<string> versions = await ServerDownload.ListCoreVersionsAsync(
                ServerDownload.CoreKind.NeoForge, "1.21", CancellationToken.None);

            Assert.Equal(["21.0.167"], versions);
            Assert.Contains(requests, u => u.Contains("neoforged.forgecdn.net", StringComparison.Ordinal));
        }
        finally
        {
            ServerDownload.SetHttpForTests(null);
        }
    }

    [Fact]
    public async Task DownloadFileAsync_rejects_redirect_to_loopback_and_never_requests_it()
    {
        RedirectToLoopbackHandler handler = new();
        using HttpClient client = new(handler);
        ServerDownload.SetHttpForTests(client);
        FastDownloader.SetHttpForTests(client);
        string directory = Path.Combine(AppContext.BaseDirectory, "test-data", "round2-download-" + Guid.NewGuid().ToString("N"));
        string target = Path.Combine(directory, "server.jar");
        try
        {
            InvalidOperationException error = await Assert.ThrowsAsync<InvalidOperationException>(() =>
                ServerDownload.DownloadFileAsync("https://1.1.1.1/server.jar", target, null, CancellationToken.None));

            Assert.NotNull(error.InnerException);
            Assert.Contains("回环", error.InnerException!.Message);
            Assert.False(handler.LoopbackRequested, "重定向到回环地址的请求不能被发出");
        }
        finally
        {
            ServerDownload.SetHttpForTests(null);
            FastDownloader.SetHttpForTests(null);
            try
            {
                if (Directory.Exists(directory)) Directory.Delete(directory, recursive: true);
            }
            catch (IOException)
            {
            }
            catch (UnauthorizedAccessException)
            {
            }
        }
    }

    [Fact]
    public async Task NeoForge_server_start_script_uses_discovered_arguments_file_path()
    {
        string directory = Path.Combine(AppContext.BaseDirectory, "test-data", "server-script-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(directory);
        try
        {
            var result = new ServerDownload.InstallResult
            {
                ServerDirectory = directory,
                CoreVersion = "47.1.105",
                StartupArgumentsPath = "libraries/net/neoforged/forge/1.20.1-47.1.105/win_args.txt"
            };
            string script = await ServerDownload.WriteStartScriptAsync(
                result, new ServerDownload.InstallOptions { Core = ServerDownload.CoreKind.NeoForge }, CancellationToken.None);
            string content = await File.ReadAllTextAsync(script);
            Assert.Contains("@libraries/net/neoforged/forge/1.20.1-47.1.105/win_args.txt nogui", content, StringComparison.Ordinal);

            IReadOnlyList<string> sources = MofuCore.Download.Minecraft.NeoforgeLoaderDownload
                .GetInstallerCandidateUrls("1.21.1", "21.1.268");
            Assert.StartsWith("https://bmclapi2.bangbang93.com/neoforge/version/21.1.268/", sources[0], StringComparison.Ordinal);
        }
        finally
        {
            if (Directory.Exists(directory)) Directory.Delete(directory, true);
        }
    }

    [Fact]
    public async Task Server_metadata_request_falls_back_to_candidate_mirror()
    {
        List<string> requested = [];
        using HttpClient client = new(new DelegateHandler(request =>
        {
            string url = request.RequestUri!.AbsoluteUri;
            requested.Add(url);
            if (url.StartsWith("https://bmclapi2.bangbang93.com/fabric-meta/", StringComparison.Ordinal))
            {
                return new HttpResponseMessage(HttpStatusCode.OK) { Content = new StringContent("{\"version\":\"ok\"}") };
            }
            throw new HttpRequestException("primary metadata unreachable");
        }));
        ServerDownload.SetHttpForTests(client);
        try
        {
            var payload = await ServerDownload.HttpGetJsonWithCandidatesAsync<Dictionary<string, string>>(
                "https://meta.fabricmc.net/v2/versions/test", CancellationToken.None);

            Assert.Equal("ok", payload!["version"]);
            Assert.Contains(requested, url => url.StartsWith("https://bmclapi2.bangbang93.com/fabric-meta/", StringComparison.Ordinal));
        }
        finally
        {
            ServerDownload.SetHttpForTests(null);
        }
    }

    private sealed class DelegateHandler(Func<HttpRequestMessage, HttpResponseMessage> handler) : HttpMessageHandler
    {
        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
            => Task.FromResult(handler(request));
    }

    private sealed class RedirectToLoopbackHandler : HttpMessageHandler
    {
        public bool LoopbackRequested { get; private set; }

        protected override Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            string url = request.RequestUri?.AbsoluteUri ?? string.Empty;
            if (url.Contains("127.0.0.1", StringComparison.Ordinal))
            {
                LoopbackRequested = true;
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([1, 2, 3, 4]),
                });
            }

            if (request.Method == HttpMethod.Head)
            {
                return Task.FromResult(new HttpResponseMessage(HttpStatusCode.OK)
                {
                    Content = new ByteArrayContent([]),
                });
            }

            HttpResponseMessage redirect = new(HttpStatusCode.Found);
            redirect.Headers.Location = new Uri("https://127.0.0.1/evil.jar");
            return Task.FromResult(redirect);
        }
    }
}
