using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.LogShare;

/// <summary>单个待上传文件。</summary>
public sealed record LogShareFile(string Name, string Content);

/// <summary>公开元数据条目（LogShare 会原样展示 visible=true 的条目）。</summary>
public sealed record LogShareMetadata(string Key, string Value, string Label);

/// <summary>上传结果。</summary>
public sealed class LogShareUploadResult
{
    public bool Success { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;
    public string FilesUrl { get; set; } = string.Empty;
    public string RawUrl { get; set; } = string.Empty;

    /// <summary>删除凭据：服务端只返回一次，丢了就删不掉。</summary>
    public string Token { get; set; } = string.Empty;

    public bool Deduplicated { get; set; }
    public int FileCount { get; set; }
    public bool RequiresFileSelection { get; set; }
    public List<LogShareRemoteFile> Files { get; set; } = [];
    public string Error { get; set; } = string.Empty;

    public bool HasUrl => Success && Url.Length > 0;

    public static LogShareUploadResult Fail(string error) =>
        new() { Success = false, Error = error };
}

/// <summary>服务端返回的文件条目。</summary>
public sealed class LogShareRemoteFile
{
    public string Name { get; set; } = string.Empty;
    public long Size { get; set; }
    public long Lines { get; set; }
    public string Raw { get; set; } = string.Empty;
    public string Insights { get; set; } = string.Empty;
}

/// <summary>服务端限额。</summary>
public sealed class LogShareLimits
{
    public long StorageTime { get; set; }
    public int MaxFiles { get; set; }
    public long MaxTotalBytes { get; set; }
    public long MaxRequestBodyBytes { get; set; }
}

/// <summary>Codex 分析里的一条问题 / 信息。</summary>
public sealed class LogShareMessage
{
    public string Message { get; set; } = string.Empty;
    public int Counter { get; set; }
    public List<string> Solutions { get; set; } = [];
}

/// <summary>崩溃日志的分析结果。</summary>
public sealed class LogShareInsights
{
    public string Id { get; set; } = string.Empty;
    public string Name { get; set; } = string.Empty;
    public string Type { get; set; } = string.Empty;
    public string Version { get; set; } = string.Empty;
    public string Title { get; set; } = string.Empty;
    public List<LogShareMessage> Problems { get; set; } = [];
    public List<LogShareMessage> Information { get; set; } = [];

    public bool IsEmpty => Problems.Count == 0 && Information.Count == 0;
}

/// <summary>
/// LogShare 开放接口客户端（<c>https://api.logshare.cn</c>）。
///
/// 契约要点（与旧版示例插件不同，按服务端当前文档实现）：
/// <list type="bullet">
/// <item>上传用 <c>files: [{name, content}]</c> 数组；旧版的 <c>content</c> 字段仍兼容但已不推荐。</item>
/// <item>分析接口是 <c>GET /v1/insights/{id}[/{filename}]</c>，按已上传文件执行，返回的
/// 是 Codex 的原始分析 JSON（不带 success 外壳）；旧版的 <c>POST /v1/analyse</c> 已下线。</item>
/// <item>限额：文件数 ≤ 200、展开后合计 ≤ 20 MiB、请求体 ≤ 32 MiB，且不限制单个文件的行数。</item>
/// <item>删除走 <c>DELETE /v1/log/{id}</c>，<c>Authorization: Bearer &lt;token&gt;</c>，id 支持逗号分隔。</item>
/// </list>
/// </summary>
public sealed class LogShareClient
{
    public const string DefaultBaseUrl = "https://api.logshare.cn";

    /// <summary>服务端限制：文件数。</summary>
    public const int MaximumFiles = 200;

    /// <summary>服务端限制：展开后合计字节数（20 MiB）。</summary>
    public const long MaximumTotalBytes = 20L * 1024 * 1024;

    /// <summary>服务端限制：请求体字节数（32 MiB）。</summary>
    public const long MaximumRequestBodyBytes = 32L * 1024 * 1024;

    /// <summary>上传即表示同意 LogShare 的服务协议与隐私政策。</summary>
    public const string EulaNotice =
        "上传即表示同意 LogShare 的服务协议与隐私政策：日志内容会公开，保留 7 天后自动删除，" +
        "且请勿包含密码、令牌等敏感信息。";

    private static readonly TimeSpan RequestTimeout = TimeSpan.FromSeconds(60);

