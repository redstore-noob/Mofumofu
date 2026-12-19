namespace Mofumofu.ExtensionAPI;

/// <summary>界面扩展入口（<see cref="IPluginContext.UI"/>）。各子域见对应属性。</summary>
public interface IUi
{
    /// <summary>提示与弹窗（notify 权限）。</summary>
    IPopup Popup { get; }

    /// <summary>页面注入、注册新页面与创作中心工具（widget 权限）。</summary>
    IPages Pages { get; }

    /// <summary>桌面小组件（widget 权限）。</summary>
    IWidgets Widgets { get; }

    /// <summary>启动器任务栏右侧图标（widget 权限）。</summary>
    ITaskbar Taskbar { get; }

    /// <summary>系统托盘菜单项与气泡通知（widget / notify 权限）。</summary>
    ITray Tray { get; }

    /// <summary>壁纸接管（widget 权限）。</summary>
    IWallpaper Wallpaper { get; }

    /// <summary>axaml 样式合入全局（widget 权限）。</summary>
    IStyles Styles { get; }

    /// <summary>主题色、明暗模式与变化事件（无需权限）。</summary>
    ITheme Theme { get; }

    /// <summary>宿主内置图标库（无需权限）。</summary>
    IIcons Icons { get; }
}

/// <summary>宿主内置图标库：<c>Ui.Icon(kind)</c> 与 <c>Create</c> 的 kind 取自 <see cref="All"/>。</summary>
public interface IIcons
{
    /// <summary>全部可用图标 kind（只读快照）。</summary>
    IReadOnlyList<string> All { get; }

    /// <summary>判断某个 kind 是否存在。</summary>
    bool Exists(string kind);

    /// <summary>创建一个内置图标节点；kind 不存在时返回 null。</summary>
    UiNode? Create(string kind, double size = 16);
}

/// <summary>提示与弹窗。需要 <see cref="PluginPermissionZones.Notify"/> 权限。</summary>
public interface IPopup
{
    /// <summary>左下角轻提示（自动带插件名前缀）。</summary>
    void Toast(string message);

    /// <summary>居中弹窗，内容用声明式 <see cref="UiNode"/> 节点树描述。</summary>
    void Dialog(UiNode content, string title);
}

/// <summary>
/// 页面扩展：往宿主已有页面注入内容、注册新的导航页面、注册创作中心工具。
/// 需要 <see cref="PluginPermissionZones.Widget"/> 权限。
/// 所有工厂每次进入页面都会被调用一次，必须返回新建的节点树（不要复用可变节点）。
/// </summary>
public interface IPages
{
    /// <summary>
    /// 往已有页面注入内容。<paramref name="pageId"/> 如 <c>"home"</c> / <c>"download"</c> / <c>"settings"</c>，
    /// 传 <c>"*"</c> 表示所有页面；<paramref name="order"/> 越小越靠前。返回的句柄可撤销注册。
    /// </summary>
    IDisposable Inject(string pageId, PageSlot slot, Func<UiNode> content, int order = 0);

    /// <summary>在开始菜单注册一个新页面；<paramref name="isTool"/> 为 true 时进入工具区；icon 可为 null。</summary>
    IDisposable Register(string name, Func<UiNode> content, UiNode? icon = null, bool isTool = false);

    /// <summary>往创作中心工具侧栏注册一个工具页；id 建议带插件前缀，iconKind 用 <see cref="IIcons.Exists"/> 校验。</summary>
    IDisposable RegisterTool(string id, string title, string description, string iconKind, Func<UiNode> content);
}

/// <summary>小组件尺寸断点：宿主按小组件占用的网格宽度决定用哪一档布局。</summary>
public enum WidgetBreakpoint
{
    /// <summary>窄：只放得下标题和一两行核心内容。</summary>
    Small = 0,

    /// <summary>中：默认档，标题 + 内容 + 少量操作。</summary>
    Medium = 1,

    /// <summary>宽：可以并排放图表、按钮行等。</summary>
    Large = 2,
}

/// <summary>响应式小组件的构建上下文：宿主在每次重建时传入当前尺寸与断点。</summary>
/// <param name="Width">当前宽度（网格格数）。</param>
/// <param name="Height">当前高度（网格格数）。</param>
/// <param name="Breakpoint">宿主判定出的尺寸断点。</param>
public readonly record struct WidgetLayoutContext(int Width, int Height, WidgetBreakpoint Breakpoint);

/// <summary>桌面小组件。需要 <see cref="PluginPermissionZones.Widget"/> 权限。</summary>
public interface IWidgets
{
    /// <summary>注册一个静态内容的小组件；<paramref name="id"/> 会在所有组件相关调用里用于定位，返回的句柄可撤销。</summary>
    IDisposable Add(string id, UiNode content);

    /// <summary>
    /// 注册响应式小组件：玩家调整尺寸时宿主按新断点重新构建内容，而不是拉伸旧布局。
    /// 工厂可能被调用多次，必须是纯函数（不要在里面做一次性副作用）。
    /// </summary>
    IDisposable AddResponsive(string id, Func<WidgetLayoutContext, UiNode> content);

    /// <summary>替换已注册小组件的内容（响应式小组件替换后会变成静态内容）。</summary>
    void Edit(string id, UiNode content);

    /// <summary>修改小组件标题。</summary>
    void SetTitle(string id, string title);
}

/// <summary>启动器任务栏右侧的图标（版本选择框左侧）。需要 widget 权限。</summary>
public interface ITaskbar
{
    /// <summary>添加任务栏图标；id 自动加插件前缀。返回的句柄可撤销。</summary>
    IDisposable Add(string id, UiNode icon, Action onClick);

    /// <summary>跳转到内置页面（如 "home" / "download"）或插件自己注册的页面。</summary>
    void NavigateTo(string pageId);
}

/// <summary>系统托盘常驻：追加托盘菜单项、发托盘通知。</summary>
public interface ITray
{
    /// <summary>在托盘菜单「退出」之前插入一项（widget 权限）。返回的句柄可撤销。</summary>
    IDisposable AddMenuItem(string label, Action onClick);

    /// <summary>发一条托盘气泡通知（notify 权限）；平台不支持时回退为启动器 Toast。</summary>
    void Notify(string title, string message);
}

/// <summary>壁纸接管：接管后启动器自带壁纸停用，同时只有一个插件生效（widget 权限）。</summary>
public interface IWallpaper
{
    /// <summary>用声明式节点树接管背景层；返回的句柄可恢复启动器自带壁纸。</summary>
    IDisposable TakeOver(UiNode content);
}

/// <summary>axaml 样式合入全局（widget 权限）；解析与加载都在宿主侧完成，根节点必须是 &lt;Styles&gt;。</summary>
public interface IStyles
{
    /// <summary>加载一段 axaml 文本。</summary>
    IDisposable Add(string xaml);

    /// <summary>加载插件目录下的散装 axaml（相对路径），只允许插件自己目录内的文件。</summary>
    IDisposable AddFile(string relativePath);

    /// <summary>加载已打进 DLL 的 axaml 资源流（AvaloniaResource / EmbeddedResource）。</summary>
    IDisposable Add(Stream xamlStream);
}

/// <summary>主题读取：当前主题色与明暗模式。</summary>
public interface ITheme
{
    /// <summary>当前主题色 <c>#RRGGBB</c>，如 <c>#2F88FF</c>。</summary>
    string AccentHex { get; }

    /// <summary>"dark" / "light"。</summary>
    string Mode { get; }

    bool IsLight { get; }

    /// <summary>玩家切换主题 / 主题色时触发；插件停用或卸载时宿主自动退订。</summary>
    event Action Changed;
}
