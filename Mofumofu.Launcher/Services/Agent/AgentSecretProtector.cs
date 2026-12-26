using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using MofuCore.Config;

namespace Mofumofu.Launcher.Services.Agent;

public static class AgentSecretProtector
{
    private const string AesPrefix = "aesgcm:v1:";
    private const string KeyDpapiPrefix = "dpapi:v1:";
    private const string KeyRawPrefix = "raw:v1:";

    private const int NonceSize = 12;
    private const int TagSize = 16;
    private const int KeySize = 32;

    private const string KeyFileName = "secret.key";
    private const string OverrideVariable = "MOFU_AGENT_KEY_DIR";

    private static readonly byte[] Entropy =
        Encoding.UTF8.GetBytes("Mofumofu.Launcher/MofuAgent/Secret/v1");

    private static readonly byte[] Aad =
        Encoding.UTF8.GetBytes("Mofumofu.MofuAgent.Secret.v1");

    private static readonly object KeyLock = new();
    private static byte[]? _key;
    private static string? _keyError;
    private static long _keyErrorAt;
    // 主密钥临时读不出来（被杀毒 / 备份占用、ACL 瞬时变化）时，只短暂沿用上次失败，过窗口后重新尝试读取，
    // 不要把一次瞬态失败缓存到进程重启。
    private const int KeyErrorRetryDelayMs = 500;
    private static string? _resolvedDirectory;
    private static IReadOnlyList<string>? _overriddenDirectories;

    /// <summary>密文解不开（换账户 / 换机器 / 主密钥丢失 / 配置损坏），不要覆盖原值。</summary>
    public static bool DecryptFailed { get; private set; }

    /// <summary>最近一次序列化里有明文凭据因为主密钥不可用而没能加密（落盘成空串，绝不写明文）。</summary>
    public static bool SecretDropped { get; private set; }

    /// <summary>主密钥实际所在目录；还没解析出来时是首选候选目录。</summary>
    public static string KeyDirectory => _resolvedDirectory ?? PreferredDirectory;

    public static string KeyPath =>
        string.IsNullOrEmpty(KeyDirectory) ? string.Empty : Path.Combine(KeyDirectory, KeyFileName);

    private static string PreferredDirectory
    {
        get
        {
            foreach (string directory in CandidateDirectories()) return directory;
            return string.Empty;
        }
    }

    public static void ResetFlags()
    {
        DecryptFailed = false;
        SecretDropped = false;
    }

    internal static void MarkSecretDropped() => SecretDropped = true;

    /// <summary>
    /// 测试与便携部署用：整体替换候选目录列表（传 null 恢复默认链）。
    /// 覆盖期间不会碰默认目录，避免测试轮换密钥时动到真实用户的主密钥。
    /// </summary>
    public static void OverrideKeyDirectories(IEnumerable<string>? directories)
    {
        lock (KeyLock)
        {
            _overriddenDirectories = directories is null
                ? null
                : directories.Where(directory => !string.IsNullOrWhiteSpace(directory))
                    .Select(directory => directory.Trim())
                    .ToList();

            _key = null;
            _keyError = null;
            _keyErrorAt = 0;
            _resolvedDirectory = null;
        }
    }

    /// <summary>候选目录按顺序尝试：环境变量 / 覆盖列表优先且独占，否则走系统目录链。</summary>
    private static IEnumerable<string> CandidateDirectories()
    {
        List<string> raw = new();

        if (_overriddenDirectories is not null)
        {
            raw.AddRange(_overriddenDirectories);
        }
        else
        {
            string? overrideValue = Environment.GetEnvironmentVariable(OverrideVariable);
            if (!string.IsNullOrWhiteSpace(overrideValue))
            {
                foreach (string part in overrideValue.Split(';'))
                {
                    string trimmed = part.Trim();
                    if (trimmed.Length > 0) raw.Add(trimmed);
                }
            }
            else
            {
                raw.AddRange(DefaultDirectories());
            }
        }

        var seen = new HashSet<string>(StringComparer.OrdinalIgnoreCase);
        foreach (string directory in raw)
        {
            if (seen.Add(directory)) yield return directory;
        }
    }

