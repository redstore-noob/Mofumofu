using System;
using System.Diagnostics;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services;

/// <summary>一条一言：正文 + 出处（作品名）+ 作者，<see cref="From"/> / <see cref="FromWho"/> 可能为空。</summary>
public sealed record HitokotoQuote(string Text, string? From, string? FromWho);

/// <summary>
/// 一言组件的数据源：官方 Hitokoto API（<see href="https://v1.hitokoto.cn/"/>）。
/// 公益接口不保证可用性，所以这里的约定是「永不抛异常」——超时、离线、非 200、JSON 异常一律返回 null，
/// 由调用方决定怎么提示失败（组件不做内置句子兜底）。
/// </summary>
public static class HitokotoService
{
    private const string Endpoint = "https://v1.hitokoto.cn/";
    private const string UserAgent = "MofumofuLauncher/1.0 (+hitokoto widget)";
    private const int MaxLength = 40;
    private const int MaxResponseBytes = 16 * 1024;

    private static readonly HttpClient Http = CreateClient();

    private static readonly object Sync = new();
    private static Task<HitokotoQuote?>? _inFlight;

    /// <summary>最近一次成功取到的一言。组件重建时先拿它垫底，不用重新请求。</summary>
    public static HitokotoQuote? Last { get; private set; }

    private static HttpClient CreateClient()
    {
        var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(8) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", UserAgent);
        client.DefaultRequestHeaders.TryAddWithoutValidation("Accept", "application/json");
        return client;
    }

    /// <summary>
    /// 取一条随机一言。并发调用共享同一个在途请求（避免连点把公益接口刷爆），
    /// 失败返回 null，不抛异常。
    /// </summary>
    public static Task<HitokotoQuote?> FetchAsync(CancellationToken cancellationToken = default)
    {
        lock (Sync)
        {
            if (_inFlight is { IsCompleted: false } running) return running;

            Task<HitokotoQuote?> task = FetchCoreAsync(cancellationToken);
            _inFlight = task;
            return task;
        }
    }

    private static async Task<HitokotoQuote?> FetchCoreAsync(CancellationToken cancellationToken)
    {
        try
        {
            using var request = new HttpRequestMessage(
                HttpMethod.Get, $"{Endpoint}?encode=json&max_length={MaxLength}");
            using HttpResponseMessage response = await Http
                .SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            // 响应体大小设上限：接口正常只有几百字节，异常响应不该把内存撑大。
            if (response.Content.Headers.ContentLength is > MaxResponseBytes) return null;

            await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = await JsonDocument.ParseAsync(stream, cancellationToken: cancellationToken)
                .ConfigureAwait(false);

            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;

            string? text = ReadString(root, "hitokoto");
            if (string.IsNullOrWhiteSpace(text)) return null;

            var quote = new HitokotoQuote(text.Trim(), ReadString(root, "from"), ReadString(root, "from_who"));
            Last = quote;
            return quote;
        }
        catch (Exception exception)
        {
            Debug.WriteLine("[hitokoto] fetch failed: " + exception.Message);
            return null;
        }
    }

    private static string? ReadString(JsonElement root, string name)
    {
        if (!root.TryGetProperty(name, out JsonElement value)) return null;
        if (value.ValueKind != JsonValueKind.String) return null;

        string? text = value.GetString();
        return string.IsNullOrWhiteSpace(text) ? null : text.Trim();
    }
}
