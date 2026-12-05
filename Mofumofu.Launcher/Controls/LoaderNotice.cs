using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Mofumofu.Launcher.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 加载器相关的安装提示。NeoForge 的下载源近期在中国大陆被防火墙拦截，
/// 选中它安装时给出红字预警，免得用户装到一半失败却不知道原因。
/// </summary>
public static class LoaderNotice
{
    /// <summary>NeoForge 安装受阻的红字提示文案。</summary>
    public static string NeoForgeBlockedText => L.T(
        "Loader.Notice.NeoForgeBlocked",
        "近期 NeoForge 被中国大陆防火墙禁用，可能安装不成功");

    /// <summary>红字提示（弹窗里用，带一层淡红底）。</summary>
    public static Control NeoForgeBlocked()
    {
        return new TextBlock
        {
            Text = NeoForgeBlockedText,
            FontSize = 12,
            TextWrapping = TextWrapping.Wrap,
            Foreground = ThemeTokens.Brush("NekoDangerBrush"),
        };
    }
}
