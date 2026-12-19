namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 控制启动器弹出信息的接口，需要 <see cref="PluginPermissionZones.Notify"/> 权限。
/// v2 起弹窗内容使用声明式 <see cref="UiNode"/> 节点树，而不是 Avalonia 控件对象。
/// </summary>
public interface IPopup
{
    public void Dialog(UiNode content, string title);
    public void Toast(string message);
}
