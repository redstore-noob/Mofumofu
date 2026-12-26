using System;
using System.Globalization;
using System.Text;

namespace Mofumofu.Launcher.Controls.Markdown;

/// <summary>
/// 资源详情正文常来自网页编辑器，里面混有简单 HTML（&lt;br&gt;、&lt;a&gt;、&lt;b&gt;、&lt;p&gt;、&lt;h2&gt;、&lt;details&gt; 等）。
/// 这里只在文档模式启用：逐行预处理并跳过围栏代码块，把常见标签降级成 Markdown 写法、解码常见实体，未知标签直接剥掉；
/// 手写扫描，不抛异常。聊天 Markdown 不经过这里，保持原样。
/// </summary>
internal static class MarkdownHtml
{
    public static string? Normalize(string? source)
    {
        if (string.IsNullOrEmpty(source)) return source;
        if (source.IndexOf('<') < 0 && source.IndexOf('&') < 0) return source;

        string[] lines = source.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n');
        var output = new StringBuilder(source.Length + 32);
        bool inFence = false;
        foreach (string line in lines)
        {
            if (line.TrimStart().StartsWith("```", StringComparison.Ordinal))
            {
                inFence = !inFence;
                output.Append(line).Append('\n');
                continue;
            }
            output.Append(inFence ? line : ConvertLine(line)).Append('\n');
        }
        return output.ToString();
    }

