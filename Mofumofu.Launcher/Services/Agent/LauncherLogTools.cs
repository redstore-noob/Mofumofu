using System;
using System.Collections.Generic;
using System.Globalization;
using System.IO;
using System.Linq;
using System.Text;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Config;
using Mofumofu.Launcher.Services.LogShare;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// 只读的日志/崩溃报告工具：让 Agent 在玩家同意分享的范围内查看本地报错，而不是只能让玩家手动贴日志。
/// 只读取游戏目录下的 crash-reports/*.txt 与 logs/latest.log；文件名不接受路径，内容先脱敏再按上限截断。
/// 与其它读取本机信息的 launcher.* 工具一样带 ExposesLocalInfo，只对受信任端点开放。
/// </summary>
public static class LauncherLogTools
{
    public const int DefaultCrashReportChars = 6000;
    public const int MaxCrashReportChars = 12000;
    public const int DefaultLogLines = 120;
    public const int MaxLogLines = 300;
    public const int MaxLogChars = 12000;
    private const int MaxListedReports = 20;
    private const int MaxLogTailBytes = 512 * 1024;

    public static IEnumerable<AgentToolDefinition> Create()
    {
        yield return new AgentToolDefinition
        {
            Name = "launcher.list_crash_reports",
            Description = "列出游戏目录 crash-reports 里的崩溃报告（文件名、时间、大小，按时间从新到旧，最多 20 份）。" +
                          "需要看具体内容时再用 launcher.read_crash_report 读取。",
            ParametersSchema = """{"type":"object","properties":{},"required":[]}""",
            ExposesLocalInfo = true,
            Handler = (_, _, cancellationToken) => Task.Run(() => ListCrashReports(CurrentGameDirectory()), cancellationToken),
        };

        yield return new AgentToolDefinition
        {
            Name = "launcher.read_crash_report",
            Description = "读取一份崩溃报告（已对令牌与本机用户名脱敏，最多 12000 字符）。不传 name 时读最新的一份；" +
                          "先用 launcher.list_crash_reports 看有哪几份。",
            ParametersSchema = """{"type":"object","properties":{"name":{"type":"string","description":"crash-reports 里的 .txt 文件名，可省略（默认最新）"},"max_chars":{"type":"integer","description":"最多返回多少字符，默认 6000，上限 12000"}},"required":[]}""",
            ExposesLocalInfo = true,
            Handler = (arguments, _, cancellationToken) => Task.Run(
                () => ReadCrashReport(CurrentGameDirectory(), AgentToolArgs.String(arguments, "name"),
                    AgentToolArgs.Int(arguments, "max_chars", DefaultCrashReportChars)), cancellationToken),
        };

        yield return new AgentToolDefinition
        {
            Name = "launcher.read_latest_log",
            Description = "读取游戏最近一次运行日志 logs/latest.log 的末尾若干行（已脱敏，默认 120 行，最多 300 行/12000 字符）。" +
                          "适合排查没有崩溃报告的启动失败、模组报错或卡死。",
            ParametersSchema = """{"type":"object","properties":{"lines":{"type":"integer","description":"读取末尾多少行，默认 120，上限 300"},"max_chars":{"type":"integer","description":"最多返回多少字符，默认 12000，上限 12000"}},"required":[]}""",
            ExposesLocalInfo = true,
            Handler = (arguments, _, cancellationToken) => Task.Run(
                () => ReadLatestLog(CurrentGameDirectory(), AgentToolArgs.Int(arguments, "lines", DefaultLogLines),
                    AgentToolArgs.Int(arguments, "max_chars", MaxLogChars)), cancellationToken),
        };
    }

    private static string CurrentGameDirectory()
    {
        // 默认版本隔离时日志与崩溃报告在 versions/<选中实例>/ 下，而不是游戏根目录。
        string directory = AgentGameDirectory.ResolveActive();
        if (directory.Length == 0)
            throw new InvalidOperationException("还没有设置游戏目录，请玩家先在启动器里设置游戏目录。");
        return directory;
    }

    /// <summary>列出 crash-reports 里的 .txt 报告；目录或报告不存在时返回可读的说明而不是抛错。</summary>
    public static string ListCrashReports(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return "还没有设置游戏目录。";
        try
        {
            string folder = Path.Combine(gameDirectory, LogShareService.CrashReportFolder);
            if (!Directory.Exists(folder)) return "没有找到 crash-reports 目录。";

            FileInfo[] files = new DirectoryInfo(folder).GetFiles("*.txt")
                .OrderByDescending(file => file.LastWriteTimeUtc).ToArray();
            if (files.Length == 0) return "crash-reports 里还没有崩溃报告。";

            var builder = new StringBuilder();
            builder.Append("找到 ").Append(files.Length).Append(" 份崩溃报告（按时间从新到旧）：");
            foreach (FileInfo file in files.Take(MaxListedReports))
            {
                builder.Append('\n').Append("- ").Append(file.Name).Append(" · ")
                    .Append(file.LastWriteTime.ToString("yyyy-MM-dd HH:mm", CultureInfo.InvariantCulture))
                    .Append(" · ").Append(FormatSize(file.Length));
            }

            if (files.Length > MaxListedReports)
                builder.Append('\n').Append("（只列出最近的 ").Append(MaxListedReports).Append(" 份）");
            builder.Append('\n').Append("用 launcher.read_crash_report 读取其中一份（不传 name 读最新）。");
            return builder.ToString();
        }
        catch (Exception error) when (error is IOException or UnauthorizedAccessException)
        {
            return "无法读取崩溃报告目录：" + error.Message;
        }
    }

