using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Headless;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.LogicalTree;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// OreUI 控件主题回归：禁用态、选中悬停对比度、三态复选框与键盘焦点可见性。
/// </summary>
[Trait("Category", "UI")]
public class Round3OreUiControlsTests
{
    private static void RunInOre(string theme, Action body)
    {
        var settings = LocalSettings.Current;
        string originalStyle = settings.UiStyle;
        string originalTheme = settings.Theme;
        try
        {
            settings.UiStyle = "oreui";
            settings.Theme = theme;
            ThemeManager.Apply(theme, "klein");
            body();
        }
        finally
        {
            settings.UiStyle = originalStyle;
            settings.Theme = originalTheme;
            ThemeManager.Apply(originalTheme, settings.AccentColor);
        }
    }

    private static void Relayout(Window window)
    {
        for (int i = 0; i < 3; i++)
        {
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(window.Width, window.Height));
            window.Arrange(new Rect(0, 0, window.Width, window.Height));
            Dispatcher.UIThread.RunJobs();
        }
    }

    private static void Pump(int milliseconds)
    {
        using var cts = new CancellationTokenSource(milliseconds);
        try { Dispatcher.UIThread.MainLoop(cts.Token); }
        catch (OperationCanceledException) { }
        Dispatcher.UIThread.RunJobs();
    }

    private static Color ColorOf(IBrush? brush) =>
        Assert.IsAssignableFrom<ISolidColorBrush>(brush).Color;

    private static Color OreColor(string key) =>
        Assert.IsType<SolidColorBrush>(Application.Current!.FindResource(key)).Color;

    private static T Descendant<T>(Visual root, string name) where T : Control
    {
        T? found = root.GetVisualDescendants().OfType<T>().FirstOrDefault(child => child.Name == name);
        Assert.True(found is not null, $"找不到模板部件 {typeof(T).Name}#{name}");
        return found!;
    }

    private static Control? OptionalDescendant(Visual root, string name) =>
        root.GetVisualDescendants().OfType<Control>().FirstOrDefault(child => child.Name == name);

    private static double Luminance(Color color)
    {
        static double Channel(byte value)
        {
            double s = value / 255.0;
            return s <= 0.03928 ? s / 12.92 : Math.Pow((s + 0.055) / 1.055, 2.4);
        }

        return 0.2126 * Channel(color.R) + 0.7152 * Channel(color.G) + 0.0722 * Channel(color.B);
    }

    private static double Contrast(Color a, Color b)
    {
        double l1 = Luminance(a);
        double l2 = Luminance(b);
        if (l1 < l2) (l1, l2) = (l2, l1);
        return (l1 + 0.05) / (l2 + 0.05);
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void Disabled_button_variants_and_toggle_buttons_look_disabled(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var primary = new Button { Content = "P", Classes = { "primary" } };
            var primaryDisabled = new Button { Content = "P", Classes = { "primary" }, IsEnabled = false };
            var danger = new Button { Content = "D", Classes = { "Danger" } };
            var dangerDisabled = new Button { Content = "D", Classes = { "Danger" }, IsEnabled = false };
            var plainDisabled = new Button { Content = "N", IsEnabled = false };
            var toggle = new ToggleButton { Content = "T" };
            var toggleDisabled = new ToggleButton { Content = "T", IsEnabled = false };
            var toggleCheckedDisabled = new ToggleButton { Content = "T", IsChecked = true, IsEnabled = false };

            var stack = new StackPanel
            {
                Spacing = 4,
                Children = { primary, primaryDisabled, danger, dangerDisabled, plainDisabled, toggle, toggleDisabled, toggleCheckedDisabled },
            };
            var window = new Window { Width = 240, Height = 360, Content = stack };
            window.Show();
            Relayout(window);
            try
            {
                Color disabledBg = OreColor("OreButtonDisabledBrush");
                Color disabledFg = OreColor("OreInkDimBrush");
                Assert.Equal(disabledBg, ColorOf(plainDisabled.Background));

                // 被禁用时必须压过 primary / Danger / checked 的强调色，否则用户看不出按钮不可点。
                foreach (Button button in new Button[] { primaryDisabled, dangerDisabled })
                {
                    Assert.Equal(disabledBg, ColorOf(button.Background));
                    Assert.Equal(disabledFg, ColorOf(button.Foreground));
                }

                foreach (ToggleButton button in new[] { toggleDisabled, toggleCheckedDisabled })
                {
                    Assert.Equal(disabledBg, ColorOf(button.Background));
                    Assert.Equal(disabledFg, ColorOf(button.Foreground));
                }

                // 启用态仍然保持各自的强调色。
                Assert.Equal(OreColor("OreAccentBrush"), ColorOf(primary.Background));
                Assert.Equal(OreColor("OreDangerBrush"), ColorOf(danger.Background));
                Assert.Equal(OreColor("OreButtonBrush"), ColorOf(toggle.Background));
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void Disabled_checkbox_and_toggle_switch_are_greyed_out(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var check = new CheckBox { Content = "C" };
            var checkDisabled = new CheckBox { Content = "C", IsEnabled = false };
            var toggleSwitch = new ToggleSwitch { Content = "S", IsChecked = true };
            var toggleSwitchDisabled = new ToggleSwitch { Content = "S", IsChecked = true, IsEnabled = false };
            var listItem = new ListBoxItem { Content = "L" };
            var listItemDisabled = new ListBoxItem { Content = "L", IsEnabled = false };

            var stack = new StackPanel
            {
                Spacing = 4,
                Children = { check, checkDisabled, toggleSwitch, toggleSwitchDisabled, listItem, listItemDisabled },
            };
            var window = new Window { Width = 240, Height = 320, Content = stack };
            window.Show();
            Relayout(window);
            try
            {
                Assert.Equal(1d, check.Opacity);
                Assert.True(checkDisabled.Opacity < 0.9, "禁用的 CheckBox 必须灰化");
                Assert.Equal(1d, toggleSwitch.Opacity);
                Assert.True(toggleSwitchDisabled.Opacity < 0.9, "禁用的 ToggleSwitch 必须灰化");
                Assert.Equal(1d, listItem.Opacity);
                Assert.True(listItemDisabled.Opacity < 0.9, "禁用的 ListBoxItem 必须灰化");
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Theory]
    [InlineData("light")]
    [InlineData("dark")]
    public void Selected_hovered_list_and_combo_items_keep_readable_contrast(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var list = new ListBox
            {
                Width = 200,
                Height = 110,
                ItemsSource = new[] { "Alpha", "Beta", "Gamma" },
                SelectedIndex = 0,
            };
            var combo = new ComboBox
            {
                Width = 200,
                ItemsSource = new[] { "One", "Two" },
                SelectedIndex = 0,
            };
            var stack = new StackPanel { Spacing = 8, Children = { list, combo } };
            var window = new Window { Width = 280, Height = 240, Content = stack };
            window.Show();
            Relayout(window);
            try
            {
                ListBoxItem listItem = list.GetVisualDescendants().OfType<ListBoxItem>()
                    .First(item => item.Classes.Contains(":selected"));
                Color selectedBg = ColorOf(listItem.Background);
                Assert.True(Contrast(ColorOf(listItem.Foreground), selectedBg) >= 4.5,
                    $"选中项对比度不足：fg={ColorOf(listItem.Foreground)} bg={selectedBg}");

                ((IPseudoClasses)listItem.Classes).Set(":pointerover", true);
                Dispatcher.UIThread.RunJobs();
                double listContrast = Contrast(ColorOf(listItem.Foreground), ColorOf(listItem.Background));
                Assert.True(listContrast >= 4.5,
                    $"选中并悬停的列表项文字看不清：theme={theme} fg={ColorOf(listItem.Foreground)} bg={ColorOf(listItem.Background)} contrast={listContrast:0.00}");
                ((IPseudoClasses)listItem.Classes).Set(":pointerover", false);

                combo.IsDropDownOpen = true;
                Pump(120);
                Relayout(window);
                ComboBoxItem? comboItem = combo.GetLogicalDescendants().OfType<ComboBoxItem>()
                    .FirstOrDefault(item => item.Classes.Contains(":selected"));
                Assert.NotNull(comboItem);
                ((IPseudoClasses)comboItem!.Classes).Set(":pointerover", true);
                Dispatcher.UIThread.RunJobs();
                double comboContrast = Contrast(ColorOf(comboItem.Foreground), ColorOf(comboItem.Background));
                Assert.True(comboContrast >= 4.5,
                    $"选中并悬停的下拉项文字看不清：theme={theme} fg={ColorOf(comboItem.Foreground)} bg={ColorOf(comboItem.Background)} contrast={comboContrast:0.00}");
                ((IPseudoClasses)comboItem.Classes).Set(":pointerover", false);
                combo.IsDropDownOpen = false;
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void Three_state_checkbox_renders_indeterminate_mark(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var partial = new CheckBox { Content = "部分选中", IsThreeState = true, IsChecked = null };
            var full = new CheckBox { Content = "全选", IsThreeState = true, IsChecked = true };
            var none = new CheckBox { Content = "未选", IsThreeState = true, IsChecked = false };
            var stack = new StackPanel { Spacing = 4, Children = { partial, full, none } };
            var window = new Window { Width = 240, Height = 180, Content = stack };
            window.Show();
            Relayout(window);
            try
            {
                Assert.Contains(":indeterminate", partial.Classes);

                Control? partialDash = OptionalDescendant(partial, "PART_Indeterminate");
                Assert.NotNull(partialDash);
                Assert.True(partialDash!.IsVisible, "半选状态必须画出横杠");
                Assert.False(Descendant<Control>(partial, "PART_Check").IsVisible, "半选状态不应显示对勾");
                Assert.Equal(OreColor("OreAccentBrush"), ColorOf(Descendant<Border>(partial, "PART_Border").Background));

                Assert.True(Descendant<Control>(full, "PART_Check").IsVisible);
                Control? fullDash = OptionalDescendant(full, "PART_Indeterminate");
                Assert.True(fullDash is null || !fullDash.IsVisible, "全选状态不应显示半选横杠");
                Assert.Equal(OreColor("OreAccentBrush"), ColorOf(Descendant<Border>(full, "PART_Border").Background));

                Assert.False(Descendant<Control>(none, "PART_Check").IsVisible);
                Control? noneDash = OptionalDescendant(none, "PART_Indeterminate");
                Assert.True(noneDash is null || !noneDash.IsVisible, "未选状态不应显示半选横杠");
                Assert.Equal(OreColor("OreFieldBrush"), ColorOf(Descendant<Border>(none, "PART_Border").Background));
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void Keyboard_focus_is_visible_on_ore_controls(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var check = new CheckBox { Content = "C" };
            var radio = new RadioButton { Content = "R" };
            var toggleSwitch = new ToggleSwitch { Content = "S" };
            var toggleButton = new ToggleButton { Content = "TB" };
            var slider = new Slider { Width = 120, Value = 20 };
            var listItem = new ListBoxItem { Content = "Item" };
            var tabItem = new TabItem { Header = "Tab" };
            var stack = new StackPanel
            {
                Spacing = 4,
                Children = { check, radio, toggleSwitch, toggleButton, slider, listItem, tabItem },
            };
            var window = new Window { Width = 280, Height = 380, Content = stack };
            window.Show();
            Relayout(window);
            try
            {
                Color ink = OreColor("OreInkBrush");

                void FocusAndAssert(Control control, string label, Func<Color?> borderColor)
                {
                    // Button / ToggleButton 带 50ms 的 BrushTransition，焦点描边颜色会从旧色过渡；
                    // 这里只验证焦点样式最终落到的颜色，先去掉过渡避免读到中间色。
                    control.Transitions = null;
                    bool focused = control.Focus(NavigationMethod.Tab);
                    Dispatcher.UIThread.RunJobs();
                    Assert.True(focused, label + " 应可获得键盘焦点");
                    Assert.Contains(":focus-visible", control.Classes);
                    Assert.Equal(ink, borderColor());
                }

                FocusAndAssert(check, "CheckBox", () => ColorOf(Descendant<Border>(check, "PART_Border").BorderBrush));
                FocusAndAssert(radio, "RadioButton", () => ColorOf(Descendant<Border>(radio, "PART_Root").BorderBrush));
                FocusAndAssert(toggleSwitch, "ToggleSwitch", () => ColorOf(Descendant<Border>(toggleSwitch, "SwitchKnobBounds").BorderBrush));
                FocusAndAssert(toggleButton, "ToggleButton", () => ColorOf(toggleButton.BorderBrush));
                FocusAndAssert(slider, "Slider", () => ColorOf(Descendant<Thumb>(slider, "PART_Thumb").BorderBrush));
                FocusAndAssert(listItem, "ListBoxItem", () => ColorOf(Descendant<Border>(listItem, "PART_Root").BorderBrush));
                Assert.Equal(new Thickness(2), Descendant<Border>(listItem, "PART_Root").BorderThickness);
                FocusAndAssert(tabItem, "TabItem", () => ColorOf(Descendant<Border>(tabItem, "PART_LayoutRoot").BorderBrush));
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void ToggleSwitch_knob_travel_is_symmetric_inside_bordered_track(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var toggle = new ToggleSwitch { IsChecked = false };
            var window = new Window { Width = 120, Height = 60, Content = toggle };
            window.Show();
            Relayout(window);
            try
            {
                Border track = Descendant<Border>(toggle, "SwitchKnobBounds");
                Border knob = Descendant<Border>(toggle, "SwitchKnob");
                Assert.Equal(0d, knob.RenderTransform?.Value.M31 ?? 0, 3);

                // 去掉 150ms 的位移过渡，直接核对勾选后滑块的最终位置。
                knob.Transitions = null;
                toggle.IsChecked = true;
                Relayout(window);

                double innerWidth = track.Bounds.Width - track.BorderThickness.Left - track.BorderThickness.Right;
                double sideMargin = knob.Margin.Left;
                // 滑块从左内边距 sideMargin 出发，滑到右内边距同样为 sideMargin 的位置。
                double expectedTravel = innerWidth - knob.Bounds.Width - sideMargin * 2;
                Assert.True(expectedTravel > 0, "开关轨道内宽不足以容纳滑块");
                Assert.Equal(expectedTravel, knob.RenderTransform?.Value.M31 ?? 0, 3);
            }
            finally
            {
                window.Close();
            }
        }));
    }

    [Theory]
    [InlineData("dark")]
    [InlineData("light")]
    public void ProgressBar_indeterminate_toggles_root_opacity_and_shows_indicator(string theme)
    {
        HeadlessUi.Run(() => RunInOre(theme, () =>
        {
            var bar = new ProgressBar { Width = 200, Height = 14, IsIndeterminate = true };
            var window = new Window { Width = 220, Height = 40, Content = bar };
            window.Show();
            Relayout(window);
            try
            {
                Panel determinate = Descendant<Panel>(bar, "DeterminateRoot");
                Panel indeterminate = Descendant<Panel>(bar, "IndeterminateRoot");
                Border indicator = Descendant<Border>(bar, "IndeterminateProgressBarIndicator");

                Assert.Equal(0d, determinate.Opacity, 3);
                Assert.Equal(1d, indeterminate.Opacity, 3);
                Assert.True(indicator.Bounds.Width > 0, "不定进度指示条宽度应大于 0");
                Assert.True(indicator.Bounds.Height > 0, "不定进度指示条高度应大于 0");

                bar.IsIndeterminate = false;
                Dispatcher.UIThread.RunJobs();
                Assert.Equal(1d, determinate.Opacity, 3);
                Assert.Equal(0d, indeterminate.Opacity, 3);
            }
            finally
            {
                window.Close();
            }
        }));
    }
}
