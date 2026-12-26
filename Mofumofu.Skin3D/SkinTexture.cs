using System;
using System.IO;
using System.Net.Http;
using System.Runtime.InteropServices;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Media.Imaging;
using Avalonia.Platform;

namespace Mofumofu.Skin3D;

internal sealed class SkinTextureData
{
    public required int Width { get; init; }
    public required int Height { get; init; }
    public required byte[] Rgba { get; init; }
}

internal static class SkinTextureLoader
{
    private static readonly HttpClient Http = new();

    /// <summary>单个贴图来源（下载 / data URL）的字节上限：皮肤与披风都是小图，防止异常/恶意来源铺满内存。</summary>
    internal const int MaxSourceBytes = 2 * 1024 * 1024;
    private const int MaxImageDimension = 4096;
    private const long MaxImagePixels = 4096L * 1024; // 4096×1024，兼容高清披风，拒绝解压炸弹

    public static async Task<byte[]> ReadBytesAsync(string source, CancellationToken cancellationToken)
    {
        if (string.IsNullOrWhiteSpace(source))
            throw new ArgumentException("贴图地址不能为空。", nameof(source));

        string value = source.Trim();
        if (value.StartsWith("data:", StringComparison.OrdinalIgnoreCase))
        {
            if (value.StartsWith("data:image/", StringComparison.OrdinalIgnoreCase) == false)
                throw new NotSupportedException("data URL 只支持 image/* 媒体类型。");
            int comma = value.IndexOf(',');
            if (comma < 0) throw new FormatException("无效的 data URL。");
            if (value[..comma].Contains(";base64", StringComparison.OrdinalIgnoreCase) == false)
                throw new FormatException("无效的 data URL（缺少 ;base64）。");

            string payload = value[(comma + 1)..];
            long estimated = ((long)payload.Length / 4 + 1) * 3;
            if (estimated > MaxSourceBytes) throw new InvalidDataException("贴图数据超过大小上限。");
            byte[] decoded;
            try
            {
                decoded = Convert.FromBase64String(payload);
            }
            catch (FormatException)
            {
                throw new FormatException("无效的 base64 贴图数据。");
            }
            if (decoded.Length > MaxSourceBytes) throw new InvalidDataException("贴图数据超过大小上限。");
            return decoded;
        }

        if (Uri.TryCreate(value, UriKind.Absolute, out Uri? uri) &&
            (uri.Scheme == Uri.UriSchemeHttp || uri.Scheme == Uri.UriSchemeHttps))
        {
            using HttpResponseMessage response = await Http
                .GetAsync(uri, HttpCompletionOption.ResponseHeadersRead, cancellationToken)
                .ConfigureAwait(false);
            response.EnsureSuccessStatusCode();
            if (response.Content.Headers.ContentLength is > MaxSourceBytes)
                throw new InvalidDataException("贴图文件超过大小上限。");

            await using Stream stream = await response.Content.ReadAsStreamAsync(cancellationToken).ConfigureAwait(false);
            using var buffer = new MemoryStream();
            byte[] chunk = new byte[16 * 1024];
            while (true)
            {
                int read = await stream.ReadAsync(chunk, cancellationToken).ConfigureAwait(false);
                if (read <= 0) break;
                if (buffer.Length + read > MaxSourceBytes) throw new InvalidDataException("贴图文件超过大小上限。");
                buffer.Write(chunk, 0, read);
            }
            return buffer.ToArray();
        }

        // 不再回退 File.ReadAllBytesAsync：任意本地路径会让公开的加载 API 变成任意文件读取器。
        throw new NotSupportedException("只支持 http(s) 或 data:image/... 贴图地址，不接受本地文件路径。");
    }

    public static SkinTextureData DecodeSkin(byte[] png, out bool legacy)
    {
        (int width, int height) = ReadPngHeader(png);
        ValidateDimensions(width, height);
        if (width != 64 || height is not (32 or 64))
            throw new InvalidDataException("Minecraft 皮肤必须是 64×64 或旧版 64×32 PNG。");

        SkinTextureData decoded = Decode(png);
        legacy = decoded.Height == 32;
        return legacy ? ConvertLegacySkin(decoded) : decoded;
    }

    public static SkinTextureData DecodeCape(byte[] png)
    {
        (int width, int height) = ReadPngHeader(png);
        ValidateDimensions(width, height);
        if (width != height * 2)
            throw new InvalidDataException("披风贴图必须使用 2:1 尺寸，例如 64×32。");
        return Decode(png);
    }

    public static SkinTextureData DecodeNameTag(Bitmap bitmap) => DecodeBitmap(bitmap);

    private static (int Width, int Height) ReadPngHeader(ReadOnlySpan<byte> png)
    {
        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (png.Length < 33 || png[..8].SequenceEqual(signature) == false)
            throw new InvalidDataException("不是有效的 PNG 贴图文件。");
        if (png[8] != 0 || png[9] != 0 || png[10] != 0 || png[11] != 13 ||
            png[12] != (byte)'I' || png[13] != (byte)'H' || png[14] != (byte)'D' || png[15] != (byte)'R')
            throw new InvalidDataException("不是有效的 PNG 贴图文件。");

        uint width = ((uint)png[16] << 24) | ((uint)png[17] << 16) | ((uint)png[18] << 8) | png[19];
        uint height = ((uint)png[20] << 24) | ((uint)png[21] << 16) | ((uint)png[22] << 8) | png[23];
        if (width == 0 || height == 0 || width > int.MaxValue || height > int.MaxValue)
            throw new InvalidDataException("贴图尺寸无效。");
        return ((int)width, (int)height);
    }

