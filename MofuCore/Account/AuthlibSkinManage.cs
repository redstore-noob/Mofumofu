using System.Net;
using System.Net.Http.Headers;
using System.Text;
using System.Text.Json;

using MofuCore.Config;
namespace MofuCore.Account;

/// <summary>皮肤站默认档案中解析出的贴图；URL 已通过元数据 skinDomains 白名单校验后才下载。</summary>
public sealed class AuthlibTextures
{
    public byte[] Skin { get; init; } = [];
    public byte[]? Cape { get; init; }
    public bool Slim { get; init; }
}

public partial class AuthlibAccountManage
{
    private const long ProfileMaximumBytes = 512L * 1024;
    private const long ErrorBodyMaximumBytes = 32L * 1024;

    /// <summary>
    /// 读取当前选中角色的皮肤与披风。贴图地址来自皮肤站返回的 Base64 textures 属性，
    /// 但只有 HTTPS 且主机命中 Yggdrasil 元数据 skinDomains 白名单时才下载；
    /// 没有公开档案或没有皮肤时返回 null，调用方继续使用本地/内置预览。
    /// </summary>
    public async Task<AuthlibTextures?> FetchTexturesAsync(AuthlibCredential credential, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        string apiRoot = RequireHttpsRoot(credential.ApiRoot);
        string profileId = RequireProfileId(credential.ProfileUuid);
        string metadata = credential.YggdrasilMetadata;
        if (string.IsNullOrWhiteSpace(metadata))
        {
            // 旧版本保存的凭据可能没有原始元数据，此时才补取一次（不自动落盘）。
            metadata = (await RequestMetadataAsync(apiRoot, cancellationToken).ConfigureAwait(false)).Metadata;
        }

        IReadOnlyList<string> skinDomains = ParseSkinDomains(metadata);
        string profileUrl = $"{apiRoot}/sessionserver/session/minecraft/profile/{profileId}";
        string profileBody;
        HttpStatusCode profileStatus;
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(profileUrl, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            profileStatus = response.StatusCode;
            if (profileStatus is HttpStatusCode.NoContent or HttpStatusCode.NotFound) return null;
            if (!response.IsSuccessStatusCode)
            {
                throw new AuthlibAuthenticationException($"读取皮肤站档案失败（HTTP {(int)profileStatus}）。");
            }

            profileBody = await ReadBoundedTextAsync(response, ProfileMaximumBytes, "皮肤站档案响应超过体积上限。", cancellationToken).ConfigureAwait(false);
        }
        catch (AuthlibAuthenticationException) { throw; }
        catch (HttpRequestException e)
        {
            throw new AuthlibAuthenticationException($"读取皮肤站档案失败：无法连接 {HostOf(profileUrl)}", false, e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthlibAuthenticationException($"读取皮肤站档案超时：{HostOf(profileUrl)}", false, e);
        }
        catch (IOException e)
        {
            throw new AuthlibAuthenticationException($"读取皮肤站档案失败：{e.Message}", false, e);
        }

        string? encodedTextures = null;
        try
        {
            using JsonDocument document = JsonDocument.Parse(profileBody);
            JsonElement root = document.RootElement;
            if (root.ValueKind != JsonValueKind.Object) return null;
            // 个别实现直接返回 textures 对象而不包 properties，按同样结构读取。
            if (root.TryGetProperty("textures", out JsonElement direct) && direct.ValueKind == JsonValueKind.Object)
            {
                return await DownloadTexturesAsync(direct, skinDomains, cancellationToken).ConfigureAwait(false);
            }

            if (!root.TryGetProperty("properties", out JsonElement properties) || properties.ValueKind != JsonValueKind.Array) return null;
            foreach (JsonElement property in properties.EnumerateArray())
            {
                if (property.ValueKind == JsonValueKind.Object &&
                    property.TryGetProperty("name", out JsonElement name) && name.ValueKind == JsonValueKind.String &&
                    string.Equals(name.GetString(), "textures", StringComparison.OrdinalIgnoreCase) &&
                    property.TryGetProperty("value", out JsonElement value) && value.ValueKind == JsonValueKind.String &&
                    !string.IsNullOrWhiteSpace(value.GetString()))
                {
                    encodedTextures = value.GetString();
                    break;
                }
            }
        }
        catch (JsonException e)
        {
            throw new AuthlibAuthenticationException("皮肤站档案响应格式无效。", false, e);
        }

        if (encodedTextures is null) return null;
        try
        {
            byte[] decoded = Convert.FromBase64String(encodedTextures);
            using JsonDocument texturesDocument = JsonDocument.Parse(decoded);
            JsonElement textures = texturesDocument.RootElement;
            if (textures.ValueKind == JsonValueKind.Object && textures.TryGetProperty("textures", out JsonElement nested))
            {
                if (nested.ValueKind != JsonValueKind.Object)
                {
                    throw new AuthlibAuthenticationException("皮肤站返回的贴图属性格式无效。");
                }

                textures = nested;
            }

            if (textures.ValueKind != JsonValueKind.Object)
            {
                throw new AuthlibAuthenticationException("皮肤站返回的贴图属性格式无效。");
            }

            return await DownloadTexturesAsync(textures, skinDomains, cancellationToken).ConfigureAwait(false);
        }
        catch (FormatException e)
        {
            throw new AuthlibAuthenticationException("皮肤站返回的贴图属性无法解码。", false, e);
        }
        catch (JsonException e)
        {
            throw new AuthlibAuthenticationException("皮肤站返回的贴图属性格式无效。", false, e);
        }
    }

    private async Task<AuthlibTextures?> DownloadTexturesAsync(JsonElement textures, IReadOnlyList<string> skinDomains, CancellationToken cancellationToken)
    {
        string? skinUrl = ReadTextureUrl(textures, "SKIN", out bool slim);
        string? capeUrl = ReadTextureUrl(textures, "CAPE", out _);
        if (skinUrl is null && capeUrl is null) return null;
        if (skinUrl is null) return null;
        Uri skinUri = RequireAllowedTextureUri(skinUrl, skinDomains);
        Uri? capeUri = capeUrl is null ? null : RequireAllowedTextureUri(capeUrl, skinDomains);
        byte[] skin = await DownloadTextureAsync(skinUri, "皮肤", cancellationToken).ConfigureAwait(false);
        byte[]? cape = capeUri is null ? null : await DownloadTextureAsync(capeUri, "披风", cancellationToken).ConfigureAwait(false);
        return new AuthlibTextures { Skin = skin, Cape = cape, Slim = slim };
    }

    private static string? ReadTextureUrl(JsonElement textures, string key, out bool slim)
    {
        slim = false;
        if (!textures.TryGetProperty(key, out JsonElement entry) || entry.ValueKind != JsonValueKind.Object) return null;
        if (!entry.TryGetProperty("url", out JsonElement urlElement) || urlElement.ValueKind != JsonValueKind.String) return null;
        string? url = urlElement.GetString()?.Trim();
        if (string.IsNullOrEmpty(url)) return null;
        if (key == "SKIN" && entry.TryGetProperty("metadata", out JsonElement metadata) && metadata.ValueKind == JsonValueKind.Object &&
            metadata.TryGetProperty("model", out JsonElement model) && model.ValueKind == JsonValueKind.String)
        {
            slim = string.Equals(model.GetString(), "slim", StringComparison.OrdinalIgnoreCase);
        }

        return url;
    }

    private async Task<byte[]> DownloadTextureAsync(Uri uri, string purpose, CancellationToken cancellationToken)
    {
        try
        {
            using HttpResponseMessage response = await _http.GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            // HttpClient 会自动跟随重定向；最终地址仍必须满足 HTTPS 与皮肤域名白名单，防止被跳转到任意外站或明文地址。
            Uri? finalUri = response.RequestMessage?.RequestUri;
            if (finalUri is not null && (finalUri.Scheme != Uri.UriSchemeHttps || !string.Equals(finalUri.Host, uri.Host, StringComparison.OrdinalIgnoreCase)))
            {
                throw new AuthlibAuthenticationException($"皮肤站{purpose}地址被重定向到不受信任的来源。");
            }

            if (!response.IsSuccessStatusCode)
            {
                throw new AuthlibAuthenticationException($"下载皮肤站{purpose}失败（HTTP {(int)response.StatusCode}）。");
            }

            return await ReadBoundedBytesAsync(response, SizeLimits.SkinTextureMaximumBytes, $"皮肤站{purpose}贴图超过 4 MiB 上限。", cancellationToken).ConfigureAwait(false);
        }
        catch (AuthlibAuthenticationException) { throw; }
        catch (HttpRequestException e)
        {
            throw new AuthlibAuthenticationException($"下载皮肤站{purpose}失败：无法连接 {uri.Host}", false, e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthlibAuthenticationException($"下载皮肤站{purpose}超时：{uri.Host}", false, e);
        }
        catch (IOException e)
        {
            throw new AuthlibAuthenticationException($"下载皮肤站{purpose}失败：{e.Message}", false, e);
        }
    }

    /// <summary>向皮肤站提交 PNG 皮肤（PUT /api/user/profile/{uuid}/skin，Bearer 访问令牌与 multipart model/file）。</summary>
    public async Task UploadSkinAsync(AuthlibCredential credential, byte[] pngBytes, bool slim, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(credential);
        if (pngBytes is null || pngBytes.Length == 0)
        {
            throw new AuthlibAuthenticationException("皮肤文件为空。");
        }

        if (string.IsNullOrWhiteSpace(credential.AccessToken))
        {
            throw new AuthlibAuthenticationException("皮肤站账号没有访问令牌，请重新登录。");
        }

        string apiRoot = RequireHttpsRoot(credential.ApiRoot);
        string profileId = RequireProfileId(credential.ProfileUuid);
        string endpoint = $"{apiRoot}/api/user/profile/{profileId}/skin";
        using MultipartFormDataContent form = new();
        form.Add(new StringContent(slim ? "slim" : string.Empty, Encoding.UTF8), "model");
        ByteArrayContent file = new(pngBytes);
        file.Headers.ContentType = new MediaTypeHeaderValue("image/png");
        form.Add(file, "file", "skin.png");
        using HttpRequestMessage request = new(HttpMethod.Put, endpoint) { Content = form };
        request.Headers.Authorization = new AuthenticationHeaderValue("Bearer", credential.AccessToken.Trim());
        try
        {
            using HttpResponseMessage response = await _http.SendAsync(request, HttpCompletionOption.ResponseHeadersRead, cancellationToken).ConfigureAwait(false);
            if (response.IsSuccessStatusCode) return;
            string body = string.Empty;
            try { body = await ReadBoundedTextAsync(response, ErrorBodyMaximumBytes, string.Empty, cancellationToken).ConfigureAwait(false); }
            catch (Exception e) when (e is IOException or AuthlibAuthenticationException) { }
            string detail = ExtractSkinErrorMessage(body);
            int status = (int)response.StatusCode;
            string prefix = status is 401 or 403
                ? $"皮肤站拒绝了皮肤上传（HTTP {status}），请重新登录后再试。"
                : $"上传皮肤到皮肤站失败（HTTP {status}）。";
            throw new AuthlibAuthenticationException(string.IsNullOrEmpty(detail) ? prefix : $"{prefix}{detail}");
        }
        catch (AuthlibAuthenticationException) { throw; }
        catch (HttpRequestException e)
        {
            throw new AuthlibAuthenticationException($"上传皮肤失败：无法连接皮肤站 {HostOf(endpoint)}", false, e);
        }
        catch (TaskCanceledException e) when (!cancellationToken.IsCancellationRequested)
        {
            throw new AuthlibAuthenticationException($"上传皮肤超时：皮肤站 {HostOf(endpoint)} 没有响应（请检查网络后重试）", false, e);
        }
        catch (IOException e)
        {
            throw new AuthlibAuthenticationException($"上传皮肤失败：{e.Message}", false, e);
        }
    }

    private static string ExtractSkinErrorMessage(string body)
    {
        if (string.IsNullOrWhiteSpace(body)) return string.Empty;
        try
        {
            using JsonDocument document = JsonDocument.Parse(body);
            if (document.RootElement.ValueKind != JsonValueKind.Object) return string.Empty;
            foreach (string key in new[] { "errorMessage", "error", "message" })
            {
                if (document.RootElement.TryGetProperty(key, out JsonElement value) && value.ValueKind == JsonValueKind.String)
                {
                    string message = value.GetString()?.Trim() ?? string.Empty;
                    if (message.Length > 0) return message.Length <= 160 ? message : message[..160] + "…";
                }
            }
        }
        catch (JsonException) { }
        return string.Empty;
    }

    private static string RequireHttpsRoot(string? value)
    {
        if (string.IsNullOrWhiteSpace(value) || !Uri.TryCreate(value.Trim(), UriKind.Absolute, out Uri? uri) ||
            uri.Scheme != Uri.UriSchemeHttps || string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0 ||
            uri.Query.Length > 0 || uri.Fragment.Length > 0)
        {
            throw new AuthlibAuthenticationException("皮肤站地址无效，仅支持不含凭据的 HTTPS 地址。");
        }

        return uri.GetLeftPart(UriPartial.Path).TrimEnd('/');
    }

    private static string RequireProfileId(string? value)
    {
        string profileId = NormalizeProfileId(value);
        if (profileId.Length != 32 || !profileId.All(Uri.IsHexDigit))
        {
            throw new AuthlibAuthenticationException("皮肤站角色的 UUID 无效，请重新登录。");
        }

        return profileId;
    }

    private static IReadOnlyList<string> ParseSkinDomains(string metadata)
    {
        try
        {
            using JsonDocument document = JsonDocument.Parse(metadata);
            if (document.RootElement.ValueKind != JsonValueKind.Object ||
                !document.RootElement.TryGetProperty("skinDomains", out JsonElement domains) || domains.ValueKind != JsonValueKind.Array)
            {
                return Array.Empty<string>();
            }

            List<string> result = [];
            foreach (JsonElement domain in domains.EnumerateArray())
            {
                if (domain.ValueKind != JsonValueKind.String) continue;
                string entry = domain.GetString()?.Trim().TrimEnd('.').ToLowerInvariant() ?? string.Empty;
                bool suffix = entry.StartsWith('.');
                string bare = suffix ? entry[1..] : entry;
                if (bare.Length == 0 || bare.Contains('/') || bare.Contains(':') || bare.Contains('*') || bare.Any(char.IsWhiteSpace)) continue;
                result.Add(suffix ? "." + bare : bare);
            }

            return result;
        }
        catch (JsonException e)
        {
            throw new AuthlibAuthenticationException("皮肤站元数据格式无效，无法确认贴图域名白名单。", false, e);
        }
    }

    private static Uri RequireAllowedTextureUri(string value, IReadOnlyList<string> skinDomains)
    {
        if (!Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) || uri.Scheme != Uri.UriSchemeHttps ||
            string.IsNullOrEmpty(uri.Host) || uri.UserInfo.Length > 0 || uri.IsDefaultPort == false && uri.Port == 0)
        {
            throw new AuthlibAuthenticationException("皮肤站返回的贴图地址不安全，仅允许经过白名单验证的 HTTPS 地址。");
        }

        string host = uri.Host.TrimEnd('.').ToLowerInvariant();
        bool allowed = false;
        foreach (string entry in skinDomains)
        {
            if (entry.StartsWith('.'))
            {
                string suffix = entry[1..];
                if (host.Length > suffix.Length + 1 && host.EndsWith("." + suffix, StringComparison.Ordinal)) { allowed = true; break; }
            }
            else if (string.Equals(host, entry, StringComparison.Ordinal)) { allowed = true; break; }
        }

        if (!allowed)
        {
            throw new AuthlibAuthenticationException("皮肤站返回的贴图地址不在该皮肤站的 skinDomains 白名单内，已拒绝加载。");
        }

        return uri;
    }

    private static async Task<byte[]> ReadBoundedBytesAsync(HttpResponseMessage response, long maximumBytes, string tooLargeMessage, CancellationToken cancellationToken)
    {
        if (response.Content.Headers.ContentLength is long declared && declared > maximumBytes)
        {
            throw new AuthlibAuthenticationException(tooLargeMessage);
        }

        await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
        using MemoryStream buffer = new();
        byte[] chunk = new byte[16 * 1024];
        long total = 0;
        while (true)
        {
            int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
            if (read == 0) break;
            total += read;
            if (total > maximumBytes) throw new AuthlibAuthenticationException(tooLargeMessage);
            buffer.Write(chunk, 0, read);
        }

        return buffer.ToArray();
    }

    private static async Task<string> ReadBoundedTextAsync(HttpResponseMessage response, long maximumBytes, string tooLargeMessage, CancellationToken cancellationToken)
    {
        byte[] bytes = await ReadBoundedBytesAsync(response, maximumBytes, tooLargeMessage, cancellationToken).ConfigureAwait(false);
        return Encoding.UTF8.GetString(bytes);
    }
}
