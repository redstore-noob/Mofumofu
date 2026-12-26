using System;
using System.Threading;
using System.Threading.Tasks;

namespace Mofumofu.Launcher.Services.LogShare;

/// <summary>
/// 启动日志分享到 mclo.gs 的入口：上传前先用 <see cref="LogShareService.Redact"/> 脱敏
/// （令牌、密码、Cookie、本机用户名与用户目录等），再交给 <see cref="McloGsClient"/> 上传。
/// 注意：mclo.gs 上的日志是公开的，调用方必须先向用户说明并取得确认；本服务不负责确认交互。
/// </summary>
public sealed class McloGsService
{
    /// <summary>界面默认使用的共享实例（真实网络）。</summary>
    public static McloGsService Shared { get; } = new(new McloGsClient());

    private readonly McloGsClient _client;

    public McloGsService(McloGsClient client)
    {
        _client = client ?? throw new ArgumentNullException(nameof(client));
    }

    public McloGsClient Client => _client;

    /// <summary>
    /// 脱敏并上传日志文本。成功时返回可公开访问的分享链接；失败时返回可读错误分类，不抛异常
    /// （调用方主动取消 <paramref name="cancellationToken"/> 时仍按 .NET 约定抛出 <see cref="OperationCanceledException"/>）。
    /// </summary>
    public async Task<McloGsShareResult> ShareAsync(string logText, CancellationToken cancellationToken = default)
    {
        if (string.IsNullOrWhiteSpace(logText))
        {
            return McloGsShareResult.Failed(McloGsShareErrorKind.EmptyContent, "日志内容为空。");
        }

        // 上传的必须是脱敏后的副本；界面上展示的本地日志保持原样。
        string redacted = LogShareService.Redact(logText);
        return await _client.ShareAsync(redacted, cancellationToken).ConfigureAwait(false);
    }
}
