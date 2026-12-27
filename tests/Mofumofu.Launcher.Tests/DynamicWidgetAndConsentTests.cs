using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Threading;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Controls.Primitives;
using Avalonia.Interactivity;
using Avalonia.Media;
using Avalonia.Threading;
using Avalonia.VisualTree;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Services.Plugins;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Views.Widgets;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

[Trait("Category", "UI")]
public sealed class DynamicWidgetAndConsentTests
{
    private const BindingFlags Flags = BindingFlags.NonPublic | BindingFlags.Instance;

    private static List<object> GetWidgetHosts(HomeView view) =>
        ((IEnumerable)typeof(HomeView).GetField("_widgets", Flags)!.GetValue(view)!)
            .Cast<object>().ToList();

    private static Control GetWidgetHostGrid(object entry) =>
        (Control)entry.GetType().GetProperty("Host")!.GetValue(entry)!;

    private static NekoCard GetWidgetCard(object entry) =>
        (NekoCard)entry.GetType().GetProperty("Card")!.GetValue(entry)!;

    private static Dictionary<string, DesktopWidgetPlacement> GetPlacements(HomeView view) =>
        (Dictionary<string, DesktopWidgetPlacement>)typeof(HomeView)
            .GetField("_placements", Flags)!.GetValue(view)!;

    private static void Layout(Window window, HomeView view)
    {
        Dispatcher.UIThread.RunJobs();
        window.Measure(new Size(1400, 900));
        window.Arrange(new Rect(0, 0, 1400, 900));
        Dispatcher.UIThread.RunJobs();
    }

    [Fact]
    public void DynamicWidget_keeps_placement_move_context_menu_and_inner_border_across_lifecycle()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalRoot = YamlRead.DataRoot;
            var originalPages = settings.DesktopWidgetPages;
            var originalWidgets = settings.DesktopWidgets;
            int originalVersion = settings.DesktopLayoutVersion;
            int originalActive = settings.ActiveDesktopWidgetPage;
            DirectoryInfo? root = null;
            Window? window = null;
            IDisposable? token = null;

            const string dynId = "ZzzProbeWidget.todo";
            try
            {
                root = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "test-data", "dyn-widget-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;
                Localization.Localization.Initialize();

                // 模拟重启：插件尚未注册小组件，但磁盘布局里已经存了它的位置。
                settings.DesktopLayoutVersion = 10;
                settings.ActiveDesktopWidgetPage = 0;
                settings.DesktopWidgetPages = new List<DesktopWidgetPage>
                {
                    new()
                    {
                        Id = "page-1",
                        Name = "1",
                        Widgets = new List<DesktopWidgetPlacement>
                        {
                            new() { Id = dynId, X = 4, Y = 2, W = 6, H = 4 },
                        },
                    },
                };
                settings.DesktopWidgets = settings.DesktopWidgetPages[0].Widgets.ToList();

                var view = new HomeView();
                window = new Window { Width = 1400, Height = 900, Content = view };
                window.Show();
                Layout(window, view);

                Assert.True(GetPlacements(view).ContainsKey(dynId), "启动时尚未注册的动态组件位置不应被丢弃");
                Assert.Contains(settings.DesktopWidgetPages[0].Widgets, p => p.Id == dynId);
                Assert.Contains(settings.DesktopWidgets, p => p.Id == dynId);

                // 插件随后注册小组件：直接按原位置显示出来，并带右键菜单与内 Border。
                token = WidgetRegistry.RegisterDynamic(
                    dynId, "探针小组件", "描述", () => new StackPanel { Children = { new TextBlock { Text = "内容" } } }, 4, 3);
                Layout(window, view);

                var entry = GetWidgetHosts(view).Single(e =>
                    ((WidgetDefinition)e.GetType().GetProperty("Definition")!.GetValue(e)!).Id == dynId);
                Control hostGrid = GetWidgetHostGrid(entry);
                Assert.True(hostGrid.IsVisible);
                Assert.Equal(4, GetPlacements(view)[dynId].X);
                Assert.Equal(2, GetPlacements(view)[dynId].Y);

                ContextMenu? menu = hostGrid.ContextMenu;
                Assert.NotNull(menu);
                var items = menu!.ItemsSource!.Cast<object>().ToList();
                Assert.Contains(items, m => (string)m.GetType().GetProperty("Header")!.GetValue(m)! == "移除组件");

                Control innerContent = GetWidgetCard(entry).Content as Control
                    ?? throw new Xunit.Sdk.XunitException("卡片内容为空");
                Assert.IsType<Border>(innerContent);
                Assert.Equal(new Thickness(16, 14, 16, 14), ((Border)innerContent).Padding);

                // 模拟插件重载先注销再注册：摆放位置不被清掉也不丢持久化。
                token.Dispose();
                token = null;
                Layout(window, view);
                Assert.True(GetPlacements(view).ContainsKey(dynId));
                Assert.Contains(LocalSettings.Current.DesktopWidgetPages[0].Widgets, p => p.Id == dynId);

                token = WidgetRegistry.RegisterDynamic(
                    dynId, "探针小组件", "描述", () => new StackPanel(), 4, 3);
                Layout(window, view);
                Assert.True(GetWidgetHostGrid(GetWidgetHosts(view).Single(e =>
                    ((WidgetDefinition)e.GetType().GetProperty("Definition")!.GetValue(e)!).Id == dynId)).IsVisible);

                // 右键菜单「移除组件」可真正从桌面移除并清掉持久化位置。
                var entryAfter = GetWidgetHosts(view).Single(e =>
                    ((WidgetDefinition)e.GetType().GetProperty("Definition")!.GetValue(e)!).Id == dynId);
                ContextMenu menuAfter = GetWidgetHostGrid(entryAfter).ContextMenu!;
                var removeItem = menuAfter.ItemsSource!.Cast<object>()
                    .First(m => (string)m.GetType().GetProperty("Header")!.GetValue(m)! == "移除组件");
                var clickEvent = (typeof(MenuItem).GetField("ClickEvent", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)
                                  ?? typeof(MenuItem).GetProperty("ClickEvent", BindingFlags.Public | BindingFlags.Static)?.GetValue(null)) as RoutedEvent
                                 ?? Button.ClickEvent;
                ((MenuItem)removeItem).RaiseEvent(new RoutedEventArgs(clickEvent));

                for (int i = 0; i < 100 && GetPlacements(view).ContainsKey(dynId); i++)
                {
                    Dispatcher.UIThread.RunJobs();
                    Thread.Sleep(20);
                }
                Assert.False(GetPlacements(view).ContainsKey(dynId));
                Assert.DoesNotContain(LocalSettings.Current.DesktopWidgetPages[0].Widgets, p => p.Id == dynId);
            }
            finally
            {
                token?.Dispose();
                if (window is not null)
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }

