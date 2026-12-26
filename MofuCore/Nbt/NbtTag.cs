using System.Globalization;

namespace MofuCore.Nbt;

/// <summary>NBT 标签类型（Java Edition 二进制 NBT 规范中的 tag id）。</summary>
public enum NbtTagType : byte
{
    End = 0,
    Byte = 1,
    Short = 2,
    Int = 3,
    Long = 4,
    Float = 5,
    Double = 6,
    ByteArray = 7,
    String = 8,
    List = 9,
    Compound = 10,
    IntArray = 11,
    LongArray = 12,
}

/// <summary>
/// NBT 标签基类。这棵树可变：读出来后可以就地改值，再由 <see cref="NbtCodec"/> 写回；
/// 未触碰的标签（包括本库不认识的扩展字段）原样保留。
/// </summary>
public abstract class NbtTag
{
    public abstract NbtTagType Type { get; }

    public abstract NbtTag Clone();

    /// <summary>按内容比较两棵标签树（Compound 忽略键顺序）。</summary>
    public static bool ContentEquals(NbtTag? left, NbtTag? right)
    {
        if (ReferenceEquals(left, right))
        {
            return true;
        }

        if (left is null || right is null || left.Type != right.Type)
        {
            return false;
        }

        switch (left)
        {
            case NbtByte a:
                return a.Value == ((NbtByte)right).Value;
            case NbtShort a:
                return a.Value == ((NbtShort)right).Value;
            case NbtInt a:
                return a.Value == ((NbtInt)right).Value;
            case NbtLong a:
                return a.Value == ((NbtLong)right).Value;
            case NbtFloat a:
                return BitConverter.SingleToInt32Bits(a.Value) == BitConverter.SingleToInt32Bits(((NbtFloat)right).Value);
            case NbtDouble a:
                return BitConverter.DoubleToInt64Bits(a.Value) == BitConverter.DoubleToInt64Bits(((NbtDouble)right).Value);
            case NbtString a:
                return string.Equals(a.Value, ((NbtString)right).Value, StringComparison.Ordinal);
            case NbtByteArray a:
                return a.Value.AsSpan().SequenceEqual(((NbtByteArray)right).Value);
            case NbtIntArray a:
                return a.Value.AsSpan().SequenceEqual(((NbtIntArray)right).Value);
            case NbtLongArray a:
                return a.Value.AsSpan().SequenceEqual(((NbtLongArray)right).Value);
            case NbtList a:
                {
                    NbtList b = (NbtList)right;
                    if (a.Count != b.Count)
                    {
                        return false;
                    }

                    for (int i = 0; i < a.Count; i++)
                    {
                        if (!ContentEquals(a[i], b[i]))
                        {
                            return false;
                        }
                    }

                    return true;
                }
            case NbtCompound a:
                {
                    NbtCompound b = (NbtCompound)right;
                    if (a.Count != b.Count)
                    {
                        return false;
                    }

                    foreach (string key in a.Keys)
                    {
                        if (!b.TryGet(key, out NbtTag? other) || !ContentEquals(a[key], other))
                        {
                            return false;
                        }
                    }

                    return true;
                }
            default:
                return false;
        }
    }
}

public sealed class NbtByte : NbtTag
{
    public NbtByte(sbyte value)
    {
        Value = value;
    }

    public sbyte Value { get; set; }

    public override NbtTagType Type => NbtTagType.Byte;

    public override NbtTag Clone() => new NbtByte(Value);

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture) + "b";
}

public sealed class NbtShort : NbtTag
{
    public NbtShort(short value)
    {
        Value = value;
    }

    public short Value { get; set; }

    public override NbtTagType Type => NbtTagType.Short;

    public override NbtTag Clone() => new NbtShort(Value);

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture) + "s";
}

public sealed class NbtInt : NbtTag
{
    public NbtInt(int value)
    {
        Value = value;
    }

    public int Value { get; set; }

    public override NbtTagType Type => NbtTagType.Int;

    public override NbtTag Clone() => new NbtInt(Value);

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture);
}

public sealed class NbtLong : NbtTag
{
    public NbtLong(long value)
    {
        Value = value;
    }

    public long Value { get; set; }

    public override NbtTagType Type => NbtTagType.Long;

    public override NbtTag Clone() => new NbtLong(Value);

    public override string ToString() => Value.ToString(CultureInfo.InvariantCulture) + "L";
}

public sealed class NbtFloat : NbtTag
{
    public NbtFloat(float value)
    {
        Value = value;
    }

