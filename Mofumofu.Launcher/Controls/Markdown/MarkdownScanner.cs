using System;
using System.Collections.Generic;
using System.Text;

namespace Mofumofu.Launcher.Controls.Markdown;

/// <summary>
/// 手写扫描器：先把源码切成块，再把每块的文字切成行内节点。
/// 全程不用正则；遇到不合法的写法一律当纯文本，任何输入都不会抛异常。
/// </summary>
internal static class MarkdownScanner
{
    private const char Tick = (char)96;

    public static IReadOnlyList<MdBlock> Scan(string? source)
    {
        var blocks = new List<MdBlock>();
        if (string.IsNullOrWhiteSpace(source)) return blocks;

        string[] lines = SplitLines(source);
        var prose = new List<string>();

        void FlushProse()
        {
            if (prose.Count == 0) return;
            blocks.Add(new MdProse(Inline(string.Join("\n", prose))));
            prose.Clear();
        }

        int at = 0;
        while (at < lines.Length)
        {
            string raw = lines[at];
            string line = raw.Trim();

            if (IsFenceStart(line))
            {
                FlushProse();
                string language = line[3..].Trim();
                var code = new StringBuilder();
                at++;
                while (at < lines.Length && !IsFenceStart(lines[at].Trim()))
                {
                    code.AppendLine(lines[at]);
                    at++;
                }

                if (at < lines.Length) at++;
                blocks.Add(new MdFence(language, code.ToString().TrimEnd('\n', '\r')));
                continue;
            }

            if (line.Length == 0)
            {
                FlushProse();
                at++;
                continue;
            }

            if (IsSheetHeader(lines, at))
            {
                FlushProse();
                var cells = new List<IReadOnlyList<string>> { Cells(line) };
                at += 2;
                while (at < lines.Length && lines[at].Trim().StartsWith('|'))
                {
                    cells.Add(Cells(lines[at].Trim()));
                    at++;
                }

                blocks.Add(new MdSheet(cells));
                continue;
            }

            if (TryTitle(line, out int level, out string titleText))
            {
                FlushProse();
                blocks.Add(new MdTitle(level, Inline(titleText)));
                at++;
                continue;
            }

            if (IsBreak(line))
            {
                FlushProse();
                blocks.Add(new MdBreak());
                at++;
                continue;
            }

            if (line.StartsWith('>'))
            {
                FlushProse();
                var quoted = new List<string>();
                while (at < lines.Length && lines[at].Trim().StartsWith('>'))
                {
                    quoted.Add(lines[at].Trim().TrimStart('>').Trim());
                    at++;
                }

                blocks.Add(new MdCallout(Inline(string.Join("\n", quoted))));
                continue;
            }

            if (TryMarker(line, out _, ordered: false, out _) || TryMarker(line, out _, ordered: true, out _))
            {
                FlushProse();
                blocks.Add(ParseList(lines, ref at));
                continue;
            }

            prose.Add(raw.TrimEnd());
            at++;
        }

        FlushProse();
        return blocks;
    }

    private static string[] SplitLines(string source)
    {
        var lines = new List<string>();
        var current = new StringBuilder();

        for (int index = 0; index < source.Length; index++)
        {
            char ch = source[index];
            if (ch == '\r' || ch == '\n')
            {
                lines.Add(current.ToString());
                current.Clear();
                if (ch == '\r' && index + 1 < source.Length && source[index + 1] == '\n') index++;
                continue;
            }

            current.Append(ch);
        }

        lines.Add(current.ToString());
        return lines.ToArray();
    }

    private static bool IsFenceStart(string line) =>
        line.Length >= 3 && line[0] == Tick && line[1] == Tick && line[2] == Tick;

