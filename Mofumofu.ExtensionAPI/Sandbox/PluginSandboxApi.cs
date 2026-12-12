namespace Mofumofu.ExtensionAPI.Sandbox;

/// <summary>
/// 插件沙箱：宿主给每个插件分配的独立「地盘」。
///
/// 设计目标（对应「插件读不到真实数据、摸不到其他插件」）：
/// <list type="bullet">
/// <item>每个插件有独立的数据目录，插件之间互不可见；插件也拿不到启动器的配置目录。</item>
/// <item>密钥走插件自己的保险箱，插件读不到启动器全局的凭据（例如玩家的 CurseForge Key）。</item>
/// <item>沙箱不提供任何枚举其它插件的入口——插件之间不存在「看见彼此」的通路。</item>
/// </list>
///
/// 宿主内部一律用强类型门面（见 <see cref="Mofumofu.ExtensionAPI.UI.IPluginContext"/>）向插件下发数据，
/// 插件拿到的永远是脱离宿主的快照，不会拿到宿主对象引用。
/// </summary>
public interface IPluginSandbox
{
    /// <summary>沙箱标识，等于插件 id。</summary>
    string SandboxId { get; }

    /// <summary>
    /// 本插件专属的数据目录（宿主保证已创建）。目录只属于当前插件，其它插件拿不到路径，
    /// 插件也不应把它写到启动器的配置目录里。
    /// </summary>
    string DataDirectory { get; }

    /// <summary>把相对路径解析成沙箱内的绝对路径；越界（../ 或绝对路径）时抛异常。</summary>
    string ResolvePath(string relativePath);

    /// <summary>路径是否落在本沙箱目录内。</summary>
    bool Contains(string path);

    /// <summary>
    /// 读取插件自己的密钥。插件只能读到「自己存进来」的密钥，
    /// 启动器全局的凭据（例如全局 CurseForge API Key）不会出现在这里。
    /// </summary>
    bool TryGetSecret(string name, out string value);

    /// <summary>写入插件自己的密钥（宿主加密后落盘）。</summary>
    void SetSecret(string name, string value);

    /// <summary>删除插件自己的密钥。</summary>
    void RemoveSecret(string name);
}

/// <summary>
/// 宿主公开的「非敏感概览」。刻意不含账号名、令牌、文件路径等真实数据，
/// 插件拿到的只有聚合数字与版本号。
/// </summary>
public interface IHostInfo
{
    /// <summary>启动器展示版本。</summary>
    string LauncherVersion { get; }

    /// <summary>宿主实现的插件 API 版本。</summary>
    string PluginApiVersion { get; }

    /// <summary>玩家已添加的实例总数（只给数字，不给实例 id 与路径）。</summary>
    int InstanceCount { get; }

    /// <summary>账号总数（只给数字，不给账号名与 uuid）。</summary>
    int AccountCount { get; }

    /// <summary>当前主题名（dark / light 等）。</summary>
    string ThemeName { get; }
}
