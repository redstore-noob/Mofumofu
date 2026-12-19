using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Security.Cryptography;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;
using Mofumofu.ExtensionAPI;
using Mofumofu.Launcher.Services.Agent;

namespace Mofumofu.Launcher.Services.Plugins;

/// <summary>
/// 插件沙箱：每个插件一块独立地盘。
///
/// 这一层负责兑现「插件读不到真实数据、摸不到其他插件」里宿主能真正管住的部分：
/// <list type="number">
/// <item>插件的数据与密钥都落在自己的沙箱目录里；插件之间互不可见，也没有枚举别的插件的入口。</item>
/// <item>插件只能读到「自己存进来」的密钥；启动器全局凭据（例如玩家的 CurseForge API Key）不再下发。</item>
/// <item>插件拿到的宿主数据一律是脱离宿主的快照（见 <see cref="IHostInfo"/>），不含账号名、令牌与文件路径。</item>
/// </list>
///
/// 边界说明：插件与启动器同进程，仍拥有同等的系统权限（能读写本机文件）。宿主对此的取舍是
/// 「能力面收口」——所有受支持的宿主能力都必须经过沙箱门面，插件拿不到宿主对象引用，
/// 也拿不到宿主程序集（MofuCore / Mofumofu.Launcher 不进插件的加载上下文）。
/// 插件页的风险提示里同样会说明这一点。
/// </summary>
public sealed class PluginSandbox : IPluginSandbox
{
    /// <summary>沙箱内的密钥文件名。</summary>
    public const string SecretsFileName = "secrets.json";

    /// <summary>插件配置文件名（沿用旧路径，保证已装插件的配置不丢）。</summary>
    internal const string ConfigFileName = "config.yaml";

    private static readonly JsonSerializerOptions JsonOptions = new() { WriteIndented = true };

    private readonly object _gate = new();
    private readonly string _secretsPath;
    private Dictionary<string, string>? _secrets;

    public PluginSandbox(string pluginId)
    {
        if (string.IsNullOrWhiteSpace(pluginId))
        {
            throw new ArgumentException("插件 id 不能为空。", nameof(pluginId));
        }

        SandboxId = pluginId;
        DataDirectory = Path.Combine(
            MofuCore.Config.YamlRead.DataRoot,
            MofuCore.Config.YamlRead.DataDirectoryName,
            "plugin",
            pluginId);
        _secretsPath = Path.Combine(DataDirectory, SecretsFileName);
        EnsureDirectory();
    }

    public string Id => SandboxId;

    public string SandboxId { get; }

    public string DataDirectory { get; }

    /// <summary>沙箱根目录（宿主侧用于校验路径是否越界）。</summary>
    internal string RootDirectory => Path.GetFullPath(DataDirectory);

    /// <summary>插件配置文件路径（沙箱内）。</summary>
    public string ConfigPath => Path.Combine(DataDirectory, ConfigFileName);

    /// <summary>把相对路径解析成沙箱内的绝对路径；越界（../ 或绝对路径）时抛异常。</summary>
    public string ResolvePath(string relativePath)
    {
        if (string.IsNullOrWhiteSpace(relativePath))
        {
            throw new ArgumentException("路径不能为空。", nameof(relativePath));
        }

        if (Path.IsPathRooted(relativePath))
        {
            throw new InvalidOperationException("沙箱内只接受相对路径。");
        }

        string root = RootDirectory;
        string full = Path.GetFullPath(Path.Combine(root, relativePath));
        if (!IsUnder(root, full))
        {
            throw new InvalidOperationException("路径越出沙箱目录：" + relativePath);
        }

        return full;
    }

    /// <summary>路径是否落在本沙箱目录内。</summary>
    public bool Contains(string path)
    {
        if (string.IsNullOrWhiteSpace(path)) return false;
        try
        {
            return IsUnder(RootDirectory, Path.GetFullPath(path));
        }
        catch
        {
            return false;
        }
    }

