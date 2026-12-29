using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;

namespace MofuCore.Account;

// Microsoft / Authlib 账号与 Yggdrasil clientToken 统一加密保存在 accounts.token。
public sealed class AccountStore
{
    private static readonly JsonSerializerOptions JsonOptions = new() { PropertyNameCaseInsensitive = true };

    // 保险库是「读-改-写」整体，跨实例共享同一文件，必须串行化避免并发互相覆盖
    private static readonly object VaultGate = new();

    private readonly MinecraftTokenCrypto _crypto;

    public AccountStore(MinecraftTokenCrypto crypto)
    {
        _crypto = crypto ?? throw new ArgumentNullException(nameof(crypto));
    }

    public MinecraftTokenCrypto Crypto => _crypto;

    public void SaveMicrosoftAccount(MicrosoftAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            vault.Microsoft.RemoveAll(item => SameUuid(item.Uuid, account.Uuid));
            vault.Microsoft.Insert(0, account.Clone());
            SaveVault(vault);
        }
    }

    public IReadOnlyList<MicrosoftAccount> LoadMicrosoftAccounts()
    {
        lock (VaultGate) return LoadVault().Microsoft;
    }

    public bool RemoveMicrosoftAccount(string uuid)
    {
        if (string.IsNullOrWhiteSpace(uuid)) return false;
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int removed = vault.Microsoft.RemoveAll(item => SameUuid(item.Uuid, uuid));
            if (removed > 0)
            {
                SaveVault(vault);
            }

            return removed > 0;
        }
    }

    /// <summary>
    /// 只把刷新后的凭据写回「仍然存在」的账号；账号已被删除时什么都不做。
    /// 令牌刷新是异步的，期间用户可能删掉账号——用 Save 会把删掉的账号重新插回库里。
    /// </summary>
    public bool UpdateMicrosoftAccount(MicrosoftAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Microsoft.FindIndex(item => SameUuid(item.Uuid, account.Uuid));
            if (index < 0)
            {
                return false;
            }

            vault.Microsoft[index] = account.Clone();
            SaveVault(vault);
            return true;
        }
    }

    /// <summary>
    /// CAS 更新：仅当库中当前 RefreshToken 仍等于 expectedRefreshToken 时才写回，防止并发刷新/改名把新轮换的 RT 覆盖回旧值。
    /// </summary>
    public bool UpdateMicrosoftAccountIfRefreshTokenMatches(string uuid, string? expectedRefreshToken, MicrosoftAccount account)
    {
        ArgumentNullException.ThrowIfNull(account);
        if (string.IsNullOrWhiteSpace(uuid)) return false;
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Microsoft.FindIndex(item => SameUuid(item.Uuid, uuid));
            if (index < 0) return false;
            if (!string.Equals(vault.Microsoft[index].RefreshToken, expectedRefreshToken, StringComparison.Ordinal)) return false;
            vault.Microsoft[index] = account.Clone();
            SaveVault(vault);
            return true;
        }
    }

    /// <summary>只改用户名，不动 AccessToken / RefreshToken，避免改名期间冲掉并发刷新的新令牌。</summary>
    public bool UpdateMicrosoftUsername(string uuid, string newUsername)
    {
        if (string.IsNullOrWhiteSpace(uuid) || string.IsNullOrWhiteSpace(newUsername)) return false;
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Microsoft.FindIndex(item => SameUuid(item.Uuid, uuid));
            if (index < 0) return false;
            vault.Microsoft[index].Username = newUsername.Trim();
            SaveVault(vault);
            return true;
        }
    }

    public void SaveAuthlibCredential(AuthlibCredential credential)
    {
        ArgumentNullException.ThrowIfNull(credential);
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            vault.Authlib.RemoveAll(item =>
                SameUuid(item.ProfileUuid, credential.ProfileUuid) &&
                SameApiRoot(item.ApiRoot, credential.ApiRoot));
            vault.Authlib.Insert(0, credential.Clone());
            SaveVault(vault);
        }
    }

    public IReadOnlyList<AuthlibCredential> LoadAuthlibCredentials()
    {
        lock (VaultGate) return LoadVault().Authlib;
    }

    public bool RemoveAuthlibCredential(string profileUuid, string apiRoot)
    {
        string uuid = (profileUuid ?? string.Empty).Trim();
        if (uuid.Length == 0 || string.IsNullOrWhiteSpace(apiRoot))
        {
            return false;
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int removed = vault.Authlib.RemoveAll(item =>
                SameUuid(item.ProfileUuid, uuid) && SameApiRoot(item.ApiRoot, apiRoot));
            if (removed > 0)
            {
                SaveVault(vault);
            }

            return removed > 0;
        }
    }

    /// <summary>
    /// 只更新「仍然存在」的皮肤站凭据的 AccessToken；凭据已被删除时什么都不做。
    /// 与 <see cref="UpdateMicrosoftAccount"/> 同理：防止异步令牌保活把已删除的账号写回库里。
    /// </summary>
    public bool UpdateAuthlibAccessToken(string profileUuid, string apiRoot, string accessToken)
    {
        string uuid = (profileUuid ?? string.Empty).Trim();
        if (uuid.Length == 0 || string.IsNullOrWhiteSpace(apiRoot) || string.IsNullOrWhiteSpace(accessToken))
        {
            return false;
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Authlib.FindIndex(item =>
                SameUuid(item.ProfileUuid, uuid) && SameApiRoot(item.ApiRoot, apiRoot));
            if (index < 0)
            {
                return false;
            }

            vault.Authlib[index].AccessToken = accessToken;
            SaveVault(vault);
            return true;
        }
    }

    /// <summary>
    /// 把 validate / refresh 后仍绑定的令牌、ClientToken 与角色名写回仍存在的凭据，
    /// 不替换存储键或重新插入；账号在刷新期间被删除时返回 false，绝不复活。
    /// </summary>
    public bool UpdateAuthlibCredential(string profileUuid, string apiRoot, AuthlibCredential refreshed)
    {
        ArgumentNullException.ThrowIfNull(refreshed);
        string uuid = (profileUuid ?? string.Empty).Trim();
        if (uuid.Length == 0 || string.IsNullOrWhiteSpace(apiRoot))
        {
            return false;
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Authlib.FindIndex(item =>
                SameUuid(item.ProfileUuid, uuid) && SameApiRoot(item.ApiRoot, apiRoot));
            if (index < 0)
            {
                return false;
            }

            AuthlibCredential existing = vault.Authlib[index];
            if (!string.IsNullOrWhiteSpace(refreshed.AccessToken))
            {
                existing.AccessToken = refreshed.AccessToken;
            }
            if (!string.IsNullOrWhiteSpace(refreshed.ClientToken))
            {
                existing.ClientToken = refreshed.ClientToken.Trim();
            }
            if (!string.IsNullOrWhiteSpace(refreshed.ProfileName))
            {
                existing.ProfileName = refreshed.ProfileName.Trim();
            }
            if (!string.IsNullOrWhiteSpace(refreshed.ServerName))
            {
                existing.ServerName = refreshed.ServerName.Trim();
            }
            if (!string.IsNullOrWhiteSpace(refreshed.YggdrasilMetadata))
            {
                existing.YggdrasilMetadata = refreshed.YggdrasilMetadata;
            }
            if (refreshed.MetadataFetchedAtUtc != default)
            {
                existing.MetadataFetchedAtUtc = refreshed.MetadataFetchedAtUtc;
            }
            SaveVault(vault);
            return true;
        }
    }

    private static string NormalizeUuid(string? uuid) =>
        (uuid ?? string.Empty).Trim().Replace("-", string.Empty, StringComparison.Ordinal).ToLowerInvariant();

    private static bool SameUuid(string? left, string? right)
    {
        string a = NormalizeUuid(left);
        string b = NormalizeUuid(right);
        return a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
    }

    private static bool SameApiRoot(string? left, string? right)
    {
        static string Key(string? value)
        {
            string text = (value ?? string.Empty).Trim().TrimEnd('/');
            if (Uri.TryCreate(text, UriKind.Absolute, out Uri? uri))
            {
                // scheme 与 host 大小写不敏感，路径在 Linux Web 服务器上可能大小写敏感，必须 Ordinal 比较
                return uri.Scheme.ToLowerInvariant() + "://" + uri.Authority.ToLowerInvariant() +
                       uri.AbsolutePath.TrimEnd('/');
            }
            return text;
        }

        string a = Key(left);
        string b = Key(right);
        return a.Length > 0 && b.Length > 0 && string.Equals(a, b, StringComparison.Ordinal);
    }

    public void SaveOfflineAccount(string username)
    {
        string name = (username ?? string.Empty).Trim();
        if (name.Length == 0)
        {
            throw new ArgumentException("离线账号名不能为空。", nameof(username));
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            if (vault.Offline.Contains(name, StringComparer.OrdinalIgnoreCase))
            {
                return;
            }

            vault.Offline.Insert(0, name);
            SaveVault(vault);
        }
    }

    public IReadOnlyList<string> LoadOfflineAccounts()
    {
        lock (VaultGate) return LoadVault().Offline;
    }

    public bool RemoveOfflineAccount(string username)
    {
        string name = (username ?? string.Empty).Trim();
        if (name.Length == 0) return false;

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int removed = vault.Offline.RemoveAll(item =>
                string.Equals(item, name, StringComparison.OrdinalIgnoreCase));
            if (removed > 0)
            {
                SaveVault(vault);
            }

            return removed > 0;
        }
    }

    /// <summary>本安装固定，首次调用时生成并落盘。</summary>
    public string GetOrCreateClientToken()
    {
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            if (!string.IsNullOrWhiteSpace(vault.ClientToken))
            {
                return vault.ClientToken;
            }

            vault.ClientToken = Guid.NewGuid().ToString("D");
            SaveVault(vault);
            return vault.ClientToken;
        }
    }

    private Vault LoadVault()
    {
        string path = VaultPath();
        if (!File.Exists(path))
        {
            return new Vault();
        }

        string stored;
        try
        {
            stored = File.ReadAllText(path, Encoding.UTF8);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            // 文件存在却读不出来：绝不能当空库返回，否则下一次 Save 会覆盖并永久丢账号
            throw new MicrosoftAuthenticationException("账号令牌文件读取失败，已中止以避免覆盖：" + e.Message);
        }

        if (string.IsNullOrWhiteSpace(stored))
        {
            // 已存在的凭据文件被截断成空白：绝不能当空库返回再被下一次 Save 覆盖，fail-closed 保留现场。
            throw new MicrosoftAuthenticationException("账号令牌文件为空（可能被截断），已中止以避免覆盖。请从备份恢复或手动移走损坏文件后重新登录。");
        }

        if (_crypto.TryDecrypt(stored, out string json))
        {
            return DeserializeVault(json);
        }

        // 解不开：fail-closed，绝不覆盖现有文件
        throw new MicrosoftAuthenticationException("账号令牌文件无法解密或已损坏，已中止以避免覆盖。请检查加密密钥或从备份恢复。");
    }

    private static Vault DeserializeVault(string json)
    {
        try
        {
            Vault vault = JsonSerializer.Deserialize<Vault>(json, JsonOptions) ?? new Vault();
            vault.Microsoft ??= [];
            vault.Authlib ??= [];
            vault.Offline ??= [];
            vault.ClientToken ??= string.Empty;
            return vault;
        }
        catch (JsonException e)
        {
            throw new MicrosoftAuthenticationException("账号令牌文件内容损坏，已中止以避免覆盖：" + e.Message);
        }
    }

    private void SaveVault(Vault vault)
    {
        string path = VaultPath();
        string temporaryPath = string.Empty;
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
                MinecraftTokenCrypto.EnsurePrivateDirectoryPermissions(directory);
            }

            string json = JsonSerializer.Serialize(vault, JsonOptions);
            string stored = _crypto.Encrypt(json);
            if (string.IsNullOrEmpty(stored))
            {
                // fail-closed：加密不可用时绝不明文写回（泄密），直接报错保住现有密文库
                throw new MicrosoftAuthenticationException("账号令牌加密失败，已中止写入以避免明文泄露。");
            }

            // 唯一临时名 + UnixCreateMode 0600 原子创建：避免「先写默认权限文件再 chmod」之间的权限窗口
            temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            FileStreamOptions options = new()
            {
                Mode = FileMode.CreateNew,
                Access = FileAccess.Write,
                Share = FileShare.None,
            };
            if (!OperatingSystem.IsWindows())
            {
                options.UnixCreateMode = UnixFileMode.UserRead | UnixFileMode.UserWrite;
            }

            using (FileStream stream = new(temporaryPath, options))
            {
                byte[] bytes = Encoding.UTF8.GetBytes(stored);
                stream.Write(bytes, 0, bytes.Length);
            }

            File.Move(temporaryPath, path, true);
            temporaryPath = string.Empty;
            MinecraftTokenCrypto.EnsurePrivateFilePermissions(path);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MicrosoftAuthenticationException("账号令牌写入磁盘失败：" + e.Message, string.Empty, e);
        }
        catch (CryptographicException e)
        {
            throw new MicrosoftAuthenticationException("账号令牌加密失败（主密钥不可用）：" + e.Message, string.Empty, e);
        }
        finally
        {
            if (temporaryPath.Length > 0 && File.Exists(temporaryPath))
            {
                try { File.Delete(temporaryPath); } catch { }
            }
        }
    }

    private string VaultPath()
    {
        return Path.Combine(_crypto.StorageDirectory, "accounts.token");
    }

    private sealed class Vault
    {
        [JsonPropertyName("Microsoft")] public List<MicrosoftAccount> Microsoft { get; set; } = [];
        [JsonPropertyName("Authlib")] public List<AuthlibCredential> Authlib { get; set; } = [];
        [JsonPropertyName("Offline")] public List<string> Offline { get; set; } = [];
        [JsonPropertyName("ClientToken")] public string ClientToken { get; set; } = string.Empty;
    }
}
