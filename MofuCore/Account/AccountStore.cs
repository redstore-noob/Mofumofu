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
            vault.Microsoft.RemoveAll(item => string.Equals(item.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase));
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
        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int removed = vault.Microsoft.RemoveAll(item =>
                string.Equals(item.Uuid, uuid, StringComparison.OrdinalIgnoreCase));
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
            int index = vault.Microsoft.FindIndex(item =>
                string.Equals(item.Uuid, account.Uuid, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            vault.Microsoft[index] = account.Clone();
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
                string.Equals(item.ProfileUuid, credential.ProfileUuid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.ApiRoot.TrimEnd('/'), credential.ApiRoot.TrimEnd('/'), StringComparison.OrdinalIgnoreCase));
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
        string root = (apiRoot ?? string.Empty).Trim().TrimEnd('/');
        if (uuid.Length == 0)
        {
            return false;
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int removed = vault.Authlib.RemoveAll(item =>
                string.Equals(item.ProfileUuid, uuid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.ApiRoot.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase));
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
        string root = (apiRoot ?? string.Empty).Trim().TrimEnd('/');
        if (uuid.Length == 0)
        {
            return false;
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Authlib.FindIndex(item =>
                string.Equals(item.ProfileUuid, uuid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.ApiRoot.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase));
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
        string root = (apiRoot ?? string.Empty).Trim().TrimEnd('/');
        if (uuid.Length == 0)
        {
            return false;
        }

        lock (VaultGate)
        {
            Vault vault = LoadVault();
            int index = vault.Authlib.FindIndex(item =>
                string.Equals(item.ProfileUuid, uuid, StringComparison.OrdinalIgnoreCase) &&
                string.Equals(item.ApiRoot.TrimEnd('/'), root, StringComparison.OrdinalIgnoreCase));
            if (index < 0)
            {
                return false;
            }

            AuthlibCredential existing = vault.Authlib[index];
            existing.AccessToken = refreshed.AccessToken;
            if (!string.IsNullOrWhiteSpace(refreshed.ClientToken))
            {
                existing.ClientToken = refreshed.ClientToken.Trim();
            }
            if (!string.IsNullOrWhiteSpace(refreshed.ProfileName))
            {
                existing.ProfileName = refreshed.ProfileName.Trim();
            }
            SaveVault(vault);
            return true;
        }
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
            return new Vault();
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
            return JsonSerializer.Deserialize<Vault>(json, JsonOptions) ?? new Vault();
        }
        catch (JsonException e)
        {
            throw new MicrosoftAuthenticationException("账号令牌文件内容损坏，已中止以避免覆盖：" + e.Message);
        }
    }

    private void SaveVault(Vault vault)
    {
        string path = VaultPath();
        try
        {
            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }

            string json = JsonSerializer.Serialize(vault, JsonOptions);
            string stored = _crypto.Encrypt(json);
            if (string.IsNullOrEmpty(stored))
            {
                // fail-closed：加密不可用时绝不明文写回（泄密），直接报错保住现有密文库
                throw new MicrosoftAuthenticationException("账号令牌加密失败，已中止写入以避免明文泄露。");
            }

            // 唯一临时名：避免多进程/多线程并发时固定 .tmp 互相覆盖
            string temporaryPath = path + "." + Guid.NewGuid().ToString("N") + ".tmp";
            File.WriteAllText(temporaryPath, stored, new UTF8Encoding(false));
            if (!OperatingSystem.IsWindows())
            {
                File.SetUnixFileMode(temporaryPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
            }

            File.Move(temporaryPath, path, true);
        }
        catch (Exception e) when (e is IOException or UnauthorizedAccessException)
        {
            throw new MicrosoftAuthenticationException("账号令牌写入磁盘失败：" + e.Message);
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