    private static bool IsSheetHeader(string[] lines, int at)
    {
        if (at + 1 >= lines.Length) return false;

        string head = lines[at].Trim();
        string rule = lines[at + 1].Trim();
        if (!head.StartsWith('|') || !rule.StartsWith('|')) return false;

        bool sawDash = false;
        foreach (char ch in rule)
        {
            if (ch == '-') sawDash = true;
            else if (ch != '|' && ch != ':' && ch != ' ') return false;
        }

        return sawDash;
    }

    private static IReadOnlyList<string> Cells(string line)
    {
        string trimmed = line.Trim();
        if (trimmed.StartsWith('|')) trimmed = trimmed[1..];
        if (trimmed.EndsWith('|')) trimmed = trimmed[..^1];

        var cells = new List<string>();
        foreach (string part in trimmed.Split('|')) cells.Add(part.Trim());
        return cells;
    }

    private static bool TryTitle(string line, out int level, out string text)
    {
        level = 0;
        text = string.Empty;

        while (level < line.Length && line[level] == '#') level++;
        if (level == 0 || level > 6) return false;
        if (level < line.Length && line[level] != ' ' && line[level] != '\t') return false;

        text = line[level..].Trim();
        return true;
    }

    private static bool IsBreak(string line)
    {
        if (line.Length < 3) return false;

        char mark = line[0];
        if (mark != '-' && mark != '*' && mark != '_') return false;

        foreach (char ch in line)
        {
            if (ch != mark) return false;
        }

        return true;
    }

    private sealed class ListDraft
    {
        public int Level;
        public int Number;
        public bool Ordered;
        public bool? Checked;
        public StringBuilder Text = new();
    }

    /// <summary>
    /// 解析一段连续列表：支持无序 / 有序 / 混合嵌套（按前导缩进分层）、任务列表（- [ ] / - [x]）
    /// 以及缩进更深的续行；遇到空行、标题、围栏、引用、表格或回到基准缩进的另一类列表就停。
    /// </summary>
    private static MdBlock ParseList(string[] lines, ref int at)
    {
        string firstRaw = lines[at];
        int baseIndent = IndentOf(firstRaw);
        bool blockOrdered = TryMarker(firstRaw.Trim(), out _, ordered: true, out _);
        var drafts = new List<ListDraft>();

        while (at < lines.Length)
        {
            string raw = lines[at];
            string trimmed = raw.Trim();
            if (trimmed.Length == 0) break;
            if (IsFenceStart(trimmed) || IsBreak(trimmed) || IsSheetHeader(lines, at)) break;
            if (TryTitle(trimmed, out _, out _)) break;
            if (trimmed.StartsWith('>')) break;

            int indent = IndentOf(raw);
            int number = 0;
            bool isBullet = TryMarker(trimmed, out string markerText, ordered: false, out _);
            bool isNumber = !isBullet && TryMarker(trimmed, out markerText, ordered: true, out number);
            if (isBullet || isNumber)
            {
                bool ordered = isNumber;
                // 回到基准缩进却换成另一种列表：结束当前块，交给外层重新起块；缩进更深的异类列表视为嵌套子项。
                if (indent <= baseIndent && ordered != blockOrdered) break;
                var draft = new ListDraft
                {
                    Level = Math.Max(0, (indent - baseIndent) / 2),
                    Ordered = ordered,
                    Number = ordered ? number : 0,
                };
                if (!ordered && TryCheckbox(ref markerText, out bool? check)) draft.Checked = check;
                draft.Text.Append(markerText);
                drafts.Add(draft);
                at++;
                continue;
            }

            // 缩进续行：并入上一条列表项，避免多行列表项被拆成普通段落。
            if (drafts.Count > 0 && indent > baseIndent)
            {
                drafts[^1].Text.Append(' ').Append(trimmed);
                at++;
                continue;
            }

            break;
        }

        var items = new List<MdListItem>(drafts.Count);
        foreach (ListDraft draft in drafts)
        {
            items.Add(new MdListItem(draft.Level, draft.Number, draft.Ordered, Inline(draft.Text.ToString()), draft.Checked));
        }

        return blockOrdered ? new MdNumbers(items) : new MdBullets(items);
    }

