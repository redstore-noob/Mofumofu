using System;
using System.Collections;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Reflection;
using System.Runtime.CompilerServices;
using System.Runtime.Loader;
using System.Text.RegularExpressions;
using System.Threading;
using Avalonia;
using Avalonia.Media;
using Avalonia.Threading;
using Mofumofu.Launcher.Services;
using OreUI.Services;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// OreUI 主题回归：静态缓存不能钉死在非 UI 线程；样式引用的色板键必须在深浅两套里都定义；
/// 先挂浅色再卸载也不能留下 Ore 资源。
/// </summary>
[Trait("Category", "UI")]
public class Round3OreUiThemeTests
{
    private static void CollectForeignAvaloniaObjects(object? value, string path, List<string> pinned, int depth = 0)
    {
        if (value is null || value is string || depth > 4) return;
        if (value is AvaloniaObject avaloniaObject)
        {
            // AvaloniaObject 在构造时捕获 Dispatcher.CurrentDispatcher；非 UI 线程创建的对象不能在 UI 线程使用。
            if (!ReferenceEquals(avaloniaObject.Dispatcher, Dispatcher.UIThread))
                pinned.Add(path + "(" + avaloniaObject.GetType().Name + ")");
            return;
        }

        if (value is IDictionary dictionary)
        {
            foreach (DictionaryEntry entry in dictionary)
            {
                CollectForeignAvaloniaObjects(entry.Value, path + "[" + entry.Key + "]", pinned, depth + 1);
            }
            return;
        }

        if (value is IEnumerable enumerable)
        {
            int index = 0;
            foreach (object? item in enumerable)
            {
                CollectForeignAvaloniaObjects(item, path + "[" + index + "]", pinned, depth + 1);
                index++;
                if (index > 4096) break;
            }
        }
    }

    [Fact]
    public void Ore_theme_static_cache_holds_no_avalonia_objects_from_non_ui_thread()
    {
        string oreDll = typeof(OreTheme).Assembly.Location;
        var alc = new AssemblyLoadContext("Round3OreUiThemeProbe", isCollectible: true);
        var pinned = new List<string>();
        Exception? failure = null;

        var thread = new Thread(() =>
        {
            try
            {
                Assembly assembly = alc.LoadFromAssemblyPath(oreDll);
                Type themeType = assembly.GetType("OreUI.Services.OreTheme", throwOnError: true)!;
                // 在后台线程首次触发静态构造：静态字段里构造的任何 AvaloniaObject 都会归属这条线程的 Dispatcher。
                themeType.GetMethod("CreateScopeResources", BindingFlags.Public | BindingFlags.Static)!
                    .Invoke(null, new object[] { false });
                foreach (FieldInfo field in themeType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    CollectForeignAvaloniaObjects(field.GetValue(null), "OreTheme." + field.Name, pinned);
                }

                Type paletteType = assembly.GetType("OreUI.Services.OrePalette", throwOnError: true)!;
                _ = paletteType.GetProperty("Tokens", BindingFlags.Public | BindingFlags.Static)!.GetValue(null);
                foreach (FieldInfo field in paletteType.GetFields(BindingFlags.Static | BindingFlags.Public | BindingFlags.NonPublic))
                {
                    CollectForeignAvaloniaObjects(field.GetValue(null), "OrePalette." + field.Name, pinned);
                }
            }
            catch (Exception ex)
            {
                failure = ex;
            }
        })
        {
            IsBackground = true,
            Name = "ore-theme-affinity-probe",
        };

        thread.Start();
        Assert.True(thread.Join(TimeSpan.FromSeconds(20)), "后台线程加载 OreUI 类型超时");
        Assert.Null(failure);
        Assert.True(pinned.Count == 0,
            "OreTheme 静态字段缓存了在非 UI 线程创建的 Avalonia 对象（换到 UI 线程使用会抛跨线程访问异常）："
            + string.Join(", ", pinned.Take(6)) + (pinned.Count > 6 ? $" 等共 {pinned.Count} 项" : string.Empty));

        alc.Unload();
    }

