using System.Text.Json;
using System.Text.Json.Serialization;

namespace Mofumofu.PluginProtocol;

/// <summary>跨进程消息信封。一条消息是「请求 / 响应 / 通知」三种之一。</summary>
public sealed class RpcMessage
{
    public string Type { get; set; } = RpcMessageTypes.Request;

    /// <summary>请求与对应响应的编号；通知恒为 0。</summary>
    public long Id { get; set; }

    public string? Method { get; set; }

    public JsonElement? Params { get; set; }

    public JsonElement? Result { get; set; }

    public RpcError? Error { get; set; }
}

public static class RpcMessageTypes
{
    public const string Request = "req";
    public const string Response = "res";
    public const string Notify = "notify";
}

public sealed class RpcError
{
    public string Code { get; set; } = RpcErrorCodes.Failed;

    public string Message { get; set; } = string.Empty;

    /// <summary>仅供宿主日志使用的附加细节，不保证下发给插件。</summary>
    public string? Detail { get; set; }
}

/// <summary>错误码；插件代理据此还原出对应类型的异常。</summary>
public static class RpcErrorCodes
{
    public const string Failed = "failed";
    public const string Permission = "permission";
    public const string Argument = "argument";
    public const string NotSupported = "not_supported";
    public const string InvalidOperation = "invalid_operation";
    public const string NotFound = "not_found";
    public const string Timeout = "timeout";
    public const string Cancelled = "cancelled";
    public const string Violation = "violation";
}

/// <summary>对端返回的错误。插件侧代理再把它翻译成插件能理解的异常类型。</summary>
public sealed class RpcRemoteException : Exception
{
    public RpcRemoteException(string code, string message, string? detail = null)
        : base(message)
    {
        Code = code;
        Detail = detail;
    }

    public string Code { get; }

    public string? Detail { get; }
}

/// <summary>协议统一的 JSON 设置：两侧必须一致。</summary>
public static class ProtocolJson
{
    public static readonly JsonSerializerOptions Options = Create();

    private static JsonSerializerOptions Create()
    {
        var options = new JsonSerializerOptions
        {
            PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
            PropertyNameCaseInsensitive = true,
            DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull,
            WriteIndented = false,
        };
        // 跨进程传输的是纯数据：允许中文等字符直接写进 UTF-8，不转义。
        options.Encoder = System.Text.Encodings.Web.JavaScriptEncoder.UnsafeRelaxedJsonEscaping;
        return options;
    }

    public static JsonElement? ToElement(object? value)
    {
        if (value is null) return null;
        if (value is JsonElement element) return element;
        return JsonSerializer.SerializeToElement(value, value.GetType(), Options);
    }

    public static T? FromElement<T>(JsonElement? element)
    {
        if (element is null) return default;
        return element.Value.Deserialize<T>(Options);
    }
}
