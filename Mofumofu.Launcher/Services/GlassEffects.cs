using System;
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
    /// 对话框遮罩的 backdrop 模糊半径；卡片模糊默认 50，见 <see cref="NekoCard.BlurRadius"/>。
    /// </summary>
    public const double BlurRadius = 18;

    public static bool Enabled { get; private set; } = true;

    /// <summary>当前环境是否值得开背景模糊（壁纸可采样 + 用户开关打开）。</summary>
    public static bool BlurActive => IsActive();

    public static void SetEnabled(bool enabled)
    {
        Enabled = enabled;
        Refresh();
    }

    public static void Refresh()
    {
        if (Application.Current?.ApplicationLifetime is not IClassicDesktopStyleApplicationLifetime desktop)
        {
            return;
        }

        Window? window = desktop.MainWindow;
        if (window is null) return;

        ApplyToWindow(window);
        Dispatcher.UIThread.Post(() =>
        {
            if (desktop.MainWindow is { } current) ApplyToWindow(current);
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

    private static void ApplyToWindow(Window window)
    {
        var active = IsActive();

        foreach (var card in window.GetVisualDescendants().OfType<NekoCard>())
        {
            ApplyToCard(card, active);
        }
    }
}