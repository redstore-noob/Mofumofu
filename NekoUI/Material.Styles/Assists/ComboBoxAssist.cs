using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Input;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.VisualTree;
using NekoUI.Controls;

namespace Material.Styles.Assists
{
    public static class ComboBoxAssist
    {
        public static readonly AvaloniaProperty<string?> LabelProperty =
            AvaloniaProperty.RegisterAttached<ComboBox, string?>(
                "Label", typeof(ComboBox));

        public static void SetLabel(AvaloniaObject element, string value) =>
            element.SetValue(LabelProperty, value);

        public static string? GetLabel(AvaloniaObject element) =>
            element.GetValue<string?>(LabelProperty);

        // Neko mod: 上游 ComboBox 下拉直开直关。接管 Popup.IsOpen 后用代码循环做展开/收起动画，
        // 避开 Avalonia style animation 在重复 attach 时冻结的问题。
        public static readonly AvaloniaProperty<bool> AnimateDropDownProperty =
            AvaloniaProperty.RegisterAttached<ComboBox, bool>(
                "AnimateDropDown", typeof(ComboBoxAssist), false, true);

        public static void SetAnimateDropDown(AvaloniaObject element, bool value) =>
            element.SetValue(AnimateDropDownProperty, value);

        public static bool GetAnimateDropDown(AvaloniaObject element) =>
            element.GetValue<bool>(AnimateDropDownProperty);

        private static readonly ConditionalWeakTable<ComboBox, Popup> WatchedPopups = new();
        private static readonly ConditionalWeakTable<ComboBox, int[]> Generation = new();

        static ComboBoxAssist()
        {
            ComboBox.IsDropDownOpenProperty.Changed.AddClassHandler<ComboBox>(OnIsDropDownOpenChanged);

            // Neko mod: 下拉项在逻辑树上挂在 ComboBox 下面，GotFocus / RequestBringIntoView 会顺着逻辑链
            // 冒泡到外层页面的 ScrollViewer。下拉走 OverlayLayer 后和页面同属一个视觉根，外层 ScrollViewer
            // 会把下拉项当成自己的内容去滚——点开下拉时页面莫名跳动。在 ComboBox 这层截断。
            InputElement.GotFocusEvent.AddClassHandler<ComboBox>(
                (combo, e) => StopRoutingFromDropDown(combo, e, e.Source));
            Control.RequestBringIntoViewEvent.AddClassHandler<ComboBox>(
                (combo, e) => StopRoutingFromDropDown(combo, e, e.TargetObject));
        }

        private static void StopRoutingFromDropDown(ComboBox combo, RoutedEventArgs e, object? origin)
        {
            if (origin is Visual visual && FindPopup(combo)?.IsInsidePopup(visual) == true)
                e.Handled = true;
        }

        private static Popup? FindPopup(ComboBox combo)
        {
            foreach (var descendant in combo.GetVisualDescendants())
            {
                if (descendant is Popup { Name: "PART_Popup" } candidate)
                    return candidate;
            }
            return null;
        }

        private static readonly ConditionalWeakTable<ComboBox, TopLevel> OutsideClickRoots = new();

        /// <summary>在顶层用隧道路由拦下「点在 ComboBox 和下拉卡之外」的按下，带动画地收起。</summary>
        private static void HookOutsideClick(ComboBox combo)
        {
            if (OutsideClickRoots.TryGetValue(combo, out _)) return;

            TopLevel? top = TopLevel.GetTopLevel(combo);
            if (top is null) return;

            var weak = new WeakReference<ComboBox>(combo);
            top.AddHandler(InputElement.PointerPressedEvent, (_, e) =>
            {
                if (!weak.TryGetTarget(out var owner) || !owner.IsDropDownOpen) return;
                if (e.Source is Visual source
                    && (IsInside(source, owner) || IsInsidePopup(source, owner))) return;
                owner.IsDropDownOpen = false;
            }, RoutingStrategies.Tunnel, handledEventsToo: true);
            OutsideClickRoots.AddOrUpdate(combo, top);
        }

        private static bool IsInside(Visual source, Visual root)
        {
            foreach (var ancestor in source.GetVisualAncestors())
            {
                if (ReferenceEquals(ancestor, root)) return true;
            }
            return false;
        }

        private static bool IsInsidePopup(Visual source, ComboBox combo)
        {
            return FindPopup(combo)?.Child is Control card && IsInside(source, card);
        }

