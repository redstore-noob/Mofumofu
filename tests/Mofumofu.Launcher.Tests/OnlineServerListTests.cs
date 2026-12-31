using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Interactivity;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using MofuCore.Nbt;
using MofuCore.ServerList;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using OreUI.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 联机页「已保存的服务器」（当前实例的 servers.dat）：
/// 服务层往返/损坏保护/外部修改/输入校验/路径防逃逸，以及 OnlineView 在 Neko 与 Ore 两套皮肤下的列表、添加、编辑、删除确认与错误态。
/// </summary>
public sealed class OnlineServerListTests
{
    // 1×1 合法 PNG（base64），用来验证图标能原样落盘、读回并解码成 Bitmap。
    private const string PngBase64 = "iVBORw0KGgoAAAANSUhEUgAAAAEAAAABCAQAAAC1HAwCAAAAC0lEQVR42mNk+A8AAQUBAScY42YAAAAASUVORK5CYII=";

    // ── 服务层 ────────────────────────────────────────────────────────────────

    [Fact]
    public void Saved_servers_round_trip_add_edit_delete_on_an_isolated_instance()
    {
        string root = NewRoot();
        try
        {
            string gameDirectory = Path.Combine(root, "game");
            string expectedPath = Path.Combine(gameDirectory, "versions", "alpha", "servers.dat");
            var service = InstanceServerListService.ForInstance(gameDirectory, "alpha", isolated: true);

            Assert.Equal(Path.GetFullPath(expectedPath), service.FilePath);
            Assert.Equal("alpha", service.InstanceId);
            Assert.False(service.HasError);
            Assert.True(service.CanEdit);
            Assert.Empty(service.Entries);
            Assert.False(File.Exists(expectedPath)); // 缺失文件不创建，首次添加才写盘

            ServerListOperationResult added = service.Add("  My Server  ", "  minecraft://mc.example.com  ", ServerPackPolicy.Enabled);
            Assert.True(added.Success);
            Assert.Equal(ServerListOperationStatus.Ok, added.Status);
            Assert.True(File.Exists(expectedPath));

            ServerListEntry first = Assert.Single(service.Entries);
            Assert.Equal("My Server", first.Name);
            Assert.Equal("mc.example.com", first.Address);
            Assert.Equal(ServerPackPolicy.Enabled, first.PackPolicy);
            Assert.False(first.Hidden);
            Assert.False(first.HasIcon);

            Assert.True(service.Add("Local", "127.0.0.1:25566").Success);
            Assert.Equal(2, service.Entries.Count);

            ServerListOperationResult edited = service.Edit(0, "Renamed", "[::1]:25565", ServerPackPolicy.Disabled, hidden: true);
            Assert.True(edited.Success);

            // 重新打开一个服务实例，确认全部字段真的落盘（而不仅是内存快照）。
            var reopened = InstanceServerListService.ForInstance(gameDirectory, "alpha", isolated: true);
            Assert.False(reopened.HasError);
            Assert.Equal(2, reopened.Entries.Count);
            Assert.Equal("Renamed", reopened.Entries[0].Name);
            Assert.Equal("[::1]:25565", reopened.Entries[0].Address);
            Assert.Equal(ServerPackPolicy.Disabled, reopened.Entries[0].PackPolicy);
            Assert.True(reopened.Entries[0].Hidden);
            Assert.Equal("Local", reopened.Entries[1].Name);
            Assert.Equal("127.0.0.1:25566", reopened.Entries[1].Address);
            Assert.Equal(ServerPackPolicy.Prompt, reopened.Entries[1].PackPolicy);

            Assert.True(reopened.Delete(1).Success);
            var afterDelete = InstanceServerListService.ForInstance(gameDirectory, "alpha", isolated: true);
            ServerListEntry only = Assert.Single(afterDelete.Entries);
            Assert.Equal("Renamed", only.Name);
            Assert.True(only.Hidden);
            Assert.True(afterDelete.Delete(0).Success);

            var empty = InstanceServerListService.ForInstance(gameDirectory, "alpha", isolated: true);
            Assert.Empty(empty.Entries);
            Assert.True(File.Exists(expectedPath)); // 清空列表不删文件，写回空列表
            Assert.Empty(ServerListFile.Load(expectedPath).Entries);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    [Fact]
    public void Shared_root_mode_uses_game_root_servers_dat_and_missing_file_is_created_only_on_first_add()
    {
        string root = NewRoot();
        try
        {
            string gameDirectory = Path.Combine(root, "game");
            Directory.CreateDirectory(gameDirectory);
            string rootPath = Path.GetFullPath(Path.Combine(gameDirectory, "servers.dat"));

            Assert.Equal(rootPath, InstanceServerListService.ResolveServersDatPath(gameDirectory, "alpha", isolated: false));
            var shared = InstanceServerListService.ForInstance(gameDirectory, "alpha", isolated: false);
            Assert.Equal(rootPath, shared.FilePath);
            Assert.False(File.Exists(shared.FilePath));
            Assert.False(shared.FileExists);
            Assert.Empty(shared.Entries);
            Assert.False(shared.HasError);

            Assert.True(shared.Add("Root Server", "root.example.com").Success);
            Assert.True(File.Exists(rootPath));
            Assert.True(shared.FileExists);

            // 隔离实例读写 versions/<id>/servers.dat，与共享根目录的列表互不干扰。
            var isolated = InstanceServerListService.ForInstance(gameDirectory, "alpha", isolated: true);
            Assert.NotEqual(shared.FilePath, isolated.FilePath);
            Assert.Empty(isolated.Entries);
            Assert.True(isolated.Add("Isolated Server", "isolated.example.com").Success);
            Assert.Single(isolated.Entries);
            Assert.Single(shared.Entries);
            Assert.Equal("Root Server", shared.Entries[0].Name);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    [Fact]
    public void Corrupted_file_is_reported_without_overwriting_and_recovers_after_external_fix()
    {
        string root = NewRoot();
        try
        {
            string datPath = InstanceServerListService.ResolveServersDatPath(root, "alpha", isolated: true);
            Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
            byte[] garbage = [0x00, 0x01, 0x02, 0x03, 0x7F, 0x00, 0x00];
            File.WriteAllBytes(datPath, garbage);

            var service = InstanceServerListService.ForInstance(root, "alpha", isolated: true);
            Assert.True(service.HasError);
            Assert.Equal(ServerListErrorKind.MalformedFile, service.ErrorKind);
            Assert.False(string.IsNullOrWhiteSpace(service.ErrorDetail));
            Assert.False(service.CanEdit);
            Assert.Empty(service.Entries);
            Assert.True(service.FileExists);

            // 损坏状态下所有增删改/刷新都被拒绝，并且原文件一个字节都不能被改写。
            ServerListOperationResult add = service.Add("New", "mc.example.com");
            Assert.False(add.Success);
            Assert.Equal(ServerListOperationStatus.LoadFailed, add.Status);
            Assert.Equal(ServerListInputError.None, add.InputError);
            Assert.Equal(ServerListOperationStatus.LoadFailed, service.Edit(0, "X", "x.example.com").Status);
            Assert.Equal(ServerListOperationStatus.LoadFailed, service.Delete(0).Status);
            Assert.Equal(ServerListOperationStatus.LoadFailed, service.Refresh().Status);
            Assert.Equal(ServerListErrorKind.MalformedFile, service.ErrorKind);
            Assert.Equal(garbage, File.ReadAllBytes(datPath));

            // 合法 NBT 但缺少 servers 列表：同样按损坏处理且不覆盖。
            File.WriteAllBytes(datPath, NbtCodec.Serialize(new NbtFile(new NbtCompound(), "")));
            byte[] missingServers = File.ReadAllBytes(datPath);
            Assert.Equal(ServerListOperationStatus.LoadFailed, service.Refresh().Status);
            Assert.Equal(ServerListErrorKind.MalformedFile, service.ErrorKind);
            Assert.Equal(missingServers, File.ReadAllBytes(datPath));
            Assert.False(service.CanEdit);

            // 外部把文件修好（或删掉重建）后，点刷新即可恢复，不需要重开页面。
            string validPath = Path.Combine(root, "valid.dat");
            ServerListFile good = ServerListFile.Load(validPath);
            good.Add(MinecraftServer.Create("Fixed", "fixed.example.com"));
            File.Copy(validPath, datPath, overwrite: true);

            ServerListOperationResult refresh = service.Refresh();
            Assert.True(refresh.Success);
            Assert.False(service.HasError);
            Assert.Equal(ServerListErrorKind.None, service.ErrorKind);
            Assert.Null(service.ErrorDetail);
            Assert.True(service.CanEdit);
            Assert.Equal("Fixed", Assert.Single(service.Entries).Name);

            // 恢复后可以正常写入。
            Assert.True(service.Add("Second", "second.example.com").Success);
            Assert.Equal(2, InstanceServerListService.ForInstance(root, "alpha", isolated: true).Entries.Count);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    [Fact]
    public void External_modification_is_refused_and_surfaced_then_recovers_after_reload()
    {
        string root = NewRoot();
        try
        {
            string datPath = InstanceServerListService.ResolveServersDatPath(root, "alpha", isolated: true);
            Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
            var service = InstanceServerListService.ForInstance(root, "alpha", isolated: true);
            Assert.True(service.Add("First", "first.example.com").Success);

            // 模拟游戏（或另一个程序）在启动器加载之后重写了列表。
            var other = ServerListFile.Load(datPath);
            other.Add(MinecraftServer.Create("GameWritten", "game.example.com"));
            byte[] externalBytes = File.ReadAllBytes(datPath);

            ServerListOperationResult add = service.Add("Second", "second.example.com");
            Assert.False(add.Success);
            Assert.Equal(ServerListOperationStatus.SaveFailed, add.Status);
            Assert.Equal(ServerListErrorKind.ModifiedExternally, service.ErrorKind);
            Assert.False(string.IsNullOrWhiteSpace(service.ErrorDetail));
            Assert.False(service.CanEdit);
            Assert.Equal(externalBytes, File.ReadAllBytes(datPath)); // 没有覆盖游戏刚写入的内容
            // 核心已回滚：内存快照仍是外部修改前的那一条，不包含未落盘的 Second。
            Assert.Equal("First", Assert.Single(service.Entries).Name);

            Assert.Equal(ServerListOperationStatus.SaveFailed, service.Edit(0, "Changed", "changed.example.com").Status);
            Assert.Equal(ServerListOperationStatus.SaveFailed, service.Delete(0).Status);
            Assert.Equal(externalBytes, File.ReadAllBytes(datPath));
            Assert.Equal(ServerListErrorKind.ModifiedExternally, service.ErrorKind);

            // 重新加载采纳外部内容并清掉冲突，之后可以继续编辑。
            ServerListOperationResult refresh = service.Refresh();
            Assert.True(refresh.Success);
            Assert.False(service.HasError);
            Assert.True(service.CanEdit);
            Assert.Equal(new[] { "First", "GameWritten" }, service.Entries.Select(entry => entry.Name).ToArray());
            Assert.True(service.Add("Third", "third.example.com").Success);
            Assert.Equal(3, InstanceServerListService.ForInstance(root, "alpha", isolated: true).Entries.Count);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    [Fact]
    public void Icons_are_decoded_preserved_across_edits_and_bad_icon_data_does_not_break_loading()
    {
        string root = NewRoot();
        try
        {
            string datPath = InstanceServerListService.ResolveServersDatPath(root, "alpha", isolated: true);
            Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
            byte[] expectedPng = Convert.FromBase64String(PngBase64);
            ServerListFile file = ServerListFile.Load(datPath);
            file.Add(MinecraftServer.Create("WithIcon", "icon.example.com").WithIcon(PngBase64));
            file.Add(MinecraftServer.Create("BadIcon", "bad.example.com").WithIcon("!!!not-base64!!!"));

            var service = InstanceServerListService.ForInstance(root, "alpha", isolated: true);
            Assert.False(service.HasError);
            Assert.Equal(2, service.Entries.Count);
            Assert.True(service.Entries[0].HasIcon);
            Assert.Equal(expectedPng, service.Entries[0].IconPng);
            Assert.False(service.Entries[1].HasIcon);
            Assert.Null(service.Entries[1].IconPng);

            // 编辑名称/地址/策略后图标仍留在 servers.dat 里，未知/不认识的图标数据也不影响加载。
            Assert.True(service.Edit(0, "WithIcon2", "icon2.example.com", ServerPackPolicy.Enabled).Success);
            var reopened = InstanceServerListService.ForInstance(root, "alpha", isolated: true);
            Assert.True(reopened.Entries[0].HasIcon);
            Assert.Equal(expectedPng, reopened.Entries[0].IconPng);
            Assert.Equal("WithIcon2", reopened.Entries[0].Name);
            Assert.Equal(ServerPackPolicy.Enabled, reopened.Entries[0].PackPolicy);
            Assert.Equal("BadIcon", reopened.Entries[1].Name);
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    [Fact]
    public void Name_and_address_validation_matrix()
    {
        // 名称：去首尾空白、非空、上限 32（HMCL 编辑框上限）、拒绝控制字符。
        Assert.True(ServerListValidation.TryNormalizeName("  My Server  ", out string normalizedName, out ServerListInputError nameError));
        Assert.Equal("My Server", normalizedName);
        Assert.Equal(ServerListInputError.None, nameError);
        Assert.True(ServerListValidation.TryNormalizeName(new string('a', 32), out _, out _));
        Assert.True(ServerListValidation.TryNormalizeName("  我的世界服务器  ", out string cjkName, out _));
        Assert.Equal("我的世界服务器", cjkName);
        Assert.Equal(ServerListInputError.NameEmpty, NameError(""));
        Assert.Equal(ServerListInputError.NameEmpty, NameError("   "));
        Assert.Equal(ServerListInputError.NameEmpty, NameError(null));
        Assert.Equal(ServerListInputError.NameTooLong, NameError(new string('a', 33)));
        Assert.Equal(ServerListInputError.NameTooLong, NameError("  " + new string('a', 33) + "  "));
        Assert.Equal(ServerListInputError.NameContainsControlCharacters, NameError("line\nbreak"));
        Assert.Equal(ServerListInputError.NameContainsControlCharacters, NameError("tab\tname"));

        // 地址：host / host:port / [IPv6] / [IPv6]:port 以及 HMCL 接受的 SRV、IDN、user@host、?query 写法。
        string[] validAddresses =
        [
            "mc.example.com",
            "play.example.com:25565",
            "localhost:25566",
            "127.0.0.1",
            "127.0.0.1:25565",
            "[::1]:25565",
            "[::1]",
            "::1",
            "2001:db8::1",
            "mc.example.com:",
            "mc.example.com:0",
            "mc.example.com:65535",
            "MC.Example.COM:25565",
            "mc.example.com:025565",
            "例子.测试",
            "mc.example.com.",
            "_minecraft._tcp.example.com",
            "user@play.example.com:25565",
            "play.example.com?foo=bar",
            "minecraft://mc.example.com:25565",
            "MINECRAFT://[::1]:25565",
            "  mc.example.com:25565  ",
        ];
        foreach (string raw in validAddresses)
        {
            Assert.True(ServerListValidation.TryNormalizeAddress(raw, out string normalized, out ServerListInputError error),
                "应接受合法地址：" + raw + "（实际错误：" + error + "）");
            Assert.Equal(ServerListInputError.None, error);
            Assert.False(string.IsNullOrWhiteSpace(normalized));
            string trimmed = raw.Trim();
            string expected = trimmed.StartsWith("minecraft://", StringComparison.OrdinalIgnoreCase)
                ? trimmed["minecraft://".Length..]
                : trimmed;
            Assert.Equal(expected, normalized);
        }

        Assert.Equal("mc.example.com:25565", NormalizeAddress("minecraft://mc.example.com:25565"));
        Assert.Equal("[::1]:25565", NormalizeAddress("MINECRAFT://[::1]:25565"));
        Assert.Equal("例子.测试", NormalizeAddress("  例子.测试  "));
        Assert.Equal("user@play.example.com:25565", NormalizeAddress("user@play.example.com:25565"));
        Assert.Equal("play.example.com?foo=bar", NormalizeAddress("play.example.com?foo=bar"));

        (string Raw, ServerListInputError Expected)[] invalidAddresses =
        [
            ("", ServerListInputError.AddressEmpty),
            ("   ", ServerListInputError.AddressEmpty),
            ("minecraft://", ServerListInputError.AddressEmpty),
            ("minecraft://   ", ServerListInputError.AddressEmpty),
            ("mc example.com", ServerListInputError.AddressContainsWhitespaceOrControl),
            ("mc.example.com :25565", ServerListInputError.AddressContainsWhitespaceOrControl),
            ("mc.example.com\tfoo", ServerListInputError.AddressContainsWhitespaceOrControl),
            ("mc.example.com\nfoo", ServerListInputError.AddressContainsWhitespaceOrControl),
            ("mc.example.com\u0001", ServerListInputError.AddressContainsWhitespaceOrControl),
            ("bad host:25565", ServerListInputError.AddressContainsWhitespaceOrControl),
            (":25565", ServerListInputError.AddressMissingHost),
            ("[::1", ServerListInputError.AddressInvalidIPv6),
            ("[]:25565", ServerListInputError.AddressInvalidIPv6),
            ("[not-ipv6]:25565", ServerListInputError.AddressInvalidIPv6),
            ("[::1]25565", ServerListInputError.AddressInvalidFormat),
            ("[::1]:abc", ServerListInputError.AddressInvalidPort),
            ("[::1]:65536", ServerListInputError.AddressInvalidPort),
            ("mc.example.com:abc", ServerListInputError.AddressInvalidPort),
            ("mc.example.com:65536", ServerListInputError.AddressInvalidPort),
            ("mc.example.com:99999", ServerListInputError.AddressInvalidPort),
            ("mc.example.com:-1", ServerListInputError.AddressInvalidPort),
            ("mc.example.com:25565/path", ServerListInputError.AddressInvalidPort),
            ("mc.example.com:1:2", ServerListInputError.AddressInvalidIPv6),
            ("http://mc.example.com", ServerListInputError.AddressInvalidPort),
            ("https://mc.example.com:25565", ServerListInputError.AddressInvalidIPv6),
            ("host/slash", ServerListInputError.AddressInvalidHost),
            ("host\\backslash", ServerListInputError.AddressInvalidHost),
            ("ho$t.example.com", ServerListInputError.AddressInvalidHost),
        ];
        foreach ((string raw, ServerListInputError expected) in invalidAddresses)
        {
            Assert.False(ServerListValidation.TryNormalizeAddress(raw, out string normalized, out ServerListInputError error),
                "应拒绝非法地址：" + raw);
            Assert.Equal(expected, error);
            Assert.Equal(string.Empty, normalized);
        }

        // 已保存地址 → (host, port)：ping 与直连启动共用。
        Assert.True(ServerListValidation.TryParseHostAndPort("[::1]:25566", out string host, out int port));
        Assert.Equal("::1", host);
        Assert.Equal(25566, port);
        Assert.True(ServerListValidation.TryParseHostAndPort("mc.example.com", out host, out port));
        Assert.Equal("mc.example.com", host);
        Assert.Equal(25565, port);
        Assert.True(ServerListValidation.TryParseHostAndPort("[::1]", out host, out port));
        Assert.Equal("::1", host);
        Assert.Equal(25565, port);
        Assert.True(ServerListValidation.TryParseHostAndPort("user@play.example.com:25566", out host, out port));
        Assert.Equal("play.example.com", host);
        Assert.Equal(25566, port);
        Assert.True(ServerListValidation.TryParseHostAndPort("play.example.com?x=1", out host, out port));
        Assert.Equal("play.example.com", host);
        Assert.Equal(25565, port);
        Assert.True(ServerListValidation.TryParseHostAndPort("minecraft://mc.example.com:25567", out host, out port));
        Assert.Equal("mc.example.com", host);
        Assert.Equal(25567, port);
        Assert.False(ServerListValidation.TryParseHostAndPort("   ", out _, out _));
    }

    [Fact]
    public void Invalid_input_never_creates_or_touches_servers_dat()
    {
        string root = NewRoot();
        try
        {
            string datPath = InstanceServerListService.ResolveServersDatPath(root, "alpha", isolated: true);
            var service = InstanceServerListService.ForInstance(root, "alpha", isolated: true);
            Assert.False(File.Exists(datPath));

            ServerListOperationResult emptyName = service.Add("", "mc.example.com");
            Assert.False(emptyName.Success);
            Assert.Equal(ServerListOperationStatus.ValidationFailed, emptyName.Status);
            Assert.Equal(ServerListInputError.NameEmpty, emptyName.InputError);

            ServerListOperationResult badAddress = service.Add("Good", "mc example.com");
            Assert.False(badAddress.Success);
            Assert.Equal(ServerListOperationStatus.ValidationFailed, badAddress.Status);
            Assert.Equal(ServerListInputError.AddressContainsWhitespaceOrControl, badAddress.InputError);

            ServerListOperationResult badPort = service.Add("Good", "mc.example.com:70000");
            Assert.Equal(ServerListInputError.AddressInvalidPort, badPort.InputError);

            Assert.False(File.Exists(datPath)); // 校验失败绝不落盘 / 不建文件
            Assert.Empty(service.Entries);
            Assert.False(service.HasError);

            Assert.Equal(ServerListOperationStatus.EntryNotFound, service.Edit(5, "Good", "mc.example.com").Status);
            Assert.Equal(ServerListOperationStatus.EntryNotFound, service.Delete(5).Status);
            Assert.False(File.Exists(datPath));
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    [Fact]
    public void Path_resolution_rejects_instance_ids_that_could_escape_versions()
    {
        string root = NewRoot();
        try
        {
            string game = Path.Combine(root, "game");
            string versionsRoot = Path.GetFullPath(Path.Combine(game, "versions"));
            Assert.Equal(
                Path.GetFullPath(Path.Combine(versionsRoot, "alpha", "servers.dat")),
                InstanceServerListService.ResolveServersDatPath(game, "alpha", isolated: true));
            Assert.Equal(
                Path.GetFullPath(Path.Combine(game, "servers.dat")),
                InstanceServerListService.ResolveServersDatPath(game, "alpha", isolated: false));

            // 合法但带空格 / Unicode 的实例 ID 仍可用。
            foreach (string goodId in new[] { "My Instance", "我的世界", "1.20.1-Forge_47.2.0" })
            {
                string resolved = InstanceServerListService.ResolveServersDatPath(game, goodId, isolated: true);
                Assert.Equal(Path.GetFullPath(Path.Combine(versionsRoot, goodId, "servers.dat")), resolved);
                Assert.StartsWith(versionsRoot + Path.DirectorySeparatorChar, resolved, StringComparison.OrdinalIgnoreCase);
                Assert.False(File.Exists(Path.Combine(game, "versions", goodId, goodId + ".json"))); // 只解析路径，不创建目录
            }

            string[] badIds =
            [
                "", "   ", ".", "..", " . ", "../evil", "..\\evil", "a/b", "a\\b", "/etc/passwd",
                "C:\\Windows", "C:evil", "a:b", "alpha/../../evil", "versions/../x", "a\u0001b", "alpha\u0000x",
            ];
            foreach (string bad in badIds)
            {
                Assert.Throws<ArgumentException>(() => InstanceServerListService.ResolveServersDatPath(game, bad, isolated: true));
                Assert.Throws<ArgumentException>(() => InstanceServerListService.ResolveServersDatPath(game, bad, isolated: false));
                Assert.Throws<ArgumentException>(() => InstanceServerListService.ForInstance(game, bad, isolated: true));
            }

            Assert.Throws<ArgumentException>(() => InstanceServerListService.ResolveServersDatPath("   ", "alpha", isolated: true));
            Assert.Throws<ArgumentException>(() => InstanceServerListService.ResolveServersDatPath(game, null!, isolated: true));
            Assert.Throws<ArgumentException>(() => InstanceServerListService.ForInstance(game, "../evil", isolated: false));

            // 任何一次失败都不能在 versions 目录之外留下文件。
            Assert.False(File.Exists(Path.Combine(root, "evil", "servers.dat")));
            Assert.False(File.Exists(Path.Combine(root, "servers.dat")));
            Assert.False(Directory.Exists(Path.Combine(root, "evil")));
        }
        finally
        {
            DeleteQuietly(root);
        }
    }

    // ── 界面（无头 Avalonia） ─────────────────────────────────────────────────

    [Trait("Category", "UI")]
    [Fact]
    public void ServerListRow_decodes_valid_png_and_falls_back_to_default_icon_when_icon_is_broken()
    {
        HeadlessUi.Run(() =>
        {
            byte[] png = Convert.FromBase64String(PngBase64);
            var good = new ServerListRow(new ServerListEntry(0, "Good", "good.example.com", false, ServerPackPolicy.Prompt, png),
                "fallback", "—", string.Empty, string.Empty, canEdit: true);
            Assert.True(good.HasIcon);
            Assert.False(good.ShowDefaultIcon);
            Assert.NotNull(good.Icon);
            Assert.Equal("Good", good.Name);

            var brokenPng = new ServerListRow(new ServerListEntry(1, "Broken", "broken.example.com", false, ServerPackPolicy.Prompt, Encoding.UTF8.GetBytes("not a png")),
                "fallback", "—", string.Empty, string.Empty, canEdit: true);
            Assert.False(brokenPng.HasIcon);
            Assert.True(brokenPng.ShowDefaultIcon);
            Assert.Null(brokenPng.Icon);
            Assert.Equal("Broken", brokenPng.Name);

            var nameless = new ServerListRow(new ServerListEntry(2, "", "", false, ServerPackPolicy.Prompt, null),
                "fallback-name", "—", string.Empty, string.Empty, canEdit: false);
            Assert.Equal("fallback-name", nameless.Name);
            Assert.Equal("—", nameless.Address);
            Assert.False(nameless.CanEdit);

            good.Dispose();
            brokenPng.Dispose();
            nameless.Dispose();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void OnlineView_manages_saved_servers_for_the_selected_instance_in_both_designs()
    {
        HeadlessUi.Run(() =>
        {
            foreach (string style in new[] { "neko", "oreui" })
            {
                using var env = new UiEnv(style);
                env.PrepareInstance("alpha");
                SeedSavedServers(env,
                    MinecraftServer.Create("Hypixel", "mc.hypixel.net").WithIcon(PngBase64),
                    MinecraftServer.Create("Local", "127.0.0.1:25566", ServerPackPolicy.Enabled).WithHidden(true),
                    MinecraftServer.Create("Dead", "127.0.0.1:1"));
                Assert.Equal(style == "oreui", OreTheme.IsAttached);

                var view = new OnlineView();
                env.Show(view);

                var list = view.FindControl<ListBox>("SavedServersList")!;
                var countText = view.FindControl<TextBlock>("SavedServersCountText")!;
                var instanceText = view.FindControl<TextBlock>("SavedServersInstanceText")!;
                var errorPanel = view.FindControl<Border>("SavedServersErrorPanel")!;
                var emptyText = view.FindControl<TextBlock>("SavedServersEmptyText")!;
                var formTitle = view.FindControl<TextBlock>("SavedServersFormTitle")!;
                var form = view.FindControl<Grid>("SavedServerForm")!;
                var nameBox = view.FindControl<TextBox>("SavedServerNameBox")!;
                var addressBox = view.FindControl<TextBox>("SavedServerAddressBox")!;
                var policyCombo = view.FindControl<ComboBox>("SavedServerPackCombo")!;
                var submit = view.FindControl<Button>("SavedServerSubmitButton")!;
                var cancelEdit = view.FindControl<Button>("SavedServerCancelEditButton")!;
                var formError = view.FindControl<TextBlock>("SavedServerFormError")!;
                var confirmPanel = view.FindControl<Border>("SavedServersConfirmPanel")!;
                var confirmText = view.FindControl<TextBlock>("SavedServersConfirmText")!;
                var pingButton = view.FindControl<Button>("SavedServerPingButton")!;
                var joinButton = view.FindControl<Button>("SavedServerJoinButton")!;
                var pingText = view.FindControl<TextBlock>("SavedServerPingText")!;
                var reloadButton = view.FindControl<Button>("SavedServersReloadButton")!;
                var card = view.FindControl<NekoCard>("SavedServersCard")!;

                if (style == "oreui")
                {
                    // Ore 皮肤把 NekoCard 换成直角 2px 描边面板，卡片自身必须跟随主题而不是写死圆角。
                    Assert.Equal(new CornerRadius(0), card.CornerRadius);
                }
                else
                {
                    Assert.NotEqual(new CornerRadius(0), card.CornerRadius);
                }

                // 列表：图标、名称、地址、资源包/隐藏徽章都来自当前实例的 servers.dat。
                Assert.True(list.IsVisible);
                Assert.False(errorPanel.IsVisible);
                Assert.False(emptyText.IsVisible);
                Assert.True(reloadButton.IsEnabled);
                Assert.Equal("实例：alpha", instanceText.Text);
                Assert.Contains("3", countText.Text ?? string.Empty);

                List<ServerListRow> rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
                Assert.Equal(3, rows.Count);
                Assert.Equal("Hypixel", rows[0].Name);
                Assert.Equal("mc.hypixel.net", rows[0].Address);
                Assert.True(rows[0].HasIcon);
                Assert.NotNull(rows[0].Icon);
                Assert.False(rows[0].ShowPackPolicyBadge);
                Assert.Equal("Local", rows[1].Name);
                Assert.False(rows[1].HasIcon);
                Assert.True(rows[1].ShowPackPolicyBadge);
                Assert.Contains("允许", rows[1].PackPolicyBadge);
                Assert.True(rows[1].ShowHiddenBadge);
                Assert.Equal("Dead", rows[2].Name);

                // 初始为添加模式：空表单、无选中、Ping/直连禁用、无删除确认。
                Assert.Equal("添加服务器", formTitle.Text);
                Assert.Equal("添加", submit.Content as string);
                Assert.Equal(string.Empty, nameBox.Text);
                Assert.Equal(string.Empty, addressBox.Text);
                Assert.Equal(0, policyCombo.SelectedIndex);
                Assert.False(cancelEdit.IsVisible);
                Assert.Equal(-1, list.SelectedIndex);
                Assert.False(pingButton.IsEnabled);
                Assert.False(joinButton.IsEnabled);
                Assert.False(confirmPanel.IsVisible);
                Assert.False(formError.IsVisible);
                Assert.True(form.IsEnabled);
                Assert.True(submit.IsEnabled);

                // 选中一行 → 自动填入名称/地址/资源包策略，进入编辑模式，并成为 Ping 与直连目标。
                list.SelectedIndex = 1;
                Relayout(env.Window);
                Assert.Equal("编辑服务器", formTitle.Text);
                Assert.Equal("Local", nameBox.Text);
                Assert.Equal("127.0.0.1:25566", addressBox.Text);
                Assert.Equal(1, policyCombo.SelectedIndex);
                Assert.Equal("保存修改", submit.Content as string);
                Assert.True(cancelEdit.IsVisible);
                Assert.True(pingButton.IsEnabled);
                Assert.True(joinButton.IsEnabled);

                // 编辑并写回：地址规范化、资源包策略生效、隐藏标记与其它条目的图标不被弄丢。
                nameBox.Text = "Local Renamed";
                addressBox.Text = "minecraft://[::1]:25566";
                policyCombo.SelectedIndex = 2;
                Click(submit, env.Window);
                Assert.Contains(env.Toasts, toast => toast.Contains("已保存服务器修改", StringComparison.Ordinal));
                var persisted = InstanceServerListService.ForInstance(env.GameDirectory, "alpha", isolated: true);
                Assert.Equal("Local Renamed", persisted.Entries[1].Name);
                Assert.Equal("[::1]:25566", persisted.Entries[1].Address);
                Assert.Equal(ServerPackPolicy.Disabled, persisted.Entries[1].PackPolicy);
                Assert.True(persisted.Entries[1].Hidden);
                Assert.True(persisted.Entries[0].HasIcon);
                Assert.Equal(1, list.SelectedIndex); // 编辑后仍选中同一行
                rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
                Assert.Equal("Local Renamed", rows[1].Name);
                Assert.Contains("拒绝", rows[1].PackPolicyBadge);

                // 取消编辑回到添加模式：表单清空、选中清除、Ping/直连禁用。
                Click(cancelEdit, env.Window);
                Assert.Equal(-1, list.SelectedIndex);
                Assert.Equal("添加服务器", formTitle.Text);
                Assert.Equal("添加", submit.Content as string);
                Assert.Equal(string.Empty, nameBox.Text);
                Assert.Equal(string.Empty, addressBox.Text);
                Assert.Equal(0, policyCombo.SelectedIndex);
                Assert.False(cancelEdit.IsVisible);
                Assert.False(pingButton.IsEnabled);
                Assert.False(joinButton.IsEnabled);

                // 表单校验：错误就地显示，不写盘、不创建记录。
                nameBox.Text = string.Empty;
                addressBox.Text = "mc.example.com";
                Click(submit, env.Window);
                Assert.True(formError.IsVisible);
                Assert.Contains("请填写服务器名称", formError.Text);
                Assert.Equal(3, SavedCount(env));

                nameBox.Text = "New Server";
                addressBox.Text = "mc example.com";
                Click(submit, env.Window);
                Assert.True(formError.IsVisible);
                Assert.Contains("空白或控制字符", formError.Text);
                Assert.Equal(3, SavedCount(env));

                addressBox.Text = "mc.example.com:70000";
                Click(submit, env.Window);
                Assert.True(formError.IsVisible);
                Assert.Contains("端口", formError.Text);
                Assert.Equal(3, SavedCount(env));

                // 通过校验后添加：minecraft:// 前缀被剥掉，其余原样保存，Toast 提示，列表与表单复位。
                addressBox.Text = "minecraft://mc.example.com:25570";
                Click(submit, env.Window);
                Assert.False(formError.IsVisible);
                Assert.Contains(env.Toasts, toast => toast.Contains("已添加服务器", StringComparison.Ordinal));
                var afterAdd = InstanceServerListService.ForInstance(env.GameDirectory, "alpha", isolated: true);
                Assert.Equal(4, afterAdd.Entries.Count);
                Assert.Equal("New Server", afterAdd.Entries[3].Name);
                Assert.Equal("mc.example.com:25570", afterAdd.Entries[3].Address);
                rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
                Assert.Equal(4, rows.Count);
                Assert.Equal("New Server", rows[3].Name);
                Assert.Equal(-1, list.SelectedIndex);
                Assert.Equal("添加服务器", formTitle.Text);
                Assert.Equal(string.Empty, nameBox.Text);
                Assert.Equal(string.Empty, addressBox.Text);

                // Ping：选中离线地址（127.0.0.1:1，连接会被立即拒绝或 4 秒超时）后状态文本落到离线提示。
                list.SelectedIndex = 2;
                Relayout(env.Window);
                Assert.Equal("Dead", nameBox.Text);
                Assert.True(pingButton.IsEnabled);
                Click(pingButton, env.Window);
                WaitFor(() => (pingText.Text ?? string.Empty).Contains("无法连接", StringComparison.Ordinal)
                               || (pingText.Text ?? string.Empty).Contains("在线", StringComparison.Ordinal),
                    env.Window, timeoutMs: 9000);
                Assert.Contains("无法连接", pingText.Text);
                Assert.True(pingButton.IsEnabled); // 异步结束后恢复可点

                // 删除确认：第一次点行内删除只展开确认条，不写盘；取消则什么也不发生。
                Button deleteButton = RowDeleteButton(list, 2);
                Click(deleteButton, env.Window);
                Assert.True(confirmPanel.IsVisible);
                Assert.Contains("Dead", confirmText.Text);
                Assert.Equal(4, SavedCount(env));
                Click(view.FindControl<Button>("CancelDeleteServerButton")!, env.Window);
                Assert.False(confirmPanel.IsVisible);
                Assert.Equal(4, SavedCount(env));

                // 再次删除并确认：条目从文件与界面同时消失，Toast 提示。
                Click(RowDeleteButton(list, 2), env.Window);
                Assert.True(confirmPanel.IsVisible);
                Click(view.FindControl<Button>("ConfirmDeleteServerButton")!, env.Window);
                Assert.False(confirmPanel.IsVisible);
                var afterDelete = InstanceServerListService.ForInstance(env.GameDirectory, "alpha", isolated: true);
                Assert.Equal(3, afterDelete.Entries.Count);
                Assert.DoesNotContain(afterDelete.Entries, entry => entry.Name == "Dead");
                Assert.Contains(env.Toasts, toast => toast.Contains("已删除服务器", StringComparison.Ordinal));
                rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
                Assert.Equal(3, rows.Count);
                Assert.Equal("New Server", rows[2].Name);
                Assert.Equal(-1, list.SelectedIndex);
                Assert.Equal("添加服务器", formTitle.Text);

                // 顶部/卡片「重新加载」重新读取磁盘并刷新列表。
                var externalWriter = ServerListFile.Load(InstanceServerListService.ResolveServersDatPath(env.GameDirectory, "alpha", isolated: true));
                externalWriter.Add(MinecraftServer.Create("FromDisk", "disk.example.com"));
                Click(reloadButton, env.Window);
                Assert.Contains(env.Toasts, toast => toast.Contains("服务器列表已重新加载", StringComparison.Ordinal));
                rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
                Assert.Equal(4, rows.Count);
                Assert.Equal("FromDisk", rows[3].Name);

                env.Window.Content = null;
            }
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void OnlineView_surfaces_malformed_servers_dat_without_overwriting_and_recovers_on_reload()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new UiEnv("neko");
            env.PrepareInstance("alpha");
            string datPath = InstanceServerListService.ResolveServersDatPath(env.GameDirectory, "alpha", isolated: true);
            Directory.CreateDirectory(Path.GetDirectoryName(datPath)!);
            byte[] garbage = [0x00, 0x01, 0x02, 0x03, 0x7F, 0x00, 0x00];
            File.WriteAllBytes(datPath, garbage);

            var view = new OnlineView();
            env.Show(view);

            var errorPanel = view.FindControl<Border>("SavedServersErrorPanel")!;
            var errorTitle = view.FindControl<TextBlock>("SavedServersErrorTitle")!;
            var errorDetail = view.FindControl<TextBlock>("SavedServersErrorDetail")!;
            var list = view.FindControl<ListBox>("SavedServersList")!;
            var emptyText = view.FindControl<TextBlock>("SavedServersEmptyText")!;
            var form = view.FindControl<Grid>("SavedServerForm")!;
            var submit = view.FindControl<Button>("SavedServerSubmitButton")!;
            var reload = view.FindControl<Button>("SavedServersReloadButton")!;
            var nameBox = view.FindControl<TextBox>("SavedServerNameBox")!;
            var addressBox = view.FindControl<TextBox>("SavedServerAddressBox")!;

            // 损坏状态：清晰的错误面板 + 原始详情，不是普通空状态；表单禁用、重新加载仍可用。
            Assert.True(errorPanel.IsVisible, "损坏文件应显示错误面板");
            Assert.Contains("损坏", errorTitle.Text);
            Assert.Contains("无法解析 servers.dat", errorDetail.Text);
            Assert.False(list.IsVisible);
            Assert.False(emptyText.IsVisible);
            Assert.False(form.IsEnabled);
            Assert.False(submit.IsEnabled);
            Assert.True(reload.IsEnabled, "损坏状态下重新加载按钮仍应可用");

            // 即便有人绕过禁用状态触发提交，也不会覆盖原文件。
            nameBox.Text = "Overwrite";
            addressBox.Text = "mc.example.com";
            Click(submit, env.Window);
            Assert.Equal(garbage, File.ReadAllBytes(datPath));
            Assert.True(errorPanel.IsVisible, "绕过禁用提交后仍应显示错误面板");

            // 重新加载仍是损坏状态：继续保留原文件并 Toast 报错。
            Click(reload, env.Window);
            Assert.True(errorPanel.IsVisible, "重新加载损坏文件后仍应显示错误面板");
            Assert.Equal(garbage, File.ReadAllBytes(datPath));
            Assert.Contains(env.Toasts, toast => toast.Contains("操作失败", StringComparison.Ordinal));

            // 外部修好文件后再点「重新加载」：错误面板消失，列表与表单恢复可用。
            string validPath = Path.Combine(env.GameDirectory, "valid.dat");
            ServerListFile good = ServerListFile.Load(validPath);
            good.Add(MinecraftServer.Create("Fixed", "fixed.example.com"));
            File.Copy(validPath, datPath, overwrite: true);

            Click(reload, env.Window);
            Assert.False(errorPanel.IsVisible, "修好文件后错误面板应消失");
            Assert.True(list.IsVisible, "修好文件后列表应可见");
            Assert.False(emptyText.IsVisible);
            Assert.True(form.IsEnabled, "修好文件后表单应可用");
            Assert.True(submit.IsEnabled, "修好文件后提交按钮应可用");
            List<ServerListRow> rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
            Assert.Equal("Fixed", Assert.Single(rows).Name);
            Assert.Contains(env.Toasts, toast => toast.Contains("服务器列表已重新加载", StringComparison.Ordinal));

            // 恢复后可以从界面继续添加。
            nameBox.Text = "AfterFix";
            addressBox.Text = "after.example.com";
            Click(submit, env.Window);
            Assert.Equal(2, SavedCount(env));
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void OnlineView_shows_no_instance_state_and_switches_list_when_the_selected_instance_changes()
    {
        HeadlessUi.Run(() =>
        {
            using var env = new UiEnv("neko");
            MakeInstance(env.GameDirectory, "alpha");
            MakeInstance(env.GameDirectory, "beta");
            SeedSavedServersFor(env, "alpha", MinecraftServer.Create("Alpha Server", "alpha.example.com"));
            SeedSavedServersFor(env, "beta", MinecraftServer.Create("Beta Server", "beta.example.com"));

            // 未选择实例：不读任何文件、不显示错误，只给出明确的空状态，表单与重新加载禁用。
            var view = new OnlineView();
            env.Show(view);

            var list = view.FindControl<ListBox>("SavedServersList")!;
            var errorPanel = view.FindControl<Border>("SavedServersErrorPanel")!;
            var emptyText = view.FindControl<TextBlock>("SavedServersEmptyText")!;
            var instanceText = view.FindControl<TextBlock>("SavedServersInstanceText")!;
            var form = view.FindControl<Grid>("SavedServerForm")!;
            var submit = view.FindControl<Button>("SavedServerSubmitButton")!;
            var reload = view.FindControl<Button>("SavedServersReloadButton")!;
            var countText = view.FindControl<TextBlock>("SavedServersCountText")!;

            Assert.False(errorPanel.IsVisible);
            Assert.False(list.IsVisible);
            Assert.True(emptyText.IsVisible);
            Assert.Contains("未选择实例", emptyText.Text);
            Assert.Equal("未选择实例", instanceText.Text);
            Assert.False(form.IsEnabled);
            Assert.False(submit.IsEnabled);
            Assert.False(reload.IsEnabled);
            Assert.Equal(string.Empty, countText.Text);

            // 底栏切换实例（GameState.Changed）时，联机页的服务器列表跟着切到当前实例的 servers.dat。
            GameState.SetVersion("alpha");
            Relayout(env.Window);
            Assert.True(list.IsVisible);
            Assert.False(emptyText.IsVisible);
            Assert.Equal("实例：alpha", instanceText.Text);
            List<ServerListRow> rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
            Assert.Equal("Alpha Server", Assert.Single(rows).Name);
            Assert.True(form.IsEnabled);
            Assert.True(reload.IsEnabled);

            GameState.SetVersion("beta");
            Relayout(env.Window);
            rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
            Assert.Equal("Beta Server", Assert.Single(rows).Name);
            Assert.Equal("实例：beta", instanceText.Text);

            // 切到一个还没有 servers.dat 的实例：空列表状态（非错误），可以直接用表单添加第一个。
            MakeInstance(env.GameDirectory, "gamma");
            GameState.SetVersion("gamma");
            Relayout(env.Window);
            Assert.True(emptyText.IsVisible);
            Assert.False(list.IsVisible);
            Assert.False(errorPanel.IsVisible);
            Assert.Contains("暂无保存的服务器", emptyText.Text);
            Assert.True(form.IsEnabled);
            Assert.True(submit.IsEnabled);

            var nameBox = view.FindControl<TextBox>("SavedServerNameBox")!;
            var addressBox = view.FindControl<TextBox>("SavedServerAddressBox")!;
            nameBox.Text = "First Gamma";
            addressBox.Text = "gamma.example.com";
            Click(submit, env.Window);
            Assert.True(list.IsVisible);
            rows = Assert.IsAssignableFrom<IEnumerable<ServerListRow>>(list.ItemsSource).ToList();
            Assert.Equal("First Gamma", Assert.Single(rows).Name);
            Assert.True(File.Exists(InstanceServerListService.ResolveServersDatPath(env.GameDirectory, "gamma", isolated: true)));
            Assert.False(File.Exists(Path.Combine(env.GameDirectory, "servers.dat")));
        });
    }

    // ── 测试脚手架 ────────────────────────────────────────────────────────────

    private static string NewRoot() =>
        Path.Combine(AppContext.BaseDirectory, "test-data", "online-server-list-" + Guid.NewGuid().ToString("N"));

    private static void DeleteQuietly(string? directory)
    {
        try
        {
            if (!string.IsNullOrEmpty(directory) && Directory.Exists(directory))
            {
                Directory.Delete(directory, recursive: true);
            }
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    private static ServerListInputError NameError(string? raw)
    {
        ServerListValidation.TryNormalizeName(raw, out _, out ServerListInputError error);
        return error;
    }

    private static string NormalizeAddress(string raw)
    {
        Assert.True(ServerListValidation.TryNormalizeAddress(raw, out string normalized, out ServerListInputError error),
            "应接受合法地址：" + raw + "（实际错误：" + error + "）");
        return normalized;
    }

    private static void MakeInstance(string gameDirectory, string id)
    {
        string directory = Path.Combine(gameDirectory, "versions", id);
        Directory.CreateDirectory(directory);
        File.WriteAllText(
            Path.Combine(directory, id + ".json"),
            "{\"id\":\"" + id + "\",\"type\":\"release\",\"mainClass\":\"net.minecraft.client.main.Main\",\"libraries\":[]}");
    }

    private static int SavedCount(UiEnv env) =>
        InstanceServerListService.ForInstance(env.GameDirectory, "alpha", isolated: true).Entries.Count;

    private static void SeedSavedServersFor(UiEnv env, string instanceId, params MinecraftServer[] servers)
    {
        string path = InstanceServerListService.ResolveServersDatPath(env.GameDirectory, instanceId, isolated: true);
        Directory.CreateDirectory(Path.GetDirectoryName(path)!);
        ServerListFile file = ServerListFile.Load(path);
        foreach (MinecraftServer server in servers)
        {
            file.Add(server);
        }
    }

    private static void SeedSavedServers(UiEnv env, params MinecraftServer[] servers) =>
        SeedSavedServersFor(env, "alpha", servers);

    private static void Relayout(Window window)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    private static void Click(Button button, Window window)
    {
        // 与现有联机页测试一致：RaiseEvent 触发 Click 事件；若以后按钮改绑 Command 也照常执行。
        if (button.Command is { } command)
        {
            if (command.CanExecute(button.CommandParameter))
            {
                command.Execute(button.CommandParameter);
            }
        }
        else
        {
            button.RaiseEvent(new RoutedEventArgs(Button.ClickEvent));
        }

        Relayout(window);
    }

    private static void WaitFor(Func<bool> condition, Window window, int timeoutMs = 5000)
    {
        long deadline = Environment.TickCount64 + timeoutMs;
        while (!condition())
        {
            if (Environment.TickCount64 > deadline)
            {
                Assert.Fail("等待异步 UI 动作超时（" + timeoutMs + "ms）");
            }

            Dispatcher.UIThread.RunJobs();
            Thread.Sleep(15);
        }

        Relayout(window);
    }

    private static Button RowDeleteButton(ListBox list, int rowIndex)
    {
        Button? button = list.GetVisualDescendants().OfType<Button>()
            .FirstOrDefault(candidate => candidate.DataContext is ServerListRow row && row.Index == rowIndex);
        Assert.NotNull(button);
        return button!;
    }

    /// <summary>
    /// 联机页 UI 用例的隔离环境：临时 DataRoot / 游戏目录 / 实例选择 / 主题 / 语言 / Toast 记录，
    /// Dispose 时逐项还原，避免污染其它 UI 测试。
    /// </summary>
    private sealed class UiEnv : IDisposable
    {
        private readonly string _oldDataRoot;
        private readonly string _oldSelectedInstanceId;
        private readonly string _oldUiStyle;
        private readonly string _oldTheme;
        private readonly string _oldLanguage;
        private readonly bool _oldSuppress;
        private readonly bool _oldAnimations;
        private readonly List<string> _toasts = new();

        public UiEnv(string style)
        {
            Root = Path.Combine(AppContext.BaseDirectory, "test-data", "online-server-ui-" + Guid.NewGuid().ToString("N"));
            GameDirectory = Path.Combine(Root, "game");
            Directory.CreateDirectory(GameDirectory);

            _oldDataRoot = YamlRead.DataRoot;
            _oldSelectedInstanceId = LocalSettings.Current.SelectedInstanceId;
            _oldUiStyle = LocalSettings.Current.UiStyle;
            _oldTheme = LocalSettings.Current.Theme;
            _oldLanguage = LocalSettings.Current.Language;
            _oldSuppress = LocalSettings.SuppressPersistence;
            _oldAnimations = UiAnimations.Enabled;

            YamlRead.DataRoot = Path.Combine(Root, "config");
            Directory.CreateDirectory(YamlRead.DataRoot);
            LocalSettings.SuppressPersistence = true;
            UiAnimations.Enabled = false;
            LocalSettings.Current.UiStyle = style;
            LocalSettings.Current.Theme = "dark";
            LocalSettings.Current.SelectedInstanceId = string.Empty;
            GameState.ResetForTests();
            InstanceCatalog.ClearCaches();
            Assert.True(YamlRead.SetPrimaryGameDirectory(GameDirectory));
            Localization.Localization.Initialize();
            Localization.Localization.SetLanguage("zh-CN");
            ThemeManager.Apply("dark", LocalSettings.Current.AccentColor);
            Shell.ToastRequested += RecordToast;
        }

        public string Root { get; }

        public string GameDirectory { get; }

        public Window Window { get; } = new() { Width = 1400, Height = 900 };

        public IReadOnlyList<string> Toasts => _toasts;

        /// <summary>造一个实例并把它设为当前选中实例（联机页按 GameState.SelectedVersion 读取列表）。</summary>
        public void PrepareInstance(string id)
        {
            MakeInstance(GameDirectory, id);
            LocalSettings.Current.SelectedInstanceId = id;
            GameState.ResetForTests();
        }

        public void Show(Control view)
        {
            Window.Content = view;
            Window.Show();
            Relayout(Window);
            Dispatcher.UIThread.RunJobs();
        }

        private void RecordToast(string message) => _toasts.Add(message);

        public void Dispose()
        {
            Shell.ToastRequested -= RecordToast;
            Window.Close();
            Dispatcher.UIThread.RunJobs();
            Window.Content = null;

            LocalSettings.Current.SelectedInstanceId = _oldSelectedInstanceId;
            GameState.ResetForTests();
            LocalSettings.Current.UiStyle = _oldUiStyle;
            LocalSettings.Current.Theme = _oldTheme;
            LocalSettings.Current.Language = _oldLanguage;
            Localization.Localization.SetLanguage(_oldLanguage);
            LocalSettings.SuppressPersistence = _oldSuppress;
            UiAnimations.Enabled = _oldAnimations;
            YamlRead.DataRoot = _oldDataRoot;
            InstanceCatalog.ClearCaches();
            ThemeManager.Apply(_oldTheme, LocalSettings.Current.AccentColor);

            DeleteQuietly(Root);
        }
    }
}
