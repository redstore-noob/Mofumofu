using System;
using System.Collections.Generic;
using System.Linq;

namespace Mofumofu.Launcher.Services.Agent;

public enum AgentDiffKind
{
    Context,
    Add,
    Remove
}

public sealed class AgentDiffLine
{
    public AgentDiffKind Kind { get; set; } = AgentDiffKind.Context;
    public string Text { get; set; } = string.Empty;
}

/// <summary>
/// 一次文件改动：聊天页据此显示绿色的 +N、红色 -M，以及可展开的行级 diff。
/// </summary>
public sealed class AgentFileChange
{
    public string Path { get; set; } = string.Empty;
    public bool Created { get; set; }
    public int Added { get; set; }
    public int Removed { get; set; }

    /// <summary>行级 diff 被截断（只影响展示，不影响统计数字）。</summary>
    public bool Truncated { get; set; }

    public List<AgentDiffLine> Lines { get; set; } = new();
}

public static class AgentDiff
{
    /// <summary>落盘的行数上限：会话 JSON 里存整份 diff 会迅速膨胀。</summary>
    public const int MaxStoredLines = 400;

    private const int ContextLines = 3;
    private const long MaxLcsCells = 1_000_000;

    public static AgentFileChange Compare(string path, string? before, string after)
    {
        (List<AgentDiffLine> lines, int added, int removed) = Compute(before, after);
        List<AgentDiffLine> trimmed = TrimContext(lines);

        bool truncated = false;
        if (trimmed.Count > MaxStoredLines)
        {
            trimmed = trimmed.GetRange(0, MaxStoredLines);
            truncated = true;
        }

        return new AgentFileChange
        {
            Path = path,
            Created = before is null,
            Added = added,
            Removed = removed,
            Truncated = truncated,
            Lines = trimmed,
        };
    }

    public static (List<AgentDiffLine> Lines, int Added, int Removed) Compute(string? before, string after)
    {
        List<string> oldLines = SplitLines(before ?? string.Empty);
        List<string> newLines = SplitLines(after);
        var lines = new List<AgentDiffLine>();

        int prefix = 0;
        while (prefix < oldLines.Count && prefix < newLines.Count &&
               string.Equals(oldLines[prefix], newLines[prefix], StringComparison.Ordinal))
        {
            prefix++;
        }

        int suffix = 0;
        while (suffix < oldLines.Count - prefix && suffix < newLines.Count - prefix &&
               string.Equals(oldLines[oldLines.Count - 1 - suffix], newLines[newLines.Count - 1 - suffix], StringComparison.Ordinal))
        {
            suffix++;
        }

        for (int i = 0; i < prefix; i++) lines.Add(Line(AgentDiffKind.Context, oldLines[i]));

        List<string> oldMiddle = oldLines.GetRange(prefix, oldLines.Count - prefix - suffix);
        List<string> newMiddle = newLines.GetRange(prefix, newLines.Count - prefix - suffix);

        if ((long)oldMiddle.Count * newMiddle.Count <= MaxLcsCells)
        {
            AppendLcs(oldMiddle, newMiddle, lines);
        }
        else
        {
            // 文件太大就不做 LCS：整段替换，统计数字仍然准确。
            foreach (string line in oldMiddle) lines.Add(Line(AgentDiffKind.Remove, line));
            foreach (string line in newMiddle) lines.Add(Line(AgentDiffKind.Add, line));
        }

        for (int i = oldLines.Count - suffix; i < oldLines.Count; i++)
            lines.Add(Line(AgentDiffKind.Context, oldLines[i]));

        int added = lines.Count(line => line.Kind == AgentDiffKind.Add);
        int removed = lines.Count(line => line.Kind == AgentDiffKind.Remove);
        return (lines, added, removed);
    }

    /// <summary>按行切分，兼容 CRLF / LF / CR；末尾换行不产生空行。</summary>
    public static List<string> SplitLines(string? text)
    {
        var lines = new List<string>();
        if (string.IsNullOrEmpty(text)) return lines;

        int start = 0;
        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch != '\n' && ch != '\r') continue;

            lines.Add(text[start..i]);
            if (ch == '\r' && i + 1 < text.Length && text[i + 1] == '\n') i++;
            start = i + 1;
        }

        if (start < text.Length) lines.Add(text[start..]);
        return lines;
    }

    private static void AppendLcs(List<string> oldLines, List<string> newLines, List<AgentDiffLine> output)
    {
        int n = oldLines.Count;
        int m = newLines.Count;
        var table = new int[n + 1, m + 1];

        for (int i = n - 1; i >= 0; i--)
            for (int j = m - 1; j >= 0; j--)
                table[i, j] = string.Equals(oldLines[i], newLines[j], StringComparison.Ordinal)
                    ? table[i + 1, j + 1] + 1
                    : Math.Max(table[i + 1, j], table[i, j + 1]);

        int x = 0;
        int y = 0;
        while (x < n && y < m)
        {
            if (string.Equals(oldLines[x], newLines[y], StringComparison.Ordinal))
            {
                output.Add(Line(AgentDiffKind.Context, oldLines[x]));
                x++;
                y++;
            }
            else if (table[x + 1, y] >= table[x, y + 1])
            {
                output.Add(Line(AgentDiffKind.Remove, oldLines[x]));
                x++;
            }
            else
            {
                output.Add(Line(AgentDiffKind.Add, newLines[y]));
                y++;
            }
        }

        while (x < n) output.Add(Line(AgentDiffKind.Remove, oldLines[x++]));
        while (y < m) output.Add(Line(AgentDiffKind.Add, newLines[y++]));
    }

    /// <summary>只保留改动附近 ContextLines 行以内的上下文，避免整份文件塞进会话记录。</summary>
    private static List<AgentDiffLine> TrimContext(List<AgentDiffLine> lines)
    {
        var keep = new bool[lines.Count];
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Kind == AgentDiffKind.Context) continue;

            int from = Math.Max(0, i - ContextLines);
            int to = Math.Min(lines.Count - 1, i + ContextLines);
            for (int j = from; j <= to; j++) keep[j] = true;
        }

        var result = new List<AgentDiffLine>(lines.Count);
        for (int i = 0; i < lines.Count; i++)
            if (keep[i]) result.Add(lines[i]);
        return result;
    }

    private static AgentDiffLine Line(AgentDiffKind kind, string text) => new() { Kind = kind, Text = text };
}
