using System.Linq;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 按钮文字裁切回归：OreUI 按钮模板自带 2px 底部阴影与 2px 描边，
/// 沿用 NekoUI 的 16,8 / 13,6 内边距会让固定 Height=34 的按钮正文只剩 12px 而被裁切。
/// </summary>
[Trait("Category", "UI")]
public sealed class ButtonTextClippingTests
{
    [Fact]
    public void FixedHeightButtonsDoNotClipLabelTextInBothUiStyles()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");

                foreach (string uiStyle in new[] { "neko", "oreui" })
                {
                    settings.UiStyle = uiStyle;
                    settings.Theme = "dark";
                    ThemeManager.Apply("dark", "klein");

                    var plugins = new PluginsView();
                    var window = new Window { Width = 1400, Height = 900, Content = plugins };
                    window.Show();
                    try
                    {
                        Dispatcher.UIThread.RunJobs();
                        window.Measure(new Size(1400, 900));
                        window.Arrange(new Rect(0, 0, 1400, 900));
                        Dispatcher.UIThread.RunJobs();

                        var labels = plugins.GetVisualDescendants().OfType<TextBlock>()
                            .Where(block => !string.IsNullOrEmpty(block.Text) && block.FontSize <= 13)
                            .ToList();
                        Assert.NotEmpty(labels);
                        foreach (TextBlock label in labels)
                        {
                            AssertLabelNotClipped(label, uiStyle + "/插件页");
                        }
                    }
                    finally
                    {
                        window.Close();
                        Dispatcher.UIThread.RunJobs();
                    }

                    // 无类名、固定高度 34 的普通按钮同样走 Ore 基础按钮内边距。
                    var plainLabel = new TextBlock { Text = "测试按钮文字", FontSize = 13 };
                    var button = new Button
                    {
                        Height = 34,
                        Content = new StackPanel
                        {
                            Orientation = Avalonia.Layout.Orientation.Horizontal,
                            Spacing = 7,
                            VerticalAlignment = Avalonia.Layout.VerticalAlignment.Center,
                            Children =
                            {
                                new IconParkIcon { Kind = "IconPlus", Width = 14, Height = 14 },
                                plainLabel,
                            },
                        },
                    };
                    var plainWindow = new Window { Width = 400, Height = 200, Content = button };
                    plainWindow.Show();
                    try
                    {
                        Dispatcher.UIThread.RunJobs();
                        plainWindow.Measure(new Size(400, 200));
                        plainWindow.Arrange(new Rect(0, 0, 400, 200));
                        Dispatcher.UIThread.RunJobs();
                        Assert.Equal(34, button.Bounds.Height);
                        AssertLabelNotClipped(plainLabel, uiStyle + "/普通按钮");
                    }
                    finally
                    {
                        plainWindow.Close();
                        Dispatcher.UIThread.RunJobs();
                    }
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

    private static void AssertLabelNotClipped(TextBlock label, string context)
    {
        double layoutHeight = label.TextLayout?.Height ?? label.DesiredSize.Height;
        Assert.True(layoutHeight > 0, context + " 文本行高应大于 0");
        Assert.True(
            label.Bounds.Height + 0.5 >= layoutHeight,
            $"{context} 按钮文字被裁切：「{label.Text}」显示高度 {label.Bounds.Height:0.##} < 行高 {layoutHeight:0.##}");
    }
}
