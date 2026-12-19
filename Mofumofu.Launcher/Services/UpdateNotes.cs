using System;
using System.Text;
using System.Text.RegularExpressions;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 把 GitHub Release 的 Markdown 说明压成弹窗里能直接读的纯文本：
/// 去掉标题井号、粗体星号、链接括号与 HTML 注释，保留换行与列表结构。
/// 之前直接把原文截断 600 字丢进 TextBlock，满屏井号和星号反而更难读。
/// </summary>
public static class UpdateNotes
{
    public const int DefaultMaxChars = 1800;

    private static readonly Regex Comment = new(@"<!--.*?-->", RegexOptions.Singleline);
    private static readonly Regex Heading = new(@"^\s{0,3}#{1,6}\s*(?<text>.*?)\s*#*\s*$");
    private static readonly Regex Bullet = new(@"^\s*[-*+]\s+");
    private static readonly Regex Ordered = new(@"^\s{0,3}(?<n>\d+)[.)]\s+");
    private static readonly Regex Quote = new(@"^\s{0,3}>\s?");
    private static readonly Regex Image = new(@"!\[(?<alt>[^\]]*)\]\([^)]*\)");
    private static readonly Regex Link = new(@"\[(?<text>[^\]]*)\]\((?<url>[^)\s]+)[^)]*\)");
    private static readonly Regex Bold = new(@"(\*\*|__)(?<text>.+?)\1");
    private static readonly Regex Strike = new(@"~~(?<text>.+?)~~");
    private static readonly Regex Code = new(@"`(?<text>[^`]+)`");
    private static readonly Regex Italic = new(@"(?<![*\w])\*(?<text>[^*\s][^*]*?)\*(?![*\w])");

    public static string ToPlainText(string? markdown, int maxChars = DefaultMaxChars)
    {
        if (string.IsNullOrWhiteSpace(markdown)) return string.Empty;

        string text = Comment.Replace(markdown, string.Empty).Replace("\r\n", "\n").Replace('\r', '\n');
        var builder = new StringBuilder(text.Length);
        bool inFence = false;

        foreach (string raw in text.Split('\n'))
        {
            string line = raw.TrimEnd();
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                // 代码围栏本身不显示，内容原样保留。
                inFence = !inFence;
                continue;
            }

            if (inFence)
            {
                builder.Append(line).Append('\n');
                continue;
            }

            line = Quote.Replace(line, string.Empty);
            Match heading = Heading.Match(line);
            if (heading.Success)
            {
                AppendLine(builder, Inline(heading.Groups["text"].Value));
                continue;
            }

            line = Bullet.Replace(line, "· ");
            line = Ordered.Replace(line, match => match.Groups["n"].Value + ". ");
            AppendLine(builder, Inline(line));
        }

        return Truncate(CollapseBlankLines(builder.ToString()).Trim(), maxChars);
    }

    private static void AppendLine(StringBuilder builder, string line)
    {
        builder.Append(line).Append('\n');
    }

    private static string Inline(string value)
    {
        string result = Image.Replace(value, match => match.Groups["alt"].Value);
        result = Link.Replace(result, match => match.Groups["text"].Value.Length > 0
            ? match.Groups["text"].Value
            : match.Groups["url"].Value);
        result = Bold.Replace(result, match => match.Groups["text"].Value);
        result = Strike.Replace(result, match => match.Groups["text"].Value);
        result = Code.Replace(result, match => match.Groups["text"].Value);
        result = Italic.Replace(result, match => match.Groups["text"].Value);
        return result.TrimEnd();
    }

    private static string CollapseBlankLines(string value)
    {
        var builder = new StringBuilder(value.Length);
        int blank = 0;
        foreach (string line in value.Split('\n'))
        {
            if (line.Trim().Length == 0)
            {
                blank++;
                if (blank > 1) continue;
            }
            else
            {
                blank = 0;
            }

            builder.Append(line).Append('\n');
        }

        return builder.ToString();
    }

    private static string Truncate(string value, int maxChars)
    {
        if (maxChars <= 0 || value.Length <= maxChars) return value;

        int cut = value.LastIndexOf('\n', maxChars);
        if (cut < maxChars / 2) cut = maxChars;
        return value[..cut].TrimEnd() + "…";
    }
}
