using System;
using System.IO;
using System.IO.Compression;
using System.Linq;
using System.Text;
using System.Text.Json;
using MofuCore.Worlds;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// Round3：MofuCore.Worlds.WorldDataPacks 世界数据包 API。
/// 覆盖：列举（目录启用/禁用、zip 启用/禁用、pack.mcmeta 解析）、启用/禁用切换、
/// 添加单包 zip（校验 pack.mcmeta、覆盖策略、原子换入）与整合包 zip（datapacks/ 安全解压）、删除、存档锁检查。
/// </summary>
public sealed class Round3WorldsDataPackTests : IDisposable
{
    private readonly string _root;
    private readonly string _world;

    public Round3WorldsDataPackTests()
    {
        _root = Path.Combine(AppContext.BaseDirectory, "test-data", "round3-datapacks-" + Guid.NewGuid().ToString("N"));
        Directory.CreateDirectory(_root);
        _world = Path.Combine(_root, "world");
        Directory.CreateDirectory(_world);
        File.WriteAllBytes(Path.Combine(_world, "level.dat"), Round3TestSupport.LevelDat("PackWorld"));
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

    private string DataPacksDirectory => Path.Combine(_world, "datapacks");

    private static byte[] Utf8(string text) => Encoding.UTF8.GetBytes(text);

    private static string Meta(string description = "Test Pack", int format = 15) =>
        JsonSerializer.Serialize(new { pack = new { pack_format = format, description } });

    private static void WritePackMeta(string path, string json) => File.WriteAllText(path, json);

    [Fact]
    public void List_recognizes_directory_and_zip_packs_both_enabled_and_disabled()
    {
        Assert.Empty(WorldDataPacks.List(_world));
        Directory.CreateDirectory(DataPacksDirectory);

        // 启用的目录包（对象形式的文本组件描述）。
        string dirA = Path.Combine(DataPacksDirectory, "alpha");
        Directory.CreateDirectory(dirA);
        WritePackMeta(Path.Combine(dirA, "pack.mcmeta"),
            "{\"pack\":{\"pack_format\":26,\"description\":{\"text\":\"Alpha \",\"extra\":[{\"text\":\"Pack\"}]}}}");
        File.WriteAllBytes(Path.Combine(dirA, "pack.png"), Round3TestSupport.MinimalPng(16, 16));

        // 禁用的目录包：pack.mcmeta.disabled。
        string dirB = Path.Combine(DataPacksDirectory, "beta.v2");
        Directory.CreateDirectory(dirB);
        WritePackMeta(Path.Combine(dirB, "pack.mcmeta.disabled"), Meta("Beta", 15));

        // 启用的 zip 包。
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "gamma.zip"),
            ("pack.mcmeta", Utf8(Meta("Gamma", 12))),
            ("pack.png", Round3TestSupport.MinimalPng(8, 8)),
            ("data/gamma/functions/a.mcfunction", Utf8("say hi")));