    private static void ValidateDimensions(int width, int height)
    {
        // 在交给平台解码器分配像素缓冲区之前先挡住尺寸炸弹。
        if (width > MaxImageDimension || height > MaxImageDimension || (long)width * height > MaxImagePixels)
            throw new InvalidDataException($"贴图尺寸超过上限（最大 {MaxImageDimension}×{MaxImageDimension} 且 {MaxImagePixels} 像素以内）。");
    }

    public static bool DetectSlim(SkinTextureData skin)
    {
        if (skin.Width != 64 || skin.Height != 64) return false;

        return IsTransparent(skin, 50, 16, 2, 4) &&
               IsTransparent(skin, 54, 20, 2, 12) &&
               IsTransparent(skin, 42, 48, 2, 4) &&
               IsTransparent(skin, 46, 52, 2, 12);
    }

    private static SkinTextureData Decode(byte[] png)
    {
        (int width, int height) = ReadPngHeader(png);
        ValidateDimensions(width, height);
        using var stream = new MemoryStream(png, writable: false);
        using var bitmap = new Bitmap(stream);
        return DecodeBitmap(bitmap);
    }

    private static SkinTextureData DecodeBitmap(Bitmap bitmap)
    {
        using var converted = new WriteableBitmap(
            bitmap.PixelSize, new Vector(96, 96), PixelFormat.Bgra8888, AlphaFormat.Premul);
        using (var framebuffer = converted.Lock())
            bitmap.CopyPixels(framebuffer);
        using var pixels = converted.Lock();
        return ReadFramebuffer(pixels);
    }

    private static SkinTextureData ReadFramebuffer(ILockedFramebuffer framebuffer)
    {
        int width = framebuffer.Size.Width;
        int height = framebuffer.Size.Height;
        int bytesPerPixel = framebuffer.Format.BitsPerPixel / 8;
        if (bytesPerPixel != 4)
            throw new NotSupportedException($"暂不支持 {framebuffer.Format} 像素格式。");

        byte[] result = new byte[width * height * 4];
        byte[] row = new byte[framebuffer.RowBytes];
        bool bgra = framebuffer.Format == PixelFormat.Bgra8888;
        bool rgba = framebuffer.Format == PixelFormat.Rgba8888;
        if (!bgra && !rgba)
            throw new NotSupportedException($"暂不支持 {framebuffer.Format} 像素格式。");

        for (int y = 0; y < height; y++)
        {
            Marshal.Copy(framebuffer.Address + y * framebuffer.RowBytes, row, 0, row.Length);
            for (int x = 0; x < width; x++)
            {
                int source = x * 4;
                int target = (y * width + x) * 4;
                result[target] = bgra ? row[source + 2] : row[source];
                result[target + 1] = row[source + 1];
                result[target + 2] = bgra ? row[source] : row[source + 2];
                result[target + 3] = row[source + 3];
            }
        }

        return new SkinTextureData { Width = width, Height = height, Rgba = result };
    }

    private static bool IsTransparent(SkinTextureData skin, int x, int y, int width, int height)
    {
        for (int py = y; py < y + height; py++)
        for (int px = x; px < x + width; px++)
            if (skin.Rgba[(py * skin.Width + px) * 4 + 3] != 0)
                return false;
        return true;
    }

    private static SkinTextureData ConvertLegacySkin(SkinTextureData legacy)
    {
        byte[] rgba = new byte[64 * 64 * 4];
        Array.Copy(legacy.Rgba, 0, rgba, 0, 64 * 32 * 4);
        var modern = new SkinTextureData { Width = 64, Height = 64, Rgba = rgba };

        MirrorBox(legacy, modern, 0, 16, 4, 12, 4, 16, 48);
        MirrorBox(legacy, modern, 40, 16, 4, 12, 4, 32, 48);
        return modern;
    }

    private static void MirrorBox(
        SkinTextureData source, SkinTextureData target,
        int oldU, int oldV, int width, int height, int depth,
        int newU, int newV)
    {
        CopyMirrored(source, target, oldU + depth, oldV, width, depth,
            newU + depth, newV);
        CopyMirrored(source, target, oldU + depth + width, oldV, width, depth,
            newU + depth + width, newV);
        CopyMirrored(source, target, oldU, oldV + depth, depth, height,
            newU + depth + width, newV + depth);
        CopyMirrored(source, target, oldU + depth, oldV + depth, width, height,
            newU + depth, newV + depth);
        CopyMirrored(source, target, oldU + depth + width, oldV + depth, depth, height,
            newU, newV + depth);
        CopyMirrored(source, target, oldU + depth + width + depth, oldV + depth, width, height,
            newU + depth + width + depth, newV + depth);
    }

    private static void CopyMirrored(
        SkinTextureData source, SkinTextureData target,
        int sourceX, int sourceY, int width, int height,
        int targetX, int targetY)
    {
        for (int y = 0; y < height; y++)
        for (int x = 0; x < width; x++)
        {
            int from = ((sourceY + y) * source.Width + sourceX + x) * 4;
            int to = ((targetY + y) * target.Width + targetX + width - 1 - x) * 4;
            Buffer.BlockCopy(source.Rgba, from, target.Rgba, to, 4);
        }
    }
}
