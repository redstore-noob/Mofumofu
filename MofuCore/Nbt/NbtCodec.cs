using System.Buffers.Binary;
using System.IO.Compression;
using System.Text;
using MofuCore.Tools;

namespace MofuCore.Nbt;

/// <summary>NBT 数据损坏或不符合规范时抛出。</summary>
public sealed class NbtFormatException : IOException
{
    public NbtFormatException(string message)
        : base(message)
    {
    }

    public NbtFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>读取 NBT 时的安全上限，避免恶意或损坏的 level.dat / servers.dat 拖垮启动器。</summary>
public sealed class NbtReadOptions
{
    public static NbtReadOptions Default { get; } = new();

    /// <summary>Compound / List 的最大嵌套层级。</summary>
    public int MaxDepth { get; init; } = 512;

    /// <summary>单次读取允许的标签总数上限。</summary>
    public int MaxTags { get; init; } = 4_000_000;

    /// <summary>GZIP 解压后的最大字节数（防止压缩炸弹）；也是 <see cref="NbtCodec.ReadFile"/> 允许的原始文件大小上限。</summary>
    public int MaxDecompressedBytes { get; init; } = 256 * 1024 * 1024;

    /// <summary><see cref="NbtCodec.ReadFile"/> 允许读取的原始文件大小上限。</summary>
    public int MaxFileBytes { get; init; } = 256 * 1024 * 1024;
}

/// <summary>
/// Java Edition 二进制 NBT 编解码器（big-endian，修改版 UTF-8 字符串）。
/// 负责 level.dat / playerdata / servers.dat 等原版数据文件，读写都会保留未知标签。
/// </summary>
public static class NbtCodec
{
    private const byte GzipMagic0 = 0x1F;
    private const byte GzipMagic1 = 0x8B;

    /// <summary>读取 NBT：自动识别 GZIP（level.dat）与未压缩（servers.dat）两种容器。</summary>
    public static NbtFile Read(byte[] data, NbtReadOptions? options = null)
    {
        ArgumentNullException.ThrowIfNull(data);
        options ??= NbtReadOptions.Default;

        byte[] payload = data;
        if (data.Length >= 2 && data[0] == GzipMagic0 && data[1] == GzipMagic1)
        {
            payload = Decompress(data, options.MaxDecompressedBytes);
        }

        return new Reader(payload, options).ReadRoot();
    }

    public static NbtFile ReadFile(string path, NbtReadOptions? options = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(path);
        options ??= NbtReadOptions.Default;

        FileInfo info = new(path);
        if (info.Length > options.MaxFileBytes)
        {
            throw new NbtFormatException("NBT 文件过大（" + info.Length + " 字节，上限 " + options.MaxFileBytes + "）：" + path);
        }

        byte[] data = File.ReadAllBytes(path);
        return Read(data, options);
    }

    /// <summary>序列化为 NBT 字节；<paramref name="gzip"/> 为 true 时输出 GZIP 容器（level.dat 使用）。</summary>
    public static byte[] Serialize(NbtFile file, bool gzip = false)
    {
        ArgumentNullException.ThrowIfNull(file);
        Writer writer = new();
        writer.WriteRoot(file);
        byte[] raw = writer.ToArray();
        return gzip ? Compress(raw) : raw;
    }

    public static byte[] Serialize(NbtCompound root, string rootName = "", bool gzip = false)
    {
        ArgumentNullException.ThrowIfNull(root);
        return Serialize(new NbtFile(root, rootName), gzip);
    }

    /// <summary>原子写文件（同目录临时文件 + 替换），失败不会留下半截 NBT。</summary>
    public static void WriteFile(string path, NbtFile file, bool gzip = false)
    {
        byte[] data = Serialize(file, gzip);
        AtomicFile.WriteAllBytes(path, data);
    }

    private static byte[] Compress(byte[] raw)
    {
        using MemoryStream output = new();
        using (GZipStream gzip = new(output, CompressionLevel.Optimal, leaveOpen: true))
        {
            gzip.Write(raw, 0, raw.Length);
        }

        return output.ToArray();
    }

