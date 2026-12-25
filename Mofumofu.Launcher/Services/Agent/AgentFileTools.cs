using System;
using System.Collections.Generic;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// Shell 模式下的文件工具：读、写/新增、局部编辑。三者都只在工作目录内活动，
/// 每次写入都会把 +N / -N 与行级 diff 通过 <see cref="AgentToolContext.ReportFileChange"/> 交给界面。
/// </summary>
public static class AgentFileTools
{
    public const int MaxFileBytes = 4 * 1024 * 1024;
    public const int MaxReadLines = 2000;

    public static IEnumerable<AgentToolDefinition> Create()
    {
        yield return new AgentToolDefinition
        {
            Name = "fs.read_file",
            ShellOnly = true,
            Description = "读取工作目录里的一个文本文件。返回的是原文（不带行号），改文件前先读一遍确认内容。",
            ParametersSchema = """
                {"type":"object","properties":{"path":{"type":"string","description":"相对工作目录的文件路径"},"start_line":{"type":"integer","description":"从第几行开始读，1 起，默认 1"},"max_lines":{"type":"integer","description":"最多读多少行，默认 400，上限 2000"}},"required":["path"]}
                """,
            Handler = ReadAsync,
        };

        yield return new AgentToolDefinition
        {
            Name = "fs.write_file",
            ShellOnly = true,
            Description = "写入一个文件：不存在就新建（自动建父目录），已存在就整体覆盖。改动较大时优先用 fs.edit_file。",
            ParametersSchema = """
                {"type":"object","properties":{"path":{"type":"string","description":"相对工作目录的文件路径"},"content":{"type":"string","description":"写入的完整内容"}},"required":["path","content"]}
                """,
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = WriteAsync,
        };

        yield return new AgentToolDefinition
        {
            Name = "fs.edit_file",
            ShellOnly = true,
            Description = "把文件里的一段原文替换成新内容。old_string 必须与文件内容逐字一致（含缩进与换行），默认要求只出现一次。",
            ParametersSchema = """
                {"type":"object","properties":{"path":{"type":"string","description":"相对工作目录的文件路径"},"old_string":{"type":"string","description":"要被替换的原文"},"new_string":{"type":"string","description":"替换后的内容，删除时填空字符串"},"replace_all":{"type":"boolean","description":"出现多次时是否全部替换，默认 false"}},"required":["path","old_string","new_string"]}
                """,
            Risk = AgentToolRisk.Write,
            RequiresConfirm = true,
            Handler = EditAsync,
        };
    }

