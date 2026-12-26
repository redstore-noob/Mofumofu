using System.Buffers.Binary;
using MofuCore.Nbt;
using MofuCore.Tools;

namespace MofuCore.Worlds;

/// <summary>
/// 存档图标 <c>icon.png</c> 的读取 / 校验 / 原子写入。
/// 写入前校验 PNG 签名与 IHDR（宽高 + CRC），拒绝损坏文件、超大文件与符号链接目标；
/// 写入前检查 <see cref="WorldLock"/>：存档被游戏占用时抛 <see cref="WorldLockedException"/>。
/// </summary>
public static class WorldIcon
{
    public const string FileName = "icon.png";

    /// <summary>原版世界图标的标准尺寸（64×64）。</summary>
    public const int StandardSize = 64;

    public const int MinDimension = 1;

    /// <summary>可接受的图标最大边长；原版生成 64×64，这里给足余量但拒绝离谱尺寸。</summary>
    public const int MaxDimension = 1024;

    /// <summary>允许的 icon.png 最大字节数（4 MiB）。</summary>
    public const int MaxBytes = 4 * 1024 * 1024;

    /// <summary>读取存档图标原始字节；不存在时返回 null。文件是符号链接或过大时抛 <see cref="WorldEditException"/>。</summary>
    public static byte[]? Read(string worldDirectory)
    {
        string directory = NormalizeDirectory(worldDirectory);
        string path = Path.Combine(directory, FileName);
        FileInfo info = new(path);
        if (!info.Exists)
        {
            return null;
        }

        if ((info.Attributes & FileAttributes.ReparsePoint) != 0)
        {
            throw new WorldEditException("存档图标不能是符号链接：" + path);
        }

        if (info.Length > MaxBytes)
        {
            throw new WorldEditException($"存档图标文件过大（{info.Length} 字节，上限 {MaxBytes} 字节）：{path}");
        }

        return File.ReadAllBytes(path);
    }

    /// <summary>校验并原子写入 icon.png。</summary>
    public static void Write(string worldDirectory, byte[] png)
    {
        ArgumentNullException.ThrowIfNull(png);
        string directory = NormalizeDirectory(worldDirectory);
        if (!Directory.Exists(directory))
        {
            throw new DirectoryNotFoundException("存档目录不存在：" + directory);
        }

        if (png.Length == 0)
        {
            throw new ArgumentException("图标内容为空", nameof(png));
        }

        if (png.Length > MaxBytes)
        {
            throw new ArgumentException($"图标文件过大（{png.Length} 字节，上限 {MaxBytes} 字节）", nameof(png));
        }

        if (!TryParsePng(png, out int width, out int height))
        {
            throw new ArgumentException("图标必须是有效的 PNG 图片", nameof(png));
        }

        if (width < MinDimension || height < MinDimension || width > MaxDimension || height > MaxDimension)
        {
            throw new ArgumentException(
                $"图标尺寸不受支持（{width}×{height}，允许 {MinDimension}~{MaxDimension} 像素）", nameof(png));
        }

        ThrowIfLockedByOtherProcess(directory);
        string path = Path.Combine(directory, FileName);
        if (Directory.Exists(path))
        {
            throw new IOException("icon.png 被同名目录占用：" + path);
        }

        AtomicFile.WriteAllBytes(path, png);
    }

    /// <summary>删除 icon.png；返回是否确实删除了文件。</summary>
    public static bool Remove(string worldDirectory)
    {
        string directory = NormalizeDirectory(worldDirectory);
        ThrowIfLockedByOtherProcess(directory);
        string path = Path.Combine(directory, FileName);
        if (Directory.Exists(path))
        {
            throw new IOException("icon.png 被同名目录占用：" + path);
        }

        if (!File.Exists(path))
        {
            return false;
        }

        File.Delete(path);
        return true;
    }

    /// <summary>
    /// 校验 PNG 头部：8 字节签名 + 首个块必须是 13 字节的 IHDR，且 IHDR 的 CRC-32 正确；输出像素宽高。
    /// 只读文件头，不加载像素数据。
    /// </summary>
    public static bool TryParsePng(byte[]? data, out int width, out int height)
    {
        width = 0;
        height = 0;
        if (data is null || data.Length < 33)
        {
            return false;
        }

        ReadOnlySpan<byte> signature = [0x89, 0x50, 0x4E, 0x47, 0x0D, 0x0A, 0x1A, 0x0A];
        if (!data.AsSpan(0, 8).SequenceEqual(signature))
        {
            return false;
        }

        if (BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(8)) != 13)
        {
            return false;
        }

        if (data[12] != (byte)'I' || data[13] != (byte)'H' || data[14] != (byte)'D' || data[15] != (byte)'R')
        {
            return false;
        }

        uint parsedWidth = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(16));
        uint parsedHeight = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(20));
        if (parsedWidth == 0 || parsedHeight == 0 || parsedWidth > int.MaxValue || parsedHeight > int.MaxValue)
        {
            return false;
        }

        uint expectedCrc = BinaryPrimitives.ReadUInt32BigEndian(data.AsSpan(29));
        if (ComputeCrc32(data.AsSpan(12, 17)) != expectedCrc)
        {
            return false;
        }

        width = (int)parsedWidth;
        height = (int)parsedHeight;
        return true;
    }

    internal static void ThrowIfLockedByOtherProcess(string directory)
    {
        if (WorldLock.IsLockedByOtherProcess(directory))
        {
            throw new WorldLockedException("存档正被游戏或其他进程占用（session.lock 已锁定），已拒绝修改图标：" + directory);
        }
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> bytes)
    {
        uint crc = 0xFFFFFFFFu;
        foreach (byte value in bytes)
        {
            crc ^= value;
            for (int bit = 0; bit < 8; bit++)
            {
                crc = (crc & 1) != 0 ? (crc >> 1) ^ 0xEDB88320u : crc >> 1;
            }
        }

        return ~crc;
    }

    private static string NormalizeDirectory(string worldDirectory)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(worldDirectory);
        return Path.TrimEndingDirectorySeparator(Path.GetFullPath(worldDirectory));
    }
}