    private static string RepoPath(string relativePath, [CallerFilePath] string sourceFile = "")
    {
        // 产物写到仓库外（例如 --artifacts-path %TEMP%\...）时 AppContext.BaseDirectory 不在仓库树下，
        // 因此依次从程序目录、当前目录、本测试源文件所在位置向上查找仓库根目录。
        foreach (string? start in new[] { AppContext.BaseDirectory, Environment.CurrentDirectory, Path.GetDirectoryName(sourceFile) })
        {
            if (string.IsNullOrEmpty(start)) continue;
            for (DirectoryInfo? dir = new(start); dir is not null; dir = dir.Parent)
            {
                if (!File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx"))) continue;
                return Path.Combine(dir.FullName, relativePath);
            }
        }
        throw new FileNotFoundException("找不到仓库根目录：" + relativePath);
    }

    [Fact]
    public void Ore_controls_only_reference_tokens_defined_for_both_light_and_dark()
    {
        // .axaml 会被 Avalonia 编译成 XAML 资源，运行时 AssetLoader 不暴露编译后的 xaml 源码；
        // 这里直接读取仓库里的样式源文件来核对引用的色板键。
        string xaml = File.ReadAllText(RepoPath("OreUI/Themes/OreControls.axaml"));

        var referenced = Regex.Matches(xaml, @"\{DynamicResource\s+(Ore[A-Za-z0-9_]+)\}")
            .Select(match => match.Groups[1].Value)
            .Distinct()
            .OrderBy(key => key, StringComparer.Ordinal)
            .ToList();
        Assert.NotEmpty(referenced);

        IReadOnlyDictionary<string, string[]> dark = OrePalette.OreTokensFor(light: false);
        IReadOnlyDictionary<string, string[]> light = OrePalette.OreTokensFor(light: true);
        Assert.Equal(
            dark.Keys.OrderBy(key => key, StringComparer.Ordinal),
            light.Keys.OrderBy(key => key, StringComparer.Ordinal));

        // 字体族等非色板令牌定义在 OreTheme.axaml 的 Styles.Resources 里。
        string themeXaml = File.ReadAllText(RepoPath("OreUI/Themes/OreTheme.axaml"));
        var themeKeys = Regex.Matches(themeXaml, @"x:Key=""(Ore[A-Za-z0-9_]+)""")
            .Select(match => match.Groups[1].Value)
            .ToHashSet(StringComparer.Ordinal);

        foreach (string key in referenced)
        {
            if (dark.ContainsKey(key)) continue;
            Assert.True(themeKeys.Contains(key), "样式引用的令牌既不在 Ore 色板也不在 OreTheme.axaml 资源中：" + key);
        }

        foreach (IReadOnlyDictionary<string, string[]> tokens in new[] { dark, light })
        {
            foreach (var (key, stops) in tokens)
            {
                Assert.True(stops.Length > 0, "色板键没有色值：" + key);
                foreach (string hex in stops) Color.Parse(hex);
            }
        }
    }

    private static object? FindAppResource(Application app, string key)
        => app.TryGetResource(key, null, out object? value) ? value : null;

    [Fact]
    public void Light_first_attach_and_detach_leaves_no_ore_resource_residue()
    {
        HeadlessUi.Run(() =>
        {
            var app = Application.Current!;
            var settings = LocalSettings.Current;
            string originalStyle = settings.UiStyle;
            string originalTheme = settings.Theme;
            try
            {
                settings.UiStyle = "oreui";
                settings.Theme = "light";
                ThemeManager.Apply("light", "klein");
                Assert.True(OreTheme.IsAttached);
                Assert.True(OreTheme.VariantLight);
                Assert.Equal(Color.Parse("#FFFFFF"), Assert.IsType<SolidColorBrush>(FindAppResource(app, "OrePanelBrush")).Color);
                Assert.Equal(Color.Parse("#387E24"), Assert.IsType<SolidColorBrush>(FindAppResource(app, "OreAccentBrush")).Color);
                Assert.Equal(new CornerRadius(0), Assert.IsType<CornerRadius>(FindAppResource(app, "ShapeButton")));

                settings.UiStyle = "neko";
                ThemeManager.Apply("light", "klein");
                Assert.False(OreTheme.IsAttached);
                Assert.Null(OreTheme.VariantLight);
                Assert.False(app.Resources.TryGetResource("OrePanelBrush", null, out _),
                    "卸载 OreUI 后应用资源里不应残留 Ore 画刷");
                Assert.False(app.Resources.TryGetResource("OreAccentBrush", null, out _),
                    "卸载 OreUI 后应用资源里不应残留 Ore 画刷");
            }
            finally
            {
                settings.UiStyle = originalStyle;
                settings.Theme = originalTheme;
                ThemeManager.Apply(originalTheme, settings.AccentColor);
            }
        });
    }
}
