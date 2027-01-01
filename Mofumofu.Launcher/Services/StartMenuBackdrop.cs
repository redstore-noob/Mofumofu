using System;
using Avalonia.Controls;
using Avalonia.Media;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Services;

/// <summary>全屏开始菜单（启动台）背景遮罩的呈现方式。</summary>
public enum StartMenuBackdropMode
{
    /// <summary>用户关闭了遮罩：不铺底板，背景原样透出。</summary>
    Disabled,

    /// <summary>毛玻璃可用：铺半透明玻璃底，并对底板背后的背景做高斯模糊。</summary>
    Glass,

    /// <summary>毛玻璃不可用：铺深色（黑）/ 浅色（白）半透明遮罩，罩住一部分背景。</summary>
    Scrim,
}

/// <summary>
/// 求解全屏开始菜单背景遮罩所需的环境快照。全部是纯值，方便脱离窗口做确定性测试。
/// </summary>
public readonly record struct StartMenuBackdropContext(
    bool MaskEnabled,
    bool PanelBlurEnabled,
    bool GlassEffectsEnabled,
    bool IsOreUi,
    bool IsLight,
    bool WallpaperEnabled,
    bool WallpaperUsesInAppSurface);

/// <summary>求解结果：选择哪种遮罩、玻璃底用哪个主题令牌、底色覆盖强度多少、是否套模糊。</summary>
public readonly record struct StartMenuBackdropDecision(
    StartMenuBackdropMode Mode,
    bool IsLight,
    string BrushKey,
    double TintOpacity,
    bool ApplyBlur,
    double BlurRadius);

/// <summary>
/// 全屏开始菜单（Launchpad）的默认背景遮罩。
///
/// 规则与 <see cref="GlassEffects"/> 的「当前毛玻璃是否真的生效」保持一致：
/// - 用户把遮罩开关关掉 → <see cref="StartMenuBackdropMode.Disabled"/>，完全透出背景；
/// - 否则，NekoUI 下打开面板毛玻璃、且背景可被主窗口采样（无壁纸，或壁纸画在应用内）→ 玻璃底 + 背景模糊；
/// - 其余情况（OreUI 官方风格没有毛玻璃、面板毛玻璃关闭、视频壁纸画在独立窗口采样不到）→
///   深色主题叠黑色、浅色主题叠白色的半透明遮罩，罩住一部分背景而不是全遮死。
///
/// 玻璃底色取当前主题的 <c>NekoGlassBrush</c>（NekoUI 深 / 浅主题都自带约 72% alpha，透出背后的模糊背景）。
/// 黑白遮罩不取 <c>NekoBackdropDimBrush</c>：OreUI 的浅色主题把它定成了实黑（给壁纸压暗用），
/// 照搬会在浅色无毛玻璃时得到黑遮罩，所以这里直接按深浅主题取白 / 黑，再乘覆盖强度。
/// </summary>
public static class StartMenuBackdrop
{
    /// <summary>玻璃底用的主题令牌（NekoUI 下自带约 72% 底色，透出背后的模糊背景）。</summary>
    public const string GlassBrushKey = "NekoGlassBrush";

    /// <summary>深色主题下黑色遮罩的不透明度：压暗背景但仍能看出底下是壁纸 / 渐变。</summary>
    public const double DarkScrimOpacity = 0.46;

    /// <summary>浅色主题下白色遮罩的不透明度：提亮并压住背景，同时保留背景层次。</summary>
    public const double LightScrimOpacity = 0.55;

    /// <summary>玻璃底色板的透明度：令牌本身已带 alpha，这里按 100% 叠加，不再二次衰减。</summary>
    public const double GlassTintOpacity = 1.0;

    /// <summary>与全局毛玻璃一致的模糊半径（NekoGlass.DefaultBlurRadius）。</summary>
    public const double BlurRadius = GlassEffects.BlurRadius;

    /// <summary>
    /// 毛玻璃此刻是否真的可用。逐条对应 <see cref="GlassEffects"/>：
    /// OreUI 强关；面板毛玻璃开关 + 全局玻璃开关都要开；壁纸启用时只有画在应用内的图片 / 轮播才可采样，
    /// 画在独立窗口的视频壁纸无法采样，按不可用处理（退回遮罩）。
    /// </summary>
    public static bool IsGlassAvailable(StartMenuBackdropContext context) =>
        !context.IsOreUi
        && context.PanelBlurEnabled
        && context.GlassEffectsEnabled
        && (!context.WallpaperEnabled || context.WallpaperUsesInAppSurface);

    public static double ScrimOpacityFor(bool isLight) => isLight ? LightScrimOpacity : DarkScrimOpacity;

