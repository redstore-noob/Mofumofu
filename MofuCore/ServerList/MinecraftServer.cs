using MofuCore.Nbt;

namespace MofuCore.ServerList;

/// <summary>服务器资源包策略，对应 servers.dat 中的 <c>acceptTextures</c> 字节：缺省 = 询问，1 = 允许，0 = 拒绝。</summary>
public enum ServerPackPolicy
{
    Prompt = 0,
    Enabled = 1,
    Disabled = 2,
}

/// <summary>
/// 原版「多人游戏」服务器条目（servers.dat 里 servers 列表的一个 Compound）。
/// 不可变：所有 <c>With*</c> 方法返回新实例；原有条目里本库不认识的标签会原样保留。
/// </summary>
public sealed class MinecraftServer
{
    private readonly NbtCompound _tag;

    internal MinecraftServer(NbtCompound tag)
    {
        ArgumentNullException.ThrowIfNull(tag);
        _tag = tag;
    }

    internal NbtCompound Tag => _tag;

    /// <summary>创建新条目：只写 <c>name</c> 与 <c>ip</c>，资源包策略默认「询问」（不写 acceptTextures）。</summary>
    public static MinecraftServer Create(string name, string address, ServerPackPolicy packPolicy = ServerPackPolicy.Prompt)
    {
        ArgumentNullException.ThrowIfNull(name);
        ArgumentNullException.ThrowIfNull(address);
        NbtCompound tag = new();
        tag.SetString("name", name);
        tag.SetString("ip", address);
        MinecraftServer server = new(tag);
        return packPolicy == ServerPackPolicy.Prompt
            ? server
            : server.WithPackPolicy(packPolicy);
    }

    public string? Name => _tag.GetString("name");

    /// <summary>服务器地址，形如 <c>mc.example.com</c>、<c>play.example.com:25565</c> 或 <c>[::1]:25565</c>。</summary>
    public string? Address => _tag.GetString("ip");

    /// <summary>服务器图标（64×64 PNG 的 Base64 文本，不含 data URI 前缀）。</summary>
    public string? Icon => _tag.GetString("icon");

    /// <summary>是否在多人游戏列表中隐藏。</summary>
    public bool Hidden => _tag.GetByte("hidden") is { } hidden && hidden != 0;

    public ServerPackPolicy PackPolicy
    {
        get
        {
            sbyte? accept = _tag.GetByte("acceptTextures");
            if (accept is null)
            {
                return ServerPackPolicy.Prompt;
            }

            return accept.Value == 0 ? ServerPackPolicy.Disabled : ServerPackPolicy.Enabled;
        }
    }

    public MinecraftServer WithName(string? name) => WithString("name", name);

    public MinecraftServer WithAddress(string? address) => WithString("ip", address);

    public MinecraftServer WithIcon(string? icon) => WithString("icon", icon);

    public MinecraftServer WithPackPolicy(ServerPackPolicy policy)
    {
        return policy switch
        {
            ServerPackPolicy.Prompt => WithByte("acceptTextures", null),
            ServerPackPolicy.Enabled => WithByte("acceptTextures", 1),
            ServerPackPolicy.Disabled => WithByte("acceptTextures", 0),
            _ => throw new ArgumentOutOfRangeException(nameof(policy)),
        };
    }

    /// <summary>设置/取消隐藏。隐藏时写 <c>hidden = 1</c>，取消时移除该标签（与原版默认一致）。</summary>
    public MinecraftServer WithHidden(bool hidden) => hidden ? WithByte("hidden", 1) : WithByte("hidden", null);

    public MinecraftServer Clone() => new((NbtCompound)_tag.Clone());

    /// <summary>底层 NBT 的深拷贝，供测试或调用方检查未知字段。</summary>
    public NbtCompound ToNbtTag() => (NbtCompound)_tag.Clone();

    private MinecraftServer WithString(string key, string? value)
    {
        NbtTag? existing = _tag.Get(key);
        if (value is null)
        {
            if (existing is null)
            {
                return this;
            }
        }
        else if (existing is NbtString text && string.Equals(text.Value, value, StringComparison.Ordinal))
        {
            return this;
        }

        NbtCompound clone = (NbtCompound)_tag.Clone();
        if (value is null)
        {
            clone.Remove(key);
        }
        else
        {
            clone.SetString(key, value);
        }

        return new MinecraftServer(clone);
    }

    private MinecraftServer WithByte(string key, sbyte? value)
    {
        NbtTag? existing = _tag.Get(key);
        if (value is null)
        {
            if (existing is null)
            {
                return this;
            }
        }
        else if (existing is NbtByte number && number.Value == value.Value)
        {
            return this;
        }

        NbtCompound clone = (NbtCompound)_tag.Clone();
        if (value is null)
        {
            clone.Remove(key);
        }
        else
        {
            clone.SetByte(key, value.Value);
        }

        return new MinecraftServer(clone);
    }

    public override bool Equals(object? obj)
    {
        return obj is MinecraftServer other && NbtTag.ContentEquals(_tag, other._tag);
    }

    public override int GetHashCode()
    {
        return HashCode.Combine(Name, Address, Icon, PackPolicy, Hidden);
    }

    public override string ToString()
    {
        return (Name ?? "(未命名)") + " (" + (Address ?? "?") + ")";
    }
}
