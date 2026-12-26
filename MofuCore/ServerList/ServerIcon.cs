using MofuCore.Worlds;

namespace MofuCore.ServerList;

/// <summary>
/// <c>servers.dat</c> 条目图标（<c>icon</c> 标签）的校验：原版要求 64×64 PNG 的 Base64 文本。
/// 读取端保持宽容（<see cref="MinecraftServer.Icon"/> 原样返回）；写入端用本类校验，避免把损坏的图标写进列表。
/// </summary>
public static class ServerIcon
{
    public const int StandardSize = 64;

    /// <summary>解码后的 PNG 允许的最大字节数（64 KiB）。</summary>
    public const int MaxBytes = 64 * 1024;

    /// <summary>
    /// 校验并规范化图标 Base64 文本（去除空白并重新编码为标准 Base64）。
    /// null 或空白返回 null 表示清除图标；内容不是 64×64 PNG 时抛 <see cref="ArgumentException"/>。
    /// </summary>
    public static string? NormalizeIcon(string? iconBase64)
    {
        if (string.IsNullOrWhiteSpace(iconBase64))
        {
            return null;
        }

        if (!TryParse(iconBase64, out byte[]? png) || png is null)
        {
            throw new ArgumentException("服务器图标必须是 64×64 PNG 的 Base64 编码", nameof(iconBase64));
        }

        return Convert.ToBase64String(png);
    }

    /// <summary>解码并校验图标：必须是 Base64、解码后 ≤ <see cref="MaxBytes"/>、是 64×64 的有效 PNG。</summary>
    public static bool TryParse(string? iconBase64, out byte[]? png)
    {
        png = null;
        if (string.IsNullOrWhiteSpace(iconBase64))
        {
            return false;
        }

        string trimmed = iconBase64.Trim();
        if (trimmed.Length > (MaxBytes + 2) / 3 * 4 + 16)
        {
            return false;
        }

        byte[] bytes;
        try
        {
            bytes = Convert.FromBase64String(trimmed);
        }
        catch (FormatException)
        {
            return false;
        }

        if (bytes.Length == 0 || bytes.Length > MaxBytes)
        {
            return false;
        }

        if (!WorldIcon.TryParsePng(bytes, out int width, out int height) ||
            width != StandardSize || height != StandardSize)
        {
            return false;
        }

        png = bytes;
        return true;
    }

    /// <summary>把 64×64 PNG 字节编码为图标 Base64；null 或空数组返回 null（清除图标）；不合法抛 <see cref="ArgumentException"/>。</summary>
    public static string? FromPng(byte[]? png)
    {
        if (png is null || png.Length == 0)
        {
            return null;
        }

        if (png.Length > MaxBytes)
        {
            throw new ArgumentException($"服务器图标过大（{png.Length} 字节，上限 {MaxBytes} 字节）", nameof(png));
        }

        if (!WorldIcon.TryParsePng(png, out int width, out int height) ||
            width != StandardSize || height != StandardSize)
        {
            throw new ArgumentException("服务器图标必须是 64×64 的有效 PNG 图片", nameof(png));
        }

        return Convert.ToBase64String(png);
    }
}