    private static Task<string> ReadAsync(JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            string root = AgentWorkspace.ResolveRoot(context.Settings.Tools);
            string path = AgentWorkspace.ResolveFile(root, AgentToolArgs.String(arguments, "path"));
            if (!File.Exists(path))
                throw new FileNotFoundException($"文件不存在：{AgentWorkspace.Relative(root, path)}");

            var info = new FileInfo(path);
            if (info.Length > MaxFileBytes)
                throw new InvalidOperationException($"文件有 {info.Length} 字节，超过 {MaxFileBytes} 字节上限，无法读取。");

            List<string> lines = AgentDiff.SplitLines(ReadText(path, out _));
            int start = Math.Clamp(AgentToolArgs.Int(arguments, "start_line", 1), 1, Math.Max(1, lines.Count));
            int count = Math.Clamp(AgentToolArgs.Int(arguments, "max_lines", 400), 1, MaxReadLines);
            int end = Math.Min(lines.Count, start + count - 1);

            var builder = new StringBuilder();
            builder.Append(AgentWorkspace.Relative(root, path));
            if (lines.Count == 0)
            {
                builder.Append("（空文件）");
                return builder.ToString();
            }

            builder.Append("（第 ").Append(start).Append('-').Append(end).Append(" 行 / 共 ").Append(lines.Count).Append(" 行）")
                .AppendLine();
            for (int i = start; i <= end; i++)
            {
                builder.Append(lines[i - 1]);
                if (i < end) builder.Append('\n');
            }

            if (end < lines.Count)
                builder.Append("\n…… 还有 ").Append(lines.Count - end).Append(" 行，用 start_line 继续读。");

            return builder.ToString();
        }, cancellationToken);
    }

    private static Task<string> WriteAsync(JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            string root = AgentWorkspace.ResolveRoot(context.Settings.Tools);
            string path = AgentWorkspace.ResolveFile(root, AgentToolArgs.String(arguments, "path"));
            if (AgentToolArgs.String(arguments, "content") is not { } content)
                throw new ArgumentException("缺少 content（要写入的完整内容）。");
            if (Encoding.UTF8.GetByteCount(content) > MaxFileBytes)
                throw new InvalidOperationException($"内容超过 {MaxFileBytes} 字节上限，拒绝写入。");

            string? before = null;
            Encoding encoding = new UTF8Encoding(false);
            if (File.Exists(path))
            {
                if (new FileInfo(path).Length > MaxFileBytes)
                    throw new InvalidOperationException($"原文件超过 {MaxFileBytes} 字节上限，拒绝覆盖。");
                before = ReadText(path, out encoding);
            }

            string? directory = Path.GetDirectoryName(path);
            if (!string.IsNullOrEmpty(directory)) Directory.CreateDirectory(directory);
            File.WriteAllText(path, content, encoding);
            AgentWriteUndo.Record(root, path, before, content, encoding);

            AgentFileChange change = AgentDiff.Compare(AgentWorkspace.Relative(root, path), before, content);
            context.ReportFileChange?.Invoke(change);
            return $"已写入 {change.Path}（+{change.Added} / -{change.Removed}）。";
        }, cancellationToken);
    }

    private static Task<string> EditAsync(JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        return Task.Run(() =>
        {
            string root = AgentWorkspace.ResolveRoot(context.Settings.Tools);
            string path = AgentWorkspace.ResolveFile(root, AgentToolArgs.String(arguments, "path"));
            if (!File.Exists(path))
                throw new FileNotFoundException($"文件不存在：{AgentWorkspace.Relative(root, path)}");
            if (new FileInfo(path).Length > MaxFileBytes)
                throw new InvalidOperationException($"文件超过 {MaxFileBytes} 字节上限，拒绝编辑。");

            if (AgentToolArgs.String(arguments, "old_string") is not { } oldString || oldString.Length == 0)
                throw new ArgumentException("old_string 不能为空。");
            if (AgentToolArgs.String(arguments, "new_string") is not { } newString)
                throw new ArgumentException("缺少 new_string（替换后的内容，删除时填空字符串）。");

            string text = ReadText(path, out Encoding encoding);
            int first = text.IndexOf(oldString, StringComparison.Ordinal);
            if (first < 0)
                throw new InvalidOperationException("没有找到 old_string，请先用 fs.read_file 确认原文（注意缩进与换行）。");

            bool replaceAll = AgentToolArgs.Bool(arguments, "replace_all", false);
            int occurrences = CountOccurrences(text, oldString);
            if (occurrences > 1 && !replaceAll)
                throw new InvalidOperationException(
                    $"old_string 在文件里出现了 {occurrences} 次；请补上更多上下文让它唯一，或传 replace_all=true。");

            string updated = replaceAll
                ? text.Replace(oldString, newString, StringComparison.Ordinal)
                : text.Remove(first, oldString.Length).Insert(first, newString);

            File.WriteAllText(path, updated, encoding);
            AgentWriteUndo.Record(root, path, text, updated, encoding);

            AgentFileChange change = AgentDiff.Compare(AgentWorkspace.Relative(root, path), text, updated);
            context.ReportFileChange?.Invoke(change);
            return $"已修改 {change.Path}（+{change.Added} / -{change.Removed}）。";
        }, cancellationToken);
    }

    private static int CountOccurrences(string text, string value)
    {
        int count = 0;
        int index = 0;
        while ((index = text.IndexOf(value, index, StringComparison.Ordinal)) >= 0)
        {
            count++;
            index += value.Length;
        }

        return count;
    }

    /// <summary>读文本并保留原文件的 BOM / 编码，写回时不至于把 UTF-16 或带 BOM 的文件改成 UTF-8。</summary>
    private static string ReadText(string path, out Encoding encoding)
    {
        byte[] bytes = File.ReadAllBytes(path);
        encoding = DetectEncoding(bytes);
        using var stream = new MemoryStream(bytes, writable: false);
        using var reader = new StreamReader(stream, encoding, detectEncodingFromByteOrderMarks: true);
        return reader.ReadToEnd();
    }

    private static Encoding DetectEncoding(byte[] bytes)
    {
        if (bytes.Length >= 3 && bytes[0] == 0xEF && bytes[1] == 0xBB && bytes[2] == 0xBF)
            return new UTF8Encoding(true);
        if (bytes.Length >= 2 && bytes[0] == 0xFF && bytes[1] == 0xFE)
            return new UnicodeEncoding(false, true);
        if (bytes.Length >= 2 && bytes[0] == 0xFE && bytes[1] == 0xFF)
            return new UnicodeEncoding(true, true);
        return new UTF8Encoding(false);
    }
}