        // 禁用的 zip 包：name.zip.disabled。
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "delta.zip.disabled"),
            ("pack.mcmeta", Utf8(Meta("Delta", 18))));

        // 噪音：没有 pack.mcmeta 的目录、普通 txt、非数据包 zip、损坏的 zip。
        Directory.CreateDirectory(Path.Combine(DataPacksDirectory, "not-a-pack"));
        File.WriteAllText(Path.Combine(DataPacksDirectory, "readme.txt"), "ignore");
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "other.zip"), ("data/x.txt", Utf8("x")));
        File.WriteAllBytes(Path.Combine(DataPacksDirectory, "broken.zip"), [1, 2, 3, 4, 5]);

        WorldDataPack[] packs = WorldDataPacks.List(_world).ToArray();
        Assert.Equal(new[] { "alpha", "beta.v2", "delta", "gamma" }, packs.Select(pack => pack.Id).ToArray());

        WorldDataPack alpha = packs.Single(pack => pack.Id == "alpha");
        Assert.True(alpha.IsDirectory);
        Assert.True(alpha.Enabled);
        Assert.Equal(26, alpha.PackFormat);
        Assert.Equal("Alpha Pack", alpha.Description);
        Assert.True(alpha.HasIcon);
        Assert.Equal("alpha", alpha.FileName);

        WorldDataPack beta = packs.Single(pack => pack.Id == "beta.v2");
        Assert.True(beta.IsDirectory);
        Assert.False(beta.Enabled);
        Assert.Equal("beta.v2", beta.FileName);
        Assert.Equal(15, beta.PackFormat);
        Assert.Equal("Beta", beta.Description);
        Assert.False(beta.HasIcon);

        WorldDataPack gamma = packs.Single(pack => pack.Id == "gamma");
        Assert.False(gamma.IsDirectory);
        Assert.True(gamma.Enabled);
        Assert.Equal("gamma.zip", gamma.FileName);
        Assert.Equal(12, gamma.PackFormat);
        Assert.Equal("Gamma", gamma.Description);
        Assert.True(gamma.HasIcon);

        WorldDataPack delta = packs.Single(pack => pack.Id == "delta");
        Assert.False(delta.IsDirectory);
        Assert.False(delta.Enabled);
        Assert.Equal("delta.zip.disabled", delta.FileName);
        Assert.Equal(18, delta.PackFormat);
        Assert.False(delta.HasIcon);

        // 缺失存档返回空；非法参数抛 ArgumentException。
        Assert.Empty(WorldDataPacks.List(Path.Combine(_root, "missing")));
        Assert.Throws<ArgumentException>(() => WorldDataPacks.List(" "));
    }

    [Fact]
    public void SetEnabled_toggles_directory_and_zip_packs_by_id_or_file_name()
    {
        Directory.CreateDirectory(DataPacksDirectory);
        string dir = Path.Combine(DataPacksDirectory, "alpha");
        Directory.CreateDirectory(dir);
        WritePackMeta(Path.Combine(dir, "pack.mcmeta"), Meta("Alpha"));
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "gamma.zip"), ("pack.mcmeta", Utf8(Meta("Gamma"))));

        WorldDataPacks.SetEnabled(_world, "alpha", false);
        Assert.True(File.Exists(Path.Combine(dir, "pack.mcmeta.disabled")));
        Assert.False(File.Exists(Path.Combine(dir, "pack.mcmeta")));
        Assert.False(WorldDataPacks.List(_world).Single(pack => pack.Id == "alpha").Enabled);

        // 重复禁用为幂等操作。
        WorldDataPacks.SetEnabled(_world, "alpha", false);
        WorldDataPacks.SetEnabled(_world, "alpha", true);
        Assert.True(File.Exists(Path.Combine(dir, "pack.mcmeta")));
        Assert.False(File.Exists(Path.Combine(dir, "pack.mcmeta.disabled")));
        Assert.True(WorldDataPacks.List(_world).Single(pack => pack.Id == "alpha").Enabled);

        // zip：按文件名切换，再按 Id 切回。
        WorldDataPacks.SetEnabled(_world, "gamma.zip", false);
        Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "gamma.zip.disabled")));
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "gamma.zip")));
        WorldDataPacks.SetEnabled(_world, "gamma", true);
        Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "gamma.zip")));
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "gamma.zip.disabled")));

        Assert.Throws<WorldEditException>(() => WorldDataPacks.SetEnabled(_world, "missing", true));
        Assert.Throws<WorldEditException>(() => WorldDataPacks.Delete(_world, "missing"));
        Assert.Throws<WorldEditException>(() => WorldDataPacks.SetEnabled(_world, " ", true));
    }

    [Fact]
    public void SetEnabled_rejects_ambiguous_id_and_missing_state_file_conflicts()
    {
        Directory.CreateDirectory(DataPacksDirectory);
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "dup.zip"), ("pack.mcmeta", Utf8(Meta("Enabled"))));
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "dup.zip.disabled"), ("pack.mcmeta", Utf8(Meta("Disabled"))));

        // Id 匹配两个包（启用 + 禁用形式并存），必须要求完整文件名。
        Assert.Throws<WorldEditException>(() => WorldDataPacks.SetEnabled(_world, "dup", true));
        // 完整文件名选中启用态，但目标已存在时拒绝覆盖。
        Assert.Throws<WorldEditException>(() => WorldDataPacks.SetEnabled(_world, "dup.zip", false));

        // 删除掉禁用形式的占位后再按文件名禁用成功。
        WorldDataPacks.Delete(_world, "dup.zip.disabled");
        WorldDataPacks.SetEnabled(_world, "dup.zip", false);
        Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "dup.zip.disabled")));
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "dup.zip")));

        // 不被识别为数据包的目录（缺 pack.mcmeta）视为不存在。
        Directory.CreateDirectory(Path.Combine(DataPacksDirectory, "broken"));
        Assert.Throws<WorldEditException>(() => WorldDataPacks.SetEnabled(_world, "broken", true));
    }

    [Fact]
    public void Add_single_pack_zip_validates_and_copies_with_overwrite_semantics()
    {
        string source = Path.Combine(_root, "tools.zip");
        Round3TestSupport.CreateZip(source,
            ("pack.mcmeta", Utf8(Meta("Tools", 41))),
            ("data/tools/functions/tick.mcfunction", Utf8("say tick")));

        WorldDataPack added = Assert.Single(WorldDataPacks.Add(_world, source));
        Assert.Equal("tools", added.Id);
        Assert.Equal("tools.zip", added.FileName);
        Assert.True(added.Enabled);
        Assert.Equal(41, added.PackFormat);
        Assert.Equal("Tools", added.Description);
        Assert.Equal(File.ReadAllBytes(source), File.ReadAllBytes(Path.Combine(DataPacksDirectory, "tools.zip")));

        // 同名不覆盖：抛异常且原包保持不变（基于去掉 .zip 的 Id 判定冲突）。
        string firstBytes = Convert.ToHexString(File.ReadAllBytes(Path.Combine(DataPacksDirectory, "tools.zip")));
        string conflictingDir = Path.Combine(_root, "pack-src");
        Directory.CreateDirectory(conflictingDir);
        string sameId = Path.Combine(conflictingDir, "tools.zip");
        Round3TestSupport.CreateZip(sameId, ("pack.mcmeta", Utf8(Meta("Tools New", 42))));
        Assert.Throws<WorldEditException>(() => WorldDataPacks.Add(_world, sameId));

        Assert.Equal(firstBytes, Convert.ToHexString(File.ReadAllBytes(Path.Combine(DataPacksDirectory, "tools.zip"))));

        // overwrite: true 替换旧包。
        IReadOnlyList<WorldDataPack> replaced = WorldDataPacks.Add(_world, sameId, overwrite: true);
        WorldDataPack pack = Assert.Single(replaced);
        Assert.Equal("tools", pack.Id);
        Assert.Equal(42, pack.PackFormat);
        Assert.Equal("Tools New", pack.Description);

        // 没有 pack.mcmeta 或 pack.mcmeta 非法 JSON 的 zip 被拒绝，且不留下临时文件。
        string noMeta = Round3TestSupport.CreateZip(Path.Combine(_root, "nometa.zip"), ("data/x.txt", Utf8("x")));
        Assert.Throws<WorldArchiveException>(() => WorldDataPacks.Add(_world, noMeta));
        string badMeta = Round3TestSupport.CreateZip(Path.Combine(_root, "badmeta.zip"), ("pack.mcmeta", Utf8("{not json")));
        Assert.Throws<WorldArchiveException>(() => WorldDataPacks.Add(_world, badMeta));
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "nometa.zip")));
        Assert.DoesNotContain(Directory.GetFiles(DataPacksDirectory), file => file.Contains(".mofu-tmp-"));
        Assert.Throws<FileNotFoundException>(() => WorldDataPacks.Add(_world, Path.Combine(_root, "missing.zip")));
    }

    [Fact]
    public void Add_bundle_zip_extracts_datapacks_safely_with_overwrite_and_conflict_checks()
    {
        byte[] metaA = Utf8(Meta("Bundle A", 30));
        string bundle = Round3TestSupport.CreateZip(Path.Combine(_root, "bundle.zip"),
            ("pack.mcmeta", Utf8(Meta("Bundle Meta"))),
            ("datapacks/single/pack.mcmeta", metaA),
            ("datapacks/single/data/single/functions/f.mcfunction", Utf8("say a")),
            ("datapacks/zipped.zip", Utf8("zip-bytes")),
            ("datapacks/simple.txt", Utf8("1")),
            ("resources.zip", Utf8("ignored")));

        IReadOnlyList<WorldDataPack> added = WorldDataPacks.Add(_world, bundle);
        Assert.Contains(added, pack => pack.Id == "single" && pack.Enabled && pack.PackFormat == 30);
        Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "single", "data", "single", "functions", "f.mcfunction")));
        Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "zipped.zip")));
        Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "simple.txt")));
        Assert.False(File.Exists(Path.Combine(_world, "resources.zip")));
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "single", "pack.mcmeta.disabled")));
        if (Round3TestSupport.CanDeleteDirectoriesUnder(_root))
        {
            Assert.DoesNotContain(Directory.GetDirectories(_world), dir => Path.GetFileName(dir).StartsWith(".mofu-datapack-tmp-", StringComparison.Ordinal));
        }

        // 与已有数据包冲突：不覆盖时抛异常且不写入任何新条目。
        string conflictBundle = Round3TestSupport.CreateZip(Path.Combine(_root, "conflict.zip"),
            ("datapacks/single/pack.mcmeta", Utf8(Meta("Changed", 31))),
            ("datapacks/extra/pack.mcmeta", Utf8(Meta("Extra", 31))));
        Assert.Throws<WorldEditException>(() => WorldDataPacks.Add(_world, conflictBundle));
        Assert.False(Directory.Exists(Path.Combine(DataPacksDirectory, "extra")));
        Assert.Equal("Bundle A", WorldDataPacks.List(_world).Single(pack => pack.Id == "single").Description);

        // overwrite: true 替换冲突包并添加新包（需要删除旧目录包；受限沙箱 ACL 拒绝删除工作区内文件，则跳过该段）。
        if (Round3TestSupport.CanDeleteDirectoriesUnder(_root))
        {
            WorldDataPacks.Add(_world, conflictBundle, overwrite: true);
            Assert.Equal("Changed", WorldDataPacks.List(_world).Single(pack => pack.Id == "single").Description);
            Assert.True(File.Exists(Path.Combine(DataPacksDirectory, "extra", "pack.mcmeta")));
        }

        // ZIP-slip / 不安全条目名在任何解压前被拒绝。
        string slip = Round3TestSupport.CreateZip(Path.Combine(_root, "slip.zip"),
            ("datapacks/good/pack.mcmeta", Utf8(Meta())),
            ("datapacks/../../evil.txt", Utf8("evil")));
        Assert.Throws<WorldArchiveException>(() => WorldDataPacks.Add(_world, slip));
        Assert.False(File.Exists(Path.Combine(_world, "evil.txt")));
        Assert.False(Directory.Exists(Path.Combine(DataPacksDirectory, "good")));
    }

    [Fact]
    public void Delete_removes_directory_and_zip_packs_and_staging_cleans_up_on_failure()
    {
        Directory.CreateDirectory(DataPacksDirectory);
        string dir = Path.Combine(DataPacksDirectory, "alpha");
        Directory.CreateDirectory(Path.Combine(dir, "data"));
        WritePackMeta(Path.Combine(dir, "pack.mcmeta"), Meta("Alpha"));
        File.WriteAllText(Path.Combine(dir, "data", "x.txt"), "x");
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "gamma.zip"), ("pack.mcmeta", Utf8(Meta())));
        Round3TestSupport.CreateZip(Path.Combine(DataPacksDirectory, "delta.zip.disabled"), ("pack.mcmeta", Utf8(Meta())));

        WorldDataPacks.Delete(_world, "gamma");
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "gamma.zip")));
        WorldDataPacks.Delete(_world, "delta.zip.disabled");
        Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "delta.zip.disabled")));
        Assert.Empty(WorldDataPacks.List(_world).Where(pack => pack.Id is "gamma" or "delta"));

        // 受限沙箱 ACL 拒绝删除工作区内目录；目录包删除在可删除目录的环境验证（见报告环境受限说明）。
        if (!Round3TestSupport.CanDeleteDirectoriesUnder(_root))
        {
            return;
        }

        WorldDataPacks.Delete(_world, "alpha");
        Assert.False(Directory.Exists(dir));
        Assert.Empty(WorldDataPacks.List(_world));

        // 损坏存档路径。
        Assert.Throws<DirectoryNotFoundException>(() => WorldDataPacks.Delete(Path.Combine(_root, "missing-world"), "alpha"));
        Assert.Throws<DirectoryNotFoundException>(() => WorldDataPacks.SetEnabled(Path.Combine(_root, "missing-world"), "alpha", true));
    }

    [Fact]
    public void Write_operations_refuse_when_world_is_locked_by_game()
    {
        Directory.CreateDirectory(DataPacksDirectory);
        string dir = Path.Combine(DataPacksDirectory, "alpha");
        Directory.CreateDirectory(dir);
        WritePackMeta(Path.Combine(dir, "pack.mcmeta"), Meta("Alpha"));
        string source = Round3TestSupport.CreateZip(Path.Combine(_root, "new.zip"), ("pack.mcmeta", Utf8(Meta("New"))));

        if (!OperatingSystem.IsWindows())
        {
            // 列表与只读操作始终可用；跨进程锁语义见 WorldLock / WorldMetadataTests。
            Assert.Single(WorldDataPacks.List(_world));
            return;
        }

        string lockPath = Path.Combine(_world, "session.lock");
        using FileStream external = new(lockPath, FileMode.OpenOrCreate, FileAccess.ReadWrite, FileShare.ReadWrite);
        external.Lock(0, 1);
        try
        {
            Assert.Single(WorldDataPacks.List(_world));
            Assert.Throws<WorldLockedException>(() => WorldDataPacks.SetEnabled(_world, "alpha", false));
            Assert.Throws<WorldLockedException>(() => WorldDataPacks.Delete(_world, "alpha"));
            Assert.Throws<WorldLockedException>(() => WorldDataPacks.Add(_world, source));
            Assert.True(File.Exists(Path.Combine(dir, "pack.mcmeta")));
            Assert.False(File.Exists(Path.Combine(DataPacksDirectory, "new.zip")));
        }
        finally
        {
            external.Unlock(0, 1);
        }
    }
}
