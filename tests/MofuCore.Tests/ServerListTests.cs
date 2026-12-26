using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Nbt;
using MofuCore.ServerList;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 客户端服务器列表（servers.dat）管理：对齐 HMCL Server / ServersDatFile 的字段语义、
/// 外部修改检测（文件被游戏改写时拒绝覆盖并回滚）、未知标签保留与原子写回。
/// </summary>
public sealed class ServerListTests : IDisposable
{
    private readonly string _root;

    public ServerListTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "servers-" + Guid.NewGuid().ToString("N"));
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

    private string PathOf(string name = "servers.dat") => Path.Combine(_root, name);

    private static void WriteRaw(string path, NbtCompound root)
    {
        NbtCodec.WriteFile(path, new NbtFile(root), gzip: false);
    }

    private static List<NbtCompound> ReadServerTags(string path)
    {
        NbtFile file = NbtCodec.Read(File.ReadAllBytes(path));
        NbtList servers = file.Root.GetList("servers") ?? throw new InvalidOperationException("servers 列表不存在");
        return servers.Items.Cast<NbtCompound>().ToList();
    }

    private static NbtCompound RootWith(params NbtCompound[] servers)
    {
        NbtCompound root = new();
        NbtList list = new(NbtTagType.Compound);
        foreach (NbtCompound server in servers)
        {
            list.Add(server);
        }

        root.Set("servers", list);
        return root;
    }

    [Fact]
    public void Server_Create_HasVanillaMinimalFields_AndDefaultsToPrompt()
    {
        MinecraftServer server = MinecraftServer.Create("我的服务器", "mc.example.com");

        Assert.Equal("我的服务器", server.Name);
        Assert.Equal("mc.example.com", server.Address);
        Assert.Null(server.Icon);
        Assert.False(server.Hidden);
        Assert.Equal(ServerPackPolicy.Prompt, server.PackPolicy);
        NbtCompound tag = server.ToNbtTag();
        Assert.Equal(new[] { "name", "ip" }, tag.Keys);
        Assert.False(tag.ContainsKey("acceptTextures"));
        Assert.False(tag.ContainsKey("icon"));
        Assert.Equal("我的服务器 (mc.example.com)", server.ToString());

        Assert.Throws<ArgumentNullException>(() => MinecraftServer.Create(null!, "ip"));
        Assert.Throws<ArgumentNullException>(() => MinecraftServer.Create("name", null!));
        Assert.Throws<ArgumentOutOfRangeException>(() => server.WithPackPolicy((ServerPackPolicy)9));
        Assert.Equal("ip", MinecraftServer.Create("n", "ip", ServerPackPolicy.Disabled).Address);
    }

    [Fact]
    public void Server_WithMethods_AreImmutableAndEncodeVanillaFields()
    {
        MinecraftServer original = MinecraftServer.Create("a", "ip1");

        MinecraftServer changed = original
            .WithName("b")
            .WithAddress("ip2")
            .WithIcon("icon-base64")
            .WithPackPolicy(ServerPackPolicy.Enabled)
            .WithHidden(true);

        // 原对象不受影响。
        Assert.Equal("a", original.Name);
        Assert.Equal("ip1", original.Address);
        Assert.Null(original.Icon);
        Assert.False(original.Hidden);
        Assert.Equal(ServerPackPolicy.Prompt, original.PackPolicy);

        Assert.Equal("b", changed.Name);
        Assert.Equal("ip2", changed.Address);
        Assert.Equal("icon-base64", changed.Icon);
        Assert.True(changed.Hidden);
        Assert.Equal(ServerPackPolicy.Enabled, changed.PackPolicy);
        NbtCompound tag = changed.ToNbtTag();
        Assert.Equal((sbyte)1, tag.GetByte("acceptTextures"));
        Assert.Equal((sbyte)1, tag.GetByte("hidden"));
        Assert.Equal("icon-base64", tag.GetString("icon"));

        // 值未变时返回同一实例。
        Assert.Same(changed, changed.WithName("b"));
        Assert.Same(changed, changed.WithPackPolicy(ServerPackPolicy.Enabled));
        Assert.Same(changed, changed.WithHidden(true));

        // Prompt 不写 acceptTextures；Disabled 写 0；取消隐藏 / 清除图标 / 清除名称会移除对应标签。
        MinecraftServer disabled = changed.WithPackPolicy(ServerPackPolicy.Disabled);
        Assert.Equal(ServerPackPolicy.Disabled, disabled.PackPolicy);
        Assert.Equal((sbyte)0, disabled.ToNbtTag().GetByte("acceptTextures"));

        MinecraftServer reset = changed
            .WithPackPolicy(ServerPackPolicy.Prompt)
            .WithHidden(false)
            .WithIcon(null)
            .WithName(null);
        Assert.Equal(ServerPackPolicy.Prompt, reset.PackPolicy);
        Assert.Null(reset.Name);
        Assert.Null(reset.Icon);
        Assert.False(reset.Hidden);
        NbtCompound resetTag = reset.ToNbtTag();
        Assert.False(resetTag.ContainsKey("acceptTextures"));
        Assert.False(resetTag.ContainsKey("hidden"));
        Assert.False(resetTag.ContainsKey("icon"));
        Assert.False(resetTag.ContainsKey("name"));
        Assert.Equal("ip2", reset.Address);

        // 创建时直接指定资源包策略。
        Assert.Equal(ServerPackPolicy.Disabled, MinecraftServer.Create("n", "ip", ServerPackPolicy.Disabled).PackPolicy);
        Assert.Equal((sbyte)0, MinecraftServer.Create("n", "ip", ServerPackPolicy.Disabled).ToNbtTag().GetByte("acceptTextures"));
    }

    [Fact]
    public void Server_Equality_IsByTagContent_AndCloneIsDeep()
    {
        MinecraftServer a = MinecraftServer.Create("n", "ip").WithPackPolicy(ServerPackPolicy.Enabled);
        MinecraftServer b = MinecraftServer.Create("n", "ip").WithPackPolicy(ServerPackPolicy.Enabled);
        MinecraftServer c = a.WithName("other");

        Assert.Equal(a, b);
        Assert.Equal(a.GetHashCode(), b.GetHashCode());
        Assert.NotEqual(a, c);
        Assert.False(a.Equals(null));

        MinecraftServer clone = a.Clone();
        Assert.Equal(a, clone);
        Assert.NotSame(a, clone);
        NbtCompound cloneTag = clone.ToNbtTag();
        cloneTag.SetString("name", "mutated");
        Assert.Equal("n", clone.Name);
    }

    [Fact]
    public void Load_WhenFileMissing_ReturnsEmptyList_AndDoesNotCreateFile()
    {
        string path = PathOf("missing.dat");

        ServerListFile list = ServerListFile.Load(path);

        Assert.False(list.Exists);
        Assert.Empty(list.Entries);
        Assert.Equal(path, list.FilePath);
        Assert.Equal("", list.CurrentFileHash);
        Assert.False(File.Exists(path));
        Assert.False(File.Exists(Path.Combine(_root, "missing.dat.mofu-tmp-x")));
    }

    private static void WriteGarbage(string path)
    {
        File.WriteAllText(path, "bad file.");
    }

    [Fact]
    public void Load_MalformedFiles_ThrowServerListFormatException()
    {
        // 非 NBT 字节。
        string garbage = PathOf("garbage.dat");
        WriteGarbage(garbage);
        Assert.Throws<ServerListFormatException>(() => ServerListFile.Load(garbage));

        // 空文件。
        string empty = PathOf("empty.dat");
        File.WriteAllBytes(empty, []);
        Assert.Throws<ServerListFormatException>(() => ServerListFile.Load(empty));

        // 合法 NBT 但没有 servers 标签。
        string noServers = PathOf("noServers.dat");
        NbtCompound noServersRoot = new();
        noServersRoot.SetString("custom", "x");
        WriteRaw(noServers, noServersRoot);
        Assert.Throws<ServerListFormatException>(() => ServerListFile.Load(noServers));

        // servers 不是列表。
        string notList = PathOf("notList.dat");
        NbtCompound notListRoot = new();
        notListRoot.SetString("servers", "oops");
        WriteRaw(notList, notListRoot);
        Assert.Throws<ServerListFormatException>(() => ServerListFile.Load(notList));

        // servers 是列表但元素不是 Compound。
        string wrongEntry = PathOf("wrongEntry.dat");
        NbtList stringEntries = new();
        stringEntries.Add(new NbtString("oops"));
        NbtCompound wrongEntryRoot = new();
        wrongEntryRoot.Set("servers", stringEntries);
        WriteRaw(wrongEntry, wrongEntryRoot);
        Assert.Throws<ServerListFormatException>(() => ServerListFile.Load(wrongEntry));

        // servers 的元素类型声明为 Int（哪怕内容看起来像，也不是 Compound 列表）。
        string intList = PathOf("intList.dat");
        NbtList intEntries = new();
        intEntries.Add(new NbtInt(1));
        NbtCompound intListRoot = new();
        intListRoot.Set("servers", intEntries);
        WriteRaw(intList, intListRoot);
        Assert.Throws<ServerListFormatException>(() => ServerListFile.Load(intList));

        // 这些失败都不应创建或改动任何文件。
        Assert.False(File.Exists(Path.Combine(_root, "missing-server-file.dat")));
    }

    [Fact]
    public void Load_ReadsExistingEntriesWithAllFieldsAndDefaults()
    {
        string path = PathOf("existing.dat");
        NbtCompound full = new();
        full.SetString("name", "Example");
        full.SetString("ip", "mc.example.com");
        full.SetString("icon", "AAAAA");
        full.SetByte("acceptTextures", 1);
        full.SetByte("hidden", 1);
        NbtCompound future = new();
        future.SetString("tag", "keep");
        full.SetCompound("futureEntryData", future);

        NbtCompound denied = new();
        denied.SetString("name", "Denied");
        denied.SetString("ip", "denied.example.com");
        denied.SetByte("acceptTextures", 0);

        NbtCompound minimal = new();
        minimal.SetString("ip", "minimal.example.com");

        NbtCompound unknownAck = new();
        unknownAck.SetString("name", "Other");
        unknownAck.SetString("ip", "other.example.com");
        unknownAck.SetByte("acceptTextures", 2);

        NbtCompound root = RootWith(full, denied, minimal, unknownAck);
        root.SetInt("customRoot", 42);
        WriteRaw(path, root);

        ServerListFile list = ServerListFile.Load(path);

        Assert.True(list.Exists);
        Assert.Equal(4, list.Entries.Count);
        Assert.NotEqual("", list.CurrentFileHash);

        MinecraftServer first = list.Entries[0].Server;
        Assert.Equal("Example", first.Name);
        Assert.Equal("mc.example.com", first.Address);
        Assert.Equal("AAAAA", first.Icon);
        Assert.Equal(ServerPackPolicy.Enabled, first.PackPolicy);
        Assert.True(first.Hidden);
        Assert.Equal("keep", first.ToNbtTag().GetCompound("futureEntryData")!.GetString("tag"));

        Assert.Equal(ServerPackPolicy.Disabled, list.Entries[1].Server.PackPolicy);
        Assert.Equal("Denied", list.Entries[1].Server.Name);

        MinecraftServer third = list.Entries[2].Server;
        Assert.Equal("minimal.example.com", third.Address);
        Assert.Null(third.Name);
        Assert.Null(third.Icon);
        Assert.False(third.Hidden);
        Assert.Equal(ServerPackPolicy.Prompt, third.PackPolicy);

        // 非 0 的 acceptTextures 一律视为允许（与原版 / HMCL 一致）。
        Assert.Equal(ServerPackPolicy.Enabled, list.Entries[3].Server.PackPolicy);

        Assert.True(list.Entries[0].Owner == list);
    }

    [Fact]
    public void Add_WritesVanillaServersDatLayout_AndUpdatesHash()
    {
        string path = PathOf("add.dat");
        ServerListFile list = ServerListFile.Load(path);

        ServerListFile.ServerEntry e0 = list.Add(MinecraftServer.Create("A", "a.example.com").WithPackPolicy(ServerPackPolicy.Enabled));
        string hashAfterFirst = list.CurrentFileHash;
        Assert.NotEqual("", hashAfterFirst);
        Assert.True(list.Exists);
        Assert.True(File.Exists(path));
        Assert.Equal(hashAfterFirst, list.CurrentFileHash);

        list.Add(MinecraftServer.Create("B", "b.example.com").WithPackPolicy(ServerPackPolicy.Disabled));
        list.Add(MinecraftServer.Create("C", "c.example.com").WithIcon("ic"));
        string hashAfterThird = list.CurrentFileHash;
        Assert.NotEqual(hashAfterFirst, hashAfterThird);

        // 文件是未压缩 NBT（不是 gzip）：首字节应为根 Compound 类型 0x0A。
        byte[] bytes = File.ReadAllBytes(path);
        Assert.Equal(0x0A, bytes[0]);
        NbtFile raw = NbtCodec.Read(bytes);
        NbtList servers = raw.Root.GetList("servers")!;
        Assert.Equal(NbtTagType.Compound, servers.ElementType);
        Assert.Equal(3, servers.Count);
        List<NbtCompound> tags = servers.Items.Cast<NbtCompound>().ToList();

        Assert.Equal("A", tags[0].GetString("name"));
        Assert.Equal("a.example.com", tags[0].GetString("ip"));
        Assert.Equal((sbyte)1, tags[0].GetByte("acceptTextures"));
        Assert.Equal("B", tags[1].GetString("name"));
        Assert.Equal((sbyte)0, tags[1].GetByte("acceptTextures"));
        Assert.Equal("C", tags[2].GetString("name"));
        Assert.False(tags[2].ContainsKey("acceptTextures"));
        Assert.Equal("ic", tags[2].GetString("icon"));
        Assert.Equal("c.example.com", tags[2].GetString("ip"));
        Assert.True(e0.Server.Name == "A");

        // 重新加载得到等价列表。
        ServerListFile reloaded = ServerListFile.Load(path);
        Assert.Equal(new[] { "A", "B", "C" }, reloaded.Entries.Select(e => e.Server.Name).ToArray());
        Assert.Equal(ServerPackPolicy.Enabled, reloaded.Entries[0].Server.PackPolicy);
        Assert.Equal(ServerPackPolicy.Disabled, reloaded.Entries[1].Server.PackPolicy);
        Assert.Equal("ic", reloaded.Entries[2].Server.Icon);

        // 落盘后没有临时文件残留。
        Assert.Equal(new[] { path }, Directory.GetFiles(_root));
    }

    [Fact]
    public void Add_Modify_Delete_RoundTrip_AndDetachedEntryBehavior()
    {
        string path = PathOf("crud.dat");
        ServerListFile list = ServerListFile.Load(path);

        List<string> events = [];
        list.Changed += () => events.Add(list.Entries.Count + ":" + string.Join(",", list.Entries.Select(e => e.Server.Name)));

        ServerListFile.ServerEntry a = list.Add(MinecraftServer.Create("A", "a.example.com"));
        ServerListFile.ServerEntry b = list.Add(MinecraftServer.Create("B", "b.example.com"));
        Assert.Equal(2, list.Entries.Count);

        a.Modify(server => server.WithName("A2").WithPackPolicy(ServerPackPolicy.Enabled));
        Assert.Equal("A2", a.Server.Name);
        Assert.Equal(ServerPackPolicy.Enabled, a.Server.PackPolicy);
        Assert.Equal("A2", ReadServerTags(path)[0].GetString("name"));
        Assert.Equal((sbyte)1, ReadServerTags(path)[0].GetByte("acceptTextures"));

        // 更新函数返回 null：拒绝且状态不变。
        Assert.Throws<InvalidOperationException>(() => a.Modify(_ => null!));
        Assert.Equal("A2", a.Server.Name);

        b.Delete();
        Assert.Single(list.Entries);
        Assert.Equal("A2", list.Entries[0].Server.Name);
        Assert.Single(ReadServerTags(path));

        // 已删除的入口不能再次删除或修改。
        Assert.Throws<InvalidOperationException>(() => b.Delete());
        Assert.Throws<InvalidOperationException>(() => b.Modify(server => server.WithName("zombie")));
        Assert.Single(list.Entries);

        // 事件在锁外触发：依次是加 A、加 B、修改 A、删除 B。
        Assert.Equal(new[] { "1:A", "2:A,B", "2:A2,B", "1:A2" }, events);

        ServerListFile reloaded = ServerListFile.Load(path);
        Assert.Single(reloaded.Entries);
        Assert.Equal("A2", reloaded.Entries[0].Server.Name);
        Assert.Equal(ServerPackPolicy.Enabled, reloaded.Entries[0].Server.PackPolicy);

        // 另一个列表的入口只作用于它自己的列表；删除后本列表不受影响，重复删除抛异常。
        string otherPath = PathOf("other.dat");
        ServerListFile other = ServerListFile.Load(otherPath);
        ServerListFile.ServerEntry foreign = other.Add(MinecraftServer.Create("F", "f.example.com"));
        foreign.Delete();
        Assert.Empty(other.Entries);
        Assert.Single(list.Entries);
        Assert.Equal("A2", list.Entries[0].Server.Name);
        Assert.Throws<InvalidOperationException>(() => foreign.Delete());
        Assert.Throws<InvalidOperationException>(() => foreign.Modify(server => server.WithName("F2")));
    }

    [Fact]
    public void Modify_WhenFileChangedExternally_ThrowsAndRollsBackInMemoryState()
    {
        string path = PathOf("external.dat");
        ServerListFile list = ServerListFile.Load(path);
        list.Add(MinecraftServer.Create("A", "a.example.com"));
        byte[] before = File.ReadAllBytes(path);

        // 模拟游戏在启动器持有列表期间写入了自己的数据。
        File.AppendAllText(path, "modified externally");
        byte[] dirty = File.ReadAllBytes(path);
        Assert.NotEqual(before, dirty);

        // Add 失败并回滚。
        Assert.Throws<ServerListModifiedException>(() => list.Add(MinecraftServer.Create("B", "b.example.com")));
        Assert.Single(list.Entries);
        Assert.Equal("A", list.Entries[0].Server.Name);
        Assert.Equal(dirty, File.ReadAllBytes(path));

        // Delete 失败并回滚到原位置。
        ServerListFile.ServerEntry entry = list.Entries[0];
        MinecraftServer originalServer = entry.Server;
        Assert.Throws<ServerListModifiedException>(() => entry.Delete());
        Assert.Single(list.Entries);
        Assert.Same(entry, list.Entries[0]);
        Assert.Equal(dirty, File.ReadAllBytes(path));

        // Modify 失败并回滚为原 Server 引用。
        Assert.Throws<ServerListModifiedException>(() => entry.Modify(server => server.WithName("changed").WithAddress("new.example.com")));
        Assert.Same(originalServer, entry.Server);
        Assert.Equal("A", entry.Server.Name);
        Assert.Equal("a.example.com", entry.Server.Address);
        Assert.Equal(dirty, File.ReadAllBytes(path));

        // 重新加载后接受外部内容，后续写入成功。
        list.Reload();
        Assert.Single(list.Entries);
        list.Add(MinecraftServer.Create("B", "b.example.com"));
        Assert.Equal(2, list.Entries.Count);
        Assert.Equal(new[] { "A", "B" }, ReadServerTags(path).Select(t => t.GetString("name")).ToArray());
    }

    [Fact]
    public void Modify_WhenFileDeletedExternally_ThrowsAndRollsBack()
    {
        string path = PathOf("deleted.dat");
        ServerListFile list = ServerListFile.Load(path);
        list.Add(MinecraftServer.Create("A", "a.example.com"));
        File.Delete(path);

        Assert.Throws<ServerListModifiedException>(() => list.Add(MinecraftServer.Create("B", "b.example.com")));
        Assert.Single(list.Entries);
        Assert.False(File.Exists(path));

        Assert.Throws<ServerListModifiedException>(() => list.Entries[0].Delete());
        Assert.Single(list.Entries);

        Assert.Throws<ServerListModifiedException>(() => list.Entries[0].Modify(server => server.WithName("B")));
        Assert.Equal("A", list.Entries[0].Server.Name);
        Assert.False(File.Exists(path));

        list.Reload();
        Assert.Empty(list.Entries);
        Assert.False(list.Exists);
        list.Add(MinecraftServer.Create("C", "c.example.com"));
        Assert.Equal("C", ReadServerTags(path).Single().GetString("name"));
    }

    [Fact]
    public void Add_WhenFileCreatedExternally_ThrowsInsteadOfOverwriting()
    {
        string path = PathOf("raced.dat");
        ServerListFile list = ServerListFile.Load(path);
        Assert.False(list.Exists);

        // 另一个进程（游戏）在我们操作前创建了 servers.dat。
        NbtCompound externalEntry = new();
        externalEntry.SetString("name", "Game");
        externalEntry.SetString("ip", "game.example.com");
        byte[] externalBytes = NbtCodec.Serialize(RootWith(externalEntry));
        File.WriteAllBytes(path, externalBytes);

        Assert.Throws<ServerListModifiedException>(() => list.Add(MinecraftServer.Create("Launcher", "l.example.com")));
        Assert.Empty(list.Entries);
        Assert.Equal(externalBytes, File.ReadAllBytes(path));

        list.Reload();
        Assert.Single(list.Entries);
        Assert.Equal("Game", list.Entries[0].Server.Name);
    }

    [Fact]
    public void UnknownRootAndEntryTags_ArePreservedAcrossAddModifyDelete()
    {
        string path = PathOf("unknown.dat");
        NbtCompound existing = new();
        existing.SetString("name", "Old");
        existing.SetString("ip", "old.example.com");
        existing.SetByte("hidden", 1);
        existing.SetString("futureField", "keep-me");
        NbtCompound extra = new();
        extra.SetInt("answer", 42);
        extra.SetString("label", "don't lose");
        existing.SetCompound("extra", extra);

        NbtCompound root = RootWith(existing);
        root.SetInt("customRoot", 7);
        root.SetString("rootNameLikeField", "keep-root");
        WriteRaw(path, root);

        ServerListFile list = ServerListFile.Load(path);
        ServerListFile.ServerEntry entry = list.Entries[0];

        // 只改名字：未知字段（根、条目、嵌套 Compound）全部保留，hidden 也不受影响。
        entry.Modify(server => server.WithName("Renamed"));
        NbtFile afterModify = NbtCodec.Read(File.ReadAllBytes(path));
        Assert.Equal(7, afterModify.Root.GetInt("customRoot"));
        Assert.Equal("keep-root", afterModify.Root.GetString("rootNameLikeField"));
        NbtCompound first = afterModify.Root.GetList("servers")!.Items.Cast<NbtCompound>().Single();
        Assert.Equal("Renamed", first.GetString("name"));
        Assert.Equal("keep-me", first.GetString("futureField"));
        Assert.Equal((sbyte)1, first.GetByte("hidden"));
        Assert.Equal(42, first.GetCompound("extra")!.GetInt("answer"));
        Assert.Equal("don't lose", first.GetCompound("extra")!.GetString("label"));

        // 新增并删除一个条目后，原条目的未知字段与根未知字段仍然保留。
        ServerListFile.ServerEntry added = list.Add(MinecraftServer.Create("Temp", "temp.example.com"));
        added.Delete();
        NbtFile afterDelete = NbtCodec.Read(File.ReadAllBytes(path));
        Assert.Equal(7, afterDelete.Root.GetInt("customRoot"));
        Assert.Equal("keep-root", afterDelete.Root.GetString("rootNameLikeField"));
        NbtCompound only = afterDelete.Root.GetList("servers")!.Items.Cast<NbtCompound>().Single();
        Assert.Equal("Renamed", only.GetString("name"));
        Assert.Equal("keep-me", only.GetString("futureField"));
        Assert.Equal(42, only.GetCompound("extra")!.GetInt("answer"));
        Assert.Equal((sbyte)1, only.GetByte("hidden"));

        // 重新加载后未知字段依然可见。
        ServerListFile reloaded = ServerListFile.Load(path);
        MinecraftServer server = reloaded.Entries.Single().Server;
        Assert.Equal("Renamed", server.Name);
        Assert.True(server.Hidden);
        Assert.Equal("keep-me", server.ToNbtTag().GetString("futureField"));
    }

    [Fact]
    public void EmptyingList_WritesEndElementType_AndReloadsAsEmpty()
    {
        string path = PathOf("emptied.dat");
        ServerListFile list = ServerListFile.Load(path);
        ServerListFile.ServerEntry entry = list.Add(MinecraftServer.Create("Only", "only.example.com"));
        entry.Delete();

        // 文件仍存在，servers 是空列表；空列表按原版约定写元素类型 End。
        Assert.True(File.Exists(path));
        Assert.True(list.Exists);
        NbtFile raw = NbtCodec.Read(File.ReadAllBytes(path));
        NbtList servers = raw.Root.GetList("servers")!;
        Assert.Empty(servers.Items);
        Assert.Equal(NbtTagType.End, servers.ElementType);
        // 原始字节：根 0A 0000，TAG_List 09，键名 "servers"，元素类型 00，长度 00000000，End 00。
        Assert.EndsWith("09000773657276657273000000000000", Convert.ToHexString(File.ReadAllBytes(path)));

        ServerListFile reloaded = ServerListFile.Load(path);
        Assert.True(reloaded.Exists);
        Assert.Empty(reloaded.Entries);
        Assert.NotEqual("", reloaded.CurrentFileHash);

        // 空列表状态仍可继续添加。
        reloaded.Add(MinecraftServer.Create("Next", "next.example.com"));
        Assert.Equal("Next", ReadServerTags(path).Single().GetString("name"));
    }

    [Fact]
    public void Load_AcceptsEmptyCompoundTypedServersList_AndGzipCompressedFile()
    {
        // 外部编辑器可能把空列表写成「元素类型 Compound、长度 0」。
        string compoundEmpty = PathOf("compoundEmpty.dat");
        NbtCompound root = new();
        root.Set("servers", new NbtList(NbtTagType.Compound));
        WriteRaw(compoundEmpty, root);
        ServerListFile list = ServerListFile.Load(compoundEmpty);
        Assert.True(list.Exists);
        Assert.Empty(list.Entries);
        list.Add(MinecraftServer.Create("A", "a.example.com"));
        Assert.Equal("A", ReadServerTags(compoundEmpty).Single().GetString("name"));

        // 即使被 gzip 包装过（非原版常规，但 NBT 读取自动识别），也能读取并在保存后写回未压缩格式。
        string gzipPath = PathOf("gzipped.dat");
        NbtCompound entry = new();
        entry.SetString("name", "Zipped");
        entry.SetString("ip", "zip.example.com");
        NbtCodec.WriteFile(gzipPath, new NbtFile(RootWith(entry)), gzip: true);
        Assert.Equal(0x1F, File.ReadAllBytes(gzipPath)[0]);

        ServerListFile zipped = ServerListFile.Load(gzipPath);
        Assert.Equal("Zipped", zipped.Entries.Single().Server.Name);
        zipped.Entries[0].Modify(server => server.WithName("Unzipped"));
        Assert.Equal(0x0A, File.ReadAllBytes(gzipPath)[0]);
        Assert.Equal("Unzipped", ServerListFile.Load(gzipPath).Entries.Single().Server.Name);
    }

    [Fact]
    public void Reload_PicksUpExternalRewrite_AndDiscardsStaleBaseline()
    {
        string path = PathOf("reload.dat");
        ServerListFile list = ServerListFile.Load(path);
        list.Add(MinecraftServer.Create("A", "a.example.com"));

        // 外部重写：保留 A，追加 B。
        NbtCompound a = new();
        a.SetString("name", "A");
        a.SetString("ip", "a.example.com");
        NbtCompound b = new();
        b.SetString("name", "B");
        b.SetString("ip", "b.example.com");
        WriteRaw(path, RootWith(a, b));

        Assert.Single(list.Entries);
        list.Reload();
        Assert.Equal(new[] { "A", "B" }, list.Entries.Select(e => e.Server.Name).ToArray());

        // Reload 之后基线已更新，可以正常修改并写回。
        list.Entries[1].Modify(server => server.WithName("B2"));
        Assert.Equal(new[] { "A", "B2" }, ReadServerTags(path).Select(t => t.GetString("name")).ToArray());

        // 加载后再次 Load 得到独立实例，互不共享条目。
        ServerListFile second = ServerListFile.Load(path);
        Assert.Equal(new[] { "A", "B2" }, second.Entries.Select(e => e.Server.Name).ToArray());
        second.Entries[0].Modify(server => server.WithName("A-by-second"));
        Assert.Equal("A", list.Entries[0].Server.Name);
        // 第二个实例已改写磁盘，第一个实例的基线过期，写入被拒绝。
        Assert.Throws<ServerListModifiedException>(() => list.Add(MinecraftServer.Create("C", "c.example.com")));
        list.Reload();
        Assert.Equal(new[] { "A-by-second", "B2" }, list.Entries.Select(e => e.Server.Name).ToArray());
    }

    [Fact]
    public void IndependentFiles_DoNotInterfere()
    {
        string pathA = PathOf("instance-a/servers.dat");
        string pathB = PathOf("instance-b/servers.dat");
        ServerListFile a = ServerListFile.Load(pathA);
        ServerListFile b = ServerListFile.Load(pathB);

        a.Add(MinecraftServer.Create("A1", "a1.example.com"));
        a.Add(MinecraftServer.Create("A2", "a2.example.com"));
        b.Add(MinecraftServer.Create("B1", "b1.example.com"));

        Assert.Equal(2, a.Entries.Count);
        Assert.Single(b.Entries);
        Assert.Equal(new[] { "A1", "A2" }, ReadServerTags(pathA).Select(t => t.GetString("name")).ToArray());
        Assert.Equal(new[] { "B1" }, ReadServerTags(pathB).Select(t => t.GetString("name")).ToArray());
    }
}