    public float Value { get; set; }

    public override NbtTagType Type => NbtTagType.Float;

    public override NbtTag Clone() => new NbtFloat(Value);

    public override string ToString() => Value.ToString("R", CultureInfo.InvariantCulture) + "f";
}

public sealed class NbtDouble : NbtTag
{
    public NbtDouble(double value)
    {
        Value = value;
    }

    public double Value { get; set; }

    public override NbtTagType Type => NbtTagType.Double;

    public override NbtTag Clone() => new NbtDouble(Value);

    public override string ToString() => Value.ToString("R", CultureInfo.InvariantCulture) + "d";
}

public sealed class NbtByteArray : NbtTag
{
    public NbtByteArray(byte[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public byte[] Value { get; set; }

    public override NbtTagType Type => NbtTagType.ByteArray;

    public override NbtTag Clone() => new NbtByteArray((byte[])Value.Clone());

    public override string ToString() => "byte[" + Value.Length + "]";
}

public sealed class NbtString : NbtTag
{
    public NbtString(string value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public string Value { get; set; }

    public override NbtTagType Type => NbtTagType.String;

    public override NbtTag Clone() => new NbtString(Value);

    public override string ToString() => "\"" + Value + "\"";
}

public sealed class NbtIntArray : NbtTag
{
    public NbtIntArray(int[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public int[] Value { get; set; }

    public override NbtTagType Type => NbtTagType.IntArray;

    public override NbtTag Clone() => new NbtIntArray((int[])Value.Clone());

    public override string ToString() => "int[" + Value.Length + "]";
}

public sealed class NbtLongArray : NbtTag
{
    public NbtLongArray(long[] value)
    {
        ArgumentNullException.ThrowIfNull(value);
        Value = value;
    }

    public long[] Value { get; set; }

    public override NbtTagType Type => NbtTagType.LongArray;

    public override NbtTag Clone() => new NbtLongArray((long[])Value.Clone());

    public override string ToString() => "long[" + Value.Length + "]";
}

/// <summary>NBT 列表：所有元素必须是同一类型；空列表的 <see cref="ElementType"/> 为 <see cref="NbtTagType.End"/>。</summary>
public sealed class NbtList : NbtTag
{
    private readonly List<NbtTag> _items = [];

    public NbtList()
    {
        ElementType = NbtTagType.End;
    }

    public NbtList(NbtTagType elementType)
    {
        if (elementType is < NbtTagType.End or > NbtTagType.LongArray)
        {
            throw new ArgumentOutOfRangeException(nameof(elementType));
        }

        ElementType = elementType;
    }

    public NbtList(IEnumerable<NbtTag> items)
        : this()
    {
        ArgumentNullException.ThrowIfNull(items);
        AddRange(items);
    }

    public NbtTagType ElementType { get; private set; }

    public int Count => _items.Count;

    public IReadOnlyList<NbtTag> Items => _items;

    public NbtTag this[int index] => _items[index];

    public override NbtTagType Type => NbtTagType.List;

    public void Add(NbtTag item)
    {
        ArgumentNullException.ThrowIfNull(item);
        NbtTagType itemType = item.Type;
        if (itemType == NbtTagType.End)
        {
            throw new ArgumentException("NBT 列表不能包含 End 标签。", nameof(item));
        }

        if (ElementType == NbtTagType.End)
        {
            ElementType = itemType;
        }
        else if (ElementType != itemType)
        {
            throw new ArgumentException("NBT 列表元素类型不一致：期望 " + ElementType + "，实际 " + itemType + "。", nameof(item));
        }

        _items.Add(item);
    }

    public void AddRange(IEnumerable<NbtTag> items)
    {
        ArgumentNullException.ThrowIfNull(items);
        foreach (NbtTag item in items)
        {
            Add(item);
        }
    }

    public bool Remove(NbtTag item) => _items.Remove(item);

    public void RemoveAt(int index) => _items.RemoveAt(index);

    public void Clear() => _items.Clear();

    public override NbtTag Clone()
    {
        NbtList clone = new(ElementType);
        foreach (NbtTag item in _items)
        {
            clone.Add(item.Clone());
        }

        return clone;
    }

    public override string ToString() => "[" + string.Join(", ", _items) + "]";
}

/// <summary>
/// NBT Compound：保持键的插入顺序（写回时与读入顺序一致），并保留所有未知键。
/// </summary>
public sealed class NbtCompound : NbtTag
{
    private readonly Dictionary<string, NbtTag> _map = new(StringComparer.Ordinal);
    private readonly List<string> _order = [];

    public override NbtTagType Type => NbtTagType.Compound;

    public int Count => _order.Count;

    /// <summary>按插入顺序排列的键。</summary>
    public IReadOnlyList<string> Keys => _order;

    public NbtTag? this[string name]
    {
        get => _map.GetValueOrDefault(name);
        set
        {
            if (value is null)
            {
                Remove(name);
            }
            else
            {
                Set(name, value);
            }
        }
    }

    public bool ContainsKey(string name) => _map.ContainsKey(name);

    public bool TryGet(string name, out NbtTag? tag) => _map.TryGetValue(name, out tag);

    public NbtTag? Get(string name) => _map.GetValueOrDefault(name);

    public T? GetTag<T>(string name)
        where T : NbtTag
    {
        return _map.TryGetValue(name, out NbtTag? tag) ? tag as T : null;
    }

    public void Set(string name, NbtTag tag)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(tag);
        if (tag.Type == NbtTagType.End)
        {
            throw new ArgumentException("Compound 不能包含 End 标签。", nameof(tag));
        }

        if (!_map.ContainsKey(name))
        {
            _order.Add(name);
        }

        _map[name] = tag;
    }

    public bool Remove(string name)
    {
        ArgumentNullException.ThrowIfNull(name);
        if (!_map.Remove(name))
        {
            return false;
        }

        _order.Remove(name);
        return true;
    }

    public void Clear()
    {
        _map.Clear();
        _order.Clear();
    }

    public string? GetString(string name) => GetTag<NbtString>(name)?.Value;

    public sbyte? GetByte(string name) => GetTag<NbtByte>(name)?.Value;

    public short? GetShort(string name) => GetTag<NbtShort>(name)?.Value;

    public int? GetInt(string name) => GetTag<NbtInt>(name)?.Value;

    public long? GetLong(string name) => GetTag<NbtLong>(name)?.Value;

    public float? GetFloat(string name) => GetTag<NbtFloat>(name)?.Value;

    public double? GetDouble(string name) => GetTag<NbtDouble>(name)?.Value;

    /// <summary>读取 Byte 标签并按「非 0 即真」解释；标签不存在或不是 Byte 时返回 null。</summary>
    public bool? GetBool(string name)
    {
        NbtByte? tag = GetTag<NbtByte>(name);
        return tag is null ? null : tag.Value != 0;
    }

    public NbtCompound? GetCompound(string name) => GetTag<NbtCompound>(name);

    public NbtList? GetList(string name) => GetTag<NbtList>(name);

    public byte[]? GetByteArray(string name) => GetTag<NbtByteArray>(name)?.Value;

    public int[]? GetIntArray(string name) => GetTag<NbtIntArray>(name)?.Value;

    public long[]? GetLongArray(string name) => GetTag<NbtLongArray>(name)?.Value;

    public void SetString(string name, string value) => Set(name, new NbtString(value));

    public void SetByte(string name, sbyte value) => Set(name, new NbtByte(value));

    public void SetBool(string name, bool value) => Set(name, new NbtByte((sbyte)(value ? 1 : 0)));

    public void SetShort(string name, short value) => Set(name, new NbtShort(value));

    public void SetInt(string name, int value) => Set(name, new NbtInt(value));

    public void SetLong(string name, long value) => Set(name, new NbtLong(value));

    public void SetFloat(string name, float value) => Set(name, new NbtFloat(value));

    public void SetDouble(string name, double value) => Set(name, new NbtDouble(value));

    public void SetCompound(string name, NbtCompound value) => Set(name, value);

    public void SetList(string name, NbtList value) => Set(name, value);

    public override NbtTag Clone()
    {
        NbtCompound clone = new();
        foreach (string key in _order)
        {
            clone.Set(key, _map[key].Clone());
        }

        return clone;
    }

    public override string ToString()
    {
        return "{" + string.Join(", ", _order.Select(key => key + ": " + _map[key])) + "}";
    }
}

/// <summary>带根名称的 NBT 文档；level.dat / servers.dat 的根标签都是 Compound。</summary>
public sealed class NbtFile
{
    public NbtFile(NbtCompound root, string rootName = "")
    {
        ArgumentNullException.ThrowIfNull(root);
        Root = root;
        RootName = rootName ?? string.Empty;
    }

    public string RootName { get; set; }

    public NbtCompound Root { get; set; }

    public NbtFile Clone() => new((NbtCompound)Root.Clone(), RootName);
}