    /// <summary>读取指定名称（或最新）的崩溃报告：限制在 crash-reports 内、脱敏并截断。</summary>
    public static string ReadCrashReport(string gameDirectory, string? name, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) throw new InvalidOperationException("还没有设置游戏目录。");
        string path = ResolveCrashReport(gameDirectory, name);
        if (path.Length == 0) throw new FileNotFoundException("crash-reports 里还没有崩溃报告。");

        int limit = Math.Clamp(maxChars <= 0 ? DefaultCrashReportChars : maxChars, 500, MaxCrashReportChars);
        string text = LogShareService.Redact(ReadTextShared(path));
        int fullLength = text.Length;
        bool truncated = text.Length > limit;
        if (truncated) text = text[..limit];

        var builder = new StringBuilder();
        builder.Append("崩溃报告：").Append(Path.GetFileName(path)).Append("（已脱敏，全文 ")
            .Append(fullLength).Append(" 字符）\n---\n").Append(text);
        if (truncated)
            builder.Append("\n……（内容超过 ").Append(limit).Append(" 字符，已截断。可用 launcher.list_crash_reports 查看其它报告，或让玩家提供后续内容。）");
        return builder.ToString();
    }

    /// <summary>读取 logs/latest.log 的末尾：只回最后 lines 行，脱敏后最多 maxChars 字符。</summary>
    public static string ReadLatestLog(string gameDirectory, int lines, int maxChars)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) throw new InvalidOperationException("还没有设置游戏目录。");
        string path = Path.Combine(gameDirectory, "logs", "latest.log");
        if (!File.Exists(path))
            throw new FileNotFoundException("没有找到 logs/latest.log（游戏还没运行过，或日志已被清理）。");

        int lineCount = Math.Clamp(lines <= 0 ? DefaultLogLines : lines, 20, MaxLogLines);
        int limit = Math.Clamp(maxChars <= 0 ? MaxLogChars : maxChars, 2000, MaxLogChars);
        string text = LogShareService.Redact(ReadTailShared(path, MaxLogTailBytes));
        List<string> all = AgentDiff.SplitLines(text);
        int take = Math.Min(lineCount, all.Count);
        string output = string.Join('\n', all.Skip(all.Count - take));
        bool truncated = output.Length > limit;
        if (truncated) output = output[^limit..];

        var builder = new StringBuilder();
        builder.Append("最近一次游戏日志 logs/latest.log（最后 ").Append(take).Append(" 行，已脱敏）\n---\n").Append(output);
        if (truncated)
            builder.Append("\n……（日志过长，只保留最后 ").Append(limit).Append(" 字符。）");
        return builder.ToString();
    }

    private static string ResolveCrashReport(string gameDirectory, string? name)
    {
        string requested = (name ?? string.Empty).Trim();
        if (requested.Length == 0) return LogShareService.FindLatestCrashReport(gameDirectory);

        if (requested.IndexOfAny(Path.GetInvalidFileNameChars()) >= 0 ||
            requested.IndexOfAny(new[] { '/', '\\' }) >= 0 ||
            requested.Contains("..", StringComparison.Ordinal) ||
            !requested.EndsWith(".txt", StringComparison.OrdinalIgnoreCase) ||
            !string.Equals(Path.GetFileName(requested), requested, StringComparison.Ordinal))
            throw new ArgumentException("name 只能是 crash-reports 目录里的 .txt 文件名，不能包含路径。");

        string folder = Path.GetFullPath(Path.Combine(gameDirectory, LogShareService.CrashReportFolder));
        string full = Path.GetFullPath(Path.Combine(folder, requested));
        if (!full.StartsWith(folder + Path.DirectorySeparatorChar, StringComparison.OrdinalIgnoreCase))
            throw new ArgumentException("name 超出了 crash-reports 目录，已拒绝。");
        if (!File.Exists(full)) throw new FileNotFoundException("没有找到崩溃报告：" + requested);
        return full;
    }

    private static string FormatSize(long bytes) => bytes switch
    {
        < 1024 => bytes.ToString(CultureInfo.InvariantCulture) + " B",
        < 1024 * 1024 => (bytes / 1024.0).ToString("0.#", CultureInfo.InvariantCulture) + " KB",
        _ => (bytes / (1024.0 * 1024.0)).ToString("0.#", CultureInfo.InvariantCulture) + " MB",
    };

    private static string ReadTextShared(string path)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static string ReadTailShared(string path, int maxBytes)
    {
        using var stream = new FileStream(path, FileMode.Open, FileAccess.Read, FileShare.ReadWrite | FileShare.Delete);
        bool partial = stream.Length > maxBytes;
        if (partial) stream.Seek(stream.Length - maxBytes, SeekOrigin.Begin);
        using var reader = new StreamReader(stream, Encoding.UTF8, detectEncodingFromByteOrderMarks: true);
        string text = reader.ReadToEnd();
        if (partial)
        {
            int newline = text.IndexOf('\n');
            text = newline >= 0 ? text[(newline + 1)..] : string.Empty;
        }

        return text;
    }
}