    private static string ConvertLine(string line)
    {
        if (line.IndexOf('<') < 0 && line.IndexOf('&') < 0) return line;
        var sb = new StringBuilder(line.Length + 16);
        int i = 0;
        while (i < line.Length)
        {
            char ch = line[i];
            if (ch == '<')
            {
                int tagEnd = FindTagEnd(line, i);
                if (tagEnd > i)
                {
                    string rawTag = line[(i + 1)..tagEnd];
                    string trimmedTag = rawTag.Trim();
                    string lower = trimmedTag.ToLowerInvariant();

                    // 自动链接 <https://...> / <mailto:...> 不能当标签剥掉；必须整段没有空白，避免把 <a href="https://..."> 误判成自动链接。
                    if (!HasWhitespace(trimmedTag) && (trimmedTag.Contains("://", StringComparison.Ordinal) || lower.StartsWith("mailto:", StringComparison.Ordinal)))
                    {
                        string url = lower.StartsWith("mailto:", StringComparison.Ordinal) ? trimmedTag[7..] : trimmedTag;
                        string target = lower.StartsWith("mailto:", StringComparison.Ordinal) ? trimmedTag : url;
                        sb.Append('[').Append(url).Append("](").Append(target).Append(')');
                        i = tagEnd + 1;
                        continue;
                    }

                    // <a href="...">label</a>：整对转换成 Markdown 链接，label 里可以再带简单标签。
                    if (lower.StartsWith("a ", StringComparison.Ordinal) || lower.StartsWith("a\t", StringComparison.Ordinal))
                    {
                        int closeA = line.IndexOf("</a>", tagEnd + 1, StringComparison.OrdinalIgnoreCase);
                        if (closeA > tagEnd)
                        {
                            string? href = GetAttribute(rawTag, "href");
                            string label = ConvertLine(line[(tagEnd + 1)..closeA]).Trim();
                            if (!string.IsNullOrWhiteSpace(href))
                            {
                                sb.Append('[').Append(label.Length == 0 ? href : label).Append("](").Append(href).Append(')');
                            }
                            else
                            {
                                sb.Append(label);
                            }
                            i = closeA + 4;
                            continue;
                        }
                    }

                    // <img src="..." alt="...">：无法在这里安全地异步拉图，降级成可读的图片链接。
                    if (lower.StartsWith("img ", StringComparison.Ordinal) || lower.StartsWith("img\t", StringComparison.Ordinal) || lower == "img")
                    {
                        string? src = GetAttribute(rawTag, "src");
                        string alt = GetAttribute(rawTag, "alt") ?? "图片";
                        if (!string.IsNullOrWhiteSpace(src))
                        {
                            sb.Append("[图片：").Append(alt).Append("](").Append(src).Append(')');
                        }
                        i = tagEnd + 1;
                        continue;
                    }

                    sb.Append(ConvertTag(rawTag));
                    i = tagEnd + 1;
                    continue;
                }

                sb.Append(ch);
                i++;
                continue;
            }

            if (ch == '&')
            {
                int semi = line.IndexOf(';', i + 1);
                if (semi > i && semi - i <= 10)
                {
                    string? decoded = DecodeEntity(line[(i + 1)..semi]);
                    if (decoded is not null)
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
            }

            sb.Append(ch);
            i++;
        }
        return sb.ToString();
    }

    private static bool HasWhitespace(string value)
    {
        foreach (char ch in value)
        {
            if (char.IsWhiteSpace(ch)) return true;
        }
        return false;
    }

    private static int FindTagEnd(string line, int start)
    {
        int i = start + 1;
        if (i >= line.Length) return -1;
        if (line[i] == '/') i++;
        if (i >= line.Length || !char.IsAsciiLetter(line[i])) return -1;
        char quote = '\0';
        for (; i < line.Length; i++)
        {
            char c = line[i];
            if (quote != '\0')
            {
                if (c == quote) quote = '\0';
                continue;
            }
            if (c == '"' || c == '\'')
            {
                quote = c;
                continue;
            }
            if (c == '>') return i;
            if (c == '<') return -1;
        }
        return -1;
    }

    private static string ConvertTag(string rawTag)
    {
        string tag = rawTag.Trim();
        bool closing = tag.StartsWith('/');
        if (closing) tag = tag[1..].TrimStart();
        int end = 0;
        while (end < tag.Length && (char.IsAsciiLetterOrDigit(tag[end]) || tag[end] == '-')) end++;
        string name = tag[..end].ToLowerInvariant();
        switch (name)
        {
            case "br": return "\n";
            case "hr": return "\n---\n";
            case "p":
            case "div":
            case "section":
            case "article":
            case "center":
            case "details":
            case "summary":
            case "ul":
            case "ol":
            case "table":
            case "thead":
            case "tbody":
            case "blockquote":
                return "\n";
            case "li": return closing ? "\n" : "\n- ";
            case "tr": return "\n";
            case "td":
            case "th": return " ";
            case "h1":
            case "h2":
            case "h3":
            case "h4":
            case "h5":
            case "h6":
                if (closing) return "\n";
                return "\n" + new string('#', Math.Clamp(name[1] - '0', 1, 6)) + " ";
            case "b":
            case "strong": return "**";
            case "i":
            case "em": return "*";
            case "del":
            case "s":
            case "strike": return "~~";
            case "code":
            case "kbd":
            case "tt": return "`";
            default: return string.Empty;
        }
    }

    private static string? GetAttribute(string rawTag, string name)
    {
        int i = 0;
        while (i < rawTag.Length)
        {
            while (i < rawTag.Length && !char.IsAsciiLetter(rawTag[i])) i++;
            int start = i;
            while (i < rawTag.Length && (char.IsAsciiLetterOrDigit(rawTag[i]) || rawTag[i] == '-' || rawTag[i] == '_')) i++;
            string attr = rawTag[start..i].ToLowerInvariant();
            while (i < rawTag.Length && char.IsWhiteSpace(rawTag[i])) i++;
            if (i >= rawTag.Length || rawTag[i] != '=') continue;
            i++;
            while (i < rawTag.Length && char.IsWhiteSpace(rawTag[i])) i++;
            if (i >= rawTag.Length) break;
            string value;
            char quote = rawTag[i];
            if (quote == '"' || quote == '\'')
            {
                i++;
                int end = rawTag.IndexOf(quote, i);
                if (end < 0) end = rawTag.Length;
                value = rawTag[i..end];
                i = end + 1;
            }
            else
            {
                int end = i;
                while (end < rawTag.Length && !char.IsWhiteSpace(rawTag[end])) end++;
                value = rawTag[i..end];
                i = end;
            }
            if (attr == name) return DecodeEntities(value);
        }
        return null;
    }

    private static string DecodeEntities(string value)
    {
        if (value.IndexOf('&') < 0) return value;
        var sb = new StringBuilder(value.Length);
        int i = 0;
        while (i < value.Length)
        {
            if (value[i] == '&')
            {
                int semi = value.IndexOf(';', i + 1);
                if (semi > i && semi - i <= 10)
                {
                    string? decoded = DecodeEntity(value[(i + 1)..semi]);
                    if (decoded is not null)
                    {
                        sb.Append(decoded);
                        i = semi + 1;
                        continue;
                    }
                }
            }
            sb.Append(value[i]);
            i++;
        }
        return sb.ToString();
    }

    private static string? DecodeEntity(string entity)
    {
        switch (entity.ToLowerInvariant())
        {
            case "amp": return "&";
            case "lt": return "<";
            case "gt": return ">";
            case "quot": return "\"";
            case "apos":
            case "#39": return "'";
            case "nbsp": return " ";
            case "mdash": return "—";
            case "ndash": return "–";
            case "hellip": return "…";
            case "copy": return "©";
            case "times": return "×";
            case "lsquo": return "‘";
            case "rsquo": return "’";
            case "ldquo": return "“";
            case "rdquo": return "”";
        }
        if (entity.StartsWith("#x", StringComparison.OrdinalIgnoreCase))
        {
            if (int.TryParse(entity[2..], NumberStyles.HexNumber, CultureInfo.InvariantCulture, out int hex) && IsScalar(hex)) return char.ConvertFromUtf32(hex);
        }
        else if (entity.StartsWith('#'))
        {
            if (int.TryParse(entity[1..], NumberStyles.Integer, CultureInfo.InvariantCulture, out int dec) && IsScalar(dec)) return char.ConvertFromUtf32(dec);
        }
        return null;
    }

    private static bool IsScalar(int code) => code > 0 && code <= 0x10FFFF && (code < 0xD800 || code > 0xDFFF);
}
