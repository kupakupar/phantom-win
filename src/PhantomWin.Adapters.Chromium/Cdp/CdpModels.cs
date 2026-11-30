using System.Text.Json;
using System.Text.Json.Serialization;
using PhantomWin.Contracts.Errors;

namespace PhantomWin.Adapters.Chromium.Cdp;

/// <summary>CDP 调试通道传输模式。</summary>
[JsonConverter(typeof(JsonStringEnumConverter<CdpTransportMode>))]
public enum CdpTransportMode
{
    Pipe = 0,
    WebSocket = 1
}

/// <summary>CDP 命令成功响应。</summary>
public sealed record CdpCommandResult(
    long Id,
    JsonElement Result,
    string RawJson);

/// <summary>CDP 服务端错误载荷。</summary>
public sealed record CdpResponseError(
    int Code,
    string Message,
    string? DataJson = null);

/// <summary>CDP 异步推送事件消息。</summary>
public sealed record CdpEventMessage(
    string Method,
    JsonElement Params,
    string? SessionId,
    string RawJson);

/// <summary>结构化 CDP 协议、传输与超时异常。</summary>
public sealed class CdpException : Exception
{
    public CdpException(
        ErrorCode errorCode,
        string message,
        bool dispatched = false,
        int? cdpErrorCode = null,
        string? cdpErrorDataJson = null,
        Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        Dispatched = dispatched;
        CdpErrorCode = cdpErrorCode;
        CdpErrorDataJson = cdpErrorDataJson;
    }

    public ErrorCode ErrorCode { get; }

    public bool Dispatched { get; }

    public int? CdpErrorCode { get; }

    public string? CdpErrorDataJson { get; }
}
