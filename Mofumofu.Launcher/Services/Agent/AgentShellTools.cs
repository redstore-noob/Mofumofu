using System;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.Agent;

/// <summary>
/// Shell 模式的系统命令工具。只在 Shell 模式下暴露；工作目录固定在工作区内，
/// 命令由本机 Shell 解释（Windows 用 cmd.exe，其它系统用 /bin/sh）。
/// </summary>
public static class AgentShellTools
{
    private const int MaxOutputChars = 8000;

    public static AgentToolDefinition Create() => new()
    {
        Name = "shell.run",
        ShellOnly = true,
        MaxTimeoutSeconds = 300,
        Description = "在系统 Shell 里执行一条命令（Windows 用 cmd.exe，其它系统用 /bin/sh）。工作目录默认是工作区根目录，只能在工作区内。返回退出码、标准输出与标准错误。",
        ParametersSchema = """
            {"type":"object","properties":{"command":{"type":"string","description":"要执行的命令行"},"cwd":{"type":"string","description":"相对工作区的子目录，可省略"},"timeout_seconds":{"type":"integer","description":"超时秒数，1~300，默认 60"}},"required":["command"]}
            """,
        Risk = AgentToolRisk.Write,
        RequiresConfirm = true,
        Handler = RunAsync,
    };

    private static async Task<string> RunAsync(
        JsonElement arguments, AgentToolContext context, CancellationToken cancellationToken)
    {
        string command = (AgentToolArgs.String(arguments, "command") ?? string.Empty).Trim();
        if (command.Length == 0) throw new ArgumentException("command 不能为空。");

        string root = AgentWorkspace.ResolveRoot(context.Settings.Tools);
        string working = AgentWorkspace.ResolveDirectory(root, AgentToolArgs.String(arguments, "cwd"));
        if (!Directory.Exists(working))
            throw new DirectoryNotFoundException($"目录不存在：{AgentWorkspace.Relative(root, working)}");

        int seconds = Math.Clamp(AgentToolArgs.Int(arguments, "timeout_seconds", 60), 1, 300);

        var info = new ProcessStartInfo
        {
            FileName = OperatingSystem.IsWindows() ? "cmd.exe" : "/bin/sh",
            WorkingDirectory = working,
            UseShellExecute = false,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            CreateNoWindow = true,
            StandardOutputEncoding = Encoding.UTF8,
            StandardErrorEncoding = Encoding.UTF8,
        };

        if (OperatingSystem.IsWindows())
        {
            info.ArgumentList.Add("/d");
            info.ArgumentList.Add("/s");
            info.ArgumentList.Add("/c");
        }
        else
        {
            info.ArgumentList.Add("-c");
        }

        info.ArgumentList.Add(command);

        using var process = new Process { StartInfo = info };
        var output = new StringBuilder();
        var error = new StringBuilder();
        process.OutputDataReceived += (_, args) => { if (args.Data is not null) output.AppendLine(args.Data); };
        process.ErrorDataReceived += (_, args) => { if (args.Data is not null) error.AppendLine(args.Data); };

        if (!process.Start()) throw new InvalidOperationException("无法启动 Shell 进程。");
        process.BeginOutputReadLine();
        process.BeginErrorReadLine();

        using var timeout = CancellationTokenSource.CreateLinkedTokenSource(cancellationToken);
        timeout.CancelAfter(TimeSpan.FromSeconds(seconds));

        try
        {
            await process.WaitForExitAsync(timeout.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
            TryKill(process);
            if (cancellationToken.IsCancellationRequested) throw;
            return $"命令超过 {seconds} 秒没有结束，已强制结束。\n" + Format(output, error);
        }

        // 异步读取的输出要等进程句柄彻底收尾才会到齐。
        process.WaitForExit();
        return $"退出码：{process.ExitCode}\n" + Format(output, error);
    }

    private static void TryKill(Process process)
    {
        try
        {
            if (!process.HasExited) process.Kill(entireProcessTree: true);
        }
        catch
        {
        }
    }

    private static string Format(StringBuilder output, StringBuilder error)
    {
        var builder = new StringBuilder();
        builder.Append("标准输出：\n").Append(Clip(output.ToString()));
        if (error.Length > 0)
            builder.Append("\n标准错误：\n").Append(Clip(error.ToString()));
        return builder.ToString().TrimEnd();
    }

    private static string Clip(string text)
    {
        string trimmed = text.TrimEnd();
        if (trimmed.Length == 0) return "（空）";
        return trimmed.Length <= MaxOutputChars
            ? trimmed
            : trimmed[..MaxOutputChars] + $"\n…… 输出过长，已截断（共 {trimmed.Length} 字符）。";
    }
}
