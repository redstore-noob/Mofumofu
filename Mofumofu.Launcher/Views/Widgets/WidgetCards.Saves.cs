using System;
using System.Collections.Generic;
using System.Linq;
using System.Threading.Tasks;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Input;
using Avalonia.Layout;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using NekoUI.Services;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Views.Widgets;

internal static partial class WidgetCards
{
    /// <summary>占位色块用的主题令牌组合：按存档名散列取一个，避免所有占位块长得一样。</summary>
    private static readonly (string Background, string Foreground)[] SavePlaceholderPalette =
    [
        ("NekoAccentSoftBrush", "NekoAccentBrush"),
        ("NekoInfoSoftBrush", "NekoInfoBrush"),
        ("NekoSuccessSoftBrush", "NekoSuccessBrush"),
        ("NekoWarningSoftBrush", "NekoWarningBrush"),
        ("NekoDangerSoftBrush", "NekoDangerBrush"),
    ];

    /// <summary>
    /// 存档缩略图：列出最近玩的存档，给出世界预览图，
    /// 点一下就启动存档所在实例并尽量直接进入该世界。
    /// </summary>
    public static Control SaveGallery(WidgetSizeContext size)
    {
        var busy = false;

        var gridHost = new Grid { ColumnSpacing = 8, RowSpacing = 8 };
        var listHost = new StackPanel { Spacing = 4 };
        var instanceHost = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 6 };

        var galleryHost = new Grid();
        galleryHost.Children.Add(gridHost);
        galleryHost.Children.Add(listHost);

        var empty = WidgetChrome.Empty(L.T("Home.SaveGallery.EmptyHint", "暂无存档截图"));
        empty.IsVisible = false;

        var body = new StackPanel { Spacing = 8 };
        body.Children.Add(instanceHost);
        body.Children.Add(galleryHost);
        body.Children.Add(empty);

        var actions = new StackPanel { Orientation = Orientation.Horizontal, Spacing = 2, VerticalAlignment = VerticalAlignment.Center };
        var (card, valueText) = WidgetChrome.CardWithValue(
            L.T("Home.SaveGallery.Loading", "扫描中…"),
            actions,
            body);
        body.Children.Add(WidgetChrome.Line(valueText, actions));

        // 断点决定排布：窄尺寸一行一个，中等两列，宽尺寸三列并额外列出最近玩的实例。
        int columns = size.IsSmall ? 1 : size.IsMedium ? 2 : 3;
        int limit = size.IsSmall ? 4 : size.IsMedium ? 6 : 9;
        bool showMeta = !size.IsSmall;
        bool showInstances = size.IsLarge;

        async void Refresh()
        {
            if (busy) return;
            busy = true;
            try
            {
                var worlds = await WidgetBackend.LoadAllWorldsAsync();
                var instances = await Task.Run(() => InstanceCatalog.Scan());

                valueText.Text = L.T("Home.SaveGallery.Count", "{0} 个存档", worlds.Count);

                RenderInstances(instances);
                RenderWorlds(worlds.Take(limit).ToList());
            }
            catch
            {
                valueText.Text = L.T("Home.SaveGallery.Count", "{0} 个存档", 0);
                gridHost.Children.Clear();
                listHost.Children.Clear();
                gridHost.IsVisible = false;
                listHost.IsVisible = false;
                empty.IsVisible = true;
            }
            finally
            {
                busy = false;
            }
        }

        void RenderInstances(IReadOnlyList<InstanceSnapshot> instances)
        {
            instanceHost.Children.Clear();
            instanceHost.IsVisible = showInstances && instances.Count > 0;
            if (!instanceHost.IsVisible) return;

            instanceHost.Children.Add(WidgetChrome.Caption(L.T("Home.SaveGallery.RecentInstances", "最近玩的实例")));

            foreach (var instance in instances.Take(3))
            {
                instanceHost.Children.Add(WidgetChrome.ChipButton(
                    instance.Name,
                    "IconPlay",
                    () => WidgetQuickLaunch.Launch(
                        instance.Id,
                        [],
                        L.T("Home.SaveGallery.InstanceLaunched", "正在启动 {0}", instance.Name))));
            }
        }

        void RenderWorlds(IReadOnlyList<WidgetBackend.InstanceWorldInfo> items)
        {
            gridHost.Children.Clear();
            listHost.Children.Clear();

            bool any = items.Count > 0;
            empty.IsVisible = !any;
            gridHost.IsVisible = any && !size.IsSmall;
            listHost.IsVisible = any && size.IsSmall;
            if (!any) return;

            if (size.IsSmall)
            {
                foreach (var item in items)
                {
                    listHost.Children.Add(BuildSaveRow(item));
                }

                return;
            }

            gridHost.ColumnDefinitions = new ColumnDefinitions(string.Join(",", Enumerable.Repeat("*", columns)));
            int rows = Math.Max(1, (items.Count + columns - 1) / columns);
            gridHost.RowDefinitions = new RowDefinitions(string.Join(",", Enumerable.Repeat("Auto", rows)));

            for (int index = 0; index < items.Count; index++)
            {
                var tile = BuildSaveTile(items[index], showMeta);
                Grid.SetRow(tile, index / columns);
                Grid.SetColumn(tile, index % columns);
                gridHost.Children.Add(tile);
            }
        }

        actions.Children.Add(WidgetChrome.IconButton("IconFluentArrowClockwise",
            L.T("Home.SaveGallery.RefreshTip", "重新扫描存档"), () => Refresh()));

