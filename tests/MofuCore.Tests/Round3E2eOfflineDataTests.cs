using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text;
using MofuCore.Account;
using MofuCore.Config;
using MofuCore.Nbt;
using MofuCore.ServerList;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 第三轮端到端集成：无网络即可真实落盘的账户保险库、servers.dat 与实例配置往返。
/// 全部走生产读写路径（真实加密文件、真实 NBT 文件、真实 YAML 文件），只把根目录指向临时目录。
/// </summary>
[Collection("Round2SharedState")]
public sealed class Round3E2eOfflineDataTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "round3-offline-" + Guid.NewGuid().ToString("N"));
    private readonly string _previousDataRoot = YamlRead.DataRoot;

    public Round3E2eOfflineDataTests()
    {
        Directory.CreateDirectory(_root);
        YamlRead.DataRoot = Path.Combine(_root, "appdata");
    }

    public void Dispose()
    {
        YamlRead.DataRoot = _previousDataRoot;
        try
        {
            if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true);
        }
        catch (IOException)
        {
        }
        catch (UnauthorizedAccessException)
        {
        }
    }

    // ── 账户保险库：真实加密落盘 → 重新打开 → 更新 / 删除 ─────────────────────

    [Fact]
    public void Account_vault_roundtrips_all_account_kinds_encrypted_and_persists_across_reopen()
    {
        string vaultDirectory = Path.Combine(_root, "vault");
        var store = new AccountStore(new MinecraftTokenCrypto(vaultDirectory));

        var microsoft = new MicrosoftAccount
        {
            Username = "Steve",
            Uuid = Guid.NewGuid().ToString("D"),
            AccessToken = "secret-access-token-value",
            RefreshToken = "secret-refresh-token-value",
            ExpiresAt = DateTimeOffset.UtcNow.AddHours(2),
        };
        var authlib = new AuthlibCredential
        {
            Username = "Alex",
            ProfileName = "Alex",
            ProfileUuid = Guid.NewGuid().ToString("D"),
            ApiRoot = "https://skin.example.com/api/yggdrasil",
            AccessToken = "authlib-secret-token",
        };

        store.SaveMicrosoftAccount(microsoft);
        store.SaveAuthlibCredential(authlib);
        store.SaveOfflineAccount("LocalPlayer");
        string clientToken = store.GetOrCreateClientToken();
        Assert.False(string.IsNullOrWhiteSpace(clientToken));

        string vaultPath = Path.Combine(vaultDirectory, "accounts.token");
        Assert.True(File.Exists(vaultPath));
        string onDisk = File.ReadAllText(vaultPath, Encoding.UTF8);
        // 落盘内容必须是密文：明文令牌与账号名都不能出现。
        Assert.StartsWith(MinecraftTokenCrypto.EncryptedPrefix, onDisk);
        Assert.DoesNotContain("secret-access-token-value", onDisk);
        Assert.DoesNotContain("secret-refresh-token-value", onDisk);
        Assert.DoesNotContain("authlib-secret-token", onDisk);
        Assert.DoesNotContain("LocalPlayer", onDisk);

        // 模拟重启：清空进程内密钥缓存后新建加密器与仓库对象，真正从密钥文件重新加载。
        MinecraftTokenCrypto.ResetKeyCacheForTests();
        var reopened = new AccountStore(new MinecraftTokenCrypto(vaultDirectory));
        MicrosoftAccount loadedMicrosoft = Assert.Single(reopened.LoadMicrosoftAccounts());
        Assert.Equal("Steve", loadedMicrosoft.Username);
        Assert.Equal(microsoft.Uuid, loadedMicrosoft.Uuid);
        Assert.Equal("secret-access-token-value", loadedMicrosoft.AccessToken);
        Assert.Equal("secret-refresh-token-value", loadedMicrosoft.RefreshToken);

        AuthlibCredential loadedAuthlib = Assert.Single(reopened.LoadAuthlibCredentials());
        Assert.Equal("Alex", loadedAuthlib.ProfileName);
        Assert.Equal(authlib.ProfileUuid, loadedAuthlib.ProfileUuid);
        Assert.Equal("https://skin.example.com/api/yggdrasil", loadedAuthlib.ApiRoot);
        Assert.Equal("authlib-secret-token", loadedAuthlib.AccessToken);
        Assert.Equal(["LocalPlayer"], reopened.LoadOfflineAccounts());
        Assert.Equal(clientToken, reopened.GetOrCreateClientToken());

        // 更新令牌后再次重新打开仍然生效，且不产生明文临时文件。
        var refreshed = loadedMicrosoft.Clone();
        refreshed.AccessToken = "rotated-access-token";
        Assert.True(reopened.UpdateMicrosoftAccount(refreshed));
        var third = new AccountStore(new MinecraftTokenCrypto(vaultDirectory));
        Assert.Equal("rotated-access-token", Assert.Single(third.LoadMicrosoftAccounts()).AccessToken);
        Assert.Empty(Directory.GetFiles(vaultDirectory, "*.tmp"));

        // 删除并重新打开：删除必须持久化，不能复活。
        Assert.True(third.RemoveOfflineAccount("LocalPlayer"));
        Assert.True(third.RemoveAuthlibCredential(authlib.ProfileUuid, authlib.ApiRoot));
        var fourth = new AccountStore(new MinecraftTokenCrypto(vaultDirectory));
        Assert.Empty(fourth.LoadOfflineAccounts());
        Assert.Empty(fourth.LoadAuthlibCredentials());
        Assert.Single(fourth.LoadMicrosoftAccounts());
    }

    // ── servers.dat：新建 → 写入 → 重载 → 修改 → 外部篡改拒写 → 删除 ──────────

    [Fact]
    public void Servers_dat_roundtrips_new_add_modify_reload_and_blocks_overwriting_external_changes()
    {
        string gameDirectory = Path.Combine(_root, ".minecraft");
        string serversPath = Path.Combine(gameDirectory, "servers.dat");

        ServerListFile list = ServerListFile.Load(serversPath);
        Assert.False(list.Exists);
        Assert.Empty(list.Entries);

        ServerListFile.ServerEntry first = list.Add(
            MinecraftServer.Create("我的服务器", "mc.example.com:25565", ServerPackPolicy.Disabled)
                .WithHidden(true)
                .WithIcon("aWNvbg=="));
        list.Add(MinecraftServer.Create("Second Server", "play.example.com"));

        Assert.True(File.Exists(serversPath));
        Assert.True(list.Exists);

        ServerListFile reloaded = ServerListFile.Load(serversPath);
        Assert.Equal(2, reloaded.Entries.Count);
        MinecraftServer firstServer = reloaded.Entries[0].Server;
        Assert.Equal("我的服务器", firstServer.Name);
        Assert.Equal("mc.example.com:25565", firstServer.Address);
        Assert.Equal(ServerPackPolicy.Disabled, firstServer.PackPolicy);
        Assert.True(firstServer.Hidden);
        Assert.Equal("aWNvbg==", firstServer.Icon);
        MinecraftServer secondServer = reloaded.Entries[1].Server;
        Assert.Equal("Second Server", secondServer.Name);
        Assert.Equal(ServerPackPolicy.Prompt, secondServer.PackPolicy);
        Assert.False(secondServer.Hidden);

        // 真实磁盘格式：未压缩 NBT，根节点包含 servers 列表，每项含 name/ip。
        NbtFile raw = NbtCodec.Read(File.ReadAllBytes(serversPath));
        NbtList rawServers = Assert.IsType<NbtList>(raw.Root.Get("servers"));
        Assert.Equal(2, rawServers.Items.Count);
        Assert.Equal("mc.example.com:25565", ((NbtCompound)rawServers.Items[0]).GetString("ip"));

        // 修改会立即写盘，重新打开读到新值。
        reloaded.Entries[1].Modify(server => server.WithName("改名服务器").WithAddress("new.example.com:25566"));
        ServerListFile afterModify = ServerListFile.Load(serversPath);
        Assert.Equal("改名服务器", afterModify.Entries[1].Server.Name);
        Assert.Equal("new.example.com:25566", afterModify.Entries[1].Server.Address);

        // 模拟游戏在外部改写了 servers.dat：旧的 ServerListFile 必须拒绝覆盖。
        NbtFile external = NbtCodec.Read(File.ReadAllBytes(serversPath));
        external.Root.SetString("ExternalRootTag", "keep-me");
        NbtCodec.WriteFile(serversPath, external, gzip: false);
        byte[] externalBytes = File.ReadAllBytes(serversPath);

        Assert.Throws<ServerListModifiedException>(() =>
            afterModify.Add(MinecraftServer.Create("Third", "third.example.com")));
        Assert.Equal(externalBytes, File.ReadAllBytes(serversPath));
        Assert.Equal(2, afterModify.Entries.Count);

        // Reload 后基线刷新，未知根标签在后续写回中保留。
        afterModify.Reload();
        afterModify.Entries[0].Delete();
        ServerListFile afterDelete = ServerListFile.Load(serversPath);
        Assert.Single(afterDelete.Entries);
        Assert.Equal("改名服务器", afterDelete.Entries[0].Server.Name);
        NbtFile finalRaw = NbtCodec.Read(File.ReadAllBytes(serversPath));
        Assert.Equal("keep-me", finalRaw.Root.GetString("ExternalRootTag"));
        Assert.Empty(Directory.GetFiles(gameDirectory, "*.tmp*"));
    }

    // ── 实例配置：全局启动设置 + 实例级 Java 配置真实 YAML 往返 ────────────────

    [Fact]
    public void Instance_and_global_launch_config_roundtrip_through_real_yaml_files()
    {
        string gameDirectory = Path.Combine(_root, ".minecraft");
        string instanceDirectory = Path.Combine(gameDirectory, "versions", "r3-instance");
        Directory.CreateDirectory(instanceDirectory);

        var instanceConfig = new InstanceJavaConfig
        {
            AutomaticMemory = false,
            JavaExecutable = @"C:\Java\jdk-21\bin\javaw.exe",
            MinMemoryMB = 512,
            MaxMemoryMB = 3072,
            AdditionalJvmArguments = ["-XX:+UseG1GC", "-Dfile.encoding=UTF-8"],
            AdditionalGameArguments = ["--demo", "--width", "1280"],
        };
        Assert.True(YamlRead.SaveInstanceJavaConfig(instanceDirectory, instanceConfig));
        string configPath = Path.Combine(instanceDirectory, "java_config.yaml");
        Assert.True(File.Exists(configPath));

        InstanceJavaConfig loaded = YamlRead.LoadInstanceJavaConfig(instanceDirectory);
        Assert.False(loaded.AutomaticMemory);
        Assert.Equal(instanceConfig.JavaExecutable, loaded.JavaExecutable);
        Assert.Equal(512, loaded.MinMemoryMB);
        Assert.Equal(3072, loaded.MaxMemoryMB);
        Assert.Equal(instanceConfig.AdditionalJvmArguments, loaded.AdditionalJvmArguments);
        Assert.Equal(instanceConfig.AdditionalGameArguments, loaded.AdditionalGameArguments);

        // 删除实例配置后回到「继承全局」的默认值。
        Assert.True(YamlRead.DeleteInstanceJavaConfig(instanceDirectory));
        Assert.False(File.Exists(configPath));
        InstanceJavaConfig defaults = YamlRead.LoadInstanceJavaConfig(instanceDirectory);
        Assert.Null(defaults.AutomaticMemory);
        Assert.Equal(string.Empty, defaults.JavaExecutable);

        // 全局配置：游戏目录、版本隔离与启动设置写进 appdata 下的真实 YAML。
        Assert.True(YamlRead.SaveGameDirectory(gameDirectory));
        Assert.Equal(Path.GetFullPath(gameDirectory), Path.GetFullPath(YamlRead.GameDirectory));
        Assert.True(YamlRead.SaveDefaultVersionIsolation(false));
        Assert.False(YamlRead.DefaultVersionIsolation);
        Assert.True(YamlRead.SaveDefaultVersionIsolation(true));
        Assert.True(YamlRead.DefaultVersionIsolation);

        var global = new GlobalLaunchSettings
        {
            WindowWidth = 1280,
            WindowHeight = 720,
            JavaExecutable = @"C:\Java\jdk-21\bin\javaw.exe",
            AdditionalJvmArguments = ["-XX:+AlwaysPreTouch"],
            AdditionalGameArguments = ["--fullscreen"],
            ProcessPriority = "high",
            WrapperCommand = "cmd.exe /c wrap.cmd %command%",
            AdditionalEnvironmentVariables = ["MOFU_E2E=1"],
            LaunchFullscreen = true,
            SnapshotBeforeLaunch = true,
            AutomaticMemory = false,
            MinimumMemoryMb = 1536,
            MaximumMemoryMb = 4096,
            JvmTuning = "aggressive",
            AllowUnsafeVersionJvmArguments = true,
        };
        Assert.True(YamlRead.SaveGlobalLaunchSettings(global));
        GlobalLaunchSettings reloadedGlobal = YamlRead.LoadGlobalLaunchSettings();
        Assert.Equal(1280, reloadedGlobal.WindowWidth);
        Assert.Equal(720, reloadedGlobal.WindowHeight);
        Assert.Equal(global.JavaExecutable, reloadedGlobal.JavaExecutable);
        Assert.Equal(global.AdditionalJvmArguments, reloadedGlobal.AdditionalJvmArguments);
        Assert.Equal(global.AdditionalGameArguments, reloadedGlobal.AdditionalGameArguments);
        Assert.Equal("high", reloadedGlobal.ProcessPriority);
        Assert.Equal(global.WrapperCommand, reloadedGlobal.WrapperCommand);
        Assert.Equal(["MOFU_E2E=1"], reloadedGlobal.AdditionalEnvironmentVariables);
        Assert.True(reloadedGlobal.LaunchFullscreen);
        Assert.True(reloadedGlobal.SnapshotBeforeLaunch);
        Assert.False(reloadedGlobal.AutomaticMemory);
        Assert.Equal(1536, reloadedGlobal.MinimumMemoryMb);
        Assert.Equal(4096, reloadedGlobal.MaximumMemoryMb);
        Assert.Equal("aggressive", reloadedGlobal.JvmTuning);
        Assert.True(reloadedGlobal.AllowUnsafeVersionJvmArguments);

        string gameYaml = Path.Combine(YamlRead.ConfigDirectory, "game.yaml");
        Assert.True(File.Exists(gameYaml));
        Assert.Contains("1280", File.ReadAllText(gameYaml, Encoding.UTF8));
    }
}
