using System;
using System.IO;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Controls;
using Mofumofu.Launcher.Views;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// Rewind 弹窗的布局回归：
///
/// 1. 内容不能超出弹窗卡片。旧版把内容写死成 980px 宽，而卡片上限只有 880px，
///    内容直接溢出卡片被裁掉（标题和路径看不见了）。
/// 2. 内容不能被负外边距推到卡片外面去（内容左边界必须 >= 卡片左边界）。
/// </summary>
[Trait("Category", "UI")]
public class RewindLayoutTests
{
    private const double WindowWidth = 1400;
    private const double WindowHeight = 900;

    private static (MofuDialogHost Host, Window Window) ShowDialog()
    {
        var host = new MofuDialogHost();
        var anchor = new Button { Content = "回档" };
        var root = new StackPanel { Children = { anchor, host } };
        var window = new Window { Width = WindowWidth, Height = WindowHeight, Content = root };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Control content = RewindDialogContent.Build("樱之庭");
        host.Manager.CreateDialog()
            .WithContent(content)
            .From(anchor)
            .ByClickingBackground()
            .TryShow();

        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(WindowWidth, WindowHeight));
        window.Arrange(new Rect(0, 0, WindowWidth, WindowHeight));
        Dispatcher.UIThread.RunJobs();
        return (host, window);
    }

    [Fact]
    public void DialogFitsInShortWindow()
    {
        // 系统缩放 200% 时窗口逻辑高度只有六百多像素，卡片默认上限 760 会超出窗口，
        // 弹窗底部被裁掉（下面那排快照看不见）。这里按矮窗口验证。
        HeadlessUi.Run(() =>
        {
            ViewSmokeTests.Prepare();

            var host = new MofuDialogHost();
            var anchor = new Button { Content = "回档" };
            var root = new StackPanel { Children = { anchor, host } };
            var window = new Window { Width = 960, Height = 642, Content = root };
            window.Show();
            Dispatcher.UIThread.RunJobs();

            Control content = RewindDialogContent.Build("樱之庭");
            host.Manager.CreateDialog()
                .WithContent(content)
                .From(anchor)
                .ByClickingBackground()
                .TryShow();

            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(960, 642));
            window.Arrange(new Rect(0, 0, 960, 642));
            Dispatcher.UIThread.RunJobs();

            Border card = host.GetVisualDescendants()
                .OfType<Border>()
                .First(border => border.CornerRadius.TopLeft == NekoUI.Services.NekoShape.Dialog.TopLeft);

            double cardBottom = card.Bounds.Y + card.Bounds.Height;
            Assert.True(
                cardBottom <= 642,
                $"卡片底部在 {cardBottom:F1}，超出了窗口高度 642（弹窗下半部分会被裁掉）");

            // 页脚（最后一行）必须还在卡片里
            TextBlock footer = host.GetVisualDescendants()
                .OfType<TextBlock>()
                .First(text => (text.Text ?? string.Empty).Contains("横向时间轴"));
            Point? footerBottom = footer.TranslatePoint(new Point(0, footer.Bounds.Height), card);
            Assert.True(
                footerBottom != null && footerBottom.Value.Y <= card.Bounds.Height + 0.5,
                $"页脚底部不在卡片范围内（卡片高 {card.Bounds.Height:F1}）");

            window.Close();
        });
    }

    [Fact]
    public void DialogContentStaysInsideCard()
    {
        HeadlessUi.Run(() =>
        {
            (MofuDialogHost host, Window window) = ShowDialog();

            Border card = host.GetVisualDescendants()
                .OfType<Border>()
                .First(border => border.CornerRadius.TopLeft == NekoUI.Services.NekoShape.Dialog.TopLeft);

            // 内容根节点现在是一个 Grid，靠标题文字往上找它的祖先 Border
            TextBlock title = host.GetVisualDescendants()
                .OfType<TextBlock>()
                .First(text => text.Text?.Contains("实例快照时间线") == true);
            Control content = title.GetVisualAncestors()
                .OfType<Border>()
                .Last();

            double cardLeft = card.TranslatePoint(new Point(0, 0), host)!.Value.X;
            double contentLeft = content.TranslatePoint(new Point(0, 0), host)!.Value.X;

            Assert.True(
                contentLeft >= cardLeft - 0.5,
                $"内容左边界 {contentLeft:F1} 越过了卡片左边界 {cardLeft:F1}（负外边距把内容推出去了）");

            double cardRight = card.TranslatePoint(new Point(card.Bounds.Width, 0), host)!.Value.X;
            double contentRight = content.TranslatePoint(new Point(content.Bounds.Width, 0), host)!.Value.X;

            Assert.True(
                contentRight <= cardRight + 0.5,
                $"内容右边界 {contentRight:F1} 超出了卡片右边界 {cardRight:F1}");

            window.Close();
        });
    }
}