    private static IEnumerable<string> DefaultDirectories()
    {
        if (OperatingSystem.IsWindows())
        {
            yield return Path.Combine(
                Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData),
                "Mofumofu", "MofuAgent");

            string roaming = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            if (!string.IsNullOrWhiteSpace(roaming))
                yield return Path.Combine(roaming, "Mofumofu", "MofuAgent");
        }
        else if (OperatingSystem.IsMacOS())
        {
            yield return Path.Combine(ResolveHome(), "Library", "Application Support", "Mofumofu", "MofuAgent");
        }
        else
        {
            string? xdg = Environment.GetEnvironmentVariable("XDG_DATA_HOME");
            string root = string.IsNullOrWhiteSpace(xdg)
                ? Path.Combine(ResolveHome(), ".local", "share")
                : xdg;
            yield return Path.Combine(root, "Mofumofu", "MofuAgent");
        }

        // 兜底：启动器自己的配置根目录。便携部署或受限环境（低完整性进程 / 只读 AppData）下
        // 这是唯一保证可写的位置；Windows 上主密钥仍由 DPAPI(CurrentUser) 保护，安全性不变。
        yield return Path.Combine(YamlRead.ConfigDirectory, "mofuagent");
    }

    public static string Protect(string? plaintext)
    {
        if (string.IsNullOrEmpty(plaintext)) return string.Empty;
        if (LooksEncrypted(plaintext)) return plaintext;

        byte[] key = GetKeyOrThrow();
        byte[] nonce = RandomNumberGenerator.GetBytes(NonceSize);
        byte[] plain = Encoding.UTF8.GetBytes(plaintext);
        byte[] cipher = new byte[plain.Length];
        byte[] tag = new byte[TagSize];

        using (var aes = new AesGcm(key, TagSize))
        {
            aes.Encrypt(nonce, plain, cipher, tag, Aad);
        }

        byte[] payload = new byte[NonceSize + TagSize + cipher.Length];
        Buffer.BlockCopy(nonce, 0, payload, 0, NonceSize);
        Buffer.BlockCopy(tag, 0, payload, NonceSize, TagSize);
        Buffer.BlockCopy(cipher, 0, payload, NonceSize + TagSize, cipher.Length);

        return AesPrefix + Convert.ToBase64String(payload);
    }

    public static bool LooksEncrypted(string? value) =>
        value is not null && value.StartsWith(AesPrefix, StringComparison.Ordinal);

    public static string Unprotect(string? value)
    {
        if (string.IsNullOrEmpty(value)) return string.Empty;

        return value.StartsWith(AesPrefix, StringComparison.Ordinal)
            ? UnprotectAes(value)
            : value;
    }

    public static bool TryUnprotect(string? value, out string plaintext)
    {
        plaintext = Unprotect(value);
        return !LooksEncrypted(value) || !ReferenceEquals(plaintext, value);
    }

    private static string UnprotectAes(string value)
    {
        try
        {
            byte[] key = GetKeyOrThrow();
            byte[] payload = Convert.FromBase64String(value[AesPrefix.Length..]);
            if (payload.Length < NonceSize + TagSize)
                throw new CryptographicException("密文长度不正确。");

            ReadOnlySpan<byte> nonce = payload.AsSpan(0, NonceSize);
            ReadOnlySpan<byte> tag = payload.AsSpan(NonceSize, TagSize);
            ReadOnlySpan<byte> cipher = payload.AsSpan(NonceSize + TagSize);
            byte[] plain = new byte[cipher.Length];

            using (var aes = new AesGcm(key, TagSize))
            {
                aes.Decrypt(nonce, cipher, tag, plain, Aad);
            }

            return Encoding.UTF8.GetString(plain);
        }
        catch
        {
            DecryptFailed = true;
            return value;
        }
    }

    private static void SetKeyError(string message)
    {
        _keyError = message;
        _keyErrorAt = Environment.TickCount64;
    }

    private static byte[] GetKeyOrThrow()
    {
        lock (KeyLock)
        {
            if (_key is not null) return _key;
            if (_keyError is not null)
            {
                if (Environment.TickCount64 - _keyErrorAt < KeyErrorRetryDelayMs)
                    throw new CryptographicException(_keyError);
                // 退避窗口已过：清掉上次失败重新尝试（密钥可能只是被短暂占用）。
                _keyError = null;
                _keyErrorAt = 0;
            }

            List<string> candidates = CandidateDirectories().ToList();
            List<string> failures = new();
            bool unreadableExistingKey = false;

            // 第一遍：只找已经存在的主密钥。绝不因为顺序靠前的目录可写就在别处另起新密钥，
            // 那会把已落盘的凭据变成永远解不开的死数据。
            foreach (string directory in candidates)
            {
                string path = Path.Combine(directory, KeyFileName);
                if (!File.Exists(path)) continue;

                try
                {
                    string text = File.ReadAllText(path).Trim();
                    if (!TryDecodeKey(text, out byte[] existing, out string decodeError))
                    {
                        // 有主密钥但解不开：fail-closed，不新建、不覆盖。
                        SetKeyError(decodeError);
                        throw new CryptographicException(decodeError);
                    }

                    _resolvedDirectory = directory;
                    _key = existing;
                    EnsureKeyPermissions(path);
                    return existing;
                }
                catch (CryptographicException)
                {
                    throw;
                }
                catch (Exception error)
                {
                    // 文件存在但这次读不出来（被其它进程短暂占用 / 权限变化）：记下并继续找别的已有密钥，
                    // 但绝不能在第二遍把原密钥覆盖或在别处另建一把新密钥。
                    failures.Add(directory + "：" + error.Message);
                    unreadableExistingKey = true;
                }
            }

            if (unreadableExistingKey)
            {
                // 已有主密钥却读不出来：fail-closed。若此时另起新密钥，新数据会用新密钥加密，
                // 而旧凭据仍由原密钥保护；下次启动先找到原密钥，新写入的凭据就永远解不开了。
                SetKeyError("读取已存在的主密钥失败：" + string.Join("；", failures));
                throw new CryptographicException(_keyError);
            }

            // 第二遍：挑第一个真正可写的目录新建主密钥（此时已确认候选目录里没有任何已存在的主密钥）。
            foreach (string directory in candidates)
            {
                try
                {
                    Directory.CreateDirectory(directory);
                    EnsureDirectoryPermissions(directory);

                    if (!CanWrite(directory))
                    {
                        failures.Add(directory + "：没有写入权限");
                        continue;
                    }

                    byte[] created = RandomNumberGenerator.GetBytes(KeySize);
                    WriteKey(created, directory);
                    _resolvedDirectory = directory;
                    _key = created;
                    return created;
                }
                catch (Exception error)
                {
                    failures.Add(directory + "：" + error.Message);
                }
            }

            SetKeyError("创建/读取主密钥失败：" +
                        (failures.Count > 0 ? string.Join("；", failures) : "没有可用的密钥目录"));
            throw new CryptographicException(_keyError);
        }
    }

    private static bool CanWrite(string directory)
    {
        string probe = Path.Combine(directory, ".mofu-key-probe-" + Guid.NewGuid().ToString("N"));

        try
        {
            File.WriteAllText(probe, "1");
            File.Delete(probe);
            return true;
        }
        catch
        {
            return false;
        }
    }

    private static bool TryDecodeKey(string text, out byte[] key, out string error)
    {
        key = Array.Empty<byte>();
        error = string.Empty;

        try
        {
            if (text.StartsWith(KeyDpapiPrefix, StringComparison.Ordinal))
            {
                if (!OperatingSystem.IsWindows())
                {
                    error = "主密钥由 Windows DPAPI 保护，当前系统无法解开。";
                    return false;
                }

                byte[] blob = Convert.FromBase64String(text[KeyDpapiPrefix.Length..]);
                byte[] plain = ProtectedData.Unprotect(blob, Entropy, DataProtectionScope.CurrentUser);
                if (plain.Length != KeySize)
                {
                    error = "主密钥长度不正确。";
                    return false;
                }

                key = plain;
                return true;
            }

            if (text.StartsWith(KeyRawPrefix, StringComparison.Ordinal))
            {
                // Windows 上主密钥必须由 DPAPI(CurrentUser) 保护；接受 raw:v1: 等于让
                // 能改写 secret.key 的进程绕过系统保护直接解出全部凭据，这里 fail-closed。
                if (OperatingSystem.IsWindows())
                {
                    error = "Windows 上不接受明文主密钥格式。";
                    return false;
                }

                byte[] plain = Convert.FromBase64String(text[KeyRawPrefix.Length..]);
                if (plain.Length != KeySize)
                {
                    error = "主密钥长度不正确。";
                    return false;
                }

                key = plain;
                return true;
            }

            error = "无法识别的主密钥格式。";
            return false;
        }
        catch (Exception exception)
        {
            error = "读取主密钥失败：" + exception.Message;
            return false;
        }
    }

    private static void WriteKey(byte[] key, string directory)
    {
        string content;
        if (OperatingSystem.IsWindows())
        {
            byte[] blob = ProtectedData.Protect(key, Entropy, DataProtectionScope.CurrentUser);
            content = KeyDpapiPrefix + Convert.ToBase64String(blob);
        }
        else
        {
            content = KeyRawPrefix + Convert.ToBase64String(key);
        }

        // 先写临时文件再替换，避免磁盘满/中断把主密钥写成半截。
        string keyPath = Path.Combine(directory, KeyFileName);
        string temp = keyPath + ".tmp";
        File.WriteAllText(temp, content);
        if (!OperatingSystem.IsWindows())
            File.SetUnixFileMode(temp, UnixFileMode.UserRead | UnixFileMode.UserWrite);

        File.Move(temp, keyPath, true);
        EnsureKeyPermissions(keyPath);
    }

    public static void ResetKey()
    {
        lock (KeyLock)
        {
            string keyPath = KeyPath;

            try
            {
                if (!string.IsNullOrEmpty(keyPath) && File.Exists(keyPath)) File.Delete(keyPath);
                string temp = keyPath + ".tmp";
                if (!string.IsNullOrEmpty(keyPath) && File.Exists(temp)) File.Delete(temp);
            }
            catch
            {
            }

            _key = null;
            _keyError = null;
            _keyErrorAt = 0;
            _resolvedDirectory = null;
        }
    }

    private static void EnsureDirectoryPermissions(string directory)
    {
        if (OperatingSystem.IsWindows()) return;

        try
        {
            File.SetUnixFileMode(directory,
                UnixFileMode.UserRead | UnixFileMode.UserWrite | UnixFileMode.UserExecute);
        }
        catch
        {
        }
    }

    private static void EnsureKeyPermissions(string keyPath)
    {
        if (OperatingSystem.IsWindows()) return;

        try
        {
            File.SetUnixFileMode(keyPath, UnixFileMode.UserRead | UnixFileMode.UserWrite);
        }
        catch
        {
        }
    }

    private static string ResolveHome()
    {
        string home = Environment.GetFolderPath(Environment.SpecialFolder.UserProfile);
        if (!string.IsNullOrWhiteSpace(home)) return home;

        return Environment.GetEnvironmentVariable("HOME") ?? Environment.CurrentDirectory;
    }
}

