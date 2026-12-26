using System.Security.Cryptography;
using MofuCore.Nbt;

namespace MofuCore.Servers;

/// <summary>servers.dat 不是合法的 NBT、缺少 servers 列表、列表元素不是 Compound 等格式错误。</summary>
public sealed class ServerListFormatException : IOException
{
    public ServerListFormatException(string message)
        : base(message)
    {
    }

    public ServerListFormatException(string message, Exception innerException)
        : base(message, innerException)
    {
    }
}

/// <summary>servers.dat 在加载后被其他程序（通常是正在运行的游戏）修改或删除，已拒绝覆盖写入。</summary>
public sealed class ServerListModifiedException : IOException
{
    public ServerListModifiedException(string message)
        : base(message)
    {
    }
}

/// <summary>
/// 原版 <c>servers.dat</c>（实例目录或游戏根目录下）的读写管理器，对齐 HMCL <c>ServersDatFile</c>：
/// <list type="bullet">
/// <item>未压缩 big-endian NBT，根 Compound 下 <c>servers</c> 是 Compound 列表；未知根标签与条目标签原样保留；</item>
/// <item>每次增删改立即原子写回；写入前用内容哈希检测文件是否被外部修改，若被修改则抛
/// <see cref="ServerListModifiedException"/> 并回滚内存状态，绝不覆盖游戏刚写入的列表；</item>
/// <item>文件不存在时从空列表开始，首次 <see cref="Add"/> 才创建文件。</item>
/// </list>
/// 用法：<c>var list = ServerListFile.Load(path); var entry = list.Add(MinecraftServer.Create("Name", "mc.example.com")); entry.Modify(s =&gt; s.WithPackPolicy(ServerPackPolicy.Enabled)); entry.Delete();</c>
/// </summary>
public sealed class ServerListFile
{
    private const string ServersKey = "servers";

    private readonly object _gate = new();
    private readonly string _filePath;
    private readonly List<ServerEntry> _entries = [];
    private NbtCompound _root = new();
    private string _rootName = string.Empty;
    private string _currentHash = string.Empty;
    private bool _exists;

    private ServerListFile(string filePath)
    {
        _filePath = filePath;
    }

    /// <summary>servers.dat 的绝对路径（文件本身可以尚未存在）。</summary>
    public string FilePath => _filePath;

    /// <summary>调用方传入的磁盘文件当前是否存在（仅在加载/保存后更新）。</summary>
    public bool Exists
    {
        get
        {
            lock (_gate)
            {
                return _exists;
            }
        }
    }

    /// <summary>当前快照的条目（按服务器列表顺序）。条目的修改必须通过 <see cref="ServerEntry"/> 的方法进行。</summary>
    public IReadOnlyList<ServerEntry> Entries
    {
        get
        {
            lock (_gate)
            {
                return _entries.ToArray();
            }
        }
    }

    /// <summary>最近一次加载/保存时磁盘文件内容的 SHA-256（十六进制）；文件不存在时为空串。</summary>
    internal string CurrentFileHash
    {
        get
        {
            lock (_gate)
            {
                return _currentHash;
            }
        }
    }

    /// <summary>条目被成功添加、修改或删除之后触发（在释放内部锁之后）。</summary>
    public event Action? Changed;