                settings.DesktopWidgetPages = originalPages;
                settings.DesktopWidgets = originalWidgets;
                settings.DesktopLayoutVersion = originalVersion;
                settings.ActiveDesktopWidgetPage = originalActive;
                YamlRead.DataRoot = originalRoot;
                try { root?.Delete(recursive: true); } catch { }
            }
        });
    }

    [Fact]
    public void ConsentDialog_warning_and_permission_text_wrap_without_overflowing()
    {
        HeadlessUi.Run(() =>
        {
            var runtime = new PluginRuntime
            {
                Manifest = new PluginManifest
                {
                    Id = "TestConsentOverflowProbe",
                    Name = "超长插件名称布局验证示例插件",
                    Version = "1.0.0",
                    Author = "Mofumofu",
                    Directory = string.Empty,
                    Permissions = { "notify", "an.unknown.extra.long.permission.zone.name" },
                },
            };

            object? captured = null;
            Action<string, object, Control?> handler = (_, content, _) => captured = content;
            Shell.DialogRequested += handler;
            Window? window = null;
            try
            {
                PluginsView.ShowConsentDialog(runtime);
                Assert.NotNull(captured);
                var stack = Assert.IsType<StackPanel>(captured);
                window = new Window { Width = 480, Height = 900, Content = stack };
                window.Show();
                Dispatcher.UIThread.RunJobs();
                window.Measure(new Size(480, 900));
                window.Arrange(new Rect(0, 0, 480, 900));
                Dispatcher.UIThread.RunJobs();

                var warningCard = Assert.IsType<Border>(stack.Children[0]);
                var warningText = warningCard.GetVisualDescendants().OfType<TextBlock>()
                    .First(t => (t.Text ?? string.Empty).Contains("插件与启动器拥有相同系统权限"));

                Assert.True(warningText.Bounds.Height > 30,
                    $"警告红字应当在卡片内换行（高度={warningText.Bounds.Height}）");
                Assert.True(warningText.Bounds.Right <= warningCard.Bounds.Right - warningCard.Padding.Right + 2,
                    $"警告红字右边界溢出卡片：text={warningText.Bounds.Right}, card={warningCard.Bounds.Right}");

                foreach (TextBlock text in stack.GetVisualDescendants().OfType<TextBlock>())
                {
                    Assert.True(text.Bounds.Right <= stack.Bounds.Left + stack.Bounds.Width + 2,
                        $"文本「{text.Text}」右边界溢出弹窗：{text.Bounds.Right}");
                }
            }
            finally
            {
                Shell.DialogRequested -= handler;
                if (window is not null)
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
        });
    }
}
