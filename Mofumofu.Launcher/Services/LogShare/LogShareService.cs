using System;
using System.Collections.Generic;
using System.IO;
using System.Linq;
using System.Text.RegularExpressions;
using System.Threading;
using System.Threading.Tasks;
using MofuCore.Log;

namespace Mofumofu.Launcher.Services.LogShare;

/// <summary>一次崩溃日志分享的结果。</summary>
public sealed class LogShareShareOutcome
{
    public bool Success { get; set; }
    public string Id { get; set; } = string.Empty;
    public string Url { get; set; } = string.Empty;

    /// <summary>删除凭据；服务端只返回一次，丢了就删不掉。</summary>
    public string Token { get; set; } = string.Empty;

    public LogShareInsights? Insights { get; set; }
    public string Error { get; set; } = string.Empty;
}

/// <summary>
/// 崩溃日志分享：把崩溃报告脱敏后交给 LogShare 分析并生成分享链接。
///
/// 这一块原来是「LogShare 崩溃分析」示例插件的功能，API 变动后已整合进启动器本体，
/// 不再依赖外部插件。
/// </summary>
public static class LogShareService
{
    /// <summary>LogShare 接入规范建议写明启动器与版本。</summary>
    public const string Source = "Mofumofu";

    /// <summary>游戏目录下存放崩溃报告的目录名。</summary>
    public const string CrashReportFolder = "crash-reports";

