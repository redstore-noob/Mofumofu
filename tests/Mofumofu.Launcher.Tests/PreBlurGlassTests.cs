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
    private static (NekoCard Card, Border Glass, Border Body, Panel Root) Build()
    {
        var card = new NekoCard { Width = 240, Height = 120, Padding = new Thickness(12), Background = Brushes.Red };
        var window = new Window { Width = 400, Height = 300, Content = card };
        window.Show();
        Dispatcher.UIThread.RunJobs();

        Border glass = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_GlassBackdrop");
        Border body = card.GetVisualDescendants().OfType<Border>().Single(b => b.Name == "PART_BorderCard");
        Panel root = Assert.IsType<Panel>(card.GetVisualChildren().Single());
        return (card, glass, body, root);
    }

    [Fact]
    public void Glass_layer_sits_below_the_card_body_and_starts_hidden()
    {
        HeadlessUi.Run(() =>
        {
            (NekoCard card, Border glass, Border body, Panel root) = Build();

            Assert.False(glass.IsVisible);
            Assert.Null(glass.Background);
            Assert.Same(glass, card.GlassBackdropLayer);
            Assert.True(root.Children.IndexOf(glass) < root.Children.IndexOf(body));
        });
    }

    [Fact]
    public void Card_keeps_its_own_background_and_padding_on_the_body_border()
    {
        HeadlessUi.Run(() =>
        {
            (NekoCard card, _, Border body, _) = Build();

            // 底色和描边必须留在卡片本体：挪到别处会让 1px 描边直接压到壁纸上，画面就不一致了。
            Assert.Same(card.Background, body.Background);
            Assert.Equal(card.Padding, body.Padding);
            Assert.Equal(card.CornerRadius, body.CornerRadius);
        });
    }

    [Fact]
    public void Glass_effects_never_put_a_native_backdrop_on_the_glass_layer()
    {
        HeadlessUi.Run(() =>
        {
            (NekoCard card, Border glass, Border body, _) = Build();

            GlassEffects.ApplyToPage(card);

            Assert.Null(glass.BackdropEffect);
            Assert.Same(body, body);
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
