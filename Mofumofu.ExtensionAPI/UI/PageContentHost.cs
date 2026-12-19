namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 往任意页面插入内容。宿主每次进入页面时按注册顺序重建；插件返回声明式 <see cref="UiNode"/> 树。
/// </summary>
/// <remarks>
/// 需要 <see cref="PluginPermissionZones.Widget"/> 权限。<c>factory</c> 每次进入页面都会调用一次，
/// 请返回新建的节点树，不要复用可变节点实例。
/// </remarks>
public interface IPageContentHost
{
    /// <summary>
    /// pageId 如 "home"、"download"、"settings"，传 <c>"*"</c> 表示所有页面；
    /// order 数值小的排前面。返回的句柄可撤销注册。
    /// </summary>
    IDisposable Add(string pageId, Mofumofu.ExtensionAPI.Data.PageSlot slot, Func<UiNode> factory, int order = 0);
}
