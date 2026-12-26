using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Linq;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Services.LogShare;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// mclo.gs 启动日志分享回归：请求契约（JSON + content/source）、返回解析、失败分类、上传前脱敏与大小限制。
/// 全部通过注入的假 HttpMessageHandler 完成，不访问真实网络。接口事实见 https://api.mclo.gs/ （2026-12-26 实测）。
/// </summary>
public sealed class McloGsShareTests
{
    // ── 成功路径：请求契约与响应解析 ─────────────────────────────────────────────

    [Fact]
    public async Task Share_posts_documented_json_request_and_returns_link()
    {
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);

        McloGsShareResult result = await client.ShareAsync("第一行\n第二行");

        Assert.True(result.Success);
        Assert.Equal(McloGsShareErrorKind.None, result.ErrorKind);
        Assert.Equal("AbC1234", result.Id);
        Assert.Equal("https://mclo.gs/AbC1234", result.Url);
        Assert.Equal("https://api.mclo.gs/1/raw/AbC1234", result.RawUrl);
        Assert.Equal(string.Empty, result.Error);

        Assert.Equal(1, handler.Calls);
        Assert.Equal(HttpMethod.Post, handler.Method);
        Assert.Equal("https://api.mclo.gs/1/log", handler.Uri!.ToString());
        Assert.Equal("application/json", handler.ContentType);
        Assert.Contains("application/json", handler.Accept);
        Assert.Contains("Mofumofu-Launcher", handler.UserAgent);