    /// <summary>在游戏目录里找最新的崩溃报告；找不到返回空串。</summary>
    public static string FindLatestCrashReport(string gameDirectory)
    {
        if (string.IsNullOrWhiteSpace(gameDirectory)) return string.Empty;

        try
        {
            string folder = Path.Combine(gameDirectory, CrashReportFolder);
            if (!Directory.Exists(folder)) return string.Empty;

            FileInfo? newest = new DirectoryInfo(folder)
                .GetFiles("*.txt")
                .OrderByDescending(file => file.LastWriteTimeUtc)
                .FirstOrDefault();

            return newest?.FullName ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 外发前脱敏：过滤令牌、密码、Cookie、Authorization、本机用户名与用户目录路径。
    /// 服务端入库前还会再做一轮过滤，这里是本地这一层的兜底。
    /// </summary>
    public static string Redact(string log)
    {
        if (string.IsNullOrEmpty(log)) return string.Empty;

        // JSON 形式凭据被双引号包裹，靠 [=:] 规则匹配不到。
        string redacted = Regex.Replace(log,
            @"(""(?:accessToken|clientToken|auth_access_token|auth_session|uuid|username|token|password|secret|api[_-]?key|session)""\s*:\s*)""[^""]*""",
            "${1}\"[已脱敏]\"", RegexOptions.IgnoreCase);

        // 命令行空白分隔：--accessToken <token> / --uuid <uuid>。
        redacted = Regex.Replace(redacted,
            @"(--accessToken|--uuid|--username|--clientToken)\s+[^\s""']+",
            "${1} [已脱敏]", RegexOptions.IgnoreCase);

        redacted = Regex.Replace(redacted,
            @"(--accessToken|--uuid|--username|auth_access_token|auth_session|accessToken|clientToken)\s*[=:]\s*\S+",
            "${1}=[已脱敏]", RegexOptions.IgnoreCase);
        // Bearer / Basic 凭据必须先于下面的 [:=] 规则处理：否则 "Authorization: Bearer xxx"
        // 只会被通用规则吃掉 "Bearer" 一词，真正的令牌反而留在日志里。
        redacted = Regex.Replace(redacted,
            @"(Bearer|Basic)\s+[A-Za-z0-9._~+/=-]+",
            "${1} [已脱敏]", RegexOptions.IgnoreCase);

        // Authorization / Cookie 的值可能含空格（如 "Bearer xxx"、"a=1; b=2"），整行剩余部分一起脱敏。
        // 不用 ^ 锚定行首：启动日志每行带 "· [1.2s] [launcher] " 前缀，头部字段出现在行中间。
        // 用 [^\r\n]* 而不是 .*，避免把 CRLF 里的 \r 吃掉导致换行被改写。
        redacted = Regex.Replace(redacted,
            @"(Authorization|Cookie|Set-Cookie)[ \t]*[:=][ \t]*[^\r\n]*",
            "${1}: [已脱敏]", RegexOptions.IgnoreCase);

        redacted = Regex.Replace(redacted,
            @"(token|password|secret|api[_-]?key)\s*[:=]\s*\S+",
            "${1}: [已脱敏]", RegexOptions.IgnoreCase);

        // C:\Users\<name>\... 会泄漏本机用户名。
        redacted = Regex.Replace(redacted,
            @"([A-Za-z]:\\Users\\)[^\\\s""']+",
            match => match.Groups[1].Value + "[已脱敏]", RegexOptions.IgnoreCase);

        string userName = Environment.UserName;
        if (!string.IsNullOrEmpty(userName))
        {
            redacted = Regex.Replace(redacted, Regex.Escape(userName), "[已脱敏]", RegexOptions.IgnoreCase);
        }

        return redacted;
    }

    /// <summary>从崩溃报告路径反推游戏目录（crash-reports 的上一级）。</summary>
    public static string DeriveGameDirectory(string crashReportPath)
    {
        if (string.IsNullOrWhiteSpace(crashReportPath)) return string.Empty;
        try
        {
            string? folder = Path.GetDirectoryName(Path.GetFullPath(crashReportPath));
            if (string.IsNullOrEmpty(folder)) return string.Empty;
            if (!string.Equals(Path.GetFileName(folder), CrashReportFolder, StringComparison.OrdinalIgnoreCase))
            {
                return string.Empty;
            }

            return Path.GetDirectoryName(folder) ?? string.Empty;
        }
        catch
        {
            return string.Empty;
        }
    }

    /// <summary>
    /// 上传崩溃日志并取回分析结果。失败时返回 Success=false 与可直接展示的原因。
    /// </summary>
    public static async Task<LogShareShareOutcome> ShareCrashAsync(
        LogAnalysisResult result,
        string? gameDirectory = null,
        CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(result);

        var outcome = new LogShareShareOutcome();

        string reportPath = result.CrashReportPath;
        if (!File.Exists(reportPath))
        {
            reportPath = FindLatestCrashReport(gameDirectory ?? string.Empty);
        }

        if (string.IsNullOrWhiteSpace(reportPath) || !File.Exists(reportPath))
        {
            outcome.Error = "找不到崩溃报告文件。";
            return outcome;
        }

        if (string.IsNullOrWhiteSpace(gameDirectory))
        {
            gameDirectory = DeriveGameDirectory(reportPath);
        }

        string content;
        try
        {
            content = await File.ReadAllTextAsync(reportPath, cancellationToken).ConfigureAwait(false);
        }
        catch (Exception error)
        {
            outcome.Error = "读取崩溃报告失败：" + error.Message;
            return outcome;
        }

        if (string.IsNullOrWhiteSpace(content))
        {
            outcome.Error = "崩溃报告是空的。";
            return outcome;
        }

        string redacted = Redact(content);
        string fileName = Path.GetFileName(reportPath);

        var metadata = new List<LogShareMetadata>();
        if (!string.IsNullOrWhiteSpace(result.MinecraftVersion))
        {
            metadata.Add(new LogShareMetadata("version", result.MinecraftVersion, "Minecraft 版本"));
        }

        if (!string.IsNullOrWhiteSpace(result.ModLoader))
        {
            metadata.Add(new LogShareMetadata("loader", result.ModLoader, "模组加载器"));
        }

        metadata.Add(new LogShareMetadata("launcher", Source, "启动器"));

        var client = new LogShareClient();
        LogShareUploadResult upload = await client
            .UploadAsync([new LogShareFile(fileName, redacted)], metadata, Source, cancellationToken)
            .ConfigureAwait(false);

        if (!upload.Success)
        {
            outcome.Error = upload.Error.Length > 0 ? upload.Error : "上传失败。";
            return outcome;
        }

        outcome.Success = true;
        outcome.Id = upload.Id;
        outcome.Url = upload.Url;
        outcome.Token = upload.Token;

        // 分析按已上传的文件执行；服务端要求多文件时带文件名。
        string? analysisFile = upload.Files.Count > 0 ? upload.Files[0].Name : fileName;
        outcome.Insights = await client
            .GetInsightsAsync(upload.Id, analysisFile, cancellationToken)
            .ConfigureAwait(false);

        return outcome;
    }
}
