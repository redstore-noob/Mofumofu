using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using Xunit;

namespace Mofumofu.Launcher.Tests;

/// <summary>检查 Web 资源里的 MD3 圆角阶梯。</summary>
public class Md3RadiusGuardTests
{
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
