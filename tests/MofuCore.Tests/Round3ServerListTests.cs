using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using MofuCore.Nbt;
using MofuCore.ServerList;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3：客户端服务器列表新增核心 API —— 排序、移动、复制、隐藏、图标编辑（ServerListFile / ServerEntry / ServerIcon）。
/// </summary>
public sealed class Round3ServerListTests : IDisposable
{
    private readonly string _root;
    private readonly string _path;

    public Round3ServerListTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-serverlist-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _path = Path.Combine(_root, "servers.dat");
    }

    public void Dispose()
    {
        try
        {
            Round3TestSupport.DeleteTree(_root);
        }
        catch (Exception)
        {
        }
    }

    private static string[] Names(ServerListFile file) => file.Entries.Select(entry => entry.Server.Name ?? "").ToArray();

    private static string[] ReloadedNames(string path) =>
        ServerListFile.Load(path).Entries.Select(entry => entry.Server.Name ?? "").ToArray();

    private ServerListFile LoadThree()
    {
        ServerListFile file = ServerListFile.Load(_path);
        file.Add(MinecraftServer.Create("zeta", "b.example.com"));
        file.Add(MinecraftServer.Create("Alpha", "c.example.com"));
        file.Add(MinecraftServer.Create("beta", "a.example.com"));
        return file;
    }

    [Fact]
    public void Move_reorders_persists_rolls_back_and_raises_changed_once()
    {
        ServerListFile file = LoadThree();
        int changed = 0;
        file.Changed += () => changed++;

        file.Move(0, 2);
        Assert.Equal(new[] { "Alpha", "beta", "zeta" }, Names(file));
        Assert.Equal(1, changed);
        Assert.Equal(new[] { "Alpha", "beta", "zeta" }, ReloadedNames(_path));

        ServerListFile.ServerEntry zeta = file.Entries[2];
        file.Move(zeta, 0);
        Assert.Equal(new[] { "zeta", "Alpha", "beta" }, Names(file));
        Assert.Equal(2, changed);
        Assert.Equal(new[] { "zeta", "Alpha", "beta" }, ReloadedNames(_path));

        // 移到原位不写盘也不触发事件。
        file.Move(1, 1);
        file.Move(file.Entries[0], 0);
        Assert.Equal(2, changed);

        Assert.Throws<ArgumentOutOfRangeException>(() => file.Move(-1, 0));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Move(0, 3));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Move(file.Entries[0], 99));
    }

    [Fact]
    public void Move_when_file_changed_externally_throws_and_restores_order()
    {
        ServerListFile file = LoadThree();
        byte[] external = NbtCodec.Serialize(new NbtFile(BuildRawRoot("external")), gzip: false);
        File.WriteAllBytes(_path, external);

        Assert.Throws<ServerListModifiedException>(() => file.Move(0, 2));

        Assert.Equal(new[] { "zeta", "Alpha", "beta" }, Names(file));
        Assert.Equal(external, File.ReadAllBytes(_path));

        // 被删除的条目不能再移动。
        ServerListFile deleted = ServerListFile.Load(Path.Combine(_root, "deleted.dat"));
        ServerListFile.ServerEntry only = deleted.Add(MinecraftServer.Create("only", "ip"));
        only.Delete();
        Assert.Throws<InvalidOperationException>(() => deleted.Move(only, 0));
    }

    private static NbtCompound BuildRawRoot(params string[] names)
    {
        NbtCompound root = new();
        NbtList list = new(NbtTagType.Compound);
        foreach (string name in names)
        {
            NbtCompound tag = new();
            tag.SetString("name", name);
            tag.SetString("ip", name + ".example.com");
            list.Add(tag);
        }

        root.Set("servers", list);
        return root;
    }

    [Fact]
    public void Copy_duplicates_entry_after_source_with_independent_state_and_persists()
    {
        ServerListFile file = LoadThree();
        int changed = 0;
        file.Changed += () => changed++;

        ServerListFile.ServerEntry original = file.Entries[1];
        ServerListFile.ServerEntry copy = file.Copy(original);
        Assert.Equal(new[] { "zeta", "Alpha", "Alpha", "beta" }, Names(file));
        Assert.Equal(1, changed);
        Assert.Equal(2, file.Entries.ToList().IndexOf(copy));
        Assert.NotSame(original, copy);
        Assert.Equal(original.Server, copy.Server);

        // 修改副本不影响原条目，并立即写盘。
        copy.Modify(server => server.WithName("AlphaCopy"));
        Assert.Equal("Alpha", original.Server.Name);
        Assert.Equal("AlphaCopy", copy.Server.Name);
        Assert.Equal(new[] { "zeta", "Alpha", "AlphaCopy", "beta" }, ReloadedNames(_path));

        // 按索引复制插到其后。
        ServerListFile.ServerEntry copiedByIndex = file.Copy(0);
        Assert.Equal("zeta", copiedByIndex.Server.Name);
        Assert.Equal(new[] { "zeta", "zeta", "Alpha", "AlphaCopy", "beta" }, Names(file));
        Assert.Equal(5, ReloadedNames(_path).Length);

        // 已删除条目不能再复制。
        copiedByIndex.Delete();
        Assert.Throws<InvalidOperationException>(() => file.Copy(copiedByIndex));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.Copy(100));
        Assert.Throws<ArgumentNullException>(() => file.Copy((ServerListFile.ServerEntry)null!));
    }

    [Fact]
    public void Copy_when_file_changed_externally_throws_and_removes_the_copy()
    {
        ServerListFile file = LoadThree();
        byte[] external = NbtCodec.Serialize(new NbtFile(BuildRawRoot("external")), gzip: false);
        File.WriteAllBytes(_path, external);

        Assert.Throws<ServerListModifiedException>(() => file.Copy(0));

        Assert.Equal(new[] { "zeta", "Alpha", "beta" }, Names(file));
        Assert.Equal(external, File.ReadAllBytes(_path));
    }

    [Fact]
    public void SortByName_and_SortByAddress_are_stable_persisted_and_rollback_on_failure()
    {
        ServerListFile file = LoadThree();
        int changed = 0;
        file.Changed += () => changed++;

        file.SortByName();
        Assert.Equal(new[] { "Alpha", "beta", "zeta" }, Names(file));
        Assert.Equal(1, changed);
        Assert.Equal(new[] { "Alpha", "beta", "zeta" }, ReloadedNames(_path));

        // 顺序未变时不再写盘 / 触发事件。
        file.SortByName();
        Assert.Equal(1, changed);

        file.SortByName(descending: true);
        Assert.Equal(new[] { "zeta", "beta", "Alpha" }, Names(file));
        Assert.Equal(2, changed);

        file.SortByAddress();
        Assert.Equal(new[] { "beta", "zeta", "Alpha" }, Names(file));
        Assert.Equal(3, changed);
        Assert.Equal(new[] { "beta", "zeta", "Alpha" }, ReloadedNames(_path));

        file.SortByAddress(descending: true);
        Assert.Equal(new[] { "Alpha", "zeta", "beta" }, Names(file));
        Assert.Equal(4, changed);

        // 名称相同的条目按地址作为次级键稳定排序。
        ServerListFile duplicateNames = ServerListFile.Load(Path.Combine(_root, "dup.dat"));
        duplicateNames.Add(MinecraftServer.Create("same", "z-addr"));
        duplicateNames.Add(MinecraftServer.Create("same", "a-addr"));
        duplicateNames.Add(MinecraftServer.Create("AAA", "m-addr"));
        duplicateNames.SortByName();
        Assert.Equal(new[] { "AAA", "same", "same" }, Names(duplicateNames));
        Assert.Equal("a-addr", duplicateNames.Entries[1].Server.Address);
        Assert.Equal("z-addr", duplicateNames.Entries[2].Server.Address);

        // 自定义比较器（全部相等）时 OrderBy 保持原有顺序（稳定排序）。
        duplicateNames.Move(2, 0);
        Assert.Equal(new[] { "z-addr", "m-addr", "a-addr" }, duplicateNames.Entries.Select(entry => entry.Server.Address).ToArray());
        duplicateNames.Sort((_, _) => 0);
        Assert.Equal(new[] { "z-addr", "m-addr", "a-addr" }, duplicateNames.Entries.Select(entry => entry.Server.Address).ToArray());

        Assert.Throws<ArgumentNullException>(() => file.Sort(null!));

        // 过滤掉 null 名称的条目不崩溃。
        ServerListFile nameless = ServerListFile.Load(Path.Combine(_root, "nameless.dat"));
        nameless.Add(MinecraftServer.Create("b", "ip"));
        nameless.Add(MinecraftServer.Create("a", "ip").WithName(null));
        nameless.SortByName();
        Assert.Equal(2, nameless.Entries.Count);

        // 外部修改后排序失败回滚。
        byte[] external = NbtCodec.Serialize(new NbtFile(BuildRawRoot("external")), gzip: false);
        File.WriteAllBytes(_path, external);
        string[] before = Names(file);
        Assert.Throws<ServerListModifiedException>(() => file.SortByName());
        Assert.Equal(before, Names(file));
        Assert.Equal(external, File.ReadAllBytes(_path));
    }

    [Fact]
    public void SetHidden_persists_flag_and_removes_tag_when_cleared()
    {
        ServerListFile file = LoadThree();
        int changed = 0;
        file.Changed += () => changed++;

        file.SetHidden(0, true);
        Assert.True(file.Entries[0].Server.Hidden);
        Assert.Equal((sbyte)1, file.Entries[0].Server.ToNbtTag().GetByte("hidden"));
        Assert.True(ServerListFile.Load(_path).Entries[0].Server.Hidden);
        Assert.Equal(1, changed);

        // 条目级方法。
        file.Entries[0].SetHidden(false);
        Assert.False(file.Entries[0].Server.Hidden);
        Assert.False(file.Entries[0].Server.ToNbtTag().ContainsKey("hidden"));
        Assert.False(ServerListFile.Load(_path).Entries[0].Server.Hidden);
        Assert.Equal(2, changed);

        Assert.Throws<ArgumentOutOfRangeException>(() => file.SetHidden(9, true));
    }

    [Fact]
    public void SetIcon_validates_64x64_png_and_persists_clears_and_rejects_invalid()
    {
        ServerListFile file = LoadThree();
        int changed = 0;
        file.Changed += () => changed++;
        byte[] png = Round3TestSupport.MinimalPng(64, 64);
        string base64 = Convert.ToBase64String(png);

        file.SetIcon(0, base64);
        Assert.Equal(base64, file.Entries[0].Server.Icon);
        Assert.Equal(1, changed);
        ServerListFile reloaded = ServerListFile.Load(_path);
        Assert.Equal(base64, reloaded.Entries[0].Server.Icon);
        Assert.True(ServerIcon.TryParse(reloaded.Entries[0].Server.Icon, out byte[]? decoded));
        Assert.Equal(png, decoded);

        // 带空白 / 换行的 Base64 被规范化。
        string spaced = " " + base64[..20] + "\n" + base64[20..] + " ";
        file.Entries[0].SetIcon(spaced);
        Assert.Equal(base64, file.Entries[0].Server.Icon);

        // 非法图标不会改动文件，也不会触发事件。
        byte[] before = File.ReadAllBytes(_path);
        int changedBefore = changed;
        Assert.Throws<ArgumentException>(() => file.SetIcon(0, "icon-base64"));
        Assert.Throws<ArgumentException>(() => file.SetIcon(0, Convert.ToBase64String(Round3TestSupport.MinimalPng(32, 32))));
        Assert.Throws<ArgumentException>(() => file.SetIcon(0, Convert.ToBase64String(Round3TestSupport.MinimalPng(64, 64, corruptCrc: true))));
        Assert.Throws<ArgumentException>(() => file.Entries[0].SetIconFromPng(Round3TestSupport.MinimalPng(64, 32)));
        Assert.Throws<ArgumentException>(() => file.SetIconFromPng(0, new byte[ServerIcon.MaxBytes + 1]));
        Assert.Equal(base64, file.Entries[0].Server.Icon);
        Assert.Equal(changedBefore, changed);
        Assert.Equal(before, File.ReadAllBytes(_path));

        // 从 PNG 字节设置（索引 / 条目级）、null 清除。
        byte[] png2 = Round3TestSupport.MinimalPng(64, 64);
        file.SetIconFromPng(1, png2);
        Assert.Equal(Convert.ToBase64String(png2), file.Entries[1].Server.Icon);
        file.Entries[0].SetIcon(null);
        Assert.Null(file.Entries[0].Server.Icon);
        Assert.False(file.Entries[0].Server.ToNbtTag().ContainsKey("icon"));
        file.SetIcon(1, "   ");
        Assert.Null(file.Entries[1].Server.Icon);
        Assert.Null(ServerListFile.Load(_path).Entries[0].Server.Icon);
        Assert.Null(ServerListFile.Load(_path).Entries[1].Server.Icon);

        Assert.Throws<ArgumentOutOfRangeException>(() => file.SetIcon(9, base64));
        Assert.Throws<ArgumentOutOfRangeException>(() => file.SetIconFromPng(-1, png));
    }

    [Fact]
    public void ServerIcon_validates_base64_png_and_size_limits()
    {
        byte[] png = Round3TestSupport.MinimalPng(64, 64);
        string base64 = Convert.ToBase64String(png);

        Assert.True(ServerIcon.TryParse(base64, out byte[]? decoded));
        Assert.Equal(png, decoded);
        Assert.Equal(base64, ServerIcon.NormalizeIcon(base64));
        Assert.Equal(base64, ServerIcon.FromPng(png));
        Assert.Null(ServerIcon.NormalizeIcon(null));
        Assert.Null(ServerIcon.NormalizeIcon("  "));
        Assert.Null(ServerIcon.FromPng(null));
        Assert.Null(ServerIcon.FromPng([]));

        Assert.False(ServerIcon.TryParse(null, out _));
        Assert.False(ServerIcon.TryParse("not base64!!", out _));
        Assert.False(ServerIcon.TryParse(Convert.ToBase64String(Round3TestSupport.MinimalPng(32, 32)), out _));
        Assert.False(ServerIcon.TryParse(Convert.ToBase64String(Round3TestSupport.MinimalPng(64, 64, corruptCrc: true)), out _));
        Assert.False(ServerIcon.TryParse(Convert.ToBase64String(new byte[20]), out _));
        Assert.Throws<ArgumentException>(() => ServerIcon.FromPng(Round3TestSupport.MinimalPng(63, 64)));
        Assert.Throws<ArgumentException>(() => ServerIcon.FromPng(new byte[ServerIcon.MaxBytes + 1]));
        Assert.Throws<ArgumentException>(() => ServerIcon.NormalizeIcon("aGVsbG8="));

        // 读取端仍保持宽容：任意字符串 Icon 可被读回。
        Assert.Equal("icon-base64", MinecraftServer.Create("a", "ip").WithIcon("icon-base64").Icon);
    }
}
