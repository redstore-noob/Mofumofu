using System.Text;
using System.Text.Json;
using MofuCore.Account;
using Xunit;

namespace MofuCore.Tests;

/// <summary>
/// 凭据库与主密钥安全回归：UUID 连字符归一化、API Root 路径大小写敏感、CAS 更新、
/// 损坏/空白文件 fail-closed 不覆盖、Linux 密钥文件权限与「有库无钥匙」拒绝重置主密钥。
/// </summary>
public sealed class CredentialKeySafetyTests : IDisposable
{
    private readonly string _root = Path.Combine(
        AppContext.BaseDirectory, "test-data", "cred-safe-" + Guid.NewGuid().ToString("N"));
    private readonly AccountStore _store;
    private readonly MinecraftTokenCrypto _crypto;

    public CredentialKeySafetyTests()
    {
        Directory.CreateDirectory(_root);
        _crypto = new MinecraftTokenCrypto(_root);
        _store = new AccountStore(_crypto);
    }

    public void Dispose()
    {
        MinecraftTokenCrypto.ResetKeyCacheForTests();
        try { if (Directory.Exists(_root)) Directory.Delete(_root, recursive: true); }
        catch (IOException) { }
        catch (UnauthorizedAccessException) { }
    }

    private const string DashedUuid = "12345678-1234-1234-1234-1234567890ab";
    private static string CompactUuid => DashedUuid.Replace("-", string.Empty);

    [Fact]
    public void Microsoft_uuid_formats_normalize_and_empty_remove_is_guarded()
    {
        _store.SaveMicrosoftAccount(new MicrosoftAccount
        {
            Username = "Steve",
            Uuid = DashedUuid,
            AccessToken = "at",
            RefreshToken = "rt",
        });
        _store.SaveMicrosoftAccount(new MicrosoftAccount
        {
            Username = "SteveNew",
            Uuid = CompactUuid.ToUpperInvariant(),
            AccessToken = "at2",
            RefreshToken = "rt2",
        });

        MicrosoftAccount single = Assert.Single(_store.LoadMicrosoftAccounts());
        Assert.Equal("SteveNew", single.Username);

        Assert.False(_store.RemoveMicrosoftAccount(""));
        Assert.False(_store.RemoveMicrosoftAccount("   "));
        Assert.Single(_store.LoadMicrosoftAccounts());

        Assert.True(_store.RemoveMicrosoftAccount(CompactUuid));
        Assert.Empty(_store.LoadMicrosoftAccounts());
    }

    [Fact]
    public void Cas_username_and_authlib_root_case_and_metadata_updates_work()
    {
        _store.SaveMicrosoftAccount(new MicrosoftAccount
        {
            Username = "OldName",
            Uuid = DashedUuid,
            AccessToken = "at-old",
            RefreshToken = "rt-old",
        });

        Assert.True(_store.UpdateMicrosoftUsername(CompactUuid, "NewName"));
        MicrosoftAccount afterName = Assert.Single(_store.LoadMicrosoftAccounts());
        Assert.Equal("NewName", afterName.Username);
        Assert.Equal("rt-old", afterName.RefreshToken);

        MicrosoftAccount stale = afterName.Clone();
        stale.RefreshToken = "rt-stale";
        Assert.False(_store.UpdateMicrosoftAccountIfRefreshTokenMatches(DashedUuid, "rt-other", stale));

        MicrosoftAccount fresh = afterName.Clone();
        fresh.RefreshToken = "rt-fresh";
        Assert.True(_store.UpdateMicrosoftAccountIfRefreshTokenMatches(CompactUuid, "rt-old", fresh));
        Assert.Equal("rt-fresh", Assert.Single(_store.LoadMicrosoftAccounts()).RefreshToken);

        _store.SaveAuthlibCredential(new AuthlibCredential
        {
            Username = "mail@example.com",
            ProfileName = "Player",
            ProfileUuid = DashedUuid,
            ApiRoot = "https://skin.example.com/API",
            AccessToken = "auth-at-1",
            YggdrasilMetadata = "{\"server\":\"old\"}",
            ServerName = "OldServer",
        });

        // 路径大小写不同在 Linux Web 端点是不同 API：不能误匹配更新
        Assert.False(_store.UpdateAuthlibAccessToken(DashedUuid, "https://skin.example.com/api", "wrong-root-token"));
        Assert.False(_store.UpdateAuthlibAccessToken(DashedUuid, "https://skin.example.com/API", ""));
        Assert.Equal("auth-at-1", Assert.Single(_store.LoadAuthlibCredentials()).AccessToken);

        Assert.True(_store.UpdateAuthlibCredential(DashedUuid, "https://skin.example.com/API", new AuthlibCredential
        {
            AccessToken = "auth-at-2",
            ProfileName = "PlayerNew",
            YggdrasilMetadata = "{\"server\":\"new\"}",
            ServerName = "NewServer",
        }));

        AuthlibCredential updated = Assert.Single(_store.LoadAuthlibCredentials());
        Assert.Equal("auth-at-2", updated.AccessToken);
        Assert.Equal("PlayerNew", updated.ProfileName);
        Assert.Equal("{\"server\":\"new\"}", updated.YggdrasilMetadata);
        Assert.Equal("NewServer", updated.ServerName);
    }

