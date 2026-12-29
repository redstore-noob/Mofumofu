using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using Avalonia.Media.Imaging;
using Mofumofu.Launcher.Models;
using MofuCore.Account;
using L = Mofumofu.Launcher.Localization.Localization;
using MofuCore.Config;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 皮肤解析入口与本地自定义皮肤 / 披风文件。
/// 解析顺序：本机自定义皮肤 → Mojang 档案（含 24h 缓存，见 <see cref="MojangProfileService"/>）
/// → 客户端 jar 内置贴图（见 <see cref="ClientSkinExtractor"/>）→ 启动器内嵌贴图。
/// </summary>
internal static class SkinTextureService
{
    private const long MaxTextureBytes = SizeLimits.SkinTextureMaximumBytes;

    private static readonly string DefaultRootDirectory = Path.Combine(
        Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
        "Mofumofu.Launcher", "skins");

    private static string? _rootOverride;

    /// <summary>测试可替换皮肤站贴图读取；生产默认为空，走保存的皮肤站凭据真实请求。</summary>
    internal static Func<AccountRow, CancellationToken, Task<AuthlibTextures?>>? AuthlibTexturesOverride { get; set; }

    /// <summary>
    /// 本地皮肤 / 披风 / 档案缓存的根目录；默认位于 LocalAppData。
    /// 设为 <c>null</c> 或空串恢复默认；测试可临时指向临时目录，避免读写真实用户数据。
    /// </summary>
    internal static string RootDirectory
    {
        get => _rootOverride ?? DefaultRootDirectory;
        set => _rootOverride = string.IsNullOrWhiteSpace(value) ? null : value;
    }

    private static string CustomDirectory => Path.Combine(RootDirectory, "custom");

    /// <summary>离线皮肤目录（顺序即展示顺序）。</summary>
    public static IReadOnlyList<OfflineSkinChoice> Catalog { get; } = new[]
    {
        new OfflineSkinChoice("steve", "Steve", false),
        new OfflineSkinChoice("alex", "Alex", true),
        new OfflineSkinChoice("noor", "Noor", true),
        new OfflineSkinChoice("sunny", "Sunny", false),
        new OfflineSkinChoice("ari", "Ari", true),
        new OfflineSkinChoice("zuri", "Zuri", true),
        new OfflineSkinChoice("makena", "Makena", false),
        new OfflineSkinChoice("kai", "Kai", true),
        new OfflineSkinChoice("efe", "Efe", true),
    };

    public static OfflineSkinChoice FindChoice(string? id) =>
        Catalog.FirstOrDefault(choice => string.Equals(choice.Id, id, StringComparison.OrdinalIgnoreCase))
        ?? Catalog[0];

    // ---------------- 对外解析 ----------------

    public static async Task<SkinTexture?> ResolveAsync(
        AccountRow row, bool slimHint, bool forceRefresh, CancellationToken cancellationToken)
    {
        // 1) 用户自选的本地皮肤优先（仅本机预览）
        if (row.CustomSkinPath is { Length: > 0 } customPath && File.Exists(customPath))
        {
            var customData = TryReadDataUrl(customPath);
            if (customData is not null)
            {
                return WithLocalCape(new SkinTexture(row.Name, customData, null, slimHint, "custom"), row);
            }
        }

        // 2) 正版账号：本地缓存（24h）→ Mojang 档案 → 过期缓存兜底
        if (row.IsMicrosoft)
        {
            var cached = MojangProfileService.ReadCache(row.Name);
            if (!forceRefresh && cached is not null && MojangProfileService.IsFresh(cached))
            {
                return WithLocalCape(cached.ToTexture(), row);
            }

            var fetched = await MojangProfileService.FetchAsync(row.Name, cancellationToken, row.Uuid);
            if (fetched is not null)
            {
                MojangProfileService.WriteCache(row.Name, fetched);

                return WithLocalCape(fetched, row);
            }

            if (cached is not null && !string.IsNullOrEmpty(cached.Skin))
            {
                return WithLocalCape(cached.ToTexture(), row);
            }
        }

        // 2.5) 皮肤站角色：按元数据 skinDomains 白名单读取档案贴图；无档案或网络失败时回退本地预览。
        if (row.IsAuthlib)
        {
            try
            {
                AuthlibTextures? textures = await FetchAuthlibTexturesAsync(row, cancellationToken);
                if (textures is { Skin.Length: > 0 })
                {
                    return WithLocalCape(new SkinTexture(
                        row.Name,
                        ToDataUrl(textures.Skin),
                        textures.Cape is { Length: > 0 } cape ? ToDataUrl(cape) : null,
                        textures.Slim,
                        "authlib"), row);
                }
            }
            catch (OperationCanceledException) when (cancellationToken.IsCancellationRequested)
            {
                throw;
            }
            catch (Exception)
            {
                // 皮肤站暂时不可达或贴图被白名单拒绝：使用本机/内置预览，不阻断账户页。
            }
        }

        // 3) 离线目录：客户端 jar 里的官方 Steve / Alex 等贴图
        var choice = FindChoice(row.OfflineSkinId);
        var bytes = await ClientSkinExtractor.ResolveDefaultBytesAsync(choice, cancellationToken);
        if (bytes is null) return await ResolveEmbeddedAsync(row, cancellationToken);

        return WithLocalCape(
            new SkinTexture(row.Name, ToDataUrl(bytes), null, choice.Slim, "client-jar"), row);
    }

