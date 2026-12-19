using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Views.Widgets;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 主页小组件默认布局回归：NekoUI 与 OreUI 共用同一份默认网格（20 列 × 9 行）
/// 与同一份默认占位，两套界面下网格尺寸、组件位置和宿主边界必须完全一致。
/// </summary>
[Trait("Category", "UI")]
public sealed class HomeWidgetLayoutTests
{
    [Fact]
    public void BothUiStylesUseSameDefaultGridAndWidgetPlacements()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            int originalColumns = settings.HomeGridColumns;
            int originalRows = settings.HomeGridRows;
            bool originalFreeScroll = settings.HomeFreeScroll;
            int originalVersion = settings.DesktopLayoutVersion;
            var originalPages = settings.DesktopWidgetPages;
            var originalWidgets = settings.DesktopWidgets;
            int originalActivePage = settings.ActiveDesktopWidgetPage;
            string originalRoot = YamlRead.DataRoot;
            DirectoryInfo? root = null;
            try
            {
                root = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "test-data", "home-layout-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;
                Localization.Localization.Initialize();
                Localization.Localization.SetLanguage("zh-CN");

                Assert.Equal(20, LocalSettings.DefaultHomeGridColumns);
                Assert.Equal(9, LocalSettings.DefaultHomeGridRows);
                string expectedDefault = string.Join(",", WidgetRegistry.DefaultLayout
                    .OrderBy(item => item.Id)
                    .Select(item => item.Id + ":" + item.X + "," + item.Y + "," + item.W + "," + item.H));

                var results = new List<(string Style, string Grid, string Layout, string Bounds)>();
                foreach (string style in new[] { "neko", "oreui" })
                {
                    settings.UiStyle = style;
                    settings.Theme = "dark";
                    ThemeManager.Apply("dark", "klein");
                    settings.HomeGridColumns = LocalSettings.DefaultHomeGridColumns;
                    settings.HomeGridRows = LocalSettings.DefaultHomeGridRows;
                    settings.HomeFreeScroll = false;
                    settings.DesktopWidgetPages = new List<DesktopWidgetPage>();
                    settings.DesktopWidgets = new List<DesktopWidgetPlacement>();
                    settings.DesktopLayoutVersion = 0;
                    settings.ActiveDesktopWidgetPage = 0;
                    results.Add(ReadHomeLayout(style));
                }

                // 两套界面都得到原始默认网格与默认占位。
                Assert.All(results, result => Assert.Equal("20x9", result.Grid));
                Assert.All(results, result => Assert.Equal(expectedDefault, result.Layout));
                Assert.Equal(results[0].Grid, results[1].Grid);
                Assert.Equal(results[0].Layout, results[1].Layout);
                Assert.Equal(results[0].Bounds, results[1].Bounds);
                Assert.NotEmpty(results[0].Bounds);

                // 用户自定义布局切到另一套界面后保持原样，不会被重置成默认布局。
                settings.DesktopLayoutVersion = 5;
                settings.DesktopWidgetPages = new List<DesktopWidgetPage>
                {
                    new()
                    {
                        Id = "page-1",
                        Name = "1",
                        Widgets = new List<DesktopWidgetPlacement>
                        {
                            new() { Id = "countdown", X = 1, Y = 1, W = 4, H = 3 },
                            new() { Id = "calendar", X = 8, Y = 0, W = 5, H = 4 },
                            new() { Id = "luck", X = 13, Y = 1, W = 4, H = 3 },
                            new() { Id = "clock", X = 14, Y = 5, W = 4, H = 2 },
                        },
                    },
                };
                settings.DesktopWidgets = settings.DesktopWidgetPages[0].Widgets;
                string custom = string.Join(",", settings.DesktopWidgetPages[0].Widgets
                    .OrderBy(item => item.Id)
                    .Select(item => item.Id + ":" + item.X + "," + item.Y + "," + item.W + "," + item.H));
                var customResults = new List<(string Style, string Grid, string Layout, string Bounds)>();
                foreach (string style in new[] { "neko", "oreui", "neko" })
                {
                    settings.UiStyle = style;
                    settings.Theme = "dark";
                    ThemeManager.Apply("dark", "klein");
                    customResults.Add(ReadHomeLayout(style));
                }
                Assert.All(customResults, result => Assert.Equal("20x9", result.Grid));
                Assert.All(customResults, result => Assert.Equal(custom, result.Layout));
                Assert.Equal(customResults[0].Bounds, customResults[1].Bounds);
                Assert.Equal(customResults[0].Bounds, customResults[2].Bounds);
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                settings.HomeGridColumns = originalColumns;
                settings.HomeGridRows = originalRows;
                settings.HomeFreeScroll = originalFreeScroll;
                settings.DesktopLayoutVersion = originalVersion;
                settings.DesktopWidgetPages = originalPages;
                settings.DesktopWidgets = originalWidgets;
                settings.ActiveDesktopWidgetPage = originalActivePage;
                YamlRead.DataRoot = originalRoot;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
                try { root?.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }

    private static (string Style, string Grid, string Layout, string Bounds) ReadHomeLayout(string style)
    {
        var view = new HomeView();
        var window = new Window { Width = 1400, Height = 900, Content = view };
        window.Show();
        try
        {
            Dispatcher.UIThread.RunJobs();
            window.Measure(new Size(1400, 900));
            window.Arrange(new Rect(0, 0, 1400, 900));
            Dispatcher.UIThread.RunJobs();

            var flags = BindingFlags.NonPublic | BindingFlags.Instance;
            int columns = (int)typeof(HomeView).GetField("_cols", flags)!.GetValue(view)!;
            int rows = (int)typeof(HomeView).GetField("_rows", flags)!.GetValue(view)!;
            var placements = (Dictionary<string, DesktopWidgetPlacement>)typeof(HomeView)
                .GetField("_placements", flags)!.GetValue(view)!;
            string layout = string.Join(",", placements.Values
                .OrderBy(item => item.Id)
                .Select(item => item.Id + ":" + item.X + "," + item.Y + "," + item.W + "," + item.H));

            var bounds = new List<string>();
            var widgets = (IEnumerable)typeof(HomeView).GetField("_widgets", flags)!.GetValue(view)!;
            foreach (object widget in widgets)
            {
                Type type = widget.GetType();
                var host = (Control)type.GetProperty("Host")!.GetValue(widget)!;
                if (!host.IsVisible) continue;
                object definition = type.GetProperty("Definition")!.GetValue(widget)!;
                string id = (string)definition.GetType().GetProperty("Id")!.GetValue(definition)!;
                bounds.Add($"{id}:{Canvas.GetLeft(host):0.##},{Canvas.GetTop(host):0.##}," +
                           $"{host.Bounds.Width:0.##}x{host.Bounds.Height:0.##}");
            }
            bounds.Sort(StringComparer.Ordinal);
            return (style, $"{columns}x{rows}", layout, string.Join(" ", bounds));
        }
        finally
        {
            window.Close();
            Dispatcher.UIThread.RunJobs();
        }
    }
}
