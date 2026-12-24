using System;
using System.Collections;
using System.IO;
using System.Reflection;
using Avalonia;
using Avalonia.Controls;
using Avalonia.Threading;
using MofuCore.Config;
using Mofumofu.Launcher.Services;
using Mofumofu.Launcher.Views;
using Mofumofu.Launcher.Views.Widgets;
using NekoUI.Controls;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 常驻毛玻璃表面的内存边界：窗口外壳（标题栏 / 底栏 / 页签胶囊）改用 Volatile 采样，
/// 卡片与弹层仍走 Retained；主页小组件内层 Border 的原生模糊必须被外层 NekoCard 取代。
/// 依据见 docs/PERFORMANCE_OPTIMIZATION.md 第 21 节。
/// </summary>
[Trait("Category", "UI")]
public sealed class HomeWidgetGlassTests
{
    [Fact]
    public void ChromeSurfacesUseTheVolatileCacheWhileContentSurfacesStayRetained()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            bool originalPersistence = LocalSettings.SuppressPersistence;
            bool originalGlass = GlassEffects.Enabled;
            try
            {
                LocalSettings.SuppressPersistence = true;
                settings.UiStyle = "neko";
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");
                GlassEffects.SetEnabled(true);
                Assert.True(GlassEffects.BlurActive);

                foreach (string name in new[] { "PART_TitleBar", "StartBar", "WidgetPageCapsule" })
                {
                    var chrome = new Border { Name = name };
                    GlassEffects.ApplyToCardSurface(chrome);
                    Assert.NotNull(chrome.BackdropEffect);
                    Assert.NotNull(chrome.BackdropEffectCache);
                    Assert.NotSame(NekoGlass.RetainedCache, chrome.BackdropEffectCache);
                }

                var content = new Border { Name = "DetailPanel" };
                GlassEffects.ApplyToCardSurface(content);
                Assert.NotNull(content.BackdropEffect);
                Assert.Same(NekoGlass.RetainedCache, content.BackdropEffectCache);
            }
            finally
            {
                if (GlassEffects.Enabled != originalGlass) GlassEffects.SetEnabled(originalGlass);
                LocalSettings.SuppressPersistence = originalPersistence;
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }

    [Fact]
    public void WidgetInnerBordersDropTheNativeBackdropTheirGlassCardReplaces()
    {
        HeadlessUi.Run(() =>
        {
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            string originalRoot = YamlRead.DataRoot;
            bool originalPersistence = LocalSettings.SuppressPersistence;
            bool originalGlass = GlassEffects.Enabled;
            DirectoryInfo? root = null;
            try
            {
                root = Directory.CreateDirectory(Path.Combine(
                    AppContext.BaseDirectory, "test-data", "home-widget-glass-" + Guid.NewGuid().ToString("N")));
                YamlRead.DataRoot = root.FullName;
                LocalSettings.SuppressPersistence = true;
                settings.UiStyle = "neko";
                settings.Theme = "dark";
                ThemeManager.Apply("dark", "klein");
                GlassEffects.SetEnabled(true);
                Assert.True(GlassEffects.BlurActive);

                // 工厂先给内层 Border 套上原生模糊；折进外层 NekoCard 并透明化后，这层必须被摘掉。
                Border factory = WidgetChrome.Card(new TextBlock { Text = "probe" });
                Assert.NotNull(factory.BackdropEffect);

                var view = new HomeView();
                var window = new Window { Width = 1400, Height = 900, Content = view };
                window.Show();
                try
                {
                    Dispatcher.UIThread.RunJobs();
                    window.Measure(new Size(1400, 900));
                    window.Arrange(new Rect(0, 0, 1400, 900));
                    Dispatcher.UIThread.RunJobs();

                    var widgets = (IEnumerable)typeof(HomeView)
                        .GetField("_widgets", BindingFlags.NonPublic | BindingFlags.Instance)!.GetValue(view)!;
                    int checkedWidgets = 0;
                    foreach (object widget in widgets)
                    {
                        object? cardObject = widget.GetType().GetProperty("Card")!.GetValue(widget);
                        var card = Assert.IsType<NekoCard>(cardObject);
                        if (card.Content is not Border inner) continue;
                        Assert.Null(inner.BackdropEffect);
                        Assert.Null(inner.BackdropEffectCache);
                        checkedWidgets++;
                    }

                    Assert.True(checkedWidgets > 0);
                }
                finally
                {
                    window.Close();
                    Dispatcher.UIThread.RunJobs();
                }
            }
            finally
            {
                YamlRead.DataRoot = originalRoot;
                LocalSettings.SuppressPersistence = originalPersistence;
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                if (GlassEffects.Enabled != originalGlass) GlassEffects.SetEnabled(originalGlass);
                ThemeManager.Apply(originalTheme, settings.AccentColor);
                try { root?.Delete(recursive: true); }
                catch (IOException) { }
                catch (UnauthorizedAccessException) { }
            }
        });
    }
}