    /// <summary>无网络、无缓存、无客户端 jar 时也必须给出完整皮肤，而不是白模。</summary>
    public static async Task<SkinTexture?> ResolveEmbeddedAsync(
        AccountRow row, CancellationToken cancellationToken)
    {
        var choice = FindChoice(row.OfflineSkinId);
        var bytes = await ClientSkinExtractor.ReadEmbeddedDefaultAsync(choice.Slim, cancellationToken);
        if (bytes is null) return null;

        return WithLocalCape(
            new SkinTexture(row.Name, ToDataUrl(bytes), null, choice.Slim, "builtin"), row);
    }

    private static async Task<AuthlibTextures?> FetchAuthlibTexturesAsync(AccountRow row, CancellationToken cancellationToken)
    {
        if (AuthlibTexturesOverride is { } provider) return await provider(row, cancellationToken);
        var handle = new MinecraftTokenHandle();
        AuthlibCredential? credential = FindAuthlibCredential(handle.LoadAuthlibCredentials(), row);
        return credential is null ? null : await handle.Authlib.FetchTexturesAsync(credential, cancellationToken);
    }

    /// <summary>按角色 UUID 与 API 根匹配已保存的皮肤站凭据；旧数据没有记录绑定时才退回账户名。</summary>
    internal static AuthlibCredential? FindAuthlibCredential(IEnumerable<AuthlibCredential> credentials, AccountRow row)
    {
        string uuid = NormalizeAuthlibId(row.AuthlibProfileUuid);
        string root = row.AuthlibApiRoot.Trim().TrimEnd('/');
        AuthlibCredential? nameMatch = null;
        foreach (AuthlibCredential credential in credentials)
        {
            string candidateId = NormalizeAuthlibId(credential.ProfileUuid);
            string candidateRoot = credential.ApiRoot.Trim().TrimEnd('/');
            bool rootMatches = root.Length == 0 || string.Equals(root, candidateRoot, StringComparison.OrdinalIgnoreCase);
            if (uuid.Length > 0 && candidateId.Length > 0)
            {
                if (string.Equals(uuid, candidateId, StringComparison.Ordinal) && rootMatches) return credential;
                continue;
            }

            string name = string.IsNullOrWhiteSpace(credential.ProfileName) ? credential.Username : credential.ProfileName;
            if (string.Equals(name, row.Name, StringComparison.OrdinalIgnoreCase) && rootMatches) nameMatch ??= credential;
        }

        return nameMatch;
    }

    private static string NormalizeAuthlibId(string? value) =>
        (value ?? string.Empty).Trim().Replace("-", string.Empty).ToLowerInvariant();

    /// <summary>账号设置了本地自定义披风时，用它替换纹理结果里的披风（官方披风优先级低于本地披风）。</summary>
    private static SkinTexture WithLocalCape(SkinTexture texture, AccountRow row)
    {
        var cape = ReadCapeDataUrl(row.Name);

        return cape is null
            ? texture
            : texture with { CapeDataUrl = cape };
    }

    public static async Task<byte[]?> ResolveCatalogBytesAsync(
        OfflineSkinChoice choice, CancellationToken cancellationToken) =>
        await ClientSkinExtractor.ResolveDefaultBytesAsync(choice, cancellationToken);