    /// <summary>读取插件自己的密钥；不存在或解不开时返回 false。</summary>
    public bool TryGetSecret(string name, out string value)
    {
        value = string.Empty;
        if (string.IsNullOrWhiteSpace(name)) return false;

        string encrypted;
        lock (_gate)
        {
            if (!Secrets.TryGetValue(name.Trim(), out string? stored) || string.IsNullOrEmpty(stored))
            {
                return false;
            }

            encrypted = stored;
        }

        try
        {
            AgentSecretProtector.ResetFlags();
            string plain = AgentSecretProtector.Unprotect(encrypted);
            if (AgentSecretProtector.DecryptFailed)
            {
                // 解不开时绝不能把密文当明文用。
                value = string.Empty;
                return false;
            }

            value = plain;
            return value.Length > 0;
        }
        catch
        {
            value = string.Empty;
            return false;
        }
        finally
        {
            AgentSecretProtector.ResetFlags();
        }
    }

    /// <summary>写入插件自己的密钥（宿主加密后落盘）。</summary>
    public void SetSecret(string name, string value)
    {
        if (string.IsNullOrWhiteSpace(name))
        {
            throw new ArgumentException("密钥名不能为空。", nameof(name));
        }

        string encrypted;
        try
        {
            AgentSecretProtector.ResetFlags();
            encrypted = AgentSecretProtector.Protect(value ?? string.Empty);
            if (AgentSecretProtector.SecretDropped)
            {
                throw new InvalidOperationException("主密钥不可用，密钥未能保存（不会落明文）。");
            }
        }
        catch (CryptographicException error)
        {
            throw new InvalidOperationException("主密钥不可用，密钥未能保存：" + error.Message, error);
        }
        finally
        {
            AgentSecretProtector.ResetFlags();
        }

        lock (_gate)
        {
            Secrets[name.Trim()] = encrypted;
            SaveSecrets();
        }
    }

    /// <summary>删除插件自己的密钥。</summary>
    public void RemoveSecret(string name)
    {
        if (string.IsNullOrWhiteSpace(name)) return;
        lock (_gate)
        {
            if (Secrets.Remove(name.Trim()))
            {
                SaveSecrets();
            }
        }
    }

    private void EnsureDirectory()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
        }
        catch
        {
            // 目录创建失败不阻断插件加载：真正写文件时再报错。
        }
    }

    private Dictionary<string, string> Secrets
    {
        get
        {
            lock (_gate)
            {
                _secrets ??= LoadSecrets();
                return _secrets;
            }
        }
    }

    private Dictionary<string, string> LoadSecrets()
    {
        try
        {
            if (!File.Exists(_secretsPath)) return new Dictionary<string, string>(StringComparer.Ordinal);
            string json = File.ReadAllText(_secretsPath);
            return JsonSerializer.Deserialize<Dictionary<string, string>>(json, JsonOptions)
                   ?? new Dictionary<string, string>(StringComparer.Ordinal);
        }
        catch
        {
            return new Dictionary<string, string>(StringComparer.Ordinal);
        }
    }

    private void SaveSecrets()
    {
        try
        {
            Directory.CreateDirectory(DataDirectory);
            string temporary = _secretsPath + ".tmp";
            File.WriteAllText(temporary, JsonSerializer.Serialize(Secrets, JsonOptions));
            File.Move(temporary, _secretsPath, true);
        }
        catch (Exception error)
        {
            PluginLog.Host("插件 " + SandboxId + " 的密钥保存失败：" + error.Message);
        }
    }

    private static bool IsUnder(string root, string candidate)
    {
        string prefix = root.TrimEnd(Path.DirectorySeparatorChar, Path.AltDirectorySeparatorChar)
                        + Path.DirectorySeparatorChar;
        return candidate.StartsWith(prefix, StringComparison.OrdinalIgnoreCase);
    }
}

/// <summary>
/// 沙箱登记处：宿主侧按插件 id 取沙箱。
///
/// 插件自己拿不到这个类（它在宿主程序集里，不进插件的加载上下文），
/// 因此不存在「A 插件通过沙箱登记处找到 B 插件」的通路。
/// </summary>
public static class PluginSandboxRegistry
{
    private static readonly Dictionary<string, PluginSandbox> Sandboxes =
        new(StringComparer.OrdinalIgnoreCase);