    private static byte[] Decompress(byte[] compressed, int maxBytes)
    {
        try
        {
            using MemoryStream input = new(compressed, writable: false);
            using GZipStream gzip = new(input, CompressionMode.Decompress);
            using MemoryStream output = new();
            byte[] buffer = new byte[81920];
            int read;
            while ((read = gzip.Read(buffer, 0, buffer.Length)) > 0)
            {
                if (output.Length + read > maxBytes)
                {
                    throw new NbtFormatException("GZIP 解压后的 NBT 数据超过上限（" + maxBytes + " 字节），已拒绝读取");
                }

                output.Write(buffer, 0, read);
            }

            return output.ToArray();
        }
        catch (NbtFormatException)
        {
            throw;
        }
        catch (Exception e) when (e is InvalidDataException or IOException)
        {
            throw new NbtFormatException("GZIP 解压失败，数据可能已损坏：" + e.Message, e);
        }
    }

    private sealed class Reader
    {
        private readonly byte[] _data;
        private readonly NbtReadOptions _options;
        private int _pos;
        private int _depth;
        private int _tagCount;

        public Reader(byte[] data, NbtReadOptions options)
        {
            _data = data;
            _options = options;
        }

        private int Remaining => _data.Length - _pos;

        public NbtFile ReadRoot()
        {
            if (Remaining < 1)
            {
                throw new NbtFormatException("NBT 数据为空");
            }

            byte rootType = ReadByte();
            if (rootType != (byte)NbtTagType.Compound)
            {
                throw new NbtFormatException("NBT 根标签必须是 Compound（类型 10），实际为类型 " + rootType);
            }

            string rootName = ReadString();
            NbtCompound root = ReadCompoundPayload();
            return new NbtFile(root, rootName);
        }

        private NbtTag ReadPayload(NbtTagType type)
        {
            if (++_tagCount > _options.MaxTags)
            {
                throw new NbtFormatException("NBT 标签数量超过上限（" + _options.MaxTags + "）");
            }

            switch (type)
            {
                case NbtTagType.Byte:
                    return new NbtByte(unchecked((sbyte)ReadByte()));
                case NbtTagType.Short:
                    return new NbtShort(ReadInt16());
                case NbtTagType.Int:
                    return new NbtInt(ReadInt32());
                case NbtTagType.Long:
                    return new NbtLong(ReadInt64());
                case NbtTagType.Float:
                    EnsureAvailable(4);
                    {
                        float value = BinaryPrimitives.ReadSingleBigEndian(_data.AsSpan(_pos, 4));
                        _pos += 4;
                        return new NbtFloat(value);
                    }
                case NbtTagType.Double:
                    EnsureAvailable(8);
                    {
                        double value = BinaryPrimitives.ReadDoubleBigEndian(_data.AsSpan(_pos, 8));
                        _pos += 8;
                        return new NbtDouble(value);
                    }
                case NbtTagType.ByteArray:
                    {
                        int length = ReadLength("ByteArray");
                        EnsureAvailable(length);
                        byte[] value = _data.AsSpan(_pos, length).ToArray();
                        _pos += length;
                        return new NbtByteArray(value);
                    }
                case NbtTagType.String:
                    return new NbtString(ReadString());
                case NbtTagType.List:
                    return ReadListPayload();
                case NbtTagType.Compound:
                    return ReadCompoundPayload();
                case NbtTagType.IntArray:
                    {
                        int length = ReadLength("IntArray");
                        EnsureAvailable((long)length * 4);
                        int[] value = new int[length];
                        for (int i = 0; i < length; i++)
                        {
                            value[i] = ReadInt32();
                        }

                        return new NbtIntArray(value);
                    }
                case NbtTagType.LongArray:
                    {
                        int length = ReadLength("LongArray");
                        EnsureAvailable((long)length * 8);
                        long[] value = new long[length];
                        for (int i = 0; i < length; i++)
                        {
                            value[i] = ReadInt64();
                        }

                        return new NbtLongArray(value);
                    }
                default:
                    throw new NbtFormatException("未知或非法的 NBT 标签类型：" + (int)type);
            }
        }