        using JsonDocument body = JsonDocument.Parse(handler.Body);
        Assert.Equal("第一行\n第二行", body.RootElement.GetProperty("content").GetString());
        Assert.Equal("Mofumofu", body.RootElement.GetProperty("source").GetString());
        // 文档里没有 title 字段：不要发送服务端不认识的字段。
        Assert.False(body.RootElement.TryGetProperty("title", out _));
    }

    [Fact]
    public async Task Share_uses_injected_endpoint_and_preserves_unicode_content()
    {
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler, endpoint: "https://mclo.test/1/log");

        const string log = "[10:24:54] [main/INFO]: 加载模组 ✓ 🚀\n[10:24:55] [main/WARN]: 第二行 \"quoted\"";
        McloGsShareResult result = await client.ShareAsync(log);

        Assert.True(result.Success);
        Assert.Equal("https://mclo.test/1/log", handler.Uri!.ToString());
        using JsonDocument body = JsonDocument.Parse(handler.Body);
        Assert.Equal(log, body.RootElement.GetProperty("content").GetString());
    }

    [Fact]
    public void Limits_match_the_live_mclo_gs_contract()
    {
        // 来自 GET https://api.mclo.gs/1/limits（2026-12-26）：maxLength=10485760、maxLines=25000、storageTime=7776000。
        Assert.Equal("https://api.mclo.gs/1/log", McloGsClient.DefaultEndpoint);
        Assert.Equal("Mofumofu", McloGsClient.SourceName);
        Assert.Equal(10 * 1024 * 1024, McloGsClient.MaximumContentBytes);
        Assert.Equal(25000, McloGsClient.MaximumLines);
    }

    // ── 上传前脱敏：真实发送的 content 不能带凭据 / 本机用户目录 / 用户名 ─────────────

    [Fact]
    public async Task Service_redacts_credentials_user_paths_and_headers_before_upload()
    {
        const string token = "tok-SuperSecret-8291";
        const string session = "sessionid=abc123SECRET";
        string log = string.Join("\n",
            "[0.1s] [launcher] 初始化启动流程",
            "[1.2s] [launcher] 启动参数：java --accessToken " + token + " --username Alice --uuid 11111111-2222-3333-4444-555555555555",
            "[1.3s] [launcher] Authorization: Bearer " + token,
            "[1.4s] [launcher] Cookie: " + session + "; theme=dark",
            "[1.5s] [launcher] password=" + token,
            "[2.0s] [launcher] 游戏目录：C:\\Users\\Alice\\AppData\\Roaming\\.minecraft\\versions\\1.21.4",
            "[3.0s] [launcher] 普通日志：加载模组 42 个");

        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);
        var service = new McloGsService(client);

        McloGsShareResult result = await service.ShareAsync(log);

        Assert.True(result.Success);
        Assert.Equal(1, handler.Calls);
        using JsonDocument body = JsonDocument.Parse(handler.Body);
        string uploaded = body.RootElement.GetProperty("content").GetString() ?? string.Empty;

        Assert.DoesNotContain(token, uploaded, StringComparison.Ordinal);
        Assert.DoesNotContain("SuperSecret", uploaded, StringComparison.Ordinal);
        Assert.DoesNotContain("Alice", uploaded, StringComparison.Ordinal);
        Assert.DoesNotContain("abc123SECRET", uploaded, StringComparison.Ordinal);
        Assert.DoesNotContain("theme=dark", uploaded, StringComparison.Ordinal);
        Assert.DoesNotContain("11111111-2222-3333-4444-555555555555", uploaded, StringComparison.Ordinal);
        Assert.Contains("[已脱敏]", uploaded);
        Assert.Contains("C:\\Users\\[已脱敏]\\AppData", uploaded);
        // 普通日志必须原样保留，不能把整段日志都抹掉。
        Assert.Contains("[0.1s] [launcher] 初始化启动流程", uploaded);
        Assert.Contains("[3.0s] [launcher] 普通日志：加载模组 42 个", uploaded);
    }

    [Fact]
    public async Task Service_redacts_environment_user_name_before_upload()
    {
        string userName = Environment.UserName;
        Assert.False(string.IsNullOrWhiteSpace(userName));
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);
        var service = new McloGsService(client);

        McloGsShareResult result = await service.ShareAsync("[launcher] 当前用户：" + userName + " 正在启动");

        Assert.True(result.Success);
        using JsonDocument body = JsonDocument.Parse(handler.Body);
        string uploaded = body.RootElement.GetProperty("content").GetString() ?? string.Empty;
        Assert.DoesNotContain(userName, uploaded, StringComparison.OrdinalIgnoreCase);
        Assert.Contains("当前用户：[已脱敏]", uploaded);
    }

    [Theory]
    [InlineData("Authorization: Bearer rawBearerToken123")]
    [InlineData("  authorization: Basic dXNlcjpwYXNzd29yZA==")]
    [InlineData("Cookie: a=1; b=2; c=3")]
    [InlineData("Set-Cookie: sid=xyz; HttpOnly")]
    public void Redact_removes_the_whole_authorization_or_cookie_value(string line)
    {
        string redacted = LogShareService.Redact(line);
        Assert.DoesNotContain("rawBearerToken123", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("dXNlcjpwYXNzd29yZA==", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("a=1", redacted, StringComparison.Ordinal);
        Assert.DoesNotContain("sid=xyz", redacted, StringComparison.Ordinal);
        Assert.Contains("[已脱敏]", redacted);
    }

    [Fact]
    public void Redact_keeps_line_endings_for_header_lines()
    {
        string redacted = LogShareService.Redact("before\r\nAuthorization: Bearer topsecret\r\nafter");
        Assert.Equal("before\r\nAuthorization: [已脱敏]\r\nafter", redacted);
    }

    // ── 本地校验：不发无意义的请求 ───────────────────────────────────────────────

    [Theory]
    [InlineData("")]
    [InlineData("   ")]
    [InlineData("\r\n\t ")]
    public async Task Empty_or_whitespace_content_is_rejected_without_any_request(string content)
    {
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);
        var service = new McloGsService(client);

        McloGsShareResult result = await service.ShareAsync(content);

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.EmptyContent, result.ErrorKind);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Byte_size_over_limit_is_rejected_before_any_request()
    {
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);

        McloGsShareResult ascii = await client.ShareAsync(new string('x', McloGsClient.MaximumContentBytes + 1));
        Assert.False(ascii.Success);
        Assert.Equal(McloGsShareErrorKind.TooLarge, ascii.ErrorKind);
        Assert.Equal(0, handler.Calls);

        // 按 UTF-8 字节数而不是字符数判断：'汉' 占 3 字节，字符数未超但字节数已超。
        string multibyte = new('汉', (McloGsClient.MaximumContentBytes / 3) + 1);
        Assert.True(multibyte.Length < McloGsClient.MaximumContentBytes);
        McloGsShareResult cjk = await client.ShareAsync(multibyte);
        Assert.False(cjk.Success);
        Assert.Equal(McloGsShareErrorKind.TooLarge, cjk.ErrorKind);
        Assert.Equal(0, handler.Calls);
    }

    [Fact]
    public async Task Line_count_over_limit_is_rejected_before_any_request()
    {
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);
        string content = string.Join("\n", Enumerable.Repeat("x", McloGsClient.MaximumLines + 1));

        McloGsShareResult result = await client.ShareAsync(content);

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.TooLarge, result.ErrorKind);
        Assert.Equal(0, handler.Calls);
    }

    // ── 失败分类：服务端错误 / 限流 / 非 JSON / 网络 / 超时 ──────────────────────────

    [Theory]
    [InlineData(HttpStatusCode.BadRequest, "{\"success\":false,\"error\":\"Required field 'content' is empty.\"}")]
    [InlineData(HttpStatusCode.OK, "{\"success\":false,\"error\":\"Log rejected by moderation.\"}")]
    public async Task Server_rejection_maps_to_rejected_with_server_detail(HttpStatusCode status, string json)
    {
        var handler = new RecordingHandler((_, _) => Json(status, json));
        using var client = new McloGsClient(handler);

        McloGsShareResult result = await client.ShareAsync("hello log");

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.Rejected, result.ErrorKind);
        Assert.Equal((int)status, result.StatusCode);
        using JsonDocument document = JsonDocument.Parse(json);
        Assert.Equal(document.RootElement.GetProperty("error").GetString(), result.Error);
    }

    [Theory]
    [InlineData("{\"success\":false,\"error\":\"Too many requests.\"}", "Too many requests.")]
    [InlineData("<html><body>429 Too Many Requests</body></html>", "mclo.gs 限流。")]
    public async Task Rate_limit_maps_to_rate_limited(string body, string expectedDetail)
    {
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(HttpStatusCode.TooManyRequests)
        {
            Content = new StringContent(body, Encoding.UTF8, "application/json"),
        });
        using var client = new McloGsClient(handler);

        McloGsShareResult result = await client.ShareAsync("hello log");

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.RateLimited, result.ErrorKind);
        Assert.Equal(429, result.StatusCode);
        Assert.Equal(expectedDetail, result.Error);
    }

    [Theory]
    [InlineData(HttpStatusCode.BadGateway, "<html>bad gateway</html>")]
    [InlineData(HttpStatusCode.InternalServerError, "{\"success\":false,\"error\":\"Internal error\"}")]
    [InlineData(HttpStatusCode.ServiceUnavailable, "")]
    public async Task Http_failures_map_to_http_error(HttpStatusCode status, string body)
    {
        var handler = new RecordingHandler((_, _) => new HttpResponseMessage(status)
        {
            Content = new StringContent(body, Encoding.UTF8, "text/html"),
        });
        using var client = new McloGsClient(handler);

        McloGsShareResult result = await client.ShareAsync("hello log");

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.HttpError, result.ErrorKind);
        Assert.Equal((int)status, result.StatusCode);
        Assert.True(result.StatusCode >= 500);
    }

    [Theory]
    [InlineData("not json at all")]
    [InlineData("<html>cloudflare challenge</html>")]
    [InlineData("[]")]
    [InlineData("{\"success\":true}")]
    [InlineData("{\"success\":true,\"url\":\"\"}")]
    [InlineData("{\"success\":true,\"url\":\"ftp://mclo.gs/x\"}")]
    [InlineData("{\"success\":true,\"url\":\"/relative\"}")]
    [InlineData("{\"success\":false}")]
    [InlineData("{\"unexpected\":true}")]
    public async Task Malformed_or_incomplete_200_response_maps_to_invalid_response(string body)
    {
        var handler = new RecordingHandler((_, _) => Json(HttpStatusCode.OK, body));
        using var client = new McloGsClient(handler);

        McloGsShareResult result = await client.ShareAsync("hello log");

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.InvalidResponse, result.ErrorKind);
        Assert.Equal(200, result.StatusCode);
        Assert.Equal(string.Empty, result.Url);
    }

    [Fact]
    public async Task Network_failure_maps_to_network_with_detail()
    {
        var handler = new RecordingHandler((_, _) => throw new HttpRequestException("connection refused"));
        using var client = new McloGsClient(handler);

        McloGsShareResult result = await client.ShareAsync("hello log");

        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.Network, result.ErrorKind);
        Assert.Equal(0, result.StatusCode);
        Assert.Contains("connection refused", result.Error, StringComparison.Ordinal);
    }

    [Fact]
    public async Task Timeout_maps_to_timeout_without_throwing()
    {
        using var client = new McloGsClient(new SlowHandler(), timeout: TimeSpan.FromMilliseconds(120));
        var watch = Stopwatch.StartNew();

        McloGsShareResult result = await client.ShareAsync("hello log");

        watch.Stop();
        Assert.False(result.Success);
        Assert.Equal(McloGsShareErrorKind.Timeout, result.ErrorKind);
        Assert.True(watch.Elapsed < TimeSpan.FromSeconds(8), "超时应在注入的 120ms 后尽快返回，实际 " + watch.Elapsed);
    }

    [Fact]
    public async Task Caller_cancellation_is_not_reported_as_timeout()
    {
        var handler = new RecordingHandler();
        using var client = new McloGsClient(handler);
        using var cts = new CancellationTokenSource();
        cts.Cancel();

        await Assert.ThrowsAnyAsync<OperationCanceledException>(() => client.ShareAsync("hello log", cts.Token));
    }

    [Fact]
    public void Invalid_endpoint_is_rejected_at_construction()
    {
        Assert.Throws<ArgumentException>(() => new McloGsClient(endpoint: "not-a-url"));
        Assert.Throws<ArgumentException>(() => new McloGsClient(endpoint: "file:///C:/mclo.log"));
    }

    // ── 辅助 ─────────────────────────────────────────────────────────────────────

    private static HttpResponseMessage Json(HttpStatusCode status, string json) => new(status)
    {
        Content = new StringContent(json, Encoding.UTF8, "application/json"),
    };

    private static HttpResponseMessage Success(string id = "AbC1234") => Json(HttpStatusCode.OK,
        JsonSerializer.Serialize(new Dictionary<string, object>
        {
            ["success"] = true,
            ["id"] = id,
            ["url"] = "https://mclo.gs/" + id,
            ["raw"] = "https://api.mclo.gs/1/raw/" + id,
        }));

    /// <summary>记录请求并返回预设响应的假 mclo.gs。</summary>
    private sealed class RecordingHandler(Func<HttpRequestMessage, string, HttpResponseMessage>? responder = null) : HttpMessageHandler
    {
        public int Calls { get; private set; }
        public HttpMethod? Method { get; private set; }
        public Uri? Uri { get; private set; }
        public string? ContentType { get; private set; }
        public string? Accept { get; private set; }
        public string? UserAgent { get; private set; }
        public string Body { get; private set; } = string.Empty;

        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            Calls++;
            Method = request.Method;
            Uri = request.RequestUri;
            ContentType = request.Content?.Headers.ContentType?.ToString();
            Accept = request.Headers.Accept.ToString();
            UserAgent = request.Headers.UserAgent.ToString();
            Body = request.Content is null ? string.Empty : await request.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            return responder is null ? Success() : responder(request, Body);
        }
    }

    private sealed class SlowHandler : HttpMessageHandler
    {
        protected override async Task<HttpResponseMessage> SendAsync(HttpRequestMessage request, CancellationToken cancellationToken)
        {
            await Task.Delay(TimeSpan.FromSeconds(10), cancellationToken).ConfigureAwait(false);
            return Success();
        }
    }
}
