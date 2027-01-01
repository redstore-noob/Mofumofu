using System;
using System.Net;
using System.Net.Http;
using System.Net.Http.Headers;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services;

internal sealed record LauncherAnnouncement(string Id, string Title, string Body, Uri? Url, string? ButtonText);

internal static class AnnouncementService
{
    private static readonly string[] Sources =
    [
        "https://project-mofumofu.online/announcement.json",
        "https://redstore-noob.github.io/announcement.json",
    ];

    private static readonly HttpClient Client = new(new SocketsHttpHandler
    {
        AllowAutoRedirect = false,
        AutomaticDecompression = DecompressionMethods.All,
        UseCookies = false,
    })
    {
        Timeout = TimeSpan.FromSeconds(4),
        MaxResponseContentBufferSize = 64 * 1024,
    };

    internal static async Task<LauncherAnnouncement?> FetchAsync(HttpClient? client = null)
    {
        client ??= Client;
        foreach (string source in Sources)
        {
            using var request = new HttpRequestMessage(HttpMethod.Get, source);
            request.Headers.Accept.Add(new MediaTypeWithQualityHeaderValue("application/json"));
            request.Headers.CacheControl = new CacheControlHeaderValue { NoCache = true };

            try
            {
                using HttpResponseMessage response = await client.SendAsync(request).ConfigureAwait(false);
                if (response.StatusCode == HttpStatusCode.NoContent) return null;
                response.EnsureSuccessStatusCode();
                byte[] json = await response.Content.ReadAsByteArrayAsync().ConfigureAwait(false);
                return Parse(json);
            }
            catch (Exception ex) when (ex is HttpRequestException or OperationCanceledException or JsonException)
            {
                // 不稳定的网络或无效的公告由镜像兜底，不打断启动。
            }
        }

        return null;
    }

    private static LauncherAnnouncement? Parse(ReadOnlySpan<byte> json)
    {
        if (json.StartsWith("\uFEFF"u8)) json = json[3..];
        var data = JsonSerializer.Deserialize(json, AnnouncementJsonContext.Default.AnnouncementPayload);
        if (data is null) return null;

        string id = data.Id?.Trim() ?? string.Empty;
        string title = data.Title?.Trim() ?? string.Empty;
        string body = data.Body?.Trim() ?? string.Empty;
        string? buttonText = data.ButtonText?.Trim();
        if (id.Length is 0 or > 128 || title.Length is 0 or > 120 || body.Length is 0 or > 12000 ||
            buttonText?.Length > 32)
            throw new JsonException("Invalid announcement fields.");

        Uri? url = null;
        if (!string.IsNullOrWhiteSpace(data.Url) &&
            (!Uri.TryCreate(data.Url.Trim(), UriKind.Absolute, out url) ||
             url.Scheme is not ("http" or "https") || url.UserInfo.Length > 0))
            throw new JsonException("Invalid announcement URL.");

        return new LauncherAnnouncement(id, title, body, url, buttonText);
    }
}

internal sealed record AnnouncementPayload(string? Id, string? Title, string? Body, string? Url, string? ButtonText);

[JsonSourceGenerationOptions(PropertyNamingPolicy = JsonKnownNamingPolicy.CamelCase)]
[JsonSerializable(typeof(AnnouncementPayload))]
internal sealed partial class AnnouncementJsonContext : JsonSerializerContext;
