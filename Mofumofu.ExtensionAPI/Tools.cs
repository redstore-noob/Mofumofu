namespace Mofumofu.ExtensionAPI;

/// <summary>
/// 插件自己的键值配置，存在插件沙箱目录的 config.yaml 里（每个插件互不可见）。
/// 读写都需要 <see cref="PluginPermissionZones.Storage"/> 权限。
/// </summary>
public interface IConfig
{
    /// <summary>读取配置项；键不存在或读取失败时返回 null。</summary>
    string? Get(string key);

    /// <summary>写入配置项；返回是否成功（含 IO 错误时返回 false）。</summary>
    bool Set(string key, string value);

    /// <summary>删除配置项；返回是否存在并成功删除。</summary>
    bool Remove(string key);
}

/// <summary>
/// 插件沙箱：宿主给每个插件分配的独立地盘（独立数据目录 + 自己的密钥保险箱）。
/// 插件之间互相不可见，也拿不到启动器的全局凭据（例如玩家的 CurseForge API Key）。
/// </summary>
public interface IPluginSandbox
{
    /// <summary>沙箱标识，等于插件 id。</summary>
    string Id { get; }

    /// <summary>本插件专属的数据目录（宿主已创建）。</summary>
    string DataDirectory { get; }

    /// <summary>把相对路径解析成沙箱内的绝对路径；越界（../ 或绝对路径）时抛异常。</summary>
    string ResolvePath(string relativePath);

    /// <summary>路径是否落在本沙箱目录内。</summary>
    bool Contains(string path);

    /// <summary>读取插件自己存的密钥（宿主加密落盘）；不存在返回 false，value 为空串。</summary>
    bool TryGetSecret(string name, out string value);

    /// <summary>写入插件自己的密钥。</summary>
    void SetSecret(string name, string value);

    /// <summary>删除插件自己的密钥。</summary>
    void RemoveSecret(string name);
}

/// <summary>
/// 宿主的非敏感概览与运行信息：只给聚合数字、版本号与可供查询的公开数据，
/// 不含账号名、令牌、文件路径等真实数据。
/// </summary>
public interface IHost
{
    /// <summary>启动器展示版本。</summary>
    string LauncherVersion { get; }

    /// <summary>宿主实现的插件 API 版本（当前 1.0.0）。</summary>
    string PluginApiVersion { get; }

    /// <summary>玩家已添加的实例总数（只给数字）。</summary>
    int InstanceCount { get; }

    /// <summary>账号总数（只给数字）。</summary>
    int AccountCount { get; }

    /// <summary>当前主题名（dark / light 等）。</summary>
    string ThemeName { get; }

    /// <summary>剩余物理内存（MB）。</summary>
    int RemainingMemoryMb { get; }

    /// <summary>查询一个 Minecraft 服务器的状态（需要 serverStatus 权限）。</summary>
    Task<ServerStatus> GetServerStatusAsync(string serverUrl, CancellationToken cancellationToken = default);
}
