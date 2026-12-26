using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>
/// 圆角守门：Avalonia 标记里的字面圆角必须落在 NekoUI 统一紧凑阶梯上。
///
/// NekoUI 通用阶梯：0 / 4 / 8 / 9999（圆形或轨道类部件）；标签页激活块的专用 6 只放在 ShapeTabTrigger 组件令牌里；
/// Web 资源仍沿用原 MD3 阶梯：0 / 4 / 8 / 12 / 16 / 28 / 9999。
/// 需要改圆角时只改 <c>NekoUI/Styles/SharedResources.axaml</c> 里的令牌，
/// 视图层一律写 <c>{DynamicResource Shape*}</c>；这里负责把偷写死数字（包括 Setter 的 Value）的行为挡住。
/// </summary>
public class Md3RadiusGuardTests
{
    private static readonly double[] AvaloniaScale = { 0, 4, 8, 9999 };
    private static readonly double[] WebScale = { 0, 4, 8, 12, 16, 28, 9999 };

    private static readonly string[] SkipFolders =
    {
        "bin", "obj", "target", "build", "node_modules", "dist", "publish",
        ".git", ".gradle", ".idea", ".tmp", ".workbuddy", ".dsh-tmp", "docs",
        // gitignored 的本地宣传物料与构建/代理沙盒：不属于仓库源码，跳过以与 CI 干净检出保持一致。
        "promo", "artifacts",
    };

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

    private static IEnumerable<string> SourceFiles(string root, string[] extensions)
    {
        foreach (var file in Directory.EnumerateFiles(root, "*", SearchOption.AllDirectories))
        {
            var relative = file[root.Length..].Replace('\\', '/');
            var segments = relative.Split('/');
            if (segments.Any(s => SkipFolders.Contains(s, StringComparer.OrdinalIgnoreCase)))
                continue;
            if (extensions.Any(e => file.EndsWith(e, StringComparison.OrdinalIgnoreCase)))
                yield return file;
        }
    }

    private static bool OnScale(double value, double[] scale) =>
        scale.Any(step => Math.Abs(step - value) < 0.001);

    [Fact]
    public void AvaloniaMarkupHasNoOffScaleCornerRadius()
    {
        var root = RepoRoot();
        Assert.NotNull(root);

        var attributePattern = new Regex(@"CornerRadius\s*=\s*\""(?<value>[0-9]+(?:\.[0-9]+)?)\""", RegexOptions.Compiled);
        var setterPattern = new Regex(@"Property\s*=\s*\""(?:Badge)?CornerRadius\""\s+Value\s*=\s*\""(?<value>[0-9]+(?:\.[0-9]+)?)\""", RegexOptions.Compiled);
        var offenders = new List<string>();

        foreach (var file in SourceFiles(root!, new[] { ".axaml", ".xaml" }))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in attributePattern.Matches(text))
            {
                if (!double.TryParse(match.Groups["value"].Value, out var value) || OnScale(value, AvaloniaScale))
                    continue;
                offenders.Add($"{Path.GetRelativePath(root!, file)}: CornerRadius=\"{value}\"");
            }
            foreach (Match match in setterPattern.Matches(text))
            {
                if (!double.TryParse(match.Groups["value"].Value, out var value) || OnScale(value, AvaloniaScale))
                    continue;
                offenders.Add($"{Path.GetRelativePath(root!, file)}: Setter CornerRadius Value=\"{value}\"");
            }
        }

        Assert.True(offenders.Count == 0,
            "这些字面圆角不在 NekoUI 统一圆角阶梯（0 / 4 / 8 / 9999）上，请改用 {DynamicResource Shape*}（或 0 直角）:\n" + string.Join("\n", offenders));
    }

    [Fact]
    public void WebStylesHaveNoOffScaleBorderRadius()
    {
        var root = RepoRoot();
        Assert.NotNull(root);

        var pattern = new Regex(@"border-radius\s*:\s*(?<value>[0-9]+(?:\.[0-9]+)?)px", RegexOptions.Compiled);
        var offenders = new List<string>();

        foreach (var file in SourceFiles(root!, new[] { ".css", ".html" }))
        {
            var text = File.ReadAllText(file);
            foreach (Match match in pattern.Matches(text))
            {
                if (!double.TryParse(match.Groups["value"].Value, out var value) || OnScale(value, WebScale))
                    continue;
                offenders.Add($"{Path.GetRelativePath(root!, file)}: border-radius: {value}px");
            }
        }

        Assert.True(offenders.Count == 0,
            "这些 CSS 圆角不在 MD3 形状阶梯上:\n" + string.Join("\n", offenders));
    }
}
