using System;
using System.Collections.Generic;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Encodings.Web;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.LogShare;

/// <summary>mclo.gs 上传失败的类型；界面据此给出可读提示，客户端本身不依赖界面文案。</summary>
public enum McloGsShareErrorKind
{
    None,
    EmptyContent,
    TooLarge,
    Network,
    Timeout,
    RateLimited,
    Rejected,
    HttpError,
    InvalidResponse,
}

/// <summary>一次 mclo.gs 日志分享的结果。</summary>
public sealed class McloGsShareResult
{
    public bool Success { get; init; }

    /// <summary>mclo.gs 的日志 ID（如 1H2Bxdf），可用于拼接 https://mclo.gs/&lt;id&gt;。</summary>
    public string Id { get; init; } = string.Empty;

    /// <summary>可公开访问的分享链接，形如 https://mclo.gs/1H2Bxdf。</summary>
    public string Url { get; init; } = string.Empty;

    /// <summary>纯文本原始日志链接，形如 https://api.mclo.gs/1/raw/1H2Bxdf。</summary>
    public string RawUrl { get; init; } = string.Empty;

    /// <summary>失败细节：服务端返回的 error 文本、HTTP 状态说明或网络异常信息；成功时为空。</summary>
    public string Error { get; init; } = string.Empty;

    public McloGsShareErrorKind ErrorKind { get; init; } = McloGsShareErrorKind.None;

    /// <summary>服务端 HTTP 状态码；网络异常/本地校验失败时为 0。</summary>
    public int StatusCode { get; init; }

    public static McloGsShareResult Failed(McloGsShareErrorKind kind, string error = "", int statusCode = 0) => new()
    {
        Success = false,
        ErrorKind = kind,
        Error = error ?? string.Empty,
        StatusCode = statusCode,
    };
}

/// <summary>
/// mclo.gs 上传客户端。接口契约以 https://api.mclo.gs/ 文档与 2026-12-26 实测为准：
/// POST https://api.mclo.gs/1/log，application/json，请求体 {"content":"...","source":"Mofumofu"}；
/// 成功返回 {"success":true,"id","url","raw",...}，失败返回 {"success":false,"error":"..."}。
/// 服务端限制 10 MiB / 25,000 行（超出会被静默截断），这里改为上传前拒绝，避免用户误以为日志完整；
/// 同时限制 60 次/分钟/IP，429 会映射为 <see cref="McloGsShareErrorKind.RateLimited"/>。
/// 日志内容在 mclo.gs 上是公开的；本客户端只负责发送调用方给出的文本（启动日志分享由 McloGsService 先脱敏）。
/// </summary>
public sealed class McloGsClient : IDisposable
{
    public const string DefaultEndpoint = "https://api.mclo.gs/1/log";

    /// <summary>写入 mclo.gs 的日志来源标识（响应里的 source 字段）。</summary>
    public const string SourceName = "Mofumofu";

    /// <summary>与服务端 GET /1/limits 的 maxLength 一致（10 MiB）。</summary>
    public const int MaximumContentBytes = 10 * 1024 * 1024;

    /// <summary>与服务端 GET /1/limits 的 maxLines 一致。</summary>
    public const int MaximumLines = 25000;