        WidgetChrome.OnBecameVisible(card, Refresh);
        Refresh();
        return card;
    }

    /// <summary>窄尺寸下的一行：缩略图 + 存档名 + 直接进入。</summary>
    private static Control BuildSaveRow(WidgetBackend.InstanceWorldInfo item)
    {
        var thumbnail = BuildSaveThumbnail(item.World, 30);

        var title = WidgetChrome.Text(item.World.Name, WidgetChrome.BodySize, "NekoTextBrush", FontWeight.SemiBold);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.MaxLines = 1;
        title.VerticalAlignment = VerticalAlignment.Center;

        var play = WidgetChrome.IconButton("IconPlay",
            L.T("Home.SaveGallery.PlayTip", "启动并进入「{0}」", item.World.Name),
            () => LaunchSave(item), 24);
        play.VerticalAlignment = VerticalAlignment.Center;

        var row = new Grid { ColumnDefinitions = new ColumnDefinitions("Auto,*,Auto") };
        row.Children.Add(thumbnail);
        Grid.SetColumn(title, 1);
        title.Margin = new Thickness(8, 0, 6, 0);
        row.Children.Add(title);
        Grid.SetColumn(play, 2);
        row.Children.Add(play);

        return row;
    }

    /// <summary>中 / 宽尺寸下的一格：预览图 + 存档名 + 归属实例与时间。</summary>
    private static Control BuildSaveTile(WidgetBackend.InstanceWorldInfo item, bool showMeta)
    {
        var thumbnail = BuildSaveThumbnail(item.World, showMeta ? 66 : 52);

        var title = WidgetChrome.Text(item.World.Name, WidgetChrome.BodySize, "NekoTextBrush", FontWeight.SemiBold);
        title.TextTrimming = TextTrimming.CharacterEllipsis;
        title.MaxLines = 1;

        var content = new StackPanel { Spacing = 5 };
        content.Children.Add(thumbnail);
        content.Children.Add(title);

        if (showMeta)
        {
            var owner = item.InstanceId ?? L.T("Home.SaveGallery.Shared", "默认实例");
            content.Children.Add(WidgetChrome.Caption(L.T("Home.SaveGallery.Meta", "{0} · {1}",
                owner, item.World.LastWrite.ToString("MM-dd HH:mm"))));
        }

        var tile = new Border
        {
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            CornerRadius = UiShapes.Chip,
            Padding = new Thickness(7, 6),
            Child = content,
            Cursor = new Cursor(StandardCursorType.Hand),
        };

        ToolTip.SetTip(tile, L.T("Home.SaveGallery.PlayTip", "启动并进入「{0}」", item.World.Name));
        tile.PointerPressed += (_, e) =>
        {
            if (!e.GetCurrentPoint(tile).Properties.IsLeftButtonPressed) return;
            e.Handled = true;
            LaunchSave(item);
        };

        return tile;
    }

    private static void LaunchSave(WidgetBackend.InstanceWorldInfo item) =>
        WidgetQuickLaunch.LaunchWorld(
            item.InstanceId,
            item.World.Name,
            item.InstanceVersion,
            L.T("Home.SaveGallery.Entering", "正在进入「{0}」", item.World.Name));

    /// <summary>
    /// 存档预览图：优先用世界目录里的 icon.png，没有就画一个占位色块。
    /// </summary>
    private static Control BuildSaveThumbnail(WidgetBackend.WorldInfo world, double height)
    {
        var image = new Image
        {
            Stretch = Stretch.UniformToFill,
            HorizontalAlignment = HorizontalAlignment.Stretch,
            VerticalAlignment = VerticalAlignment.Stretch,
        };

        var host = new Border
        {
            Height = height,
            CornerRadius = UiShapes.Thumbnail,
            ClipToBounds = true,
            Background = ThemeTokens.Brush("NekoFieldSoftBrush"),
            Child = image,
        };

        string? path = world.ThumbnailPath;
        if (string.IsNullOrEmpty(path))
        {
            host.Child = BuildSavePlaceholder(world.Name);
            return host;
        }

        var cached = ScreenshotLibrary.Peek(path, 160);
        if (cached is not null)
        {
            image.Source = cached;
            return host;
        }

        _ = LoadAsync();

        async Task LoadAsync()
        {
            var bitmap = await ScreenshotLibrary.LoadThumbnailAsync(path, 160).ConfigureAwait(false);
            if (bitmap is null) return;

            await Dispatcher.UIThread.InvokeAsync(() =>
            {
                if (image.Parent is null) return;
                image.Source = bitmap;
            });
        }

        return host;
    }

    /// <summary>没有预览图时的兜底：世界名首字母 + 主题色块。</summary>
    private static Control BuildSavePlaceholder(string worldName)
    {
        string name = worldName ?? string.Empty;
        string initial = name.Length > 0 ? name[..1].ToUpperInvariant() : "?";
        var (background, foreground) = SavePlaceholderPalette[Math.Abs(name.GetHashCode()) % SavePlaceholderPalette.Length];

        return new Border
        {
            Background = ThemeTokens.Brush(background),
            CornerRadius = UiShapes.Thumbnail,
            Child = new TextBlock
            {
                Text = initial,
                FontSize = 18,
                FontWeight = FontWeight.Bold,
                Foreground = ThemeTokens.Brush(foreground),
                HorizontalAlignment = HorizontalAlignment.Center,
                VerticalAlignment = VerticalAlignment.Center,
            },
        };
    }
}
