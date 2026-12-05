using Avalonia.Controls;

namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 往创作中心的工具侧栏注册一个工具页面。
/// </summary>
/// <remarks>
/// 需要 <see cref="PluginPermissionZones.Widget"/> 权限。<c>createPage</c> 每次进入该工具都会调用一次
/// 且必须返回新控件（不要缓存）；<c>iconKind</c> 用 <c>IPluginContext.CreateIcon</c> 取，不存在时宿主会退回默认图标。
/// 返回的句柄可撤销，插件停用 / 卸载时宿主也会代为调用。
/// </remarks>
public interface ICreatorToolRegister
{
    /// <summary>
    /// 注册一个工具。<paramref name="id"/> 建议带插件前缀（如 <c>myplugin.skin-tool</c>）避免与内置工具撞名。
    /// </summary>
    IDisposable RegisterTool(
        string id,
        string title,
        string description,
        string iconKind,
        Func<Control> createPage);
}
