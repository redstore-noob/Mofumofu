namespace Mofumofu.ExtensionAPI;

/// <summary>
/// 宿主提供给插件的能力集合（组合根）。API 1.0 把全部能力收拢到单一命名空间
/// <c>Mofumofu.ExtensionAPI</c>，并在这里按域分组：
/// <list type="bullet">
/// <item><see cref="UI"/>：弹窗、页面、小组件、任务栏、系统托盘、壁纸、样式与主题。</item>
/// <item><see cref="Game"/>：实例查询、启动玩家选中的实例、游戏事件。</item>
/// <item><see cref="Instances"/>：实例 mods 的查看、启停与删除。</item>
/// <item><see cref="Downloads"/>：版本 / 实例安装、资源搜索与安装、Java 运行时、下载任务。</item>
/// <item><see cref="Config"/>：插件自己的配置（存储在插件沙箱目录里）。</item>
/// <item><see cref="Sandbox"/>：插件专属数据目录与密钥保险箱。</item>
/// <item><see cref="Host"/>：宿主非敏感概览、服务器状态、可用内存。</item>
/// </list>
/// 插件运行在独立工作进程里，这里拿到的每个成员都是转发到宿主进程的代理：
/// 每项能力在宿主侧按权限区校验，插件进程里没有启动器程序集，也拿不到启动器的任何对象引用与密钥。
/// </summary>
public interface IPluginContext
{
    /// <summary>界面扩展：弹窗、页面、小组件、任务栏、托盘、壁纸、样式、主题、图标。</summary>
    IUi UI { get; }

    /// <summary>游戏启动与实例查询（只读 + 启动选中实例）。</summary>
    IGame Game { get; }

    /// <summary>实例内容管理：mods 列表、启停与删除。</summary>
    IInstances Instances { get; }

    /// <summary>下载：实例安装、资源搜索安装、Java 运行时、下载任务。</summary>
    IDownloads Downloads { get; }

    /// <summary>插件自己的键值配置（存在插件沙箱目录里；读写需要 storage 权限）。</summary>
    IConfig Config { get; }

    /// <summary>本插件的沙箱：独立数据目录 + 插件自己的密钥保险箱。</summary>
    IPluginSandbox Sandbox { get; }

    /// <summary>宿主的非敏感概览：版本号、实例数、账号数等聚合信息。</summary>
    IHost Host { get; }

    /// <summary>写一条插件日志；消息会自动带插件 id 前缀，需要 storage 权限。</summary>
    void Log(string message);
}
