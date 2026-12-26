using System;
using System.Collections.Generic;
using System.Globalization;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Presenters;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Media;
using Avalonia.Reactive;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using NekoUI.Controls;
using NekoUI.Converters;
using NekoUI.Ripple;
using NekoUI.Themes;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Trait("Category", "UI")]
public sealed class Round3NekoUiTests
{
    [Fact]
    public void Scroller_accepts_its_declared_properties()
    {
        HeadlessUi.Run(() =>
        {
            var scroller = new Scroller { HandleMouseWheel = true, SmallScrollMultiplier = 2.5, ScrollSpeed = 40 };
            Assert.True(scroller.HandleMouseWheel);
            Assert.Equal(2.5, scroller.SmallScrollMultiplier);
            Assert.Equal(40, scroller.ScrollSpeed);
            Assert.Equal("HandleMouseWheel", Scroller.HandleMouseWheelProperty.Name);
            Assert.Equal("SmallScrollMultiplier", Scroller.SmallScrollMultiplierProperty.Name);
            Assert.Equal("ScrollSpeed", Scroller.ScrollSpeedProperty.Name);
        });
    }

    [Fact]
    public void Custom_theme_properties_belong_to_custom_theme_and_current_theme_notifies()
    {
        Assert.Equal(typeof(CustomNekoTheme), CustomNekoTheme.PrimaryColorProperty.OwnerType);
        Assert.Equal(typeof(CustomNekoTheme), CustomNekoTheme.SecondaryColorProperty.OwnerType);

        HeadlessUi.Run(() =>
        {
            var theme = new CustomNekoTheme(null!);
            theme.PrimaryColor = Color.Parse("#FF123456");
            theme.SecondaryColor = Color.Parse("#FF654321");
            Assert.Equal(Color.Parse("#FF123456"), theme.PrimaryColor);
            Assert.Equal(Color.Parse("#FF654321"), theme.SecondaryColor);

            var resources = new ResourceDictionary();
            resources.ThemeDictionaries[ThemeVariant.Default] = new ResourceDictionary();
            typeof(NekoThemeBase)
                .GetProperty("InternalResources", BindingFlags.Instance | BindingFlags.NonPublic)!
                .SetValue(theme, resources);

            int changes = 0;
            using var subscription = theme.GetObservable(NekoThemeBase.CurrentThemeProperty)
                .Subscribe(new AnonymousObserver<IReadOnlyTheme>(_ => changes++));
            Assert.Equal(1, changes);

            theme.CurrentTheme = new Theme { Background = Color.Parse("#FF203040") };
            Assert.Equal(2, changes);

            // 让后台刷色任务收尾，避免影响到后续测试。
            Dispatcher.UIThread.RunJobs();
        });
    }

