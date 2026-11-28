using System;
using System.Collections.Generic;
using System.Runtime.CompilerServices;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Animation.Easings;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Media;
using Avalonia.VisualTree;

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
        }

        private static void OnIsDropDownOpenChanged(ComboBox combo, AvaloniaPropertyChangedEventArgs e)
        {
            if (!GetAnimateDropDown(combo)) return;

            Popup? popup = null;
            foreach (var descendant in combo.GetVisualDescendants())
            {
                if (descendant is Popup { Name: "PART_Popup" } candidate)
                {
                    popup = candidate;
                    break;
                }
            }
            if (popup is null) return;

            if (!WatchedPopups.TryGetValue(combo, out var watched) || !ReferenceEquals(watched, popup))
            {
                // 先解绑再恢复开关状态，最后才订阅 Closed，避免解绑瞬间的关闭事件反写 IsDropDownOpen 造成重入
                popup.ClearValue(Popup.IsOpenProperty);
                popup.IsOpen = combo.IsDropDownOpen;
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

        private static async Task AnimateDropDownAsync(ComboBox combo, Popup popup, Control card,
            bool open, int generation, double fromOpacity, double fromScale)
        {
            Easing easing = open ? new CircularEaseOut() : new CubicEaseIn();
            int duration = open ? 200 : 140;
            double toOpacity = open ? 1 : 0;
            double toScale = open ? 1 : 0.8;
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