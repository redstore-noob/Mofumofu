using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 「预模糊底图」毛玻璃的结构契约：玻璃层必须在卡片底下、卡片自己的底色与描边照旧留在卡片本体上。
/// 这一条是设置页滚动「画面逐像素不变」的前提，改模板时踩坏它会让卡片描边发亮。
/// </summary>
public sealed class PreBlurGlassTests
{
    [Trait("Category", "UI")]
    [Fact]
    public void Glass_layer_stays_below_the_card_body_without_a_native_backdrop()
    {
        HeadlessUi.Run(() =>
        {
            var card = new NekoCard { Width = 240, Height = 120, Padding = new Thickness(12), Background = Brushes.Red };
            var window = new Window { Width = 400, Height = 300, Content = card };
            try
            {
                window.Show();
                Dispatcher.UIThread.RunJobs();
                Border glass = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_GlassBackdrop");
                Border body = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderCard");
                Panel root = Assert.IsType<Panel>(card.GetVisualChildren().Single());
                Assert.False(glass.IsVisible);
                Assert.Null(glass.Background);
                Assert.Same(glass, card.GlassBackdropLayer);
                Assert.True(root.Children.IndexOf(glass) < root.Children.IndexOf(body));
                Assert.Same(card.Background, body.Background);
                Assert.Equal(card.Padding, body.Padding);
                Assert.Equal(card.CornerRadius, body.CornerRadius);

                GlassEffects.ApplyToPage(card);
                Assert.Null(glass.BackdropEffect);
            }
            finally
            {
                window.Close();
            }
        });
    }

    [Fact]
    public void Sample_rect_puts_the_wallpaper_origin_under_the_card_corner()
    {
        RelativeRect rect = PreBlurGlass.CreateDestinationRect(new Point(258, 64), 1960, 1292);

        Assert.Equal(RelativeUnit.Absolute, rect.Unit);
        Assert.Equal(-258, rect.Rect.X);
        Assert.Equal(-64, rect.Rect.Y);
        Assert.Equal(1960, rect.Rect.Width);
        Assert.Equal(1292, rect.Rect.Height);
    }
}