    [Fact]
    public void Color_picker_shows_default_invalid_hex_message()
    {
        HeadlessUi.Run(() =>
        {
            var picker = new NekoColorPicker { Width = 360, Height = 420 };
            var window = new Window { Width = 400, Height = 500, Content = picker };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(400, 500));
            window.Arrange(new Rect(0, 0, 400, 500));
            Dispatcher.UIThread.RunJobs();
            try
            {
                TextBox hex = picker.GetVisualDescendants().OfType<TextBox>()
                    .Single(box => box.MaxLength == 9);
                hex.Text = "xyz";
                Dispatcher.UIThread.RunJobs();

                TextBlock? error = picker.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(block => block.IsVisible && block.Text == "Invalid color; use #RRGGBB");
                Assert.NotNull(error);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Maximize_corner_radius_converter_does_not_round_trip_non_finite_fallback()
    {
        var converter = new MaximizeCornerRadiusConverter();
        object converted = converter.Convert(null, typeof(CornerRadius), null, CultureInfo.InvariantCulture);
        var cornerRadius = Assert.IsType<CornerRadius>(converted);
        object back = converter.ConvertBack(cornerRadius, typeof(Rect), null, CultureInfo.InvariantCulture);
        Assert.Same(Avalonia.Data.BindingOperations.DoNothing, back);
    }

    [Fact]
    public void Rotator_speed_is_stored_even_before_it_is_visible()
    {
        HeadlessUi.Run(() =>
        {
            var rotator = new Rotator { Speed = 120 };
            Assert.Equal(120, rotator.Speed);

            rotator.IsVisible = false;
            rotator.Speed = 45;
            Assert.Equal(45, rotator.Speed);

            var host = new Border { IsVisible = false, Child = rotator };
            var window = new Window { Width = 100, Height = 100, Content = host };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                rotator.Speed = 30;
                Assert.Equal(30, rotator.Speed);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Rotator_restarts_animation_after_becoming_visible_again()
    {
        HeadlessUi.Run(() =>
        {
            var rotator = new Rotator { Speed = 90, Width = 20, Height = 20 };
            var window = new Window { Width = 100, Height = 100, Content = rotator };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                FieldInfo running = typeof(Rotator).GetField("_isAnimationActionRunning",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.True((bool)running.GetValue(rotator)!);

                // 模拟隐藏期间渲染时钟送来一帧：循环发现不可见后自行停下。
                rotator.IsVisible = false;
                Dispatcher.UIThread.RunJobs();
                MethodInfo onFrame = typeof(Rotator).GetMethod("OnAnimationFrame",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                onFrame.Invoke(rotator, new object[] { TimeSpan.FromMilliseconds(16) });
                Assert.False((bool)running.GetValue(rotator)!);

                // 重新可见后必须自己重启，而不是永远停在上一帧角度。
                rotator.IsVisible = true;
                Dispatcher.UIThread.RunJobs();
                Assert.True((bool)running.GetValue(rotator)!);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Neko_tab_control_shows_content_assigned_to_selected_item_later()
    {
        HeadlessUi.Run(() =>
        {
            var first = new TabItem { Header = "First", Content = new TextBlock { Text = "first" } };
            var second = new TabItem { Header = "Second" };
            var tabs = new NekoTabControl { Width = 360, Height = 180 };
            tabs.Items.Add(first);
            tabs.Items.Add(second);
            tabs.SelectedIndex = 1;

            var window = new Window { Width = 400, Height = 240, Content = tabs };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                var lateContent = new TextBlock { Text = "late content", Name = "LateContent" };
                second.Content = lateContent;
                Dispatcher.UIThread.RunJobs();

                TextBlock? shown = tabs.GetVisualDescendants().OfType<TextBlock>()
                    .FirstOrDefault(block => ReferenceEquals(block, lateContent));
                Assert.Same(lateContent, shown);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Ripple_effect_releases_pointer_state_when_detached_mid_ripple()
    {
        HeadlessUi.Run(() =>
        {
            var ripple = new RippleEffect { Width = 200, Height = 100 };
            var window = new Window { Width = 400, Height = 300, Content = ripple };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Point point = ripple.TranslatePoint(new Point(60, 40), window)!.Value;
                window.MouseDown(point, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                FieldInfo pointers = typeof(RippleEffect).GetField("_pointers",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.Equal(1, (int)pointers.GetValue(ripple)!);

                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, (int)pointers.GetValue(ripple)!);
                window.MouseUp(point, MouseButton.Left);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }

    [Fact]
    public void Color_wheel_stops_dragging_when_pointer_capture_is_lost()
    {
        HeadlessUi.Run(() =>
        {
            var wheel = new ColorWheel { Width = 390, Height = 320 };
            var window = new Window { Width = 400, Height = 340, Content = wheel };
            window.Show();
            Dispatcher.UIThread.RunJobs();
            try
            {
                Point center = new Point(wheel.Bounds.Width / 2, wheel.Bounds.Height / 2);
                Point discPoint = wheel.TranslatePoint(new Point(center.X + 20, center.Y), window)!.Value;
                window.MouseDown(discPoint, MouseButton.Left);
                Dispatcher.UIThread.RunJobs();

                FieldInfo dragMode = typeof(ColorWheel).GetField("_dragMode",
                    BindingFlags.Instance | BindingFlags.NonPublic)!;
                Assert.Equal(2, (int)dragMode.GetValue(wheel)!);

                window.Content = null;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(0, (int)dragMode.GetValue(wheel)!);
                window.MouseUp(discPoint, MouseButton.Left);
            }
            finally
            {
                window.Close();
                Dispatcher.UIThread.RunJobs();
            }
        });
    }
}
