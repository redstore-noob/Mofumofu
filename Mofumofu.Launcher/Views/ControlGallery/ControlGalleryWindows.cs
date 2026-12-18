using System;
using Avalonia;
using Avalonia.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;

namespace Mofumofu.Launcher.Views.ControlGallery;

/// <summary>调试页的两个控件展示窗口：NekoUI 与 OreUI 各一扇，样式互相隔离。</summary>
public static class ControlGalleryWindows
{
    private static WeakReference<NekoWindow>? _nekoWindow;
    private static WeakReference<NekoWindow>? _oreWindow;

    public static NekoWindow CreateNekoGalleryWindow(bool light)
    {
        var window = new NekoWindow
        {
            Title = "NekoUI 控件展示",
            Width = 1080,
            Height = 780,
            MinWidth = 760,
            MinHeight = 520,
        };
        // 必须先装好窗口级样式再挂内容：控件挂到逻辑树时会立刻解析并缓存隐式 ControlTheme，
        // 顺序反了会拿到当前全局界面风格的控件主题。
        ControlGalleryThemeScope.ApplyNeko(window, light);
        window.Content = new NekoGalleryView();
        if (window.Content is NekoGalleryView nekoView) nekoView.ApplyThemeLabel(light);
        return window;
    }

    public static NekoWindow CreateOreGalleryWindow(bool light)
    {
        var window = new NekoWindow
        {
            Title = "OreUI 控件展示",
            Width = 1080,
            Height = 780,
            MinWidth = 760,
            MinHeight = 520,
        };
        ControlGalleryThemeScope.ApplyOre(window, light);
        window.Content = new OreGalleryView();
        if (window.Content is OreGalleryView oreView) oreView.ApplyThemeLabel(light);
        return window;
    }

    public static Window OpenNeko(Visual? context)
    {
        Window? owner = TopLevel.GetTopLevel(context) as Window;
        if (TryActivate(ref _nekoWindow)) return Existing(_nekoWindow);
        NekoWindow window = CreateNekoGalleryWindow(ThemeManager.IsLight);
        window.WindowStartupLocation = owner is null
            ? WindowStartupLocation.CenterScreen
            : WindowStartupLocation.CenterOwner;
        if (owner is not null && owner.IsVisible) window.Show(owner);
        else window.Show();
        _nekoWindow = new WeakReference<NekoWindow>(window);
        return window;
    }

    public static Window OpenOre(Visual? context)
    {
        Window? owner = TopLevel.GetTopLevel(context) as Window;
        if (TryActivate(ref _oreWindow)) return Existing(_oreWindow);
        NekoWindow window = CreateOreGalleryWindow(ThemeManager.IsLight);
        window.WindowStartupLocation = owner is null
            ? WindowStartupLocation.CenterScreen
            : WindowStartupLocation.CenterOwner;
        if (owner is not null && owner.IsVisible) window.Show(owner);
        else window.Show();
        _oreWindow = new WeakReference<NekoWindow>(window);
        return window;
    }

    private static bool TryActivate(ref WeakReference<NekoWindow>? reference)
    {
        if (reference is null || !reference.TryGetTarget(out NekoWindow? window)) return false;
        if (!window.IsVisible) return false;
        window.Activate();
        return true;
    }

    private static Window Existing(WeakReference<NekoWindow>? reference)
    {
        if (reference is not null && reference.TryGetTarget(out NekoWindow? window)) return window;
        throw new InvalidOperationException("控件展示窗口已经关闭。");
    }
}
