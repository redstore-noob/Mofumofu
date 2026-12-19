using System;
using System.Collections.Generic;
using System.IO;
using System.Text.RegularExpressions;
using NekoUI.Controls;
using NekoUI.Controls.Extensions;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 图标体系回归：旧的 MDI 图标体系已整体下线，界面统一走 IconPark 字形表。
/// 这里守住三件事：字形表里的路径都能解析、模板里引用的 Kind 都能在表里命中、旧 MDI 资源不再回流。
/// </summary>
/// <remarks>
/// 字形表在静态初始化时就要把路径解析成几何对象，这一步依赖 Avalonia 平台，
/// 所以断言必须跑在无头 UI 线程里（HeadlessUi.Run）。
/// </remarks>
[Trait("Category", "UI")]
public class IconThemeTests
{
    /// <summary>旧 MDI 数据集里的 Kind 名，全部应当已被 IconPark 图形取代。</summary>
    private static readonly string[] LegacyMdiKinds =
    [
        "Calendar", "Clock", "ChevronLeft", "ChevronRight", "EyeOutline", "EyeOffOutline",
        "Close", "NekoContentCut", "NekoContentCopy", "NekoContentPaste", "NekoSelectAll",
    ];

    /// <summary>找仓库根目录；找不到（例如脱离仓库单独跑测试）就跳过文件扫描。</summary>
    private static string? RepoRoot()
    {
        var dir = new DirectoryInfo(AppContext.BaseDirectory);
        while (dir is not null)
        {
            if (File.Exists(Path.Combine(dir.FullName, "Mofumofu.slnx")))
                return dir.FullName;
            dir = dir.Parent;
        }

        return null;
    }

    private static IEnumerable<string> SourceFiles(string root)
    {
        foreach (var folder in new[] { "NekoUI", "Mofumofu.Launcher" })
        {
            var dir = Path.Combine(root, folder);
            if (!Directory.Exists(dir)) continue;
            foreach (var file in Directory.EnumerateFiles(dir, "*.*", SearchOption.AllDirectories))
            {
                if (file.EndsWith(".axaml", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".xaml", StringComparison.OrdinalIgnoreCase)
                    || file.EndsWith(".cs", StringComparison.OrdinalIgnoreCase))
                {
                    yield return file;
                }
            }
        }
    }

    [Fact]
    public void 字形表里的路径都能解析()
    {
        HeadlessUi.Run(() =>
        {
            Assert.NotEmpty(IconParkGlyphs.ByKey);

            foreach (var (key, shapes) in IconParkGlyphs.ByKey)
            {
                Assert.False(string.IsNullOrWhiteSpace(key));
                Assert.NotEmpty(shapes);

                foreach (var shape in shapes)
                {
                    Assert.NotNull(shape.Geometry);
                }
            }
        });
    }

    [Fact]
    public void 模板引用的图标Kind都能在字形表命中()
    {
        HeadlessUi.Run(() =>
        {
            var root = RepoRoot();
            if (root is null) return;

            var missing = new List<string>();
            foreach (var file in SourceFiles(root))
            {
                var text = File.ReadAllText(file);
                var relative = Path.GetRelativePath(root, file);

                // XAML 属性写法：Kind="IconXxx"
                foreach (Match match in Regex.Matches(text, "Kind=\"(Icon[A-Za-z0-9]+)\""))
                {
                    var kind = match.Groups[1].Value;
                    if (!IconParkGlyphs.ByKey.ContainsKey(kind))
                        missing.Add(relative + " -> " + kind);
                }

                // 标记扩展写法：{extensions:IconParkIcon Kind=IconXxx, Size=24}
                foreach (Match match in Regex.Matches(text, "IconParkIcon Kind=(Icon[A-Za-z0-9]+)"))
                {
                    var kind = match.Groups[1].Value;
                    if (!IconParkGlyphs.ByKey.ContainsKey(kind))
                        missing.Add(relative + " -> " + kind);
                }
            }

            Assert.True(missing.Count == 0, "以下图标 Kind 在字形表里查不到：" + string.Join("; ", missing));
        });
    }

    [Fact]
    public void 旧MDI图标不再存在()
    {
        HeadlessUi.Run(() =>
        {
            foreach (var kind in LegacyMdiKinds)
            {
                Assert.False(IconParkGlyphs.ByKey.ContainsKey(kind), "旧 MDI 图标 " + kind + " 还在字形表里");
            }

            Assert.Null(typeof(IconParkIcon).Assembly.GetType("NekoUI.Controls.NekoInternalIcon"));
        });
    }

    [Fact]
    public void 标记扩展能构造图标()
    {
        HeadlessUi.Run(() =>
        {
            var icon = (IconParkIcon)new IconParkIconExtension("IconCopy", 24).ProvideValue(null!);

            Assert.Equal("IconCopy", icon.Kind);
            Assert.Equal(24, icon.Width);
            Assert.Equal(24, icon.Height);
        });
    }
}