    [Fact]
    public void Blank_vault_file_and_null_lists_never_reset_or_crash_silently()
    {
        string vaultPath = Path.Combine(_root, "accounts.token");
        _store.SaveMicrosoftAccount(new MicrosoftAccount { Username = "A", Uuid = DashedUuid, RefreshToken = "r" });

        File.WriteAllText(vaultPath, "   ", new UTF8Encoding(false));
        Assert.Throws<MicrosoftAuthenticationException>(() => _store.LoadMicrosoftAccounts());
        Assert.Equal("   ", File.ReadAllText(vaultPath));

        string enc = _crypto.Encrypt("{\"Microsoft\":null,\"Authlib\":null,\"Offline\":null,\"ClientToken\":null}");
        File.WriteAllText(vaultPath, enc, new UTF8Encoding(false));
        Assert.Empty(_store.LoadMicrosoftAccounts());
        Assert.Empty(_store.LoadAuthlibCredentials());
        Assert.Empty(_store.LoadOfflineAccounts());
    }

    [Fact]
    public void Linux_key_and_vault_permissions_are_private_and_corrupt_key_file_is_never_overwritten()
    {
        if (OperatingSystem.IsWindows()) return;

        _store.SaveMicrosoftAccount(new MicrosoftAccount { Username = "Steve", Uuid = DashedUuid, RefreshToken = "rt-secret" });
        string keyPath = Path.Combine(_root, "account.secret.key");
        string vaultPath = Path.Combine(_root, "accounts.token");
        Assert.True(File.Exists(keyPath));

        const UnixFileMode groupOtherAll =
            UnixFileMode.GroupRead | UnixFileMode.GroupWrite | UnixFileMode.GroupExecute |
            UnixFileMode.OtherRead | UnixFileMode.OtherWrite | UnixFileMode.OtherExecute;
        Assert.False((File.GetUnixFileMode(keyPath) & groupOtherAll) != 0);
        Assert.False((File.GetUnixFileMode(vaultPath) & groupOtherAll) != 0);
        Assert.Equal(UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute, File.GetUnixFileMode(_root));

        // 真正的冷启动重新加载：清进程内缓存后从 key 文件重新读取
        MinecraftTokenCrypto.ResetKeyCacheForTests();
        Assert.Equal("Steve", Assert.Single(new AccountStore(new MinecraftTokenCrypto(_root)).LoadMicrosoftAccounts()).Username);

        // 密钥文件存在但损坏：绝不生成新密钥覆盖，也绝不动 accounts.token
        byte[] vaultBefore = File.ReadAllBytes(vaultPath);
        File.WriteAllText(keyPath, "corrupted-not-base64", new UTF8Encoding(false));
        MinecraftTokenCrypto.ResetKeyCacheForTests();
        Assert.ThrowsAny<Exception>(() => new AccountStore(new MinecraftTokenCrypto(_root)).LoadMicrosoftAccounts());
        Assert.Equal("corrupted-not-base64", File.ReadAllText(keyPath));
        Assert.Equal(vaultBefore, File.ReadAllBytes(vaultPath));
    }

    [Fact]
    public void Linux_missing_key_with_existing_encrypted_vault_refuses_new_key_generation()
    {
        if (OperatingSystem.IsWindows()) return;
        // 若当前桌面会话本身有解锁的系统钥匙串存有密钥，移走文件仍可能从钥匙串恢复，跳过该场景断言
        if (MinecraftTokenCrypto.HasKeyringKeyForTests()) return;

        _store.SaveMicrosoftAccount(new MicrosoftAccount { Username = "Steve", Uuid = DashedUuid, RefreshToken = "rt" });
        string keyPath = Path.Combine(_root, "account.secret.key");
        string vaultPath = Path.Combine(_root, "accounts.token");
        byte[] keyBytes = File.ReadAllBytes(keyPath);
        byte[] vaultBytes = File.ReadAllBytes(vaultPath);

        // 移走本地密钥文件（并模拟无可用钥匙串候选）：已存在加密库时不能另建新密钥
        string backup = keyPath + ".bak";
        File.Move(keyPath, backup);
        MinecraftTokenCrypto.ResetKeyCacheForTests();
        try
        {
            bool createdNew = false;
            try
            {
                _ = new AccountStore(new MinecraftTokenCrypto(_root)).LoadMicrosoftAccounts();
            }
            catch (Exception)
            {
                // 预期 fail-closed 抛错（无论上层包装成 MicrosoftAuthenticationException 还是直接 CryptographicException）
            }

            createdNew = File.Exists(keyPath);
            Assert.False(createdNew, "已有加密库但密钥缺失时绝不能新建并写入新 account.secret.key");
            Assert.Equal(vaultBytes, File.ReadAllBytes(vaultPath));
        }
        finally
        {
            if (!File.Exists(keyPath) && File.Exists(backup)) File.Move(backup, keyPath);
        }

        MinecraftTokenCrypto.ResetKeyCacheForTests();
        Assert.Equal("Steve", Assert.Single(new AccountStore(new MinecraftTokenCrypto(_root)).LoadMicrosoftAccounts()).Username);
        Assert.Equal(keyBytes, File.ReadAllBytes(keyPath));
    }
}