/// <summary>
/// 把字符串字段在序列化时加密、反序列化时解密。
/// 只挂在真正需要保护的小字段上（ApiKey / ExtraHeaders / MCP 环境变量与请求头），不影响其它设置的可读性。
/// </summary>
public sealed class AgentSecretJsonConverter : JsonConverter<string>
{
    public override string Read(
        ref Utf8JsonReader reader, Type typeToConvert, JsonSerializerOptions options)
    {
        if (reader.TokenType == JsonTokenType.Null) return string.Empty;
        if (reader.TokenType != JsonTokenType.String) return string.Empty;
        return AgentSecretProtector.Unprotect(reader.GetString());
    }

    public override void Write(
        Utf8JsonWriter writer, string value, JsonSerializerOptions options)
    {
        if (string.IsNullOrEmpty(value))
        {
            writer.WriteStringValue(string.Empty);
            return;
        }

        try
        {
            // 已经是密文的值原样写回（Protect 内部短路），主密钥不可用时也不会丢。
            writer.WriteStringValue(AgentSecretProtector.Protect(value));
        }
        catch (CryptographicException)
        {
            // 主密钥不可用：宁可把这个字段写空并让上层提示，也绝不落明文、
            // 更不能因此让整份设置存不下来。
            AgentSecretProtector.MarkSecretDropped();
            writer.WriteStringValue(string.Empty);
        }
    }
}
