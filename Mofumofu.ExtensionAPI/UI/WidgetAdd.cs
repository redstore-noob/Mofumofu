namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 小组件尺寸断点。宿主按小组件占用的网格宽度决定用哪一档布局。
/// </summary>
public enum WidgetBreakpoint
{
    /// <summary>窄：只放得下标题和一两行核心内容。</summary>
    Small = 0,

    /// <summary>中：默认档，标题 + 内容 + 少量操作。</summary>
    Medium = 1,

    /// <summary>宽：可以并排放图表、按钮行等。</summary>
    Large = 2,
}

/// <summary>
/// 响应式布局的构建上下文。宿主在每次构建 / 尺寸变化重建时传入当前尺寸与断点。
/// </summary>
/// <param name="Width">小组件当前宽度（网格格数）。</param>
/// <param name="Height">小组件当前高度（网格格数）。</param>
/// <param name="Breakpoint">宿主判定出的尺寸断点。</param>
public readonly record struct WidgetLayoutContext(int Width, int Height, WidgetBreakpoint Breakpoint);

/// <summary>
/// 往组件盒中增加一个自定义的小组件。三个方法都需要 <see cref="PluginPermissionZones.Widget"/> 权限。
/// 内容一律是声明式 <see cref="UiNode"/> 节点树。
/// </summary>
public interface IWidgetAdd
{
    /// <summary>id 会在其他组件相关 API 中用于定位；返回的句柄可撤销。</summary>
    IDisposable WidgetAdd(string id, UiNode widget);

    /// <summary>小组件由大标题与实际内容组成，标题可单独修改。</summary>
    void WidgetTitleEdit(string id, string newTitle);

    void WidgetEdit(string id, UiNode newWidget);

    /// <summary>
    /// 响应式小组件：宿主会在玩家调整小组件尺寸时按新的断点重新构建内容，
    /// 而不是把旧布局拉伸。工厂可能被调用多次，请保证它是纯函数（不要在里面做一次性副作用）。
    /// </summary>
    /// <remarks>
    /// 带默认实现（契约惯例：新增成员须带默认实现），宿主代理都会实现它。
    /// </remarks>
    IDisposable WidgetAddResponsive(string id, Func<WidgetLayoutContext, UiNode> factory) =>
        throw new NotSupportedException("当前宿主未支持响应式小组件。");
}
