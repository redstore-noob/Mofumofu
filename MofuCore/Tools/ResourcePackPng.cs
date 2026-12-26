using System.IO.Compression;
using System.Text;

namespace MofuCore.Tools;

/// <summary>解码后的 RGBA 图像：每像素 4 字节（R,G,B,A，直通 alpha）。</summary>
public sealed class ResourcePackImage
{
    public const int MaximumDimension = 4096;
    public const long MaximumPixels = 16_777_216;

    public ResourcePackImage(int width, int height, byte[] rgba)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像尺寸必须大于 0。");
        }

        ArgumentNullException.ThrowIfNull(rgba);
        long expected = (long)width * height * 4;
        if (rgba.Length != expected)
        {
            throw new ArgumentException($"像素数据长度应为 {expected}，实际为 {rgba.Length}。", nameof(rgba));
        }

        Width = width;
        Height = height;
        Rgba = rgba;
    }

    public int Width { get; }

    public int Height { get; }

    public byte[] Rgba { get; }

    public ResourcePackImage Clone() => new(Width, Height, (byte[])Rgba.Clone());
}

/// <summary>
/// 纯 C# 的 PNG 编解码器：画板保存贴图、读取已有贴图与物品库缩略图都走这里，
/// 不依赖任何界面框架，方便在 MofuCore.Tests 里直接验证。
/// 编码输出 8 位 RGBA，解码支持非隔行的灰度 / RGB / 调色板 / 灰度+A / RGBA（1/2/4/8/16 位）。
/// </summary>
public static class ResourcePackPng
{
    public static byte[] Encode(ResourcePackImage image)
    {
        ArgumentNullException.ThrowIfNull(image);
        return Encode(image.Width, image.Height, image.Rgba);
    }

    public static byte[] Encode(int width, int height, byte[] rgba)
    {
        _ = new ResourcePackImage(width, height, rgba);
        int stride = width * 4;
        using MemoryStream raw = new((stride + 1) * height);
        for (int y = 0; y < height; y++)
        {
            raw.WriteByte(0);
            raw.Write(rgba, y * stride, stride);
        }

        using MemoryStream compressed = new();
        using (ZLibStream zlib = new(compressed, CompressionLevel.Optimal, leaveOpen: true))
        {
            raw.Position = 0;
            raw.CopyTo(zlib);
        }

        using MemoryStream png = new();
        png.Write(ResourcePackMake.PngMagic);
        byte[] header = new byte[13];
        ResourcePackMake.WriteBigEndian(header, 0, (uint)width);
        ResourcePackMake.WriteBigEndian(header, 4, (uint)height);
        header[8] = 8;
        header[9] = 6;
        ResourcePackMake.WriteChunk(png, "IHDR", header);
        ResourcePackMake.WriteChunk(png, "IDAT", compressed.ToArray());
        ResourcePackMake.WriteChunk(png, "IEND", []);
        return png.ToArray();
    }

    public static ResourcePackImage CreateSolid(int width, int height, uint argb)
    {
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像尺寸必须大于 0。");
        }

        byte a = (byte)(argb >> 24);
        byte r = (byte)(argb >> 16);
        byte g = (byte)(argb >> 8);
        byte b = (byte)argb;
        byte[] data = new byte[width * height * 4];
        for (int index = 0; index < data.Length; index += 4)
        {
            data[index] = r;
            data[index + 1] = g;
            data[index + 2] = b;
            data[index + 3] = a;
        }