        private NbtCompound ReadCompoundPayload()
        {
            EnterDepth();
            try
            {
                NbtCompound compound = new();
                while (true)
                {
                    byte rawType = ReadByte();
                    if (rawType == (byte)NbtTagType.End)
                    {
                        break;
                    }

                    if (rawType > (byte)NbtTagType.LongArray)
                    {
                        throw new NbtFormatException("未知的 NBT 标签类型：" + rawType + "（偏移 " + (_pos - 1) + "）");
                    }

                    string name = ReadString();
                    NbtTag tag = ReadPayload((NbtTagType)rawType);
                    compound.Set(name, tag);
                }

                return compound;
            }
            finally
            {
                _depth--;
            }
        }

        private NbtList ReadListPayload()
        {
            byte rawElementType = ReadByte();
            if (rawElementType > (byte)NbtTagType.LongArray)
            {
                throw new NbtFormatException("NBT 列表的元素类型非法：" + rawElementType);
            }

            int length = ReadInt32();
            if (length < 0)
            {
                throw new NbtFormatException("NBT 列表长度为负数（" + length + "），数据可能已损坏");
            }

            NbtTagType elementType = (NbtTagType)rawElementType;
            if (elementType == NbtTagType.End)
            {
                if (length != 0)
                {
                    throw new NbtFormatException("NBT 列表元素类型为 End 但长度不为 0（" + length + "）");
                }

                return new NbtList();
            }

            // 每个元素至少占 1 字节，长度不可能超过剩余数据量；提前拒绝可避免为损坏数据分配巨量内存。
            EnsureAvailable(length);
            EnterDepth();
            try
            {
                NbtList list = new(elementType);
                for (int i = 0; i < length; i++)
                {
                    list.Add(ReadPayload(elementType));
                }

                return list;
            }
            finally
            {
                _depth--;
            }
        }

        private void EnterDepth()
        {
            _depth++;
            if (_depth > _options.MaxDepth)
            {
                throw new NbtFormatException("NBT 嵌套层级超过上限（" + _options.MaxDepth + "），数据可能已损坏或为恶意构造");
            }
        }

        private int ReadLength(string kind)
        {
            int length = ReadInt32();
            if (length < 0)
            {
                throw new NbtFormatException(kind + " 长度为负数（" + length + "），数据可能已损坏");
            }

            return length;
        }

        private string ReadString()
        {
            if (Remaining < 2)
            {
                throw new NbtFormatException("NBT 字符串长度字段被截断");
            }

            int length = BinaryPrimitives.ReadUInt16BigEndian(_data.AsSpan(_pos, 2));
            _pos += 2;
            if (length > Remaining)
            {
                throw new NbtFormatException("NBT 字符串长度（" + length + "）超出剩余数据量（" + Remaining + "）");
            }

            string value = Mutf8.Decode(_data.AsSpan(_pos, length));
            _pos += length;
            return value;
        }

        private byte ReadByte()
        {
            if (_pos >= _data.Length)
            {
                throw new NbtFormatException("NBT 数据意外结束（偏移 " + _pos + "）");
            }

            return _data[_pos++];
        }

        private short ReadInt16()
        {
            EnsureAvailable(2);
            short value = BinaryPrimitives.ReadInt16BigEndian(_data.AsSpan(_pos, 2));
            _pos += 2;
            return value;
        }

        private int ReadInt32()
        {
            EnsureAvailable(4);
            int value = BinaryPrimitives.ReadInt32BigEndian(_data.AsSpan(_pos, 4));
            _pos += 4;
            return value;
        }

        private long ReadInt64()
        {
            EnsureAvailable(8);
            long value = BinaryPrimitives.ReadInt64BigEndian(_data.AsSpan(_pos, 8));
            _pos += 8;
            return value;
        }

