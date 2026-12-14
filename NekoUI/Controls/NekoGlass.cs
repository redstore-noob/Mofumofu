using System;
using Avalonia.Media;

namespace NekoUI.Controls;

/// <summary>
/// 全局毛玻璃状态。宿主（启动器 GlassEffects）写入，NekoUI 控件读取，
/// 避免 NekoUI 反向依赖宿主工程。
/// </summary>
public static class NekoGlass
{
    /// <summary>
    /// 设计规范：毛玻璃默认强度 24，与 <see cref="NekoCard.BlurRadius"/> 默认值一致。
    /// </summary>
    /// <remarks>
    /// 原来是 50（sigma ≈ 14.9），改成 24（sigma ≈ 7.4）。原生 backdrop 是每个面板各自截一张
    /// 全分辨率快照再各自模糊，高斯模糊开销大致随 sigma 线性增长，这一条直接砍掉近一半；
    /// 玻璃感弱一点，但配合 72% 的 NekoGlassBrush / 95% 的 NekoCardBrush 基本看不出差别。
    /// </remarks>
    public const double DefaultBlurRadius = 24;

    public static bool Enabled { get; set; } = true;

    public static double BlurRadius { get; set; } = DefaultBlurRadius;

    /// <summary>
    /// 背景模糊的保留快照策略：背景只变化时更新对应脏区，而不是每次合成都重新采样整块表面。
    /// 该对象不可变，可安全复用；不会改变模糊半径、取景范围或最终画面。
    /// </summary>
    public static BackdropEffectCache RetainedCache { get; } = BackdropEffectCache.Parse("Retained")!;

    /// <summary>
    /// 卡片挂进 / 摘下视觉树。宿主（启动器）据此决定这张卡要不要走预模糊底图，
    /// 而不是每次翻页都全量扫一遍整棵树。
    /// </summary>
    public static event Action<NekoCard>? CardAttached;

    public static event Action<NekoCard>? CardDetached;

    public static void NotifyCardAttached(NekoCard card) => CardAttached?.Invoke(card);

    public static void NotifyCardDetached(NekoCard card) => CardDetached?.Invoke(card);

    public static BlurEffect? CreateEffect() => CreateEffect(BlurRadius);

    /// <summary>
    /// 按指定半径创建毛玻璃效果；全局关闭或半径非正时返回 null。
    /// 动态创建的卡片 / 面板也走这里，避免在关闭毛玻璃后新建的控件仍自带模糊。
    /// </summary>
    public static BlurEffect? CreateEffect(double radius) =>
        Enabled && radius > 0 ? new BlurEffect { Radius = radius } : null;
}