        return new ResourcePackImage(width, height, data);
    }

    public static ResourcePackImage ResizeNearest(ResourcePackImage source, int width, int height)
    {
        ArgumentNullException.ThrowIfNull(source);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), "图像尺寸必须大于 0。");
        }

        byte[] target = new byte[width * height * 4];
        for (int y = 0; y < height; y++)
        {
            int sourceY = Math.Min(source.Height - 1, (int)((long)y * source.Height / height));
            for (int x = 0; x < width; x++)
            {
                int sourceX = Math.Min(source.Width - 1, (int)((long)x * source.Width / width));
                int from = (sourceY * source.Width + sourceX) * 4;
                int to = (y * width + x) * 4;
                target[to] = source.Rgba[from];
                target[to + 1] = source.Rgba[from + 1];
                target[to + 2] = source.Rgba[from + 2];
                target[to + 3] = source.Rgba[from + 3];
            }
        }

        return new ResourcePackImage(width, height, target);
    }

    public static ResourcePackImage Decode(byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        if (png.Length < 8 || !png.AsSpan(0, ResourcePackMake.PngMagic.Length).SequenceEqual(ResourcePackMake.PngMagic))
        {
            throw new InvalidOperationException("数据不是 PNG 图片。");
        }

        int offset = 8;
        int width = 0;
        int height = 0;
        int bitDepth = 0;
        int colorType = 0;
        bool headerSeen = false;
        byte[]? palette = null;
        byte[]? transparency = null;
        using MemoryStream idat = new();

        while (offset + 8 <= png.Length)
        {
            uint length = ReadUInt32(png, offset);
            if (length > int.MaxValue - 16 || (long)offset + 12 + length > png.Length)
            {
                throw new InvalidOperationException("PNG 数据被截断。");
            }

            string type = Encoding.ASCII.GetString(png, offset + 4, 4);
            int dataStart = offset + 8;
            int dataLength = (int)length;
            switch (type)
            {
                case "IHDR":
                    if (dataLength < 13)
                    {
                        throw new InvalidOperationException("PNG 文件头不完整。");
                    }

                    width = (int)Math.Min(int.MaxValue, ReadUInt32(png, dataStart));
                    height = (int)Math.Min(int.MaxValue, ReadUInt32(png, dataStart + 4));
                    bitDepth = png[dataStart + 8];
                    colorType = png[dataStart + 9];
                    int compression = png[dataStart + 10];
                    int filter = png[dataStart + 11];
                    int interlace = png[dataStart + 12];
                    if (width <= 0 || height <= 0)
                    {
                        throw new InvalidOperationException("PNG 尺寸不合法。");
                    }

                    if (width > ResourcePackImage.MaximumDimension || height > ResourcePackImage.MaximumDimension ||
                        (long)width * height > ResourcePackImage.MaximumPixels)
                    {
                        throw new InvalidOperationException("PNG 尺寸过大。");
                    }

                    if (compression != 0 || filter != 0)
                    {
                        throw new InvalidOperationException("PNG 使用了不支持的压缩或过滤方式。");
                    }

                    if (interlace != 0)
                    {
                        throw new InvalidOperationException("不支持隔行扫描（interlaced）的 PNG 图片。");
                    }

                    headerSeen = true;
                    break;
                case "PLTE":
                    palette = png.AsSpan(dataStart, dataLength).ToArray();
                    break;
                case "tRNS":
                    transparency = png.AsSpan(dataStart, dataLength).ToArray();
                    break;
                case "IDAT":
                    idat.Write(png, dataStart, dataLength);
                    break;
                case "IEND":
                    offset = png.Length;
                    break;
            }

            if (offset >= png.Length)
            {
                break;
            }

            offset += 12 + dataLength;
        }

        if (!headerSeen)
        {
            throw new InvalidOperationException("PNG 缺少 IHDR 文件头。");
        }

        int channels = colorType switch
        {
            0 => 1,
            2 => 3,
            3 => 1,
            4 => 2,
            6 => 4,
            _ => throw new InvalidOperationException("不支持的 PNG 颜色类型：" + colorType),
        };

        bool depthValid = colorType switch
        {
            0 => bitDepth is 1 or 2 or 4 or 8 or 16,
            2 => bitDepth is 8 or 16,
            3 => bitDepth is 1 or 2 or 4 or 8,
            4 => bitDepth is 8 or 16,
            6 => bitDepth is 8 or 16,
            _ => false,
        };

        if (!depthValid)
        {
            throw new InvalidOperationException("不支持的 PNG 位深度。");
        }

        if (colorType == 3 && (palette is null || palette.Length < 3))
        {
            throw new InvalidOperationException("调色板 PNG 缺少 PLTE 段。");
        }

        if (idat.Length == 0)
        {
            throw new InvalidOperationException("PNG 缺少像素数据。");
        }

        int bitsPerPixel = channels * bitDepth;
        int stride = (int)(((long)width * bitsPerPixel + 7) / 8);
        // 每条扫描线前置 1 字节过滤器类型
        long expected = (long)(stride + 1) * height;
        if (expected > 128L * 1024 * 1024)
        {
            throw new InvalidOperationException("PNG 像素数据过大。");
        }

        byte[] raw = new byte[expected];
        try
        {
            idat.Position = 0;
            using ZLibStream zlib = new(idat, CompressionMode.Decompress, leaveOpen: true);
            int readTotal = 0;
            while (readTotal < raw.Length)
            {
                int read = zlib.Read(raw, readTotal, raw.Length - readTotal);
                if (read == 0)
                {
                    break;
                }

                readTotal += read;
            }

            if (readTotal < raw.Length)
            {
                throw new InvalidOperationException("PNG 像素数据不完整。");
            }
        }
        catch (InvalidDataException e)
        {
            throw new InvalidOperationException("PNG 压缩数据损坏：" + e.Message, e);
        }

        int bytesPerPixel = Math.Max(1, bitsPerPixel / 8);
        int rowLength = stride + 1;
        byte[] previous = new byte[stride];
        byte[] current = new byte[stride];
        byte[] rgba = new byte[(long)width * height * 4];
        int outIndex = 0;

        for (int y = 0; y < height; y++)
        {
            int rowStart = y * rowLength;
            int filter = raw[rowStart];
            Array.Copy(raw, rowStart + 1, current, 0, stride);

            for (int i = 0; i < stride; i++)
            {
                int left = i >= bytesPerPixel ? current[i - bytesPerPixel] : 0;
                int up = previous[i];
                int upLeft = i >= bytesPerPixel ? previous[i - bytesPerPixel] : 0;
                int value = current[i];
                switch (filter)
                {
                    case 0:
                        break;
                    case 1:
                        value += left;
                        break;
                    case 2:
                        value += up;
                        break;
                    case 3:
                        value += (left + up) >> 1;
                        break;
                    case 4:
                        value += Paeth(left, up, upLeft);
                        break;
                    default:
                        throw new InvalidOperationException("PNG 过滤器类型不合法：" + filter);
                }

                current[i] = (byte)value;
            }

            DecodeRow(current, width, bitDepth, colorType, palette, transparency, rgba, ref outIndex);
            Array.Copy(current, previous, stride);
        }

        return new ResourcePackImage(width, height, rgba);
    }

    private static void DecodeRow(
        byte[] row,
        int width,
        int bitDepth,
        int colorType,
        byte[]? palette,
        byte[]? transparency,
        byte[] target,
        ref int outIndex)
    {
        int o = outIndex;
        switch (colorType)
        {
            case 6:
                if (bitDepth == 8)
                {
                    Array.Copy(row, 0, target, o, width * 4);
                    o += width * 4;
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        int i = x * 8;
                        target[o] = row[i];
                        target[o + 1] = row[i + 2];
                        target[o + 2] = row[i + 4];
                        target[o + 3] = row[i + 6];
                        o += 4;
                    }
                }

                break;
            case 2:
            {
                int transparentR = -1;
                int transparentG = -1;
                int transparentB = -1;
                if (transparency is { Length: >= 6 })
                {
                    transparentR = (transparency[0] << 8) | transparency[1];
                    transparentG = (transparency[2] << 8) | transparency[3];
                    transparentB = (transparency[4] << 8) | transparency[5];
                }

                if (bitDepth == 8)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int i = x * 3;
                        byte r = row[i];
                        byte g = row[i + 1];
                        byte b = row[i + 2];
                        target[o] = r;
                        target[o + 1] = g;
                        target[o + 2] = b;
                        target[o + 3] = (byte)(r == transparentR && g == transparentG && b == transparentB ? 0 : 255);
                        o += 4;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        int i = x * 6;
                        int r16 = (row[i] << 8) | row[i + 1];
                        int g16 = (row[i + 2] << 8) | row[i + 3];
                        int b16 = (row[i + 4] << 8) | row[i + 5];
                        target[o] = row[i];
                        target[o + 1] = row[i + 2];
                        target[o + 2] = row[i + 4];
                        target[o + 3] = (byte)(r16 == transparentR && g16 == transparentG && b16 == transparentB ? 0 : 255);
                        o += 4;
                    }
                }

                break;
            }
            case 0:
            {
                int transparentGray = -1;
                if (transparency is { Length: >= 2 })
                {
                    transparentGray = (transparency[0] << 8) | transparency[1];
                }

                if (bitDepth == 8)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte gray = row[x];
                        target[o] = gray;
                        target[o + 1] = gray;
                        target[o + 2] = gray;
                        target[o + 3] = (byte)(gray == transparentGray ? 0 : 255);
                        o += 4;
                    }
                }
                else if (bitDepth == 16)
                {
                    for (int x = 0; x < width; x++)
                    {
                        int value = (row[x * 2] << 8) | row[x * 2 + 1];
                        byte gray = row[x * 2];
                        target[o] = gray;
                        target[o + 1] = gray;
                        target[o + 2] = gray;
                        target[o + 3] = (byte)(value == transparentGray ? 0 : 255);
                        o += 4;
                    }
                }
                else
                {
                    int maximum = (1 << bitDepth) - 1;
                    for (int x = 0; x < width; x++)
                    {
                        int sample = ReadSubByteSample(row, x, bitDepth);
                        byte gray = (byte)(sample * 255 / maximum);
                        target[o] = gray;
                        target[o + 1] = gray;
                        target[o + 2] = gray;
                        target[o + 3] = (byte)(sample == transparentGray ? 0 : 255);
                        o += 4;
                    }
                }

                break;
            }
            case 4:
                if (bitDepth == 8)
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte gray = row[x * 2];
                        target[o] = gray;
                        target[o + 1] = gray;
                        target[o + 2] = gray;
                        target[o + 3] = row[x * 2 + 1];
                        o += 4;
                    }
                }
                else
                {
                    for (int x = 0; x < width; x++)
                    {
                        byte gray = row[x * 4];
                        target[o] = gray;
                        target[o + 1] = gray;
                        target[o + 2] = gray;
                        target[o + 3] = row[x * 4 + 2];
                        o += 4;
                    }
                }

                break;
            case 3:
            {
                int entries = palette!.Length / 3;
                for (int x = 0; x < width; x++)
                {
                    int index = bitDepth == 8 ? row[x] : ReadSubByteSample(row, x, bitDepth);
                    if (index >= entries)
                    {
                        target[o] = 0;
                        target[o + 1] = 0;
                        target[o + 2] = 0;
                        target[o + 3] = 0;
                    }
                    else
                    {
                        int p = index * 3;
                        target[o] = palette[p];
                        target[o + 1] = palette[p + 1];
                        target[o + 2] = palette[p + 2];
                        target[o + 3] = transparency is not null && index < transparency.Length
                            ? transparency[index]
                            : (byte)255;
                    }

                    o += 4;
                }

                break;
            }
        }

        outIndex = o;
    }

    private static int ReadSubByteSample(byte[] row, int index, int bitDepth)
    {
        int bitPosition = index * bitDepth;
        int byteIndex = bitPosition / 8;
        int shift = 8 - bitDepth - bitPosition % 8;
        int mask = (1 << bitDepth) - 1;
        return (row[byteIndex] >> shift) & mask;
    }

    private static byte Paeth(int left, int up, int upLeft)
    {
        int estimate = left + up - upLeft;
        int distanceLeft = Math.Abs(estimate - left);
        int distanceUp = Math.Abs(estimate - up);
        int distanceUpLeft = Math.Abs(estimate - upLeft);
        if (distanceLeft <= distanceUp && distanceLeft <= distanceUpLeft)
        {
            return (byte)left;
        }

        return distanceUp <= distanceUpLeft ? (byte)up : (byte)upLeft;
    }

    private static uint ReadUInt32(byte[] data, int offset) =>
        ((uint)data[offset] << 24) |
        ((uint)data[offset + 1] << 16) |
        ((uint)data[offset + 2] << 8) |
        data[offset + 3];
}
