using System;
using System.Net;
using System.Net.Http;
using System.Text.Json;
using System.Threading.Tasks;
using L = Mofumofu.Launcher.Localization.Localization;

namespace Mofumofu.Launcher.Services;

/// <summary>
/// 更新流程里需要区分给用户看的失败原因。原先一律把 <c>Exception.Message</c> 甩给用户，
/// 弹出来的是「Response status code does not indicate success: 403」这种没人看得懂的原文。
/// </summary>
public enum UpdateErrorKind
{
    Network,
    RateLimited,
    ServerError,
    InvalidResponse,
    NoAsset,
    MissingDigest,
    SizeMismatch,
    ChecksumMismatch,
    UnsafeAsset,
    Cancelled,
    InstallFailed,
    Unknown,
}

/// <summary>带分类的更新失败：分类决定给用户看哪句人话，<see cref="Exception.Message"/> 只进日志。</summary>
public sealed class UpdateException : Exception
{
    public UpdateException(UpdateErrorKind kind, string message, Exception? inner = null)
        : base(message, inner) => Kind = kind;

    public UpdateErrorKind Kind { get; }
}

public static class UpdateErrorText
{
    public static UpdateErrorKind Classify(Exception? error) => error switch
    {
        null => UpdateErrorKind.Unknown,
        UpdateException update => update.Kind,
        // 超时（没有带取消令牌的 TaskCanceledException）算网络问题，不是用户取消。
        TaskCanceledException => UpdateErrorKind.Network,
        OperationCanceledException => UpdateErrorKind.Cancelled,
        HttpRequestException http => FromStatus(http.StatusCode),
        JsonException => UpdateErrorKind.InvalidResponse,
        _ => UpdateErrorKind.Unknown,
    };

    public static UpdateErrorKind FromStatus(HttpStatusCode? status) => status switch
    {
        HttpStatusCode.Forbidden or HttpStatusCode.TooManyRequests => UpdateErrorKind.RateLimited,
        null => UpdateErrorKind.Network,
        >= HttpStatusCode.InternalServerError => UpdateErrorKind.ServerError,
        _ => UpdateErrorKind.Network,
    };

    public static string Describe(Exception? error) => Describe(Classify(error), error);

    public static string Describe(UpdateErrorKind kind, Exception? error = null) => kind switch
    {
        UpdateErrorKind.Network => L.T("Settings.About.Update.Error.Network",
            "连不上更新服务器，请检查网络后重试。"),
        UpdateErrorKind.RateLimited => L.T("Settings.About.Update.Error.RateLimited",
            "更新服务器暂时限流，请稍后再试，或在下方切换更新来源。"),
        UpdateErrorKind.ServerError => L.T("Settings.About.Update.Error.ServerError",
            "更新服务器出错了，请稍后再试。"),
        UpdateErrorKind.InvalidResponse => L.T("Settings.About.Update.Error.InvalidResponse",
            "更新服务器返回的数据无法识别，请稍后再试。"),
        UpdateErrorKind.NoAsset => L.T("Settings.About.Update.Error.NoAsset",
            "这个版本没有提供可用的更新包，请到发布页手动下载。"),
        UpdateErrorKind.MissingDigest => L.T("Settings.About.Update.Error.MissingDigest",
            "这个版本缺少校验信息，为安全起见已中止更新，请到发布页手动下载。"),
        UpdateErrorKind.SizeMismatch => L.T("Settings.About.Update.Error.SizeMismatch",
            "更新包下载不完整，请重试。"),
        UpdateErrorKind.ChecksumMismatch => L.T("Settings.About.Update.Error.ChecksumMismatch",
            "更新包校验失败，损坏的文件已删除，请重试。"),
        UpdateErrorKind.UnsafeAsset => L.T("Settings.About.Update.Error.UnsafeAsset",
            "更新包地址或文件名不安全，已中止更新。"),
        UpdateErrorKind.Cancelled => L.T("Settings.About.Update.Error.Cancelled", "已取消更新。"),
        UpdateErrorKind.InstallFailed => L.T("Settings.About.Update.Error.InstallFailed",
            "启动安装失败：{0}", error?.Message ?? string.Empty),
        _ => L.T("Settings.About.Update.Error.Unknown",
            "更新失败：{0}", error?.Message ?? string.Empty),
    };
}
