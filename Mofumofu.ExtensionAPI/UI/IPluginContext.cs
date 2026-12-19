using Mofumofu.ExtensionAPI.Actions;
using Mofumofu.ExtensionAPI.Downloads;
using Mofumofu.ExtensionAPI.Game;
using Mofumofu.ExtensionAPI.Java;
using Mofumofu.ExtensionAPI.Sandbox;
using Mofumofu.ExtensionAPI.Tools;

namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 宿主提供给插件的能力集合（组合根）。v2 起插件运行在独立的工作进程里，
/// 这里拿到的每个成员都是转发到宿主进程的代理：每项能力在宿主侧按权限区校验，
/// 读取类需 <see cref="PluginPermissionZones.Readonly"/>，UI 扩展需
/// <see cref="PluginPermissionZones.Widget"/>，通知需 <see cref="PluginPermissionZones.Notify"/>，
/// 网络写操作需 <see cref="PluginPermissionZones.Network"/>，配置读写需
/// <see cref="PluginPermissionZones.Storage"/>，实例写操作需 <see cref="PluginPermissionZones.InstanceWrite"/>。
/// 插件进程里不包含启动器程序集，也拿不到启动器的任何对象引用与密钥。
/// </summary>
public interface IPluginContext
{
    IPopup Popup { get; }

    IPageContentHost Pages { get; }

    IPageRegister PageRegister { get; }

    /// <summary>往创作中心工具侧栏注册工具页面；需要 Widget 权限。</summary>
    ICreatorToolRegister CreatorTools { get; }

    IWidgetAdd Widget { get; }

    IWallpaperEdit Wallpaper { get; }

    IStyleLoad Style { get; }

    IGameLaunch Game { get; }

    IInstanceDownload Downloads { get; }

    IDownloadAction DownloadAction { get; }

    IResourceDownload ResourceDownload { get; }

    IJavaDownload Java { get; }

    IInstanceAction InstanceAction { get; }

    ITaskbarTray Taskbar { get; }

    ITheme Theme { get; }

    ISystemTray SystemTray { get; }

    IConfig Config { get; }

    void Log(string message);

    /// <summary>
    /// 创建一个内置图标节点（type=icon），颜色跟随宿主主题。
    /// kind 不存在时返回 null：需要非空 <see cref="UiNode"/> 的入口请先判空。
    /// </summary>
    UiNode? CreateIcon(string kind, double size = 16);

    bool HasIcon(string kind);

    /// <summary>只读快照，插件不要强转修改。</summary>
    IReadOnlyList<string> IconKinds { get; }

    IServerStatus ServerStatus { get; }

    ILogWrite LogWrite { get; }

    IMemoryInfo MemoryInfo { get; }

    /// <summary>
    /// 本插件的沙箱：独立数据目录 + 插件自己的密钥保险箱。
    /// 插件之间互相不可见，也拿不到启动器的全局凭据。
    /// </summary>
    IPluginSandbox Sandbox { get; }

    /// <summary>
    /// 宿主的非敏感概览（版本号、实例数、账号数等聚合数字）。
    /// 不含账号名、令牌、文件路径等真实数据。
    /// </summary>
    IHostInfo Host { get; }
}