        private void EnsureAvailable(long count)
        {
            if (count < 0 || count > Remaining)
            {
                throw new NbtFormatException("NBT 数据在标签内容中途结束（需要 " + count + " 字节，仅剩 " + Remaining + " 字节）");
            }
        }
    }

    private sealed class Writer
    {
        private readonly MemoryStream _stream = new();

        public byte[] ToArray() => _stream.ToArray();

        public void WriteRoot(NbtFile file)
        {
            _stream.WriteByte((byte)NbtTagType.Compound);
            WriteStringValue(file.RootName);
            WritePayload(file.Root);
        }

        private void WritePayload(NbtTag tag)
        {
            switch (tag)
            {
                case NbtByte value:
                    _stream.WriteByte(unchecked((byte)value.Value));
                    break;
                case NbtShort value:
                    WriteInt16(value.Value);
                    break;
                case NbtInt value:
                    WriteInt32(value.Value);
                    break;
                case NbtLong value:
                    WriteInt64(value.Value);
                    break;
                case NbtFloat value:
                    {
                        Span<byte> buffer = stackalloc byte[4];
                        BinaryPrimitives.WriteSingleBigEndian(buffer, value.Value);
                        _stream.Write(buffer);
                        break;
                    }
                case NbtDouble value:
                    {
                        Span<byte> buffer = stackalloc byte[8];
                        BinaryPrimitives.WriteDoubleBigEndian(buffer, value.Value);
                        _stream.Write(buffer);
                        break;
                    }
                case NbtByteArray value:
                    WriteInt32(value.Value.Length);
                    _stream.Write(value.Value, 0, value.Value.Length);
                    break;
                case NbtString value:
                    WriteStringValue(value.Value);
                    break;
                case NbtList value:
                    WriteListPayload(value);
                    break;
                case NbtCompound value:
                    WriteCompoundPayload(value);
                    break;
                case NbtIntArray value:
                    WriteInt32(value.Value.Length);
                    foreach (int item in value.Value)
                    {
                        WriteInt32(item);
                    }

                    break;
                case NbtLongArray value:
                    WriteInt32(value.Value.Length);
                    foreach (long item in value.Value)
                    {
                        WriteInt64(item);
                    }

                    break;
                default:
                    throw new NbtFormatException("无法序列化未知的 NBT 标签类型：" + tag.Type);
            }
        }

        private void WriteCompoundPayload(NbtCompound compound)
        {
            foreach (string key in compound.Keys)
            {
                NbtTag tag = compound[key] ?? throw new NbtFormatException("NBT Compound 的键 " + key + " 没有对应标签");
                _stream.WriteByte((byte)tag.Type);
                WriteStringValue(key);
                WritePayload(tag);
            }

            _stream.WriteByte((byte)NbtTagType.End);
        }

        private void WriteListPayload(NbtList list)
        {
            // 与原版一致：空列表写 TAG_End 作为元素类型。
            NbtTagType elementType = list.Count == 0 ? NbtTagType.End : list.ElementType;
            _stream.WriteByte((byte)elementType);
            WriteInt32(list.Count);
            foreach (NbtTag item in list.Items)
            {
                WritePayload(item);
            }
        }

        private void WriteStringValue(string value)
        {
            byte[] encoded = Mutf8.Encode(value);
            if (encoded.Length > ushort.MaxValue)
            {
                throw new NbtFormatException("NBT 字符串的 MUTF-8 编码超过 65535 字节上限（" + encoded.Length + " 字节）");
            }

            WriteUInt16((ushort)encoded.Length);
            _stream.Write(encoded, 0, encoded.Length);
        }

