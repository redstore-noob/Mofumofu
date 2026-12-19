namespace Mofumofu.ExtensionAPI.UI;

/// <summary>
/// 加载 axaml，覆盖启动器原本的主题。解析与加载都在宿主侧完成。
/// </summary>
/// <remarks>
/// 需要 <see cref="PluginPermissionZones.Widget"/> 权限。多个插件的样式会互相覆盖，
/// 资源键请加插件 Id 前缀（如 MyPlugin.BackgroundBrush）；插件停用 / 卸载时宿主撤销本次样式。
/// </remarks>
public interface IStyleLoad
{
    /// <summary>
    /// 读已打进 DLL 的 axaml 资源流（AvaloniaResource / EmbeddedResource），适合正式发布的插件；
    /// 加载失败抛异常，只影响本次调用，不影响宿主与其他插件。
    /// </summary>
    IDisposable StyleEdit(Stream xamlStream);

    /// <summary>读插件目录下的散装 axaml（相对路径），适合开发调试期随改随看。</summary>
    IDisposable StyleEdit(string xamlPath);

    /// <summary>直接传一段 axaml 文本（根节点应为 Styles）。</summary>
    IDisposable StyleEditXaml(string xaml);
}
