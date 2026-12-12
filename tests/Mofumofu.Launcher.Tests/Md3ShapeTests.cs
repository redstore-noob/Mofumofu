using System;
using System.Collections.Generic;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using NekoUI.Controls;
using NekoUI.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// MD3 形状体系回归：形状令牌必须能被解析，控件圆角必须落在 MD3 形状阶梯上。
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

    [Fact]
    public void ShapeTokensResolveAndFollowMd3Scale()
    {
        HeadlessUi.Run(() =>
        {
            var expected = new Dictionary<string, double>
            {
                ["ShapeCornerNone"] = 0,
                ["ShapeCornerExtraSmall"] = 4,
                ["ShapeCornerSmall"] = 8,
                ["ShapeCornerMedium"] = 12,
                ["ShapeCornerLarge"] = 16,
                ["ShapeCornerExtraLarge"] = 28,
                ["ShapeCornerFull"] = 9999,
                ["ShapeButton"] = 9999,
                ["ShapeIconButton"] = 9999,
                ["ShapeBadge"] = 9999,
                ["ShapeTab"] = 9999,
                ["ShapeSwitch"] = 9999,
                ["ShapeProgress"] = 9999,
                ["ShapeSlider"] = 9999,
                ["ShapeScrollbar"] = 9999,
                ["ShapeIndicator"] = 9999,
                ["ShapeCard"] = 12,
                ["ShapeIconContainer"] = 12,
                ["ShapeThumbnail"] = 12,
                ["ShapePanel"] = 16,
                ["ShapeFab"] = 16,
                ["ShapeChip"] = 8,
                ["ShapeListItem"] = 8,
                ["ShapeMenu"] = 4,
                ["ShapeMenuPanel"] = 16,
                ["ShapeMenuItem"] = 9999,
                ["ShapeTextField"] = 4,
                ["ShapeTooltip"] = 4,
                ["ShapeSnackbar"] = 4,
                ["ShapeDialog"] = 28,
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

    [Fact]
    public void ButtonsAreCapsulesAndCardsUseMediumShape()
    {
        HeadlessUi.Run(() =>
        {
            var button = new Button { Content = "ok" };
            var card = new NekoCard();
            var panel = new StackPanel { Children = { button, card } };

            Window window = Host(panel);

            Assert.Equal(9999, Radius(button.CornerRadius));
            Assert.Equal(12, Radius(card.CornerRadius));

            window.Close();
        });
    }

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
            // 菜单面板用菜单家族自己的 16，不动 ShapeMenu（=4，下拉 / Flyout 仍用它）。
            Assert.Equal(16, Radius(root!.CornerRadius));

            flyout.Hide();
            window.Close();
        });
    }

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
}