    private static readonly HttpClient Http = new()
    {
        Timeout = RequestTimeout,
        // fail-closed：避免读入无上限的响应体。
        MaxResponseContentBufferSize = MaximumRequestBodyBytes + 1024 * 1024,
    };

    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    private readonly string _baseUrl;

    public LogShareClient(string baseUrl = DefaultBaseUrl)
    {
        _baseUrl = (baseUrl ?? string.Empty).Trim().TrimEnd('/');
    }

    public string BaseUrl => _baseUrl;

    public bool IsConfigured => _baseUrl.Length > 0;

    /// <summary>
    /// 上传日志。返回结果里带删除凭据 token（只在这次响应里出现一次）。
    /// 未配置 / 内容超限 / 请求失败时返回 Success=false，不抛异常。
    /// </summary>
    public async Task<LogShareUploadResult> UploadAsync(
        IReadOnlyList<LogShareFile> files,
        IReadOnlyList<LogShareMetadata>? metadata = null,
        string source = "Mofumofu",
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return LogShareUploadResult.Fail("未配置 LogShare 服务地址。");
        if (files is null || files.Count == 0) return LogShareUploadResult.Fail("没有要上传的文件。");
        if (files.Count > MaximumFiles)
            return LogShareUploadResult.Fail($"文件数超过服务端上限（{MaximumFiles} 个）。");

        long total = 0;
        foreach (LogShareFile file in files)
        {
            total += Encoding.UTF8.GetByteCount(file.Content ?? string.Empty);
        }

        if (total > MaximumTotalBytes)
            return LogShareUploadResult.Fail("日志总大小超过服务端上限（20 MiB）。");

        var payload = new Dictionary<string, object?>
        {
            ["files"] = files
                .Select(file => new Dictionary<string, object?>
                {
                    ["name"] = file.Name,
                    ["content"] = file.Content ?? string.Empty,
                })
                .ToList(),
            ["source"] = string.IsNullOrWhiteSpace(source) ? "Mofumofu" : source.Trim(),
        };

        if (metadata is { Count: > 0 })
        {
            payload["metadata"] = metadata
                .Where(entry => !string.IsNullOrWhiteSpace(entry.Key))
                .Take(100)
                .Select(entry => new Dictionary<string, object?>
                {
                    ["key"] = entry.Key.Trim(),
                    ["value"] = entry.Value ?? string.Empty,
                    ["label"] = entry.Label ?? string.Empty,
                })
                .ToList();
        }

        try
        {
            using HttpResponseMessage response = await PostJsonAsync("v1/log", payload, cancellationToken)
                .ConfigureAwait(false);
            using JsonDocument document = await ReadJsonAsync(response, cancellationToken).ConfigureAwait(false);
            JsonElement root = document.RootElement;

            if (!IsSuccess(root))
            {
                return LogShareUploadResult.Fail(ReadString(root, "error") is { Length: > 0 } error
                    ? error
                    : $"上传失败（HTTP {(int)response.StatusCode}）。");
            }

            var result = new LogShareUploadResult
            {
                Success = true,
                Id = ReadString(root, "id"),
                Url = ReadString(root, "url"),
                FilesUrl = ReadString(root, "filesUrl"),
                RawUrl = ReadString(root, "raw"),
                Token = ReadString(root, "token"),
                Deduplicated = root.TryGetProperty("deduplicated", out JsonElement dedup)
                               && dedup.ValueKind == JsonValueKind.True,
                FileCount = ReadInt(root, "fileCount") ?? files.Count,
                RequiresFileSelection = root.TryGetProperty("requiresFileSelection", out JsonElement requires)
                                        && requires.ValueKind == JsonValueKind.True,
            };

            if (root.TryGetProperty("files", out JsonElement filesElement)
                && filesElement.ValueKind == JsonValueKind.Array)
            {
                foreach (JsonElement item in filesElement.EnumerateArray())
                {
                    result.Files.Add(new LogShareRemoteFile
                    {
                        Name = ReadString(item, "name"),
                        Size = ReadLong(item, "size") ?? 0,
                        Lines = ReadLong(item, "lines") ?? 0,
                        Raw = ReadString(item, "raw"),
                        Insights = ReadString(item, "insights"),
                    });
                }
            }

            return result;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return LogShareUploadResult.Fail("上传日志超时。");
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        {
            return LogShareUploadResult.Fail("上传日志失败：" + error.Message);
        }
    }

    /// <summary>
    /// 取分析结果。服务端按已上传文件执行 Codex 分析，返回的是原始分析 JSON（没有 success 外壳）。
    /// 多文件时必须带文件名，否则服务端只回文件列表。
    /// </summary>
    public async Task<LogShareInsights?> GetInsightsAsync(
        string id,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(id)) return null;

        string endpoint = "v1/insights/" + Uri.EscapeDataString(id.Trim());
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            endpoint += "/" + Uri.EscapeDataString(fileName.Trim());
        }

