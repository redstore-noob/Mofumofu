using System;
using System.IO;
using System.Linq;
using MofuCore.Nbt;
using Xunit;

namespace MofuCore.Tests;

/// <summary>NBT 编解码器：Java 兼容字节布局、全类型往返、MUTF-8、GZIP 与损坏/恶意输入防护。</summary>
public sealed class NbtCodecTests : IDisposable
{
    private readonly string _root;

    public NbtCodecTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "nbt-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
    }

    public void Dispose()
    {
        try
        {
            if (Directory.Exists(_root))
            {
                Directory.Delete(_root, recursive: true);
            }
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
        }
    }

    private string PathOf(string name) => Path.Combine(_root, name);

    private static NbtCompound SampleRoot()
    {
        NbtCompound root = new();
        root.SetByte("byte", -5);
        root.SetShort("short", -1234);
        root.SetInt("int", 123456789);
        root.SetLong("long", long.MinValue + 7);
        root.SetFloat("float", 1.5f);
        root.SetDouble("double", -2.25);
        root.Set("byteArray", new NbtByteArray([1, 2, 3, 255]));
        root.SetString("string", "hello 世界");
        root.Set("intArray", new NbtIntArray([1, -2, 3]));
        root.Set("longArray", new NbtLongArray([long.MaxValue, 0, -1]));
        root.Set("emptyList", new NbtList(NbtTagType.Compound));

        NbtList strings = new();
        strings.Add(new NbtString("a"));
        strings.Add(new NbtString(""));
        root.Set("stringList", strings);

        NbtCompound nested = new();
        nested.SetString("name", "值");
        nested.SetInt("level", 3);
        root.SetCompound("nested", nested);

        NbtList compounds = new(NbtTagType.Compound);
        compounds.Add((NbtCompound)nested.Clone());
        NbtCompound second = new();
        second.SetBool("flag", true);
        compounds.Add(second);
        root.Set("compoundList", compounds);

        NbtList inner = new();
        inner.Add(new NbtInt(1));
        inner.Add(new NbtInt(2));
        NbtList outer = new(NbtTagType.List);
        outer.Add(inner);
        outer.Add(new NbtList());
        root.Set("listOfLists", outer);
        return root;
    }

    [Fact]
    public void Serialize_WritesJavaCompatibleBigEndianGoldenBytes()
    {
        NbtCompound root = new();
        root.SetInt("a", 1);
        root.SetString("b", "hi");

        byte[] bytes = NbtCodec.Serialize(new NbtFile(root));

        // 根: 0A 0000 | TAG_Int "a" 00000001 | TAG_String "b" 0002 6869 | End
        Assert.Equal("0A00000300016100000001080001620002686900", Convert.ToHexString(bytes));
    }

    [Fact]
    public void Serialize_WritesRootName()
    {
        NbtCompound root = new();
        root.SetInt("x", 7);
        byte[] bytes = NbtCodec.Serialize(root, rootName: "root");

        NbtFile file = NbtCodec.Read(bytes);
        Assert.Equal("root", file.RootName);
        Assert.Equal(7, file.Root.GetInt("x"));
    }

    [Fact]
    public void RoundTrip_AllTagTypes_PreservesContentAndStableBytes()
    {
        NbtFile original = new(SampleRoot(), "root");
        byte[] bytes = NbtCodec.Serialize(original);

        NbtFile read = NbtCodec.Read(bytes);

        Assert.Equal("root", read.RootName);
        Assert.True(NbtTag.ContentEquals(original.Root, read.Root));
        Assert.Equal("hello 世界", read.Root.GetString("string"));
        Assert.Equal((sbyte)-5, read.Root.GetByte("byte")!.Value);
        Assert.Equal((short)-1234, read.Root.GetShort("short"));
        Assert.Equal(123456789, read.Root.GetInt("int"));
        Assert.Equal(long.MinValue + 7, read.Root.GetLong("long"));
        Assert.Equal(1.5f, read.Root.GetFloat("float"));
        Assert.Equal(-2.25, read.Root.GetDouble("double"));
        Assert.Equal(new byte[] { 1, 2, 3, 255 }, read.Root.GetByteArray("byteArray"));
        Assert.Equal(new[] { 1, -2, 3 }, read.Root.GetIntArray("intArray"));
        Assert.Equal(new[] { long.MaxValue, 0L, -1L }, read.Root.GetLongArray("longArray"));
        Assert.True(read.Root.GetBool("nested") is null);
        Assert.True(read.Root.GetCompound("nested")!.GetBool("flag") is null);
        Assert.True(read.Root.GetList("compoundList")![1] is NbtCompound flagOwner && flagOwner.GetBool("flag") == true);

        NbtList strings = read.Root.GetList("stringList")!;
        Assert.Equal(NbtTagType.String, strings.ElementType);
        Assert.Equal(new[] { "a", "" }, strings.Items.Select(item => ((NbtString)item).Value).ToArray());

        NbtList lists = read.Root.GetList("listOfLists")!;
        Assert.Equal(NbtTagType.List, lists.ElementType);
        Assert.Equal(2, lists.Count);
        Assert.Equal(2, ((NbtList)lists[0]).Count);
        Assert.Empty(((NbtList)lists[1]).Items);
        Assert.Equal(NbtTagType.End, ((NbtList)lists[1]).ElementType);

        // 空列表按原版约定写成 End 元素类型。
        NbtList empty = read.Root.GetList("emptyList")!;
        Assert.Empty(empty.Items);
        Assert.Equal(NbtTagType.End, empty.ElementType);

        // 写回再读字节完全一致（键顺序与空列表编码稳定）。
        Assert.Equal(bytes, NbtCodec.Serialize(read));
    }

    [Fact]
    public void Gzip_RoundTrip_IsAutoDetected()
    {
        NbtFile original = new(SampleRoot());
        byte[] compressed = NbtCodec.Serialize(original, gzip: true);

        Assert.True(compressed.Length >= 2);
        Assert.Equal(0x1F, compressed[0]);
        Assert.Equal(0x8B, compressed[1]);
        Assert.NotEqual(0x1F, NbtCodec.Serialize(original)[0]);

        NbtFile fromGzip = NbtCodec.Read(compressed);
        Assert.True(NbtTag.ContentEquals(original.Root, fromGzip.Root));
    }

    [Fact]
    public void Mutf8_EncodesChineseEmojiAndNulLikeJavaDataOutput()
    {
        NbtCompound root = new();
        root.SetString("emoji", "😀");
        root.SetString("chinese", "中文世界");
        root.SetString("nul", "a\0b");

        byte[] bytes = NbtCodec.Serialize(root);

        // "emoji" => TAG_String 00 05 "emoji" 0006 ED A0 BD ED B8 80（代理项各 3 字节，而不是标准 UTF-8 的 4 字节 F0 9F 98 80）
        string hex = Convert.ToHexString(bytes);
        Assert.Contains("080005656D6F6A690006EDA0BDEDB880", hex);
        // "nul" => 61 C0 80 62
        Assert.Contains("0800036E756C000461C08062", hex);

        NbtFile read = NbtCodec.Read(bytes);
        Assert.Equal("😀", read.Root.GetString("emoji"));
        Assert.Equal("中文世界", read.Root.GetString("chinese"));
        Assert.Equal("a\0b", read.Root.GetString("nul"));
        Assert.Equal(3, read.Root.GetString("nul")!.Length);
    }

    [Fact]
    public void Mutf8_AcceptsStandardFourByteUtf8FromThirdPartyTools()
    {
        // 根 Compound、空名；TAG_String "s"：标准 UTF-8 4 字节 F0 9F 98 80（长度 4）
        byte[] bytes = Convert.FromHexString("0A0000080001730004F09F988000");

        NbtFile file = NbtCodec.Read(bytes);

        Assert.Equal("😀", file.Root.GetString("s"));
    }

    [Fact]
    public void Read_RejectsMalformedDataWithNbtFormatException()
    {
        byte[] valid = Convert.FromHexString("0A0000030001610000000100");

        Assert.Throws<NbtFormatException>(() => NbtCodec.Read([]));
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read("bad file."u8.ToArray()));
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(valid[..^1]));
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read([0x03, 0x00, 0x00, 0x00, 0x00, 0x00, 0x01, 0x00]));

        // 根 Compound 内出现未知类型 0x0D。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A00000D0001610000")));
        // ByteArray 长度为负数。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A000007000161FFFFFFFF00")));
        // 字符串长度超出剩余数据。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A000008000161FFFF00")));
        // 列表长度超出剩余数据（不能据此分配巨量内存）。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A000009000161037FFFFFFF00")));
        // 列表元素类型为 End 但长度非 0。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A000009000161000000000100")));
        // 列表元素类型非法。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A000009000161630000000000")));
        // IntArray 长度超出数据。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A00000B000161000000020000000100")));
        // 损坏的 GZIP。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read([0x1F, 0x8B, 0x08, 0x00, 0x01, 0x02]));
        // 非法 MUTF-8 续字节。
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(Convert.FromHexString("0A0000080001610002C04100")));
    }

    private static NbtCompound NestedCompound(int depth)
    {
        NbtCompound root = new();
        NbtCompound current = root;
        for (int i = 0; i < depth; i++)
        {
            NbtCompound child = new();
            current.SetCompound("child", child);
            current = child;
        }

        return root;
    }

    [Fact]
    public void Read_EnforcesDepthLimit()
    {
        byte[] deep = NbtCodec.Serialize(NestedCompound(8));

        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(deep, new NbtReadOptions { MaxDepth = 4 }));
        NbtFile ok = NbtCodec.Read(deep, new NbtReadOptions { MaxDepth = 16 });
        Assert.NotNull(ok.Root.GetCompound("child"));
    }

    [Fact]
    public void Read_EnforcesTagCountLimit()
    {
        NbtCompound root = new();
        for (int i = 0; i < 6; i++)
        {
            root.SetInt("k" + i, i);
        }

        byte[] bytes = NbtCodec.Serialize(root);
        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(bytes, new NbtReadOptions { MaxTags = 3 }));
        Assert.Equal(6, NbtCodec.Read(bytes, new NbtReadOptions { MaxTags = 6 }).Root.Count);
    }

    [Fact]
    public void Read_EnforcesDecompressedSizeLimitAgainstGzipBomb()
    {
        NbtCompound root = new();
        root.Set("payload", new NbtByteArray(new byte[4096]));
        byte[] compressed = NbtCodec.Serialize(root, gzip: true);
        Assert.True(compressed.Length < 256);

        Assert.Throws<NbtFormatException>(() => NbtCodec.Read(compressed, new NbtReadOptions { MaxDecompressedBytes = 128 }));
        Assert.NotNull(NbtCodec.Read(compressed, new NbtReadOptions { MaxDecompressedBytes = 1 << 20 }));
    }

    [Fact]
    public void WriteFile_IsAtomicGzipRoundTrip_AndLeavesNoTempFiles()
    {
        string path = PathOf("level.dat");
        NbtCompound root = new();
        root.SetString("LevelName", "测试存档");
        NbtFile file = new(root);

        NbtCodec.WriteFile(path, file, gzip: true);

        byte[] onDisk = File.ReadAllBytes(path);
        Assert.Equal(0x1F, onDisk[0]);
        Assert.Equal(0x8B, onDisk[1]);
        NbtFile read = NbtCodec.ReadFile(path);
        Assert.Equal("测试存档", read.Root.GetString("LevelName"));
        Assert.Equal(new[] { path }, Directory.GetFiles(_root));

        // 覆盖已有文件也成功，且不残留临时文件。
        root.SetString("LevelName", "改名");
        NbtCodec.WriteFile(path, file, gzip: true);
        Assert.Equal("改名", NbtCodec.ReadFile(path).Root.GetString("LevelName"));
        Assert.Equal(new[] { path }, Directory.GetFiles(_root));
    }

    [Fact]
    public void ReadFile_EnforcesFileSizeLimit_AndPropagatesMissingFile()
    {
        string path = PathOf("big.dat");
        NbtCompound root = new();
        root.SetInt("x", 1);
        NbtCodec.WriteFile(path, new NbtFile(root));

        Assert.Throws<NbtFormatException>(() => NbtCodec.ReadFile(path, new NbtReadOptions { MaxFileBytes = 8 }));
        Assert.Throws<FileNotFoundException>(() => NbtCodec.ReadFile(PathOf("missing.dat")));
    }

    [Fact]
    public void Compound_PreservesInsertionOrderAndUnknownFieldsThroughClone()
    {
        NbtCompound root = new();
        root.SetString("zeta", "1");
        root.SetInt("alpha", 2);
        root.SetString("futureField", "keep me");
        root.SetByte("temp", 1);

        Assert.Equal(new[] { "zeta", "alpha", "futureField", "temp" }, root.Keys);

        root.Remove("temp");
        NbtCompound clone = (NbtCompound)root.Clone();
        clone.SetString("zeta", "changed");

        Assert.Equal(new[] { "zeta", "alpha", "futureField" }, root.Keys);
        Assert.Equal(new[] { "zeta", "alpha", "futureField" }, clone.Keys);
        Assert.Equal("1", root.GetString("zeta"));
        Assert.Equal("changed", clone.GetString("zeta"));
        Assert.Equal("keep me", clone.GetString("futureField"));
        Assert.False(NbtTag.ContentEquals(root, clone));
    }

    [Fact]
    public void ContentEquals_ComparesByValue_IgnoringCompoundOrder_AndDistinguishingArrays()
    {
        NbtCompound left = new();
        left.SetInt("a", 1);
        left.Set("list", new NbtIntArray([1, 2]));
        NbtCompound right = new();
        right.Set("list", new NbtIntArray([1, 2]));
        right.SetInt("a", 1);

        Assert.True(NbtTag.ContentEquals(left, right));
        Assert.False(NbtTag.ContentEquals(left, new NbtInt(1)));
        Assert.False(NbtTag.ContentEquals(left, null));

        right.Set("list", new NbtIntArray([1, 3]));
        Assert.False(NbtTag.ContentEquals(left, right));
    }
}