        private static void OnIsDropDownOpenChanged(ComboBox combo, AvaloniaPropertyChangedEventArgs e)
        {
            ApplyDropGlass(combo);

            if (!GetAnimateDropDown(combo)) return;

            Popup? popup = FindPopup(combo);
            if (popup is null) return;

            if (!WatchedPopups.TryGetValue(combo, out var watched) || !ReferenceEquals(watched, popup))
            {
                // 先解绑再恢复开关状态，最后才订阅 Closed，避免解绑瞬间的关闭事件反写 IsDropDownOpen 造成重入
                popup.ClearValue(Popup.IsOpenProperty);
                popup.IsOpen = combo.IsDropDownOpen;
                // Neko mod: 自带的 light-dismiss 会把 IsOpen 直接置 false，点外面关闭时没有收起动画。
                // 关掉它，改由我们在顶层拦 PointerPressed，统一走 IsDropDownOpen 这条带动画的路
                popup.IsLightDismissEnabled = false;
                HookOutsideClick(combo);
                popup.Closed += (_, _) =>
                {
                    if (combo.IsDropDownOpen) combo.IsDropDownOpen = false;
                };
                WatchedPopups.AddOrUpdate(combo, popup);
            }

            var generation = Generation.TryGetValue(combo, out var slot) ? slot : new int[1];
            Generation.AddOrUpdate(combo, generation);
            generation[0]++;
            int current = generation[0];

            bool open = e.GetNewValue<bool>();
            var card = popup.Child as Control;
            if (card is null)
            {
                popup.IsOpen = open;
                return;
            }

            if (!open && !popup.IsOpen)
            {
                card.Opacity = 1;
                card.RenderTransform = null;
                return;
            }

            card.RenderTransformOrigin = new RelativePoint(0.5, 0, RelativeUnit.Relative);
            double currentScale = (card.RenderTransform as ScaleTransform)?.ScaleY ?? 1;
            double fromOpacity = open ? (card.Opacity < 0.999 ? card.Opacity : 0) : card.Opacity;
            double fromScale = open ? (currentScale < 0.999 ? currentScale : 0.72) : currentScale;
            card.Opacity = fromOpacity;
            card.RenderTransform = new ScaleTransform(1, fromScale);
            if (open) popup.IsOpen = true;
            _ = AnimateDropDownAsync(combo, popup, card, open, current, fromOpacity, fromScale);
        }

        /// <summary>
        /// 下拉打开时把全局毛玻璃（NekoGlass / GlassEffects）套到 PART_NekoDropBlur 上。
        /// 关着的下拉不在窗口视觉树里，GlassEffects.Refresh 扫不到，必须在打开这一刻补。
        /// </summary>
        private static void ApplyDropGlass(ComboBox combo)
        {
            if (FindPopup(combo)?.Child is not { } child) return;

            Border? blur = null;
            foreach (var d in child.GetVisualDescendants())
            {
                if (d is Border { Name: "PART_NekoDropBlur" } b)
                {
                    blur = b;
                    break;
                }
            }
            if (blur is null) return;

            blur.BackdropEffect = NekoGlass.CreateEffect();
            var key = NekoGlass.Enabled ? "NekoGlassBrush" : "NekoCardSolidBrush";
            if (Application.Current is { } app && app.TryFindResource(key, out var resource) && resource is IBrush brush)
                blur.Background = brush;
        }

        private static async Task AnimateDropDownAsync(ComboBox combo, Popup popup, Control card,
            bool open, int generation, double fromOpacity, double fromScale)
        {
            Easing easing = open ? new CircularEaseOut() : new CubicEaseIn();
            int duration = open ? 200 : 170;
            double toOpacity = open ? 1 : 0;
            double toScale = open ? 1 : 0.78;
            var startedAt = System.Diagnostics.Stopwatch.GetTimestamp();
            try
            {
                card.Opacity = fromOpacity;
                card.RenderTransform = new ScaleTransform(1, fromScale);
                while (true)
                {
                    await Task.Delay(15);
                    if (!Generation.TryGetValue(combo, out var slot) || slot[0] != generation) return;

                    double progress = System.Diagnostics.Stopwatch.GetElapsedTime(startedAt).TotalMilliseconds / duration;
                    if (progress >= 1) break;

                    double eased = easing.Ease(progress);
                    card.Opacity = fromOpacity + (toOpacity - fromOpacity) * eased;
                    card.RenderTransform = new ScaleTransform(1, fromScale + (toScale - fromScale) * eased);
                }
            }
            catch (Exception exception)
            {
                System.Diagnostics.Debug.WriteLine("[material-combobox] dropdown animation: " + exception.Message);
            }
            finally
            {
                if (Generation.TryGetValue(combo, out var tail) && tail[0] == generation)
                {
                    card.Opacity = toOpacity;
                    // 落定后摘掉 transform：常驻 ScaleTransform 会让文字走离屏 LCD 子像素渲染，暗底上出现彩边
                    card.RenderTransform = open ? null : new ScaleTransform(1, toScale);
                    if (!open) popup.IsOpen = false;
                }
            }
        }
    }
}