    /// <summary>纯函数求解：默认开启遮罩；有毛玻璃用玻璃，没有毛玻璃用白 / 黑半透明遮罩。</summary>
    public static StartMenuBackdropDecision Resolve(StartMenuBackdropContext context)
    {
        if (!context.MaskEnabled)
            return new StartMenuBackdropDecision(
                StartMenuBackdropMode.Disabled, context.IsLight, string.Empty, 0, false, 0);

        if (IsGlassAvailable(context))
            return new StartMenuBackdropDecision(
                StartMenuBackdropMode.Glass, context.IsLight, GlassBrushKey, GlassTintOpacity, true, BlurRadius);

        return new StartMenuBackdropDecision(
            StartMenuBackdropMode.Scrim, context.IsLight, string.Empty,
            ScrimOpacityFor(context.IsLight), false, 0);
    }

    /// <summary>读取当前设置与环境后求解；启动台打开时、以及打开期间主题 / 壁纸变化时调用。</summary>
    public static StartMenuBackdropDecision ResolveCurrent()
    {
        WallpaperService wallpaper = WallpaperService.Instance;
        return Resolve(new StartMenuBackdropContext(
            MaskEnabled: LocalSettings.Current.StartMenuFullscreenMask,
            // 游戏会话挂起毛玻璃时同样按不可用处理，退回黑白半透明遮罩。
            PanelBlurEnabled: LocalSettings.Current.PanelBlur && !GlassEffects.SessionSuspended,
            GlassEffectsEnabled: GlassEffects.Enabled,
            IsOreUi: ThemeManager.IsOreUI,
            IsLight: ThemeManager.IsLight,
            WallpaperEnabled: wallpaper.IsEnabled,
            WallpaperUsesInAppSurface: wallpaper.UsesInAppSurface));
    }

    /// <summary>
    /// 把底色按不透明度合成为带 alpha 的颜色。黑 / 白底本身是实色，覆盖强度只由这里的 alpha 控制，
    /// 这样遮罩层的 Opacity 可以留给入场 / 退场淡入淡出（0 → 1），不会被底色透明度打架。
    /// </summary>
    public static Color WithOpacity(Color baseColor, double opacity)
    {
        byte alpha = (byte)Math.Clamp(Math.Round(opacity * 255.0, MidpointRounding.AwayFromZero), 0, 255);
        return Color.FromArgb(alpha, baseColor.R, baseColor.G, baseColor.B);
    }

    /// <summary>黑 / 白遮罩的实色底：深色主题取黑、浅色主题取白（不随强调色或 OreUI 的压暗令牌变化）。</summary>
    public static Color ResolveScrimBaseColor(bool isLight) => isLight ? Colors.White : Colors.Black;

    /// <summary>按主题取黑 / 白遮罩最终叠加的颜色（带覆盖强度 alpha）：深色黑 46% / 浅色白 55%。</summary>
    public static Color ResolveScrimColor(bool isLight) =>
        WithOpacity(ResolveScrimBaseColor(isLight), ScrimOpacityFor(isLight));

    /// <summary>玻璃底颜色取当前主题的 NekoGlassBrush（自带约 72% alpha）；令牌缺失时按深浅主题兜底。</summary>
    public static Color ResolveGlassColor()
    {
        Color color = ThemeTokens.Color(GlassBrushKey);
        if (color.A != 0) return color;
        return ThemeManager.IsLight
            ? Color.FromArgb(0xB8, 0xFF, 0xFF, 0xFF)
            : Color.FromArgb(0xB8, 0x26, 0x1E, 0x19);
    }

    /// <summary>
    /// 把求解结果写到启动台遮罩层：玻璃模式铺带模糊的玻璃底（Retained 缓存，背景静止时不反复重算）；
    /// 遮罩模式铺带 alpha 的黑 / 白底并清掉模糊；关闭时一并清空。
    /// </summary>
    public static void Apply(Border layer, StartMenuBackdropDecision decision)
    {
        ArgumentNullException.ThrowIfNull(layer);

        switch (decision.Mode)
        {
            case StartMenuBackdropMode.Glass:
                layer.Background = new SolidColorBrush(ResolveGlassColor());
                layer.BackdropEffectCache = NekoGlass.RetainedCache;
                layer.BackdropEffect = decision.ApplyBlur
                    ? new BlurEffect { Radius = decision.BlurRadius > 0 ? decision.BlurRadius : BlurRadius }
                    : null;
                break;

            case StartMenuBackdropMode.Scrim:
                layer.Background = new SolidColorBrush(WithOpacity(ResolveScrimBaseColor(decision.IsLight), decision.TintOpacity));
                layer.BackdropEffect = null;
                layer.BackdropEffectCache = null;
                break;

            default:
                Clear(layer);
                break;
        }
    }

    /// <summary>收起启动台后清掉底色与模糊，避免隐藏层继续持有背景快照。</summary>
    public static void Clear(Border layer)
    {
        if (layer is null) return;
        layer.BackdropEffect = null;
        layer.BackdropEffectCache = null;
        layer.Background = null;
    }
}
