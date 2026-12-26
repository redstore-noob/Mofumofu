using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Text.RegularExpressions;

namespace Mofumofu.Launcher.Services.Music;

/// <summary>一句带时间轴的歌词。</summary>
/// <param name="Time">这句歌词开始唱的时间。</param>
/// <param name="Text">歌词文本（空行是间奏）。</param>
public sealed record LyricLine(TimeSpan Time, string Text);

/// <summary>
/// LRC 歌词解析：支持 <c>[mm:ss.xx]</c> / <c>[mm:ss.xxx]</c> / <c>[mm:ss]</c>，
/// 一行多个时间标签，以及 <c>[offset:±ms]</c> 偏移；<c>[ti:]</c> 这类元信息标签直接忽略。
/// 纯函数，不碰磁盘，方便单测。
/// </summary>
public static class MusicLyrics
{
    private static readonly Regex TagPattern = new(@"\[(?<body>[^\]]*)\]", RegexOptions.Compiled);
    private static readonly Regex TimePattern = new(
        @"^(?<min>\d{1,3}):(?<sec>\d{1,2})(?:[.:](?<frac>\d{1,3}))?$", RegexOptions.Compiled);
    private static readonly Regex OffsetPattern = new(@"^offset:(?<value>[+-]?\d+)$", RegexOptions.Compiled);

    /// <summary>解析 LRC 文本；没有时间标签的行会被丢弃。返回按时间升序排列的歌词。</summary>
    public static IReadOnlyList<LyricLine> Parse(string? lrc)
    {
        if (string.IsNullOrWhiteSpace(lrc)) return [];

        var lines = new List<LyricLine>();
        TimeSpan offset = TimeSpan.Zero;

        foreach (string raw in lrc.Replace("\r\n", "\n").Replace('\r', '\n').Split('\n'))
        {
            string line = raw.Trim();
            if (line.Length == 0) continue;

            MatchCollection tags = TagPattern.Matches(line);
            if (tags.Count == 0) continue;

            // 正文从最后一个「时间标签」之后开始。不能取所有标签里最后一个：
            // 歌词正文里的方括号文本（如 [Chorus]、[world]）不是时间标签，否则会被整段截掉。
            var times = new List<TimeSpan>();
            int textStart = 0;

            foreach (Match tag in tags)
            {
                string body = tag.Groups["body"].Value.Trim();

                Match offsetMatch = OffsetPattern.Match(body);
                if (offsetMatch.Success)
                {
                    // LRC 的 offset 是毫秒，正值表示歌词整体提前
                    if (int.TryParse(offsetMatch.Groups["value"].Value, NumberStyles.Integer,
                            CultureInfo.InvariantCulture, out int milliseconds))
                    {
                        offset = TimeSpan.FromMilliseconds(milliseconds);
                    }

                    continue;
                }

                Match timeMatch = TimePattern.Match(body);
                if (!timeMatch.Success) continue; // [ti:] / [ar:] 之类

                textStart = Math.Max(textStart, tag.Index + tag.Length);
                int minutes = int.Parse(timeMatch.Groups["min"].Value, CultureInfo.InvariantCulture);
                int seconds = int.Parse(timeMatch.Groups["sec"].Value, CultureInfo.InvariantCulture);
                double fraction = 0;
                if (timeMatch.Groups["frac"].Success)
                {
                    string frac = timeMatch.Groups["frac"].Value;
                    fraction = int.Parse(frac, CultureInfo.InvariantCulture) / Math.Pow(10, frac.Length);
                }

                times.Add(TimeSpan.FromMinutes(minutes) + TimeSpan.FromSeconds(seconds + fraction));
            }

            if (times.Count == 0) continue;

            string text = line[textStart..].Trim();
            foreach (TimeSpan time in times) lines.Add(new LyricLine(time, text));
        }

        lines.Sort((left, right) => left.Time.CompareTo(right.Time));

        if (offset != TimeSpan.Zero)
        {
            for (int i = 0; i < lines.Count; i++)
            {
                TimeSpan shifted = lines[i].Time - offset;
                lines[i] = lines[i] with { Time = shifted < TimeSpan.Zero ? TimeSpan.Zero : shifted };
            }

            lines.Sort((left, right) => left.Time.CompareTo(right.Time));
        }

        return lines;
    }

    /// <summary>当前时间点正在唱第几句；还没到第一句返回 -1。</summary>
    public static int IndexAt(IReadOnlyList<LyricLine> lines, TimeSpan position)
    {
        int index = -1;
        for (int i = 0; i < lines.Count; i++)
        {
            if (lines[i].Time > position) break;
            index = i;
        }

        return index;
    }

    /// <summary>读音频文件旁边的同名 .lrc；没有就返回 null。</summary>
    public static string? ReadSidecar(string? audioPath)
    {
        if (string.IsNullOrWhiteSpace(audioPath)) return null;

        try
        {
            string lrc = Path.ChangeExtension(audioPath, ".lrc");
            return File.Exists(lrc) ? File.ReadAllText(lrc) : null;
        }
        catch (Exception)
        {
            return null;
        }
    }
}
