using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Controls.Primitives.PopupPositioning;

namespace NekoUI.Assists
{
    /// <summary>
    ///     Contains attached properties for <code>SplitButton</code>.
    /// </summary>
    public static class SplitButtonAssist
    {
        /// <summary>
        ///     弹出层的停靠方向。
        ///     <see cref="MenuFlyout.Placement" /> 是 flyout 实例自己的属性（Popup.PlacementProperty 的 AddOwner），
        ///     在 SplitButton 的样式里写 setter 只会把值存到按钮身上，flyout 读不到；
        ///     这里用附加属性把值转发给 <see cref="SplitButton.Flyout" />。
        ///     保持默认 null 时不改动 flyout 自己的设置。
        /// </summary>
        public static readonly AttachedProperty<PlacementMode?> FlyoutPlacementProperty =
            AvaloniaProperty.RegisterAttached<SplitButton, PlacementMode?>(
                "FlyoutPlacement", typeof(SplitButtonAssist), null, true);

        public static PlacementMode? GetFlyoutPlacement(AvaloniaObject element) =>
            element.GetValue(FlyoutPlacementProperty);

        public static void SetFlyoutPlacement(AvaloniaObject element, PlacementMode? value) =>
            element.SetValue(FlyoutPlacementProperty, value);

        static SplitButtonAssist() {
            FlyoutPlacementProperty.Changed.AddClassHandler<SplitButton>((button, _) => Apply(button));
            SplitButton.FlyoutProperty.Changed.AddClassHandler<SplitButton>((button, _) => Apply(button));
        }

        private static void Apply(SplitButton button) {
            if (GetFlyoutPlacement(button) is { } placement && button.Flyout is PopupFlyoutBase flyout)
                flyout.Placement = placement;
        }
    }
}
