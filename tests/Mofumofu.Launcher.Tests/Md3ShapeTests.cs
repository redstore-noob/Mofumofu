using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Styling;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using NekoUI.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// NekoUI 形状体系回归：形状令牌必须能被解析，控件圆角必须落在统一紧凑阶梯（0 / 4 / 8，圆形部件 9999）上。
///
/// 特别覆盖弹层（ComboBox 下拉、菜单浮层、账户列表浮层）——弹层内容不在主视觉树里，
/// 资源查找路径和普通控件不同，圆角最容易在这里静默退化成直角。
/// </summary>
public class Md3ShapeTests
{
    private static Window Host(Control content)
    {
        var window = new Window { Width = 900, Height = 700, Content = content };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(900, 700));
        window.Arrange(new Rect(0, 0, 900, 700));
        Dispatcher.UIThread.RunJobs();
        return window;
    }

    private static double Radius(CornerRadius radius) => radius.TopLeft;

    [Trait("Category", "UI")]
    [Fact]
    public void ShapeTokensResolveAndFollowUnifiedScale()
    {
        HeadlessUi.Run(() =>
        {
            var expected = new Dictionary<string, double>
            {
                ["ShapeCornerNone"] = 0,
                ["ShapeCornerExtraSmall"] = 4,
                ["ShapeCornerSmall"] = 8,
                ["ShapeCornerMedium"] = 8,
                ["ShapeCornerLarge"] = 8,
                ["ShapeCornerExtraLarge"] = 8,
                ["ShapeCornerFull"] = 9999,
                ["ShapeButton"] = 8,
                ["ShapeIconButton"] = 8,
                ["ShapeBadge"] = 9999,
                ["ShapeTab"] = 4,
                ["ShapeTabList"] = 8,
                ["ShapeTabTrigger"] = 6,
                ["ShapeSwitch"] = 9999,
                ["ShapeProgress"] = 9999,
                ["ShapeSlider"] = 9999,
                ["ShapeScrollbar"] = 9999,
                ["ShapeIndicator"] = 9999,
                ["ShapeCard"] = 8,
                ["ShapeIconContainer"] = 8,
                ["ShapeThumbnail"] = 8,
                ["ShapePanel"] = 8,
                ["ShapeFab"] = 8,
                ["ShapeChip"] = 4,
                ["ShapeListItem"] = 4,
                ["ShapeMenu"] = 4,
                ["ShapeMenuPanel"] = 8,
                ["ShapeMenuItem"] = 4,
                ["ShapeTextField"] = 4,
                ["ShapeTooltip"] = 4,
                ["ShapeSnackbar"] = 4,
                ["ShapeDialog"] = 8,
            };

            foreach ((string key, double value) in expected)
            {
                Assert.True(
                    Application.Current!.TryGetResource(key, null, out var resolved),
                    $"应用资源里找不到形状令牌 {key}");

                var radius = Assert.IsType<CornerRadius>(resolved);
                Assert.True(
                    Math.Abs(Radius(radius) - value) < 0.001,
                    $"{key} 期望 {value}，实际 {Radius(radius)}");
            }
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void ButtonsAndCardsUseUnifiedShape()
    {
        HeadlessUi.Run(() =>
        {
            var button = new Button { Content = "ok" };
            var card = new NekoCard();
            var panel = new StackPanel { Children = { button, card } };

            Window window = Host(panel);

            Assert.Equal(8, Radius(button.CornerRadius));
            Assert.Equal(8, Radius(card.CornerRadius));

            window.Close();
        });
    }

    [Fact]
    public void ScaleSnapsToCompactShapeSteps()
    {
        Assert.Equal(0d, NekoShape.Scale(0));
        Assert.Equal(4d, NekoShape.Scale(3));
        Assert.Equal(4d, NekoShape.Scale(5));
        Assert.Equal(8d, NekoShape.Scale(7));
        Assert.Equal(8d, NekoShape.Scale(24));
    }

    [Trait("Category", "UI")]
    [Fact]
    public void ComboBoxDropDownUsesMenuShapeInsidePopup()
    {
        HeadlessUi.Run(() =>
        {
            var combo = new ComboBox { ItemsSource = new[] { "a", "b" } };
            Window window = Host(combo);

            combo.IsDropDownOpen = true;
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(900, 700));
            window.Arrange(new Rect(0, 0, 900, 700));
            Dispatcher.UIThread.RunJobs();

            var card = window.GetVisualDescendants().OfType<Card>().FirstOrDefault();
            Assert.NotNull(card);
            Assert.Equal(4, Radius(card!.CornerRadius));

            combo.IsDropDownOpen = false;
            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void MenuFlyoutUsesMenuPanelShapeInsidePopup()
    {
        HeadlessUi.Run(() =>
        {
            var button = new Button { Content = "menu" };
            Window window = Host(button);

            var flyout = new MenuFlyout();
            flyout.Items.Add(new MenuItem { Header = "item" });
            flyout.ShowAt(button);
            Dispatcher.UIThread.RunJobs();

            var presenter = window.GetVisualDescendants().OfType<MenuFlyoutPresenter>().FirstOrDefault();
            Assert.NotNull(presenter);

            var root = presenter!.GetVisualDescendants()
                .OfType<Border>()
                .FirstOrDefault(b => b.Name == "PART_RootBorder");
            Assert.NotNull(root);
            // 菜单面板用菜单家族自己的 8，不动 ShapeMenu（=4，下拉 / Flyout 仍用它）。
            Assert.Equal(8, Radius(root!.CornerRadius));

            flyout.Hide();
            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void AccountListPopoverUsesMenuShape()
    {
        HeadlessUi.Run(() =>
        {
            var popover = new AccountListPopover();
            Window window = Host(popover);

            var root = Assert.IsType<Border>(popover.Content);
            Assert.Equal(4, Radius(root.CornerRadius));

            window.Close();
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void CodeConstantsMatchXamlTokens()
    {
        HeadlessUi.Run(() =>
        {
            // XAML 令牌与 C# 常量是同一套数值的两处来源，必须永远一致。
            var pairs = new (string Key, CornerRadius Code)[]
            {
                ("ShapeCornerNone", NekoShape.None),
                ("ShapeCornerExtraSmall", NekoShape.ExtraSmall),
                ("ShapeCornerSmall", NekoShape.Small),
                ("ShapeCornerMedium", NekoShape.Medium),
                ("ShapeCornerLarge", NekoShape.Large),
                ("ShapeCornerExtraLarge", NekoShape.ExtraLarge),
                ("ShapeCornerFull", NekoShape.Full),
                ("ShapeButton", NekoShape.Button),
                ("ShapeIconButton", NekoShape.IconButton),
                ("ShapeCard", NekoShape.Card),
                ("ShapePanel", NekoShape.Panel),
                ("ShapeDialog", NekoShape.Dialog),
                ("ShapeMenu", NekoShape.Menu),
                ("ShapeMenuPanel", NekoShape.MenuPanel),
                ("ShapeMenuItem", NekoShape.MenuItem),
                ("ShapeTextField", NekoShape.TextField),
                ("ShapeChip", NekoShape.Chip),
                ("ShapeBadge", NekoShape.Badge),
                ("ShapeIconContainer", NekoShape.IconContainer),
                ("ShapeThumbnail", NekoShape.Thumbnail),
                ("ShapeFab", NekoShape.Fab),
                ("ShapeListItem", NekoShape.ListItem),
                ("ShapeTab", NekoShape.Tab),
                ("ShapeTabList", NekoShape.TabList),
                ("ShapeTabTrigger", NekoShape.TabTrigger),
                ("ShapeSwitch", NekoShape.Switch),
                ("ShapeProgress", NekoShape.Progress),
                ("ShapeSlider", NekoShape.Slider),
                ("ShapeTooltip", NekoShape.Tooltip),
                ("ShapeSnackbar", NekoShape.Snackbar),
                ("ShapeScrollbar", NekoShape.Scrollbar),
                ("ShapeIndicator", NekoShape.Indicator),
                ("ShapeTopSmall", NekoShape.TopSmall),
                ("ShapeBottomSmall", NekoShape.BottomSmall),
                ("ShapeBottomRightSmall", NekoShape.BottomRightSmall),
                ("ShapeTopMedium", NekoShape.TopMedium),
                ("ShapeBottomMedium", NekoShape.BottomMedium),
                ("ShapeLeftMedium", NekoShape.LeftMedium),
            };

            foreach ((string key, CornerRadius code) in pairs)
            {
                Assert.True(
                    Application.Current!.TryGetResource(key, null, out var resolved),
                    $"应用资源里找不到形状令牌 {key}");

                var radius = Assert.IsType<CornerRadius>(resolved);
                Assert.True(
                    radius == code,
                    $"{key} 的 XAML 值 {radius} 与 NekoShape 常量 {code} 不一致");
            }
        });
    }

    [Trait("Category", "UI")]
    [Fact]
    public void CardAsDirectWindowContentUsesStaticCardShape()
    {
        HeadlessUi.Run(() =>
        {
            // 回归：NekoCard 的 ControlTheme 曾用 {DynamicResource ShapeCard}，
            // 卡片直接作为 Window.Content 时会在 Avalonia 12 样式求值里抛属性存储重复键异常。
            // 圆角 Setter 必须解析成具体的 CornerRadius（DynamicResource 会留下扩展对象）。
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                // 显式切回 NekoUI，避免其他用例残留的界面风格影响查找结果。
                settings.UiStyle = "neko";
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");

                Assert.True(Application.Current!.TryFindResource(typeof(NekoCard), out object? resource),
                    "找不到 NekoCard 的隐式 ControlTheme");
                var theme = Assert.IsType<ControlTheme>(resource);
                Setter corner = theme.Setters.OfType<Setter>().Single(setter => setter.Property?.Name == "CornerRadius");
                Assert.Equal(new CornerRadius(8), Assert.IsType<CornerRadius>(corner.Value));

                var card = new NekoCard { Width = 240, Height = 120, Padding = new Thickness(12) };
                var window = new Window { Width = 400, Height = 300, Content = card };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    Assert.Equal(new CornerRadius(8), card.CornerRadius);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }
}
