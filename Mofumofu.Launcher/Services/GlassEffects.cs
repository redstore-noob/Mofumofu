using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services.Wallpaper;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Services;

public static class GlassEffects
{
    /// <summary>
    /// 全局毛玻璃强度（backdrop blur 半径）。设计规范默认 50，卡片 / 弹层 / 对话框遮罩统一用这一档。
    /// </summary>
    public const double BlurRadius = NekoGlass.DefaultBlurRadius;

    private const string GlassSurfaceClass = "neko-glass-surface";

    /// <summary>
    /// 这些背景令牌代表“面板级表面”。可视树里没套 NekoCard 的普通 Border
    /// （下载页卡片、设置分组、侧栏、弹层）也按同一套全局开关补上 backdrop blur。
    /// </summary>
    private static readonly string[] SurfaceBrushKeys =
    [
        "NekoCardBrush",
        "NekoCardSoftBrush",
        "NekoGlassBrush",
        "NekoDialogBrush",
        "NekoDrawerBrush",
        "NekoTitleBarBrush",
        "NekoStartBarBrush",
    ];

    public static bool Enabled { get; private set; } = true;

    /// <summary>当前环境是否值得开背景模糊（壁纸可采样 + 用户开关打开）。</summary>
    public static bool BlurActive => IsActive();

    public static void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        NekoGlass.Enabled = enabled;
        NekoGlass.BlurRadius = BlurRadius;
        Refresh();
    }

    public static void Refresh()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        if (desktop.MainWindow is null) return;

        // 覆盖所有打开的 NekoWindow：主窗口、首次启动向导、登录浏览窗口、NekoWindow 示例等，
        // 否则这些窗口里的卡片 / 底栏不会跟随全局毛玻璃开关。
        foreach (Window window in desktop.Windows)
            ApplyToWindow(window);

        Dispatcher.UIThread.Post(() =>
        {
            foreach (Window window in desktop.Windows)
                ApplyToWindow(window);
        }, DispatcherPriority.Loaded);
    }

    private static bool IsActive()
    {
        // 视频壁纸走独立窗口，主窗口内容采样不到，开玻璃只是白耗性能
        var hasBackdrop = !WallpaperService.Instance.IsEnabled
                          || WallpaperService.Instance.UsesInAppSurface;
        return Enabled && hasBackdrop;
    }

    /// <summary>
    /// 单张卡片套用当前毛玻璃状态。动态新建的卡片（如主页小组件）要在 Loaded 后调用。
    /// 底色写在卡片上，毛玻璃交给模板里的背景 Border，才能跟随圆角裁剪。
    /// </summary>
    public static void ApplyToCard(NekoCard card) => ApplyToCard(card, IsActive());

    private static void ApplyToCard(NekoCard card, bool active)
    {
        card.SetCurrentValue(Border.BackgroundProperty,
            ThemeTokens.Brush(active ? "NekoCardBrush" : "NekoCardSolidBrush"));
        card.SetCurrentValue(Border.BorderBrushProperty, ThemeTokens.Brush("NekoBorderBrush"));
        card.SetCurrentValue(NekoCard.BackgroundEffectProperty, CreateCardEffect(card, active));
    }

    private static BlurEffect? CreateCardEffect(NekoCard card, bool active)
    {
        if (!active || card.BlurRadius <= 0) return null;

        // 设计规范：卡片默认用 50 强度的原生 backdrop blur。
        return new BlurEffect { Radius = card.BlurRadius };
    }

    /// <summary>
    /// 给一张已有的半透明表面补上 backdrop blur，不改变它的底色。
    /// 用于普通 Border 卡片、开始菜单 / 拖放浮层、主页抽屉等非 NekoCard 面板。
    /// </summary>
    public static void ApplyToCardSurface(Border surface)
    {
        surface.BackdropEffect = IsActive() ? new BlurEffect { Radius = BlurRadius } : null;
    }

    /// <summary>
    /// 弹层类表面：模糊开启时换成更透的玻璃底，关闭时回到实色卡片底，
    /// 避免关掉模糊后 72% 透明底直接露出壁纸、文字看不清。
    /// </summary>
    public static void ApplyToGlassSurface(Border surface)
    {
        // 记下“这张表面需要在玻璃底 / 实色底之间切换”，全局刷新时才能一起翻转，
        // 不会因为只清了 BackdropEffect 却留下 72% 透明底而露壁纸。
        if (!surface.Classes.Contains(GlassSurfaceClass))
            surface.Classes.Add(GlassSurfaceClass);
        var active = IsActive();
        surface.BackdropEffect = active ? new BlurEffect { Radius = BlurRadius } : null;
        surface.Background = ThemeTokens.Brush(active ? "NekoGlassBrush" : "NekoCardSolidBrush");
    }

    private static void ApplyToWindow(Window window)
    {
        var active = IsActive();
        NekoGlass.Enabled = active;
        NekoGlass.BlurRadius = BlurRadius;

        foreach (var card in window.GetVisualDescendants().OfType<NekoCard>())
        {
            ApplyToCard(card, active);
        }

        // ComboBox / TextBox 的字段模糊层 + 已打开的下拉毛玻璃层，全部跟全局开关走。
        // 关掉的下拉不在视觉树里，由 ComboBoxAssist 在弹层打开时再套一次。
        foreach (var border in window.GetVisualDescendants().OfType<Border>())
        {
            if (border.Name is "PART_NekoBlur" or "PART_NekoDropBlur")
            {
                border.BackdropEffect = active ? new BlurEffect { Radius = BlurRadius } : null;
                if (border.Name == "PART_NekoDropBlur")
                {
                    // 关玻璃时换实色卡片底，别让 72% 透明底直接露壁纸
                    border.Background = ThemeTokens.Brush(active ? "NekoGlassBrush" : "NekoCardSolidBrush");
                }
                continue;
            }

            // NekoCard 模板自己的背景 Border 由卡片属性管理，不能重复覆盖。
            if (border.Name == "PART_BorderCard") continue;

            // 标记过的玻璃浮层：模糊开关同时切换底色，避免留半透明底。
            if (border.Classes.Contains(GlassSurfaceClass))
            {
                border.BackdropEffect = active ? new BlurEffect { Radius = BlurRadius } : null;
                border.Background = ThemeTokens.Brush(active ? "NekoGlassBrush" : "NekoCardSolidBrush");
                continue;
            }

            // 普通 Border 做的面板：按背景令牌识别，自动补齐毛玻璃。
            // 这些 Border 原来完全没接 NekoUI 的 blur，是本次修复的主要目标。
            if (IsCardSurface(border))
            {
                border.BackdropEffect = active ? new BlurEffect { Radius = BlurRadius } : null;
            }
        }
    }

    private static bool IsCardSurface(Border border)
    {
        IBrush? background = border.Background;
        if (background is null) return false;

        foreach (string key in SurfaceBrushKeys)
        {
            if (ReferenceEquals(background, ThemeTokens.Find(key))) return true;
        }

        return false;
    }
}