    /// <summary>
    /// 加载 servers.dat；文件不存在时返回空列表。格式损坏时抛 <see cref="ServerListFormatException"/>，
    /// 其它 I/O 错误原样抛出。
    /// </summary>
    public static ServerListFile Load(string filePath)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(filePath);
        ServerListFile list = new(Path.GetFullPath(filePath));
        list.Reload();
        return list;
    }

    /// <summary>重新从磁盘读取，丢弃内存中未保存的修改（本类每次修改都会立即保存，因此主要用在外部分修改之后）。</summary>
    public void Reload()
    {
        lock (_gate)
        {
            ReloadCore();
        }
    }

    /// <summary>在列表末尾添加服务器并立即写入文件；失败时内存状态回滚。</summary>
    public ServerEntry Add(MinecraftServer server)
    {
        ArgumentNullException.ThrowIfNull(server);
        ServerEntry entry;
        lock (_gate)
        {
            entry = new ServerEntry(this, server);
            _entries.Add(entry);
            try
            {
                SaveCore();
            }
            catch
            {
                _entries.Remove(entry);
                throw;
            }
        }

        RaiseChanged();
        return entry;
    }

    private void ReloadCore()
    {
        _entries.Clear();
        _root = new NbtCompound();
        _rootName = string.Empty;
        _currentHash = string.Empty;
        _exists = false;

        if (!File.Exists(_filePath))
        {
            return;
        }

        byte[] bytes = File.ReadAllBytes(_filePath);
        NbtFile file;
        try
        {
            file = NbtCodec.Read(bytes);
        }
        catch (NbtFormatException e)
        {
            throw new ServerListFormatException("无法解析 servers.dat：" + e.Message, e);
        }

        if (file.Root.Get(ServersKey) is not NbtList servers)
        {
            throw new ServerListFormatException("servers.dat 缺少 servers 列表标签，或该标签不是列表：" + _filePath);
        }

        List<ServerEntry> entries = [];
        foreach (NbtTag item in servers.Items)
        {
            if (item is not NbtCompound compound)
            {
                throw new ServerListFormatException("servers.dat 的 servers 列表包含非 Compound 条目：" + _filePath);
            }

            entries.Add(new ServerEntry(this, new MinecraftServer((NbtCompound)compound.Clone())));
        }

        _root = file.Root;
        _rootName = file.RootName;
        _entries.AddRange(entries);
        _currentHash = ComputeHash(bytes);
        _exists = true;
    }

    private void SaveCore()
    {
        // 1) 外部修改检测：文件存在性与内容哈希都必须和上次加载/保存时一致。
        bool existsNow = File.Exists(_filePath);
        if (_exists != existsNow)
        {
            throw new ServerListModifiedException(_exists
                ? "servers.dat 已被其他程序删除，已拒绝写入；请重新加载后再操作：" + _filePath
                : "servers.dat 已被其他程序创建，已拒绝覆盖；请重新加载后再操作：" + _filePath);
        }

        if (_exists)
        {
            byte[] currentBytes = File.ReadAllBytes(_filePath);
            string hashNow = ComputeHash(currentBytes);
            if (!string.Equals(hashNow, _currentHash, StringComparison.Ordinal))
            {
                throw new ServerListModifiedException("servers.dat 已被其他程序修改，已拒绝覆盖；请重新加载后再操作：" + _filePath);
            }
        }

        // 2) 在根标签副本上重建 servers 列表；根标签的其它未知字段保持不变。
        NbtCompound outputRoot = (NbtCompound)_root.Clone();
        NbtList servers = new(NbtTagType.Compound);
        foreach (ServerEntry entry in _entries)
        {
            servers.Add(entry.ServerTag.Clone());
        }

        outputRoot.Set(ServersKey, servers);
        byte[] outputBytes = NbtCodec.Serialize(new NbtFile(outputRoot, _rootName));

        // 3) 原子写回，然后刷新基线。
        AtomicFile.WriteAllBytes(_filePath, outputBytes);
        _root = outputRoot;
        _exists = true;
        _currentHash = ComputeHash(outputBytes);
    }

    private void RaiseChanged()
    {
        Changed?.Invoke();
    }

    private static string ComputeHash(byte[] bytes)
    {
        return Convert.ToHexString(SHA256.HashData(bytes));
    }

    /// <summary>
    /// servers.dat 中的一个条目。条目属于某个 <see cref="ServerListFile"/>；删除后入口失效，
    /// 再次删除或修改会抛 <see cref="InvalidOperationException"/>。
    /// </summary>
    public sealed class ServerEntry
    {
        private readonly ServerListFile _owner;
        private MinecraftServer _server;

        internal ServerEntry(ServerListFile owner, MinecraftServer server)
        {
            _owner = owner;
            _server = server;
        }

        public ServerListFile Owner => _owner;

        public MinecraftServer Server
        {
            get
            {
                lock (_owner._gate)
                {
                    return _server;
                }
            }
        }

        internal NbtCompound ServerTag => _server.Tag;

        /// <summary>用更新后的不可变服务器对象替换当前条目并立即写盘；失败时回滚为原对象。</summary>
        public void Modify(Func<MinecraftServer, MinecraftServer> update)
        {
            ArgumentNullException.ThrowIfNull(update);
            lock (_owner._gate)
            {
                if (!_owner._entries.Contains(this))
                {
                    throw new InvalidOperationException("该服务器条目已被删除或不属于当前列表，无法修改");
                }

                MinecraftServer old = _server;
                MinecraftServer updated = update(old) ?? throw new InvalidOperationException("更新函数不能返回 null");
                _server = updated;
                try
                {
                    _owner.SaveCore();
                }
                catch
                {
                    _server = old;
                    throw;
                }
            }

            _owner.RaiseChanged();
        }

        /// <summary>删除当前条目并立即写盘；写盘失败时条目恢复到原位置。</summary>
        public void Delete()
        {
            lock (_owner._gate)
            {
                int index = _owner._entries.IndexOf(this);
                if (index < 0)
                {
                    throw new InvalidOperationException("该服务器条目已被删除或不属于当前列表");
                }

                _owner._entries.RemoveAt(index);
                try
                {
                    _owner.SaveCore();
                }
                catch
                {
                    _owner._entries.Insert(index, this);
                    throw;
                }
            }

            _owner.RaiseChanged();
        }
    }
}