    private static int IndentOf(string raw)
    {
        int indent = 0;
        foreach (char ch in raw)
        {
            if (ch == ' ') indent++;
            else if (ch == '\t') indent += 2;
            else break;
        }
        return indent;
    }

    private static bool TryCheckbox(ref string text, out bool? check)
    {
        check = null;
        if (text.Length >= 3 && text[0] == '[' && text[2] == ']' && (text.Length == 3 || text[3] == ' '))
        {
            char mark = text[1];
            if (mark == ' ' || mark == 'x' || mark == 'X')
            {
                check = mark != ' ';
                text = text.Length > 4 ? text[4..].TrimStart() : string.Empty;
                return true;
            }
        }
        return false;
    }

    private static bool TryMarker(string line, out string text, bool ordered, out int number)
    {
        text = string.Empty;
        number = 0;

        if (ordered)
        {
            int digits = 0;
            while (digits < line.Length && char.IsAsciiDigit(line[digits])) digits++;
            if (digits == 0 || digits + 1 >= line.Length) return false;

            char punct = line[digits];
            if (punct != '.' && punct != ')') return false;
            if (line[digits + 1] != ' ') return false;

            if (int.TryParse(line[..digits], out int parsed)) number = parsed;
            text = line[(digits + 1)..].Trim();
            return true;
        }

        if (line.Length < 2) return false;

        char bullet = line[0];
        if (bullet != '-' && bullet != '*' && bullet != '+') return false;
        if (line[1] != ' ') return false;

        text = line[1..].Trim();
        return true;
    }

    /// <summary>把一段文字切成行内节点；配不上的一律留在纯文本里。</summary>
    private static IReadOnlyList<MdInline> Inline(string text)
    {
        var nodes = new List<MdInline>();
        var plain = new StringBuilder();

        void FlushPlain()
        {
            if (plain.Length == 0) return;
            nodes.Add(new MdPlain(plain.ToString()));
            plain.Clear();
        }

        int i = 0;
        while (i < text.Length)
        {
            char ch = text[i];

            if (ch == Tick)
            {
                int close = text.IndexOf(Tick, i + 1);
                if (close > i + 1)
                {
                    FlushPlain();
                    nodes.Add(new MdMono(text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }
            else if (ch == '*' && i + 1 < text.Length && text[i + 1] == '*')
            {
                int close = text.IndexOf("**", i + 2, StringComparison.Ordinal);
                if (close > i + 1)
                {
                    FlushPlain();
                    nodes.Add(new MdBold(text[(i + 2)..close]));
                    i = close + 2;
                    continue;
                }
            }
            else if (ch == '~' && i + 1 < text.Length && text[i + 1] == '~')
            {
                int close = text.IndexOf("~~", i + 2, StringComparison.Ordinal);
                if (close > i + 1)
                {
                    FlushPlain();
                    nodes.Add(new MdCrossed(text[(i + 2)..close]));
                    i = close + 2;
                    continue;
                }
            }
            else if (ch == '*')
            {
                int close = text.IndexOf('*', i + 1);
                if (close > i + 1 && text[(i + 1)..close].Contains('\n') == false)
                {
                    FlushPlain();
                    nodes.Add(new MdSlant(text[(i + 1)..close]));
                    i = close + 1;
                    continue;
                }
            }
            else if (ch == '[')
            {
                int close = text.IndexOf(']', i + 1);
                if (close > i && close + 1 < text.Length && text[close + 1] == '(')
                {
                    int end = text.IndexOf(')', close + 2);
                    if (end > close + 1)
                    {
                        FlushPlain();
                        nodes.Add(new MdAnchor(text[(i + 1)..close], text[(close + 2)..end]));
                        i = end + 1;
                        continue;
                    }
                }
            }

            plain.Append(ch);
            i++;
        }

        FlushPlain();
        return nodes;
    }
}
