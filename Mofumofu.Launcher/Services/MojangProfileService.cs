using System;
using System.IO;
using System.Net;
using System.Net.Http;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.Launcher.Models;
using MofuCore.Config;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// Mojang 档案抓取（用户名 → UUID → 贴图 URL → data URI）与 24 小时磁盘缓存。
/// 网络不可用 / 档案不存在时静默返回 <c>null</c>，由调用方回退。
/// </summary>
internal static class MojangProfileService
{
    private const string HttpUserAgent = "Mofumofu.Launcher/1.0 (skin-preview)";
    private const long MaxTextureBytes = SizeLimits.SkinTextureMaximumBytes;
    private static readonly TimeSpan CacheTtl = TimeSpan.FromHours(24);
    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = false };
    private static readonly HttpClient Http = CreateHttpClient();

    private static HttpClient CreateHttpClient()
    {
        var handler = new SocketsHttpHandler { AutomaticDecompression = DecompressionMethods.All };
        var client = new HttpClient(handler) { Timeout = TimeSpan.FromSeconds(10) };
        client.DefaultRequestHeaders.TryAddWithoutValidation("User-Agent", HttpUserAgent);

        return client;
    }

    // ---------------- Mojang 档案 ----------------

    internal static async Task<SkinTexture?> FetchAsync(
        string username, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(username)) return null;

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(10));

        try
        {
            var name = username.Trim();
            var userUrl = $"https://api.mojang.com/users/profiles/minecraft/{Uri.EscapeDataString(name)}";
            using var userResponse = await Http.GetAsync(
                userUrl, HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!userResponse.IsSuccessStatusCode) return null;

            var userJson = await userResponse.Content.ReadAsStringAsync(timeout.Token);
            using var userDocument = JsonDocument.Parse(userJson);
            if (!userDocument.RootElement.TryGetProperty("id", out var idElement)) return null;
            var uuid = idElement.GetString();
            if (string.IsNullOrWhiteSpace(uuid)) return null;

            var displayName = userDocument.RootElement.TryGetProperty("name", out var nameElement)
                ? nameElement.GetString()
                : name;

            using var profileResponse = await Http.GetAsync(
                $"https://sessionserver.mojang.com/session/minecraft/profile/{uuid}",
                HttpCompletionOption.ResponseHeadersRead, timeout.Token);
            if (!profileResponse.IsSuccessStatusCode) return null;

            var profileJson = await profileResponse.Content.ReadAsStringAsync(timeout.Token);
            var textures = ParseTextures(profileJson);
            if (textures is not { } set || set.SkinUrl.Length == 0) return null;

            var skinBytes = await DownloadBytesAsync(set.SkinUrl, timeout.Token);
            if (skinBytes is null) return null;

            byte[]? capeBytes = null;
            if (!string.IsNullOrWhiteSpace(set.CapeUrl))
            {
                capeBytes = await DownloadBytesAsync(set.CapeUrl, timeout.Token);
            }

            return new SkinTexture(
                string.IsNullOrWhiteSpace(displayName) ? name : displayName,
                SkinTextureService.ToDataUrl(skinBytes),
                capeBytes is null ? null : SkinTextureService.ToDataUrl(capeBytes),
                set.Slim,
                "mojang");
        }
        catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
        {
            throw;
        }
        catch (Exception error) when (error is OperationCanceledException or HttpRequestException
                                          or JsonException or IOException)
        {
            // 网络不可用 / 档案不存在：静默回退
            return null;
        }
    }

    private static (string SkinUrl, string? CapeUrl, bool Slim)? ParseTextures(string profileJson)
    {
        using var document = JsonDocument.Parse(profileJson);
        if (!document.RootElement.TryGetProperty("properties", out var properties)
            || properties.ValueKind != JsonValueKind.Array)
        {
            return null;
        }

        foreach (var property in properties.EnumerateArray())
        {
            if (!property.TryGetProperty("name", out var nameElement)
                || !string.Equals(nameElement.GetString(), "textures", StringComparison.Ordinal))
            {
                continue;
            }

            if (!property.TryGetProperty("value", out var valueElement)) continue;

            var encoded = valueElement.GetString();
            if (string.IsNullOrWhiteSpace(encoded)) continue;

            string decoded;
            try
            {
                decoded = Encoding.UTF8.GetString(Convert.FromBase64String(encoded));
            }
            catch (FormatException)
            {
                continue;
            }

            using var payload = JsonDocument.Parse(decoded);
            if (!payload.RootElement.TryGetProperty("textures", out var textures)) return null;

            string? skinUrl = null;
            string? capeUrl = null;
            var slim = false;

            if (textures.TryGetProperty("SKIN", out var skin))
            {
                if (skin.TryGetProperty("url", out var skinUrlElement))
                {
                    skinUrl = NormalizeTextureUrl(skinUrlElement.GetString());
                }

                if (skin.TryGetProperty("metadata", out var metadata)
                    && metadata.TryGetProperty("model", out var modelElement)
                    && string.Equals(modelElement.GetString(), "slim", StringComparison.OrdinalIgnoreCase))
                {
                    slim = true;
                }
            }

            if (textures.TryGetProperty("CAPE", out var cape)
                && cape.TryGetProperty("url", out var capeUrlElement))
            {
                capeUrl = NormalizeTextureUrl(capeUrlElement.GetString());
            }

            return (skinUrl ?? string.Empty, capeUrl, slim);
        }

        return null;
    }

    /// <summary>贴图地址归一化：https 直接用；http 仅 textures.minecraft.net 升级为 https。</summary>
    private static string? NormalizeTextureUrl(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return null;
        if (!Uri.TryCreate(value, UriKind.Absolute, out var uri)) return null;
        if (uri.Scheme == Uri.UriSchemeHttps) return uri.ToString();

        if (uri.Scheme == Uri.UriSchemeHttp
            && string.Equals(uri.Host, "textures.minecraft.net", StringComparison.OrdinalIgnoreCase))
        {
            return "https://textures.minecraft.net" + uri.AbsolutePath;
        }

        return null;
    }

    private static async Task<byte[]?> DownloadBytesAsync(string url, CancellationToken cancellationToken)
    {
        using var response = await Http.GetAsync(url, HttpCompletionOption.ResponseHeadersRead, cancellationToken);
        if (!response.IsSuccessStatusCode) return null;
        if (response.Content.Headers.ContentLength is > MaxTextureBytes) return null;

        await using var stream = await response.Content.ReadAsStreamAsync(cancellationToken);
        using var buffer = new MemoryStream();
        await stream.CopyToAsync(buffer, cancellationToken);
        if (buffer.Length == 0 || buffer.Length > MaxTextureBytes) return null;

        return buffer.ToArray();
    }

    // ---------------- 档案缓存 ----------------

    /// <summary>档案缓存条目；<see cref="FetchedAt"/> 为抓取时刻的 Unix 秒。</summary>
    internal sealed class ProfileCacheEntry
    {
        public string Name { get; set; } = string.Empty;
        public string? Skin { get; set; }
        public string? Cape { get; set; }
        public bool Slim { get; set; }
        public long FetchedAt { get; set; }

        /// <summary>转成来源标记为 <c>cache</c> 的皮肤贴图。</summary>
        public SkinTexture ToTexture() => new(Name, Skin, Cape, Slim, "cache");
    }

    /// <summary>缓存是否仍在 24 小时有效期内。</summary>
    internal static bool IsFresh(ProfileCacheEntry entry) =>
        entry.FetchedAt > 0
        && DateTimeOffset.UtcNow.ToUnixTimeSeconds() - entry.FetchedAt < (long)CacheTtl.TotalSeconds;

    /// <summary>读取账号的档案缓存；文件不存在、损坏或没有皮肤贴图时返回 <c>null</c>。</summary>
    internal static ProfileCacheEntry? ReadCache(string username)
    {
        try
        {
            var path = SkinHeadService.ProfileCachePath(username);
            if (!File.Exists(path)) return null;

            var entry = JsonSerializer.Deserialize<ProfileCacheEntry>(File.ReadAllText(path), JsonOptions);

            return entry is { Skin.Length: > 0 } ? entry : null;
        }
        catch (Exception error) when (error is IOException or JsonException)
        {
            return null;
        }
    }

    internal static void WriteCache(string username, SkinTexture texture)
    {
        if (string.IsNullOrEmpty(texture.SkinDataUrl)) return;

        try
        {
            var path = SkinHeadService.ProfileCachePath(username);
            Directory.CreateDirectory(Path.GetDirectoryName(path)!);
            var entry = new ProfileCacheEntry
            {
                Name = texture.Name,
                Skin = texture.SkinDataUrl,
                Cape = texture.CapeDataUrl,
                Slim = texture.Slim,
                FetchedAt = DateTimeOffset.UtcNow.ToUnixTimeSeconds(),
            };

            var temp = path + ".tmp";
            File.WriteAllText(temp, JsonSerializer.Serialize(entry, JsonOptions));
            File.Move(temp, path, overwrite: true);
        }
        catch (IOException)
        {
            // 缓存写失败不影响本次使用
        }
    }

    /// <summary>删除账号的档案缓存（删除账号时调用，避免残留皮肤 / 披风数据）。</summary>
    internal static void DeleteCache(string username)
    {
        if (string.IsNullOrWhiteSpace(username)) return;

        try
        {
            var path = SkinHeadService.ProfileCachePath(username);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 缓存删不掉不影响账号删除本身
        }
    }
}
