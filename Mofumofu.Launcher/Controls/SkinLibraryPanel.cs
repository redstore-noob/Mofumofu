using System;
using System.Threading;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Media.Imaging;
using Mofumofu.Launcher.Models;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Controls;

/// <summary>
/// 离线皮肤库面板：网格展示客户端内置皮肤，点击某一件时通过 <see cref="PickRequested"/> 通知外部。
/// 由调用方放进弹窗，并在事件里完成换肤。
/// </summary>
internal sealed class SkinLibraryPanel : UserControl
{
    /// <summary>用户选中了一件内置皮肤。</summary>
    public event EventHandler<OfflineSkinChoice>? PickRequested;

    public SkinLibraryPanel()
    {
        var grid = new WrapPanel
        {
            Orientation = Orientation.Horizontal,
            MaxWidth = 472,
            ItemWidth = 108,
            ItemHeight = 104,
        };

        Content = new StackPanel
        {
            Spacing = 12,
            Width = 480,
            Children =
            {
                new TextBlock
                {
                    Text = L.T("Account.Library.Title", "离线皮肤库"),
                    FontSize = 15,
                    FontWeight = FontWeight.SemiBold,
                },
                new TextBlock
                {
                    Text = L.T("Account.Library.Hint", "选择一件内置皮肤用于本地预览（从客户端资源中读取）。"),
                    FontSize = 11,
                    Foreground = ThemeTokens.Brush("NekoDimBrush"),
                    TextWrapping = TextWrapping.Wrap,
                },
                grid,
            },
        };

        foreach (var choice in SkinTextureService.Catalog)
        {
            var fallback = new TextBlock
            {
                Text = choice.Initial,
                FontSize = 18,
                FontWeight = FontWeight.SemiBold,
                Foreground = ThemeTokens.Brush("NekoMutedBrush"),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            };
            var image = new Image
            {
                Stretch = Stretch.Uniform,
                IsVisible = false,
            };
            RenderOptions.SetBitmapInterpolationMode(image, BitmapInterpolationMode.None);

            var tile = new Button
            {
                Classes = { "tile" },
                Margin = new Thickness(0, 0, 6, 6),
                Width = 102,
                Height = 98,
                Content = new StackPanel
                {
                    Spacing = 6,
                    Children =
                    {
                        new Border
                        {
                            Width = 48,
                            Height = 48,
                            CornerRadius = NekoShape.IconContainer,
                            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
                            ClipToBounds = true,
                            Child = new Panel { Children = { fallback, image } },
                        },
                        new TextBlock
                        {
                            Text = choice.DisplayName,
                            FontSize = 11,
                            HorizontalAlignment = HorizontalAlignment.Center,
                        },
                    },
                },
            };

            tile.Click += (_, _) => PickRequested?.Invoke(this, choice);

            grid.Children.Add(tile);
            _ = LoadThumbnailAsync(choice, image, fallback);
        }

        // 皮肤库逐张入场，避免一次性铺满整屏
        UiAnimations.Stagger(grid.Children, step: 26, milliseconds: 180, offsetY: 8);
    }

    /// <summary>缩略图异步补位：读到贴图后用头部替换首字母占位。</summary>
    private static async Task LoadThumbnailAsync(OfflineSkinChoice choice, Image image, TextBlock fallback)
    {
        try
        {
            var bytes = await SkinTextureService.ResolveCatalogBytesAsync(choice, CancellationToken.None);
            if (bytes is null) return;

            var head = AccountView.CreateHeadBitmap(bytes);
            if (head is null) return;

            image.Source = head;
            image.IsVisible = true;
            fallback.IsVisible = false;
        }
        catch (Exception error)
        {
            AccountView.SkinLog($"thumbnail failed for {choice.Id}", error);
        }
    }
}
