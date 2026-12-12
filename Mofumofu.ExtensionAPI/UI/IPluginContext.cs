using Avalonia.Controls;
using Mofumofu.ExtensionAPI.Actions;
using Mofumofu.ExtensionAPI.Downloads;
using Mofumofu.ExtensionAPI.Game;
using Mofumofu.ExtensionAPI.Java;
using Mofumofu.ExtensionAPI.Sandbox;
using Mofumofu.ExtensionAPI.Tools;

namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 宿主提供给插件的能力集合（组合根）：每项能力在宿主侧都按权限区校验，
/// 读取类需 <see cref="PluginPermissionZones.Readonly"/>，UI 扩展需
/// <see cref="PluginPermissionZones.Widget"/>，通知需 <see cref="PluginPermissionZones.Notify"/>，
/// 网络写操作需 <see cref="PluginPermissionZones.Network"/>，配置读写需
/// <see cref="PluginPermissionZones.Storage"/>，实例写操作需 <see cref="PluginPermissionZones.InstanceWrite"/>。
/// 为保证已编译插件兼容，扩展能力请新增「带默认实现」的接口 / 属性，不要改动既有成员签名。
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
    /// 图标颜色跟随宿主主题，无需插件处理。
    /// kind 不存在时返回 null：要求非空 <c>Control</c> 的入口（RegisterPage / Dialog / AddWidget /
    /// WallpaperTakeOver）不能直接透传返回值，否则启用 Nullable 时会得到 CS8604 警告或运行时 NRE。
    /// </summary>
    Control? CreateIcon(string kind, double size = 16);

    bool HasIcon(string kind);

    /// <summary>只读快照，插件不要强转修改。</summary>
    IReadOnlyList<string> IconKinds { get; }

    /// <summary>
    /// 带默认实现，保证已编译插件引用本接口时不会因新增成员而二进制不兼容；
    /// 未接线该成员的宿主调用时抛 <see cref="NotSupportedException"/>。
    /// </summary>
    IServerStatus ServerStatus => throw new NotSupportedException(
        "当前宿主未接线 IServerStatus（serverStatus 能力不可用）。");

    ILogWrite LogWrite => throw new NotSupportedException(
        "当前宿主未接线 ILogWrite。");

    IMemoryInfo MemoryInfo => throw new NotSupportedException(
        "当前宿主未接线 IMemoryInfo。");

    /// <summary>
    /// 本插件的沙箱：独立数据目录 + 插件自己的密钥保险箱。
    /// 插件之间互相不可见，也拿不到启动器的全局凭据。
    /// </summary>
    IPluginSandbox Sandbox => throw new NotSupportedException(
        "当前宿主未接线 IPluginSandbox（沙箱能力不可用）。");

    /// <summary>
    /// 宿主的非敏感概览（版本号、实例数、账号数等聚合数字）。
    /// 不含账号名、令牌、文件路径等真实数据。
    /// </summary>
    IHostInfo Host => throw new NotSupportedException(
        "当前宿主未接线 IHostInfo。");
}
