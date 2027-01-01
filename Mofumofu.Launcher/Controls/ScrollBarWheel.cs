using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Layout;
using Avalonia.Media;

namespace Mofumofu.Launcher.Controls;

/// <summary>横向轨道支持普通鼠标滚轮，沿用内容呈现器的滚动步长和边界处理。</summary>
public sealed class ScrollBarWheel : AvaloniaObject
{
    public static readonly AttachedProperty<bool> ForwardToContentProperty =
        AvaloniaProperty.RegisterAttached<ScrollBarWheel, ScrollBar, bool>("ForwardToContent");

    static ScrollBarWheel()
    {
        ForwardToContentProperty.Changed.AddClassHandler<ScrollBar>((bar, change) =>
        {
            if (change.GetNewValue<bool>())
                bar.AddHandler(InputElement.PointerWheelChangedEvent, OnWheel, RoutingStrategies.Tunnel);
            else
                bar.RemoveHandler(InputElement.PointerWheelChangedEvent, OnWheel);
        });
    }

    public static bool GetForwardToContent(ScrollBar bar) => bar.GetValue(ForwardToContentProperty);
    public static void SetForwardToContent(ScrollBar bar, bool value) => bar.SetValue(ForwardToContentProperty, value);

    private static void OnWheel(object? sender, PointerWheelEventArgs e)
    {
        if (sender is not ScrollBar { Orientation: Orientation.Horizontal, TemplatedParent: ScrollViewer viewer } bar ||
            e.Delta.X != 0 || e.Delta.Y == 0 || viewer.Presenter is not { } presenter) return;

        double movement = viewer.FlowDirection == FlowDirection.RightToLeft ? e.Delta.Y : -e.Delta.Y;
        if (movement > 0 ? bar.Value >= bar.Maximum : bar.Value <= bar.Minimum) return;

        // 在 ScrollBar 转发原始方向之前，把纵向滚轮转换为横向输入。
        e.Handled = true;
        presenter.RaiseEvent(new PointerWheelEventArgs(presenter, e.Pointer, viewer, e.GetPosition(viewer),
            e.Timestamp, e.Properties, e.KeyModifiers, new Vector(e.Delta.Y, 0)));
    }
}
