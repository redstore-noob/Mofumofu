using System;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;

namespace NekoUI.Controls;

public class NekoWindow : Window
{
    public static readonly StyledProperty<IImage?> TitleIconProperty =
        AvaloniaProperty.Register<NekoWindow, IImage?>(nameof(TitleIcon));

    public IImage? TitleIcon
    {
        get => GetValue(TitleIconProperty);
        set => SetValue(TitleIconProperty, value);
    }

    public static readonly StyledProperty<object?> TitleBarExtraProperty =
        AvaloniaProperty.Register<NekoWindow, object?>(nameof(TitleBarExtra));

    public object? TitleBarExtra
    {
        get => GetValue(TitleBarExtraProperty);
        set => SetValue(TitleBarExtraProperty, value);
    }

    private IconParkIcon? _maximizeIcon;

    // Window 基类把样式键固定为 typeof(Window)，不覆盖就会落到 Material 的 Window 主题上
    protected override Type StyleKeyOverride => typeof(NekoWindow);

    public NekoWindow()
    {
        WindowDecorations = WindowDecorations.BorderOnly;
        ExtendClientAreaToDecorationsHint = true;
        ExtendClientAreaTitleBarHeightHint = -1;
    }

    protected override void OnApplyTemplate(TemplateAppliedEventArgs e)
    {
        base.OnApplyTemplate(e);

        _maximizeIcon = e.NameScope.Find<IconParkIcon>("PART_MaximizeIcon");

        if (e.NameScope.Find<Button>("PART_MinimizeButton") is { } minimize)
            minimize.Click += (_, _) => WindowState = WindowState.Minimized;
        if (e.NameScope.Find<Button>("PART_MaximizeButton") is { } maximize)
            maximize.Click += (_, _) => ToggleMaximize();
        if (e.NameScope.Find<Button>("PART_CloseButton") is { } close)
            close.Click += (_, _) => Close();

        if (e.NameScope.Find<Border>("PART_TitleBar") is { } titleBar)
        {
            titleBar.AddHandler(PointerPressedEvent, OnTitleBarPressed, RoutingStrategies.Tunnel);
            titleBar.AddHandler(DoubleTappedEvent, OnTitleBarDoubleTapped);
        }

        foreach (var name in new[]
                 {
                     "PART_ResizeTop", "PART_ResizeBottom", "PART_ResizeLeft", "PART_ResizeRight",
                     "PART_ResizeTopLeft", "PART_ResizeTopRight", "PART_ResizeBottomLeft", "PART_ResizeBottomRight"
                 })
        {
            if (e.NameScope.Find<Border>(name) is { } grip)
                grip.AddHandler(PointerPressedEvent, OnResizePressed, RoutingStrategies.Tunnel);
        }

        this.GetObservable(WindowStateProperty).Subscribe(new Avalonia.Reactive.AnonymousObserver<WindowState>(_ => UpdateMaximizeIcon()));
        UpdateMaximizeIcon();
    }

    private void OnTitleBarPressed(object? sender, PointerPressedEventArgs e)
    {
        if (!e.GetCurrentPoint(this).Properties.IsLeftButtonPressed) return;
        if (IsButtonSource(e.Source)) return;

        if (WindowState == WindowState.Maximized)
            WindowState = WindowState.Normal;

        BeginMoveDrag(e);
    }

    private void OnTitleBarDoubleTapped(object? sender, TappedEventArgs e)
    {
        if (IsButtonSource(e.Source)) return;
        ToggleMaximize();
    }

    private static bool IsButtonSource(object? source) =>
        source is Avalonia.Visual visual &&
        (visual is Button || visual.FindAncestorOfType<Button>(true) is not null);

    private void ToggleMaximize()
    {
        if (!CanMaximize) return;
        WindowState = WindowState == WindowState.Maximized ? WindowState.Normal : WindowState.Maximized;
    }

    private void OnResizePressed(object? sender, PointerPressedEventArgs e)
    {
        if (WindowState == WindowState.Maximized) return;
        if (sender is Border { Tag: string tag } &&
            Enum.TryParse<WindowEdge>(tag, out var edge) &&
            CanResize &&
            e.GetCurrentPoint(this).Properties.IsLeftButtonPressed)
        {
            BeginResizeDrag(edge, e);
        }
    }

    private void UpdateMaximizeIcon()
    {
        if (_maximizeIcon is null) return;
        _maximizeIcon.Kind = WindowState == WindowState.Maximized ? "IconRestore" : "IconMaximize";
    }
}