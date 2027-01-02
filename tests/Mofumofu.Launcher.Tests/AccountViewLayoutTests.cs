using System;
using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Views;
using Mofumofu.Skin3D;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 账户页布局回归：
///
/// 1. 3D 视口不能压到名称牌上（模型铺满整页时，脚会被名称牌盖住）。
/// 2. 右侧外观卡不能超出窗口高度（窗口矮时卡片会被裁掉半截）。
/// </summary>
[Trait("Category", "UI")]
public class AccountViewLayoutTests
{
    private static (AccountView View, Window Window) Show(int width, int height)
    {
        var view = new AccountView();
        var window = new Window { Width = width, Height = height, Content = view };
        window.Show();
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(width, height));
        window.Arrange(new Rect(0, 0, width, height));
        Dispatcher.UIThread.RunJobs();
        return (view, window);
    }

    private static Control? Find(AccountView view, string name) =>
        view.GetVisualDescendants().OfType<Control>().FirstOrDefault(c => c.Name == name);

    [Theory]
    [InlineData(960, 642)]
    [InlineData(1240, 720)]
    [InlineData(1600, 900)]
    public void AppearanceCardStaysInsideWindow(int width, int height)
    {
        HeadlessUi.Run(() =>
        {
            (AccountView view, Window window) = Show(width, height);

            Control? card = Find(view, "AppearanceCard");
            Assert.NotNull(card);

            Point? top = card!.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(top);
            double bottom = top!.Value.Y + card.Bounds.Height;

            Assert.True(
                bottom <= height,
                $"外观卡底部在 {bottom:F1}，超出了窗口高度 {height}（卡片会被裁掉）");

            window.Close();
        });
    }

    [Theory]
    [InlineData(980, 500)]
    [InlineData(960, 642)]
    [InlineData(1240, 720)]
    [InlineData(1600, 900)]
    public void SkinViewerFramesStageFloorAboveNameplate(int width, int height)
    {
        HeadlessUi.Run(() =>
        {
            (AccountView view, Window window) = Show(width, height);

            var viewer = Assert.IsType<SkinView3D>(Find(view, "NativeSkinViewer"));
            Control? plate = Find(view, "Plate");
            Assert.NotNull(plate);

            Point? viewerTop = viewer.TranslatePoint(new Point(0, 0), window);
            Point? plateTop = plate!.TranslatePoint(new Point(0, 0), window);
            Assert.NotNull(viewerTop);
            Assert.NotNull(plateTop);

            double viewerBottom = viewerTop!.Value.Y + viewer.Bounds.Height;

            Assert.True(
                viewerBottom <= plateTop!.Value.Y + 0.5,
                $"3D 视口底部在 {viewerBottom:F1}，压到了名称牌顶部 {plateTop.Value.Y:F1}");

            Assert.NotNull(viewer.GroundAnchorY);
            Assert.InRange(viewer.GroundAnchorY.Value, height * 0.64, height * 0.67);
            Assert.True(viewer.GroundAnchorY.Value + 19.5 <= viewer.Bounds.Height);

            window.Close();
        });
    }
}