    /// <summary>界面资源 id → 占用它的插件 id。跨插件抢同一 id 时据此拒绝。</summary>
    private static readonly Dictionary<string, string> ResourceOwners = new(StringComparer.Ordinal);

    private static readonly object Gate = new();

    /// <summary>取得（必要时创建）某个插件的沙箱。</summary>
    public static PluginSandbox Create(string pluginId)
    {
        lock (Gate)
        {
            if (Sandboxes.TryGetValue(pluginId, out PluginSandbox? existing))
            {
                return existing;
            }

            var sandbox = new PluginSandbox(pluginId);
            Sandboxes[pluginId] = sandbox;
            return sandbox;
        }
    }

    /// <summary>宿主内部查询；插件侧没有对应入口。</summary>
    public static PluginSandbox? Get(string pluginId)
    {
        lock (Gate)
        {
            return Sandboxes.TryGetValue(pluginId, out PluginSandbox? sandbox) ? sandbox : null;
        }
    }

    /// <summary>插件卸载时回收沙箱句柄（磁盘上的数据保留，下次加载继续用）。</summary>
    public static void Destroy(string pluginId)
    {
        lock (Gate)
        {
            Sandboxes.Remove(pluginId);
            foreach (string resourceId in ResourceOwners
                         .Where(pair => string.Equals(pair.Value, pluginId, StringComparison.OrdinalIgnoreCase))
                         .Select(pair => pair.Key)
                         .ToList())
            {
                ResourceOwners.Remove(resourceId);
            }
        }
    }

    /// <summary>
    /// 登记一个界面资源的归属。资源 id 已经被别的插件占用时返回 false——
    /// 调用方据此拒绝这次注册，插件之间就摸不到彼此的页面 / 小组件 / 托盘项。
    /// </summary>
    public static bool TryClaimResource(string pluginId, string resourceId)
    {
        if (string.IsNullOrWhiteSpace(pluginId) || string.IsNullOrWhiteSpace(resourceId))
        {
            return false;
        }

        lock (Gate)
        {
            if (ResourceOwners.TryGetValue(resourceId, out string? owner))
            {
                // 同一个插件重复登记同一 id 视为续期，不算冲突。
                return string.Equals(owner, pluginId, StringComparison.OrdinalIgnoreCase);
            }

            ResourceOwners[resourceId] = pluginId;
            return true;
        }
    }
}

/// <summary>
/// 宿主概览：只给聚合数字与版本号，不含账号名、令牌、文件路径等真实数据。
/// </summary>
internal sealed class HostInfoImpl : Mofumofu.ExtensionAPI.IHost
{
    public string LauncherVersion => MofuCore.MofuCoreInfo.Version;

    public string PluginApiVersion => PluginManager.HostApiVersion.ToString();

    public int InstanceCount
    {
        get
        {
            try
            {
                return InstanceCatalog.Scan().Count;
            }
            catch
            {
                return 0;
            }
        }
    }

    public int AccountCount
    {
        get
        {
            try
            {
                var handle = new MofuCore.Account.MinecraftTokenHandle();
                return handle.LoadMicrosoftAccounts().Count
                       + handle.LoadAuthlibCredentials().Count
                       + handle.LoadOfflineAccounts().Count;
            }
            catch
            {
                return 0;
            }
        }
    }

    public string ThemeName => LocalSettings.Current.Theme;

    public int RemainingMemoryMb
    {
        get
        {
            (long _, long availableBytes) = MofuCore.Tools.MemoryRead.ReadPhysicalMemory();
            if (availableBytes <= 0) availableBytes = GC.GetGCMemoryInfo().TotalAvailableMemoryBytes;
            return (int)Math.Clamp(availableBytes / (1024 * 1024), 0L, int.MaxValue);
        }
    }

    public Task<ServerStatus> GetServerStatusAsync(string serverUrl, CancellationToken cancellationToken = default) =>
        throw new NotSupportedException("服务器状态查询由会话层实现。");
}