        private void WriteUInt16(ushort value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteUInt16BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        private void WriteInt16(short value)
        {
            Span<byte> buffer = stackalloc byte[2];
            BinaryPrimitives.WriteInt16BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        private void WriteInt32(int value)
        {
            Span<byte> buffer = stackalloc byte[4];
            BinaryPrimitives.WriteInt32BigEndian(buffer, value);
            _stream.Write(buffer);
        }

        private void WriteInt64(long value)
        {
            Span<byte> buffer = stackalloc byte[8];
            BinaryPrimitives.WriteInt64BigEndian(buffer, value);
            _stream.Write(buffer);
        }
    }
}

/// <summary>
/// Java <c>DataInput.readUTF</c> / <c>DataOutput.writeUTF</c> 使用的 modified UTF-8：
/// NUL 编码为 0xC0 0x80，补充平面字符拆成两个代理项各用 3 字节编码。
/// 解码时额外容忍第三方工具写出的标准 4 字节 UTF-8。
/// </summary>
internal static class Mutf8
{
    public static byte[] Encode(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        byte[] buffer = new byte[checked(value.Length * 3)];
        int pos = 0;
        foreach (char c in value)
        {
            if (c >= 0x0001 && c <= 0x007F)
            {
                buffer[pos++] = (byte)c;
            }
            else if (c <= 0x07FF)
            {
                buffer[pos++] = (byte)(0xC0 | ((c >> 6) & 0x1F));
                buffer[pos++] = (byte)(0x80 | (c & 0x3F));
            }
            else
            {
                buffer[pos++] = (byte)(0xE0 | ((c >> 12) & 0x0F));
                buffer[pos++] = (byte)(0x80 | ((c >> 6) & 0x3F));
                buffer[pos++] = (byte)(0x80 | (c & 0x3F));
            }
        }

        return pos == buffer.Length ? buffer : buffer[..pos];
    }

    public static string Decode(ReadOnlySpan<byte> bytes)
    {
        StringBuilder builder = new(bytes.Length);
        int i = 0;
        while (i < bytes.Length)
        {
            byte b0 = bytes[i++];
            if (b0 < 0x80)
            {
                builder.Append((char)b0);
            }
            else if ((b0 & 0xE0) == 0xC0)
            {
                if (i >= bytes.Length)
                {
                    throw new NbtFormatException("MUTF-8 字符串在双字节序列中被截断");
                }

                byte b1 = bytes[i++];
                if ((b1 & 0xC0) != 0x80)
                {
                    throw new NbtFormatException("MUTF-8 字符串包含非法的续字节");
                }

                builder.Append((char)(((b0 & 0x1F) << 6) | (b1 & 0x3F)));
            }
            else if ((b0 & 0xF0) == 0xE0)
            {
                if (i + 1 >= bytes.Length)
                {
                    throw new NbtFormatException("MUTF-8 字符串在三字节序列中被截断");
                }

                byte b1 = bytes[i++];
                byte b2 = bytes[i++];
                if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80)
                {
                    throw new NbtFormatException("MUTF-8 字符串包含非法的续字节");
                }

                builder.Append((char)(((b0 & 0x0F) << 12) | ((b1 & 0x3F) << 6) | (b2 & 0x3F)));
            }
            else if ((b0 & 0xF8) == 0xF0)
            {
                if (i + 2 >= bytes.Length)
                {
                    throw new NbtFormatException("MUTF-8 字符串在四字节序列中被截断");
                }

                byte b1 = bytes[i++];
                byte b2 = bytes[i++];
                byte b3 = bytes[i++];
                if ((b1 & 0xC0) != 0x80 || (b2 & 0xC0) != 0x80 || (b3 & 0xC0) != 0x80)
                {
                    throw new NbtFormatException("MUTF-8 字符串包含非法的续字节");
                }

                int codePoint = ((b0 & 0x07) << 18) | ((b1 & 0x3F) << 12) | ((b2 & 0x3F) << 6) | (b3 & 0x3F);
                if (codePoint is < 0x10000 or > 0x10FFFF)
                {
                    throw new NbtFormatException("MUTF-8 字符串包含非法的四字节码点");
                }

                builder.Append(char.ConvertFromUtf32(codePoint));
            }
            else
            {
                throw new NbtFormatException("MUTF-8 字符串包含非法的起始字节 0x" + b0.ToString("X2"));
            }
        }

        return builder.ToString();
    }
}