    public static readonly TimeSpan DefaultTimeout = TimeSpan.FromSeconds(30);

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        Encoder = JavaScriptEncoder.UnsafeRelaxedJsonEscaping,
    };

    private readonly HttpClient _http;
    private readonly Uri _endpoint;

    /// <param name="handler">可注入的 HTTP 处理器（单测用假服务端）；为空时走真实网络。</param>
    /// <param name="endpoint">上传端点；单测可指向本地假服务，默认 https://api.mclo.gs/1/log。</param>
    /// <param name="timeout">请求超时；默认 30 秒。</param>
    public McloGsClient(HttpMessageHandler? handler = null, string? endpoint = null, TimeSpan? timeout = null)
    {
        string rawEndpoint = string.IsNullOrWhiteSpace(endpoint) ? DefaultEndpoint : endpoint.Trim();
        if (!Uri.TryCreate(rawEndpoint, UriKind.Absolute, out Uri? uri) ||
            (uri.Scheme != Uri.UriSchemeHttp && uri.Scheme != Uri.UriSchemeHttps))
        {
            throw new ArgumentException("mclo.gs 端点必须是绝对的 http/https 地址。", nameof(endpoint));
        }

        _endpoint = uri;
        TimeSpan effectiveTimeout = timeout is { } value && value > TimeSpan.Zero ? value : DefaultTimeout;
        if (handler is null)
        {
            var sockets = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
            _http = new HttpClient(sockets, disposeHandler: true) { Timeout = effectiveTimeout };
        }
        else
        {
            // 外部注入的 handler 归调用方所有，释放客户端时不要连带释放它。
            _http = new HttpClient(handler, disposeHandler: false) { Timeout = effectiveTimeout };
        }
    }

    /// <summary>实际上传端点（绝对地址）。</summary>
    public string Endpoint => _endpoint.AbsoluteUri;

    /// <summary>
    /// 上传一段日志文本。成功时 <see cref="McloGsShareResult.Success"/> 为 true 并带分享链接；
    /// 失败（含本地校验、网络异常、服务端拒绝）返回可读的 <see cref="McloGsShareResult.ErrorKind"/>，不抛异常。
    /// 只有调用方主动取消（<paramref name="cancellationToken"/>）才会抛出 <see cref="OperationCanceledException"/>。
    /// </summary>
    public async Task<McloGsShareResult> ShareAsync(string content, CancellationToken cancellationToken = default)
    {
        // 调用方在开始前已取消：按 .NET 约定直接抛出取消异常，不要假装上传成功或超时。
        cancellationToken.ThrowIfCancellationRequested();
        if (string.IsNullOrWhiteSpace(content))
        {
            return McloGsShareResult.Failed(McloGsShareErrorKind.EmptyContent, "日志内容为空。");
        }

        int bytes = Encoding.UTF8.GetByteCount(content);
        int lines = CountLines(content);
        if (bytes > MaximumContentBytes || lines > MaximumLines)
        {
            return McloGsShareResult.Failed(McloGsShareErrorKind.TooLarge,
                $"日志大小 {bytes} 字节 / {lines} 行，超过 mclo.gs 上限 {MaximumContentBytes} 字节 / {MaximumLines} 行。");
        }

        string payload = JsonSerializer.Serialize(new Dictionary<string, object?>
        {
            ["content"] = content,
            ["source"] = SourceName,
        }, JsonOptions);

        string body;
        int statusCode;
        try
        {
            using var request = new HttpRequestMessage(HttpMethod.Post, _endpoint);
            var requestContent = new StringContent(payload, Encoding.UTF8);
            // 文档推荐 application/json；显式覆盖 StringContent 默认附带的 charset，保持请求头干净。
            requestContent.Headers.ContentType = new MediaTypeHeaderValue("application/json");
            request.Content = requestContent;
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.UserAgent.ParseAdd("Mofumofu-Launcher");

            using HttpResponseMessage response = await _http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            statusCode = (int)response.StatusCode;
            body = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return McloGsShareResult.Failed(McloGsShareErrorKind.Timeout, "连接 mclo.gs 超时。");
        }
        catch (HttpRequestException error)
        {
            return McloGsShareResult.Failed(McloGsShareErrorKind.Network, error.Message);
        }

        return ParseResponse(body, statusCode);
    }

    /// <summary>解析 mclo.gs 的 JSON 响应；对非 JSON、缺字段、非 2xx 状态码都给出确定分类。</summary>
    internal static McloGsShareResult ParseResponse(string body, int statusCode)
    {
        JsonDocument document;
        try
        {
            document = JsonDocument.Parse(body ?? string.Empty);
        }
        catch (JsonException)
        {
            if (statusCode == 429) return McloGsShareResult.Failed(McloGsShareErrorKind.RateLimited, "mclo.gs 限流。", statusCode);
            if (statusCode == 413) return McloGsShareResult.Failed(McloGsShareErrorKind.TooLarge, "mclo.gs 拒绝：内容过大。", statusCode);
            return statusCode is >= 200 and < 300
                ? McloGsShareResult.Failed(McloGsShareErrorKind.InvalidResponse, "mclo.gs 返回了非 JSON 响应。", statusCode)
                : McloGsShareResult.Failed(McloGsShareErrorKind.HttpError, "mclo.gs 返回了非 JSON 错误响应。", statusCode);
        }

        using (document)
        {
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object)
            {
                if (statusCode == 429) return McloGsShareResult.Failed(McloGsShareErrorKind.RateLimited, "mclo.gs 限流。", statusCode);
                return statusCode is >= 200 and < 300
                    ? McloGsShareResult.Failed(McloGsShareErrorKind.InvalidResponse, "mclo.gs 返回了非对象 JSON。", statusCode)
                    : McloGsShareResult.Failed(McloGsShareErrorKind.HttpError, string.Empty, statusCode);
            }

            bool success = root.TryGetProperty("success", out JsonElement successElement)
                           && successElement.ValueKind == JsonValueKind.True;
            string remoteError = ReadString(root, "error");
            if (success && statusCode is >= 200 and < 300)
            {
                string url = ReadString(root, "url");
                if (string.IsNullOrWhiteSpace(url) ||
                    !Uri.TryCreate(url, UriKind.Absolute, out Uri? link) ||
                    (link.Scheme != Uri.UriSchemeHttp && link.Scheme != Uri.UriSchemeHttps))
                {
                    return McloGsShareResult.Failed(McloGsShareErrorKind.InvalidResponse, "mclo.gs 响应缺少有效的分享链接。", statusCode);
                }

                return new McloGsShareResult
                {
                    Success = true,
                    Id = ReadString(root, "id"),
                    Url = url,
                    RawUrl = ReadString(root, "raw"),
                };
            }

            if (statusCode == 429) return McloGsShareResult.Failed(McloGsShareErrorKind.RateLimited, remoteError.Length > 0 ? remoteError : "mclo.gs 限流。", statusCode);
            if (statusCode == 413) return McloGsShareResult.Failed(McloGsShareErrorKind.TooLarge, remoteError, statusCode);
            if (statusCode is >= 200 and < 300)
            {
                // 2xx 但 success=false 或缺字段：按服务端拒绝处理，保留服务端说明。
                return remoteError.Length > 0
                    ? McloGsShareResult.Failed(McloGsShareErrorKind.Rejected, remoteError, statusCode)
                    : McloGsShareResult.Failed(McloGsShareErrorKind.InvalidResponse, string.Empty, statusCode);
            }

            if (statusCode is >= 400 and < 500)
            {
                return McloGsShareResult.Failed(McloGsShareErrorKind.Rejected, remoteError, statusCode);
            }

            return McloGsShareResult.Failed(McloGsShareErrorKind.HttpError, remoteError, statusCode);
        }
    }

    private static string ReadString(JsonElement root, string name) =>
        root.TryGetProperty(name, out JsonElement value) && value.ValueKind == JsonValueKind.String
            ? value.GetString() ?? string.Empty
            : string.Empty;

    private static int CountLines(string content)
    {
        int lines = 1;
        foreach (char c in content)
        {
            if (c == '\n') lines++;
        }
        return lines;
    }

    public void Dispose() => _http.Dispose();
}
