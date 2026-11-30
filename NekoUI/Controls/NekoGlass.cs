using Avalonia.Media;

namespace NekoUI.Controls;

/// <summary>
/// 全局毛玻璃状态。宿主（启动器 GlassEffects）写入，NekoUI 控件读取，
/// 避免 NekoUI 反向依赖宿主工程。
/// </summary>
public static class NekoGlass
{
    /// <summary>
    /// 设计规范：毛玻璃默认强度 50，与 <see cref="NekoCard.BlurRadius"/> 默认值一致。
    /// </summary>
    public const double DefaultBlurRadius = 50;

    public static bool Enabled { get; set; } = true;

    public static double BlurRadius { get; set; } = DefaultBlurRadius;

    public static BlurEffect? CreateEffect() => CreateEffect(BlurRadius);

    /// <summary>
    /// 按指定半径创建毛玻璃效果；全局关闭或半径非正时返回 null。
    /// 动态创建的卡片 / 面板也走这里，避免在关闭毛玻璃后新建的控件仍自带模糊。
    /// </summary>
    public static BlurEffect? CreateEffect(double radius) =>
        Enabled && radius > 0 ? new BlurEffect { Radius = radius } : null;
}