    // ---------------- 本地自定义皮肤 ----------------

    public static string CustomSkinPath(string accountName) =>
        Path.Combine(CustomDirectory, Sanitize(accountName) + ".png");

    public static string? ExistingCustomSkin(string accountName)
    {
        var path = CustomSkinPath(accountName);
        if (File.Exists(path)) return path;

        // 兼容旧版本按旧清洗规则保存的自定义皮肤：新哈希路径不存在时回读旧文件名
        string legacy = Path.Combine(CustomDirectory, LegacySanitizeAccountFileName(accountName) + ".png");
        return !string.Equals(path, legacy, StringComparison.Ordinal) && File.Exists(legacy) ? legacy : null;
    }

    public static string SaveCustomSkin(string sourcePath, string accountName)
    {
        var target = CustomSkinPath(accountName);
        Directory.CreateDirectory(CustomDirectory);
        File.Copy(sourcePath, target, overwrite: true);

        return target;
    }

    /// <summary>删除账号的本地自定义皮肤（删除账号时调用，避免同名新账号顶着旧皮肤）。</summary>
    public static void DeleteCustomSkin(string accountName)
    {
        try
        {
            var path = CustomSkinPath(accountName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 删除失败等价于没有自定义皮肤
        }
    }

    // ---------------- 本地自定义披风（仅启动器预览） ----------------

    private static string CapeDirectory => Path.Combine(RootDirectory, "capes");

    public static string CapePath(string accountName) =>
        Path.Combine(CapeDirectory, Sanitize(accountName) + ".png");

    public static string? ExistingCape(string accountName)
    {
        var path = CapePath(accountName);
        if (File.Exists(path)) return path;

        string legacy = Path.Combine(CapeDirectory, LegacySanitizeAccountFileName(accountName) + ".png");
        return !string.Equals(path, legacy, StringComparison.Ordinal) && File.Exists(legacy) ? legacy : null;
    }

    public static string SaveCape(string sourcePath, string accountName)
    {
        var target = CapePath(accountName);
        Directory.CreateDirectory(CapeDirectory);
        File.Copy(sourcePath, target, overwrite: true);

        return target;
    }

    public static void DeleteCape(string accountName)
    {
        try
        {
            var path = CapePath(accountName);
            if (File.Exists(path)) File.Delete(path);
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            // 删除失败等价于没有自定义披风
        }
    }

    /// <summary>读取账号的自定义披风并转 data URL；没有或读取失败返回 null。</summary>
    public static string? ReadCapeDataUrl(string accountName)
    {
        var path = CapePath(accountName);

        return File.Exists(path) ? TryReadDataUrl(path) : null;
    }

    /// <summary>校验披风文件：PNG、≤4 MiB、宽高比 2:1（64×32 / 128×64 等）。</summary>
    public static bool TryValidateCapeFile(string path, out string error)
    {
        error = string.Empty;

        try
        {
            if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            {
                error = L.T("Account.Cape.InvalidPng", "披风文件必须是 PNG 图片");

                return false;
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = L.T("Account.Local.Missing", "皮肤文件不存在");

                return false;
            }

            if (info.Length <= 0 || info.Length > MaxTextureBytes)
            {
                error = L.T("Account.Local.TooLarge", "皮肤文件为空或超过 4 MiB");

                return false;
            }

            using var bitmap = new Bitmap(path);
            var size = bitmap.PixelSize;
            if (size.Width != size.Height * 2)
            {
                error = L.T("Account.Cape.BadSize", "披风纹理的宽高比需要是 2:1（例如 64×32 或 128×64）");

                return false;
            }

            return true;
        }
        catch
        {
            error = L.T("Account.Local.BadPng", "皮肤文件不是有效的 PNG 图片");

            return false;
        }
    }

    /// <summary>校验皮肤文件：PNG、≤4 MiB、64×64 或旧版 64×32。</summary>
    public static bool TryValidateSkinFile(string path, out string error)
    {
        error = string.Empty;

        try
        {
            if (!string.Equals(Path.GetExtension(path), ".png", StringComparison.OrdinalIgnoreCase))
            {
                error = L.T("Account.Local.InvalidPng", "皮肤文件必须是 PNG 图片");

                return false;
            }

            var info = new FileInfo(path);
            if (!info.Exists)
            {
                error = L.T("Account.Local.Missing", "皮肤文件不存在");

                return false;
            }

            if (info.Length <= 0 || info.Length > MaxTextureBytes)
            {
                error = L.T("Account.Local.TooLarge", "皮肤文件为空或超过 4 MiB");

                return false;
            }

            using var bitmap = new Bitmap(path);
            var size = bitmap.PixelSize;
            if (size.Width != 64 || (size.Height != 64 && size.Height != 32))
            {
                error = L.T("Account.Local.BadSize", "Minecraft Java 皮肤必须是 64×64（或旧版 64×32）");

                return false;
            }

            return true;
        }
        catch
        {
            error = L.T("Account.Local.BadPng", "皮肤文件不是有效的 PNG 图片");

            return false;
        }
    }

    // ---------------- 小工具 ----------------

    /// <summary><see cref="ToDataUrl"/> 的逆操作：从 data URL 取回 PNG 字节，格式不对返回 <c>null</c>。</summary>
    public static byte[]? TryDecodeDataUrl(string? dataUrl)
    {
        if (string.IsNullOrEmpty(dataUrl)) return null;

        try
        {
            var comma = dataUrl.IndexOf(',');
            if (comma < 0 || comma + 1 >= dataUrl.Length) return null;

            return Convert.FromBase64String(dataUrl[(comma + 1)..]);
        }
        catch (FormatException)
        {
            return null;
        }
    }

    private static string? TryReadDataUrl(string path)
    {
        try
        {
            var bytes = File.ReadAllBytes(path);

            return bytes.Length > 0 ? ToDataUrl(bytes) : null;
        }
        catch (IOException)
        {
            return null;
        }
    }

    public static string ToDataUrl(byte[] bytes) =>
        "data:image/png;base64," + Convert.ToBase64String(bytes);

    private static string Sanitize(string value) => SanitizeAccountFileName(value);

    private static readonly HashSet<string> ReservedDeviceNames = new(StringComparer.OrdinalIgnoreCase)
    {
        "CON", "PRN", "AUX", "NUL", "COM1", "COM2", "COM3", "COM4", "COM5", "COM6", "COM7", "COM8", "COM9",
        "LPT1", "LPT2", "LPT3", "LPT4", "LPT5", "LPT6", "LPT7", "LPT8", "LPT9",
    };

    /// <summary>
    /// 账号本地文件名清洗：常规字母数字下划线名保持原样（Alex → Alex），保留前导下划线避免 _Alex 与 Alex 撞文件；
    /// 含特殊字符或被替换成下划线、或命中 Windows 保留设备名（CON/COM1 等）时附加稳定哈希后缀，彻底消除碰撞。
    /// </summary>
    internal static string SanitizeAccountFileName(string? value)
    {
        string trimmed = (value ?? string.Empty).Trim();
        var builder = new StringBuilder(trimmed.Length);
        bool hadUnsafe = false;
        foreach (char ch in trimmed)
        {
            if (char.IsLetterOrDigit(ch) || ch is '-' or '_') builder.Append(ch);
            else
            {
                builder.Append('_');
                hadUnsafe = true;
            }
        }

        string mapped = builder.ToString();
        bool empty = mapped.Length == 0;
        if (empty) mapped = "account";

        bool reserved = ReservedDeviceNames.Contains(mapped.Split('.')[0]);
        if (hadUnsafe || reserved || empty || !string.Equals(trimmed, value, StringComparison.Ordinal))
        {
            string hash = Convert.ToHexString(
                System.Security.Cryptography.SHA256.HashData(Encoding.UTF8.GetBytes(value ?? string.Empty)))
                .ToLowerInvariant()[..8];
            return mapped + "_" + hash;
        }

        return mapped;
    }

    /// <summary>旧版清洗结果：仅用于读已有自定义皮肤 / 披风文件时的兼容回退，新写入一律走新路径。</summary>
    internal static string LegacySanitizeAccountFileName(string? value)
    {
        if (string.IsNullOrWhiteSpace(value)) return "account";
        var builder = new StringBuilder(value.Length);
        foreach (char ch in value.Trim())
        {
            builder.Append(char.IsLetterOrDigit(ch) || ch is '-' or '_' ? ch : '_');
        }
        string result = builder.ToString().Trim('_');
        return result.Length == 0 ? "account" : result;
    }
}