        try
        {
            using HttpResponseMessage response = await Http
                .GetAsync(UrlOf(endpoint), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            if (string.IsNullOrWhiteSpace(text)) return null;

            using JsonDocument document = JsonDocument.Parse(text);
            return ParseInsights(document.RootElement);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>删除日志；token 是上传时拿到的删除凭据。</summary>
    public async Task<bool> DeleteAsync(
        string ids,
        string token,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(ids) || string.IsNullOrWhiteSpace(token))
        {
            return false;
        }

        string escaped = string.Join(",", ids
            .Split(',', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries)
            .Select(Uri.EscapeDataString));

        try
        {
            using HttpRequestMessage request = new(HttpMethod.Delete, UrlOf("v1/log/" + escaped));
            request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", token.Trim());
            using HttpResponseMessage response = await Http
                .SendAsync(request, cancellationToken).ConfigureAwait(false);
            return response.IsSuccessStatusCode;
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return false;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        {
            return false;
        }
    }

    /// <summary>读取原始日志内容。</summary>
    public async Task<string?> GetRawAsync(
        string id,
        string? fileName = null,
        CancellationToken cancellationToken = default)
    {
        if (!IsConfigured || string.IsNullOrWhiteSpace(id)) return null;

        string endpoint = "v1/raw/" + Uri.EscapeDataString(id.Trim());
        if (!string.IsNullOrWhiteSpace(fileName))
        {
            endpoint += "/" + Uri.EscapeDataString(fileName.Trim());
        }

        try
        {
            using HttpResponseMessage response = await Http
                .GetAsync(UrlOf(endpoint), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            return await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        {
            return null;
        }
    }

    /// <summary>取服务端限额；失败返回 null。</summary>
    public async Task<LogShareLimits?> GetLimitsAsync(CancellationToken cancellationToken = default)
    {
        if (!IsConfigured) return null;

        try
        {
            using HttpResponseMessage response = await Http
                .GetAsync(UrlOf("v1/limits"), cancellationToken).ConfigureAwait(false);
            if (!response.IsSuccessStatusCode) return null;

            string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
            using JsonDocument document = JsonDocument.Parse(text);
            JsonElement root = document.RootElement;
            return new LogShareLimits
            {
                StorageTime = ReadLong(root, "storageTime") ?? 604800,
                MaxFiles = ReadInt(root, "maxFiles") ?? MaximumFiles,
                MaxTotalBytes = ReadLong(root, "maxTotalBytes") ?? MaximumTotalBytes,
                MaxRequestBodyBytes = ReadLong(root, "maxRequestBodyBytes") ?? MaximumRequestBodyBytes,
            };
        }
        catch (OperationCanceledException) when (!cancellationToken.IsCancellationRequested)
        {
            return null;
        }
        catch (OperationCanceledException)
        {
            throw;
        }
        catch (Exception error) when (error is HttpRequestException or JsonException or IOException)
        {
            return null;
        }
    }

    private string UrlOf(string endpoint) => _baseUrl + "/" + endpoint;

    private async Task<HttpResponseMessage> PostJsonAsync(
        string endpoint,
        object payload,
        CancellationToken cancellationToken)
    {
        string body = JsonSerializer.Serialize(payload, JsonOptions);
        using StringContent content = new(body, Encoding.UTF8, "application/json");
        content.Headers.ContentType = new MediaTypeHeaderValue("application/json") { CharSet = "utf-8" };
        return await Http.PostAsync(UrlOf(endpoint), content, cancellationToken).ConfigureAwait(false);
    }

    private static async Task<JsonDocument> ReadJsonAsync(
        HttpResponseMessage response,
        CancellationToken cancellationToken)
    {
        string text = await response.Content.ReadAsStringAsync(cancellationToken).ConfigureAwait(false);
        if (string.IsNullOrWhiteSpace(text))
        {
            throw new JsonException($"服务端返回空响应（HTTP {(int)response.StatusCode}）。");
        }

        JsonDocument document = JsonDocument.Parse(text);
        // 顶层不是对象时，后续 TryGetProperty 会抛 InvalidOperationException。
        if (document.RootElement.ValueKind != JsonValueKind.Object)
        {
            document.Dispose();
            throw new JsonException($"服务端返回了非对象的 JSON 根元素（HTTP {(int)response.StatusCode}）。");
        }

        return document;
    }

    /// <summary>
    /// 解析 Codex 分析结果。服务端返回的是原始分析 JSON，字段位置在不同版本间略有差异
    /// （顶层或 analysis 下），这里两种都认，避免服务端调整结构就直接失效。
    /// </summary>
    public static LogShareInsights ParseInsights(JsonElement root)
    {
        var insights = new LogShareInsights();

        JsonElement container = root;
        if (root.ValueKind == JsonValueKind.Object
            && root.TryGetProperty("analysis", out JsonElement analysis)
            && analysis.ValueKind == JsonValueKind.Object)
        {
            container = analysis;
        }

        insights.Id = ReadString(root, "id");
        insights.Name = ReadString(container, "name");
        insights.Type = ReadString(container, "type");
        insights.Version = ReadString(container, "version");
        insights.Title = ReadString(container, "title");

        insights.Problems = ReadMessages(container, "problems");
        insights.Information = ReadMessages(container, "information");
        if (insights.Problems.Count == 0 && insights.Information.Count == 0)
        {
            // 顶层也可能直接挂着一份 analysis。
            insights.Problems = ReadMessages(root, "problems");
            insights.Information = ReadMessages(root, "information");
        }

        return insights;
    }

    private static List<LogShareMessage> ReadMessages(JsonElement parent, string propertyName)
    {
        var result = new List<LogShareMessage>();
        if (parent.ValueKind != JsonValueKind.Object) return result;
        if (!parent.TryGetProperty(propertyName, out JsonElement array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            result.Add(new LogShareMessage
            {
                Message = ReadString(item, "message"),
                Counter = ReadInt(item, "counter") ?? 0,
                Solutions = ReadStringArray(item, "solutions"),
            });
        }

        return result;
    }

    private static bool IsSuccess(JsonElement root) =>
        root.ValueKind == JsonValueKind.Object
        && root.TryGetProperty("success", out JsonElement success)
        && success.ValueKind == JsonValueKind.True;

    private static string ReadString(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object) return string.Empty;
        if (!root.TryGetProperty(propertyName, out JsonElement value)) return string.Empty;

        return value.ValueKind switch
        {
            JsonValueKind.String => value.GetString() ?? string.Empty,
            JsonValueKind.Object or JsonValueKind.Array => value.GetRawText(),
            JsonValueKind.Null or JsonValueKind.Undefined => string.Empty,
            _ => value.ToString(),
        };
    }

    private static int? ReadInt(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty(propertyName, out JsonElement value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt32(out int number) => number,
            JsonValueKind.String when int.TryParse(value.GetString(), out int parsed) => parsed,
            _ => null,
        };
    }

    private static long? ReadLong(JsonElement root, string propertyName)
    {
        if (root.ValueKind != JsonValueKind.Object) return null;
        if (!root.TryGetProperty(propertyName, out JsonElement value)) return null;

        return value.ValueKind switch
        {
            JsonValueKind.Number when value.TryGetInt64(out long number) => number,
            JsonValueKind.String when long.TryParse(value.GetString(), out long parsed) => parsed,
            _ => null,
        };
    }

    private static List<string> ReadStringArray(JsonElement root, string propertyName)
    {
        var result = new List<string>();
        if (root.ValueKind != JsonValueKind.Object) return result;
        if (!root.TryGetProperty(propertyName, out JsonElement array)
            || array.ValueKind != JsonValueKind.Array)
        {
            return result;
        }

        foreach (JsonElement item in array.EnumerateArray())
        {
            if (item.ValueKind == JsonValueKind.String)
            {
                string text = item.GetString() ?? string.Empty;
                if (text.Length > 0) result.Add(text);
            }
        }

        return result;
    }
}
