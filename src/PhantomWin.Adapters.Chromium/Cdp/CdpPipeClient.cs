using System.Buffers;
using System.Collections.Concurrent;
using System.Net;
using System.Net.Http;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Runtime.ExceptionServices;
using System.Text;
using System.Text.Json;
using PhantomWin.Contracts.Errors;

namespace PhantomWin.Adapters.Chromium.Cdp;

/// <summary>
/// 双传输 Chrome DevTools Protocol (CDP) 客户端：
/// 1. 支持 <c>--remote-debugging-pipe</c> 匿名管道的 <c>\0</c> 分帧 UTF-8 JSON 全双工收发；
/// 2. 支持 <c>127.0.0.1</c> 本地回环 WebSocket (<see cref="ClientWebSocket"/>) 全双工收发。
/// 线程安全地处理命令 ID 关联、事件订阅分发、单请求超时及取消清理。
/// </summary>
public sealed class CdpPipeClient : IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan DefaultCommandTimeout = TimeSpan.FromSeconds(10);
    public static readonly TimeSpan DefaultConnectTimeout = TimeSpan.FromSeconds(5);

    internal const int DefaultMaxMessageBytes = 64 * 1024 * 1024;
    private const int ReadChunkSize = 16 * 1024;

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);
    private static readonly JsonElement EmptyJsonObject = CreateEmptyJsonObject();

    private readonly ITransportChannel _transport;
    private readonly SemaphoreSlim _writeLock = new(1, 1);
    private readonly ConcurrentDictionary<long, TaskCompletionSource<CdpCommandResult>> _pending = new();
    private readonly object _subscriptionLock = new();
    private readonly Dictionary<string, List<EventSubscriptionEntry>> _methodSubscribers = new(StringComparer.Ordinal);
    private readonly List<EventSubscriptionEntry> _wildcardSubscribers = [];
    private readonly CancellationTokenSource _lifecycleCts = new();
    private readonly Task _receiveLoopTask;
    private readonly int _maxMessageBytes;

    private long _nextCommandId;
    private long _nextSubscriptionId;
    private int _disposed;

    private CdpPipeClient(
        ITransportChannel transport,
        CdpTransportMode transportMode,
        Uri? endpointUri,
        int maxMessageBytes)
    {
        _transport = transport;
        TransportMode = transportMode;
        EndpointUri = endpointUri;
        _maxMessageBytes = maxMessageBytes;
        _receiveLoopTask = Task.Run(() => ReceiveLoopAsync(_lifecycleCts.Token));
    }

    public CdpTransportMode TransportMode { get; }

    public Uri? EndpointUri { get; }

    public bool IsClosed => Volatile.Read(ref _disposed) != 0 || _transport.IsClosed;

    public int PendingCommandCount => _pending.Count;

    /// <summary>创建基于匿名管道 / 双向流（<c>\0</c> 分帧）的 CDP 客户端。</summary>
    public static CdpPipeClient FromPipeStreams(
        Stream readFromTarget,
        Stream writeToTarget,
        bool leaveOpen = false,
        int maxMessageBytes = DefaultMaxMessageBytes)
    {
        ArgumentNullException.ThrowIfNull(readFromTarget);
        ArgumentNullException.ThrowIfNull(writeToTarget);

        if (!readFromTarget.CanRead)
        {
            throw new ArgumentException("读取流必须支持 CanRead。", nameof(readFromTarget));
        }

        if (!writeToTarget.CanWrite)
        {
            throw new ArgumentException("写入流必须支持 CanWrite。", nameof(writeToTarget));
        }

        ValidateMaxMessageBytes(maxMessageBytes);
        var channel = new PipeStreamChannel(readFromTarget, writeToTarget, leaveOpen, maxMessageBytes);
        return new CdpPipeClient(channel, CdpTransportMode.Pipe, endpointUri: null, maxMessageBytes);
    }

    /// <summary>创建并连接到 <c>127.0.0.1</c> / <c>localhost</c> 回环 WebSocket 调试端点的 CDP 客户端。</summary>
    public static Task<CdpPipeClient> ConnectWebSocketAsync(
        Uri webSocketUri,
        TimeSpan? connectTimeout = null,
        int maxMessageBytes = DefaultMaxMessageBytes,
        CancellationToken ct = default) =>
        ConnectWebSocketAsync(webSocketUri, connectTimeout, maxMessageBytes, validateConnectedTcpEndpoints: null, ct);

    internal static async Task<CdpPipeClient> ConnectWebSocketAsync(
        Uri webSocketUri,
        TimeSpan? connectTimeout,
        int maxMessageBytes,
        Func<(IPEndPoint Local, IPEndPoint Remote), bool>? validateConnectedTcpEndpoints,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(webSocketUri);
        ValidateLoopbackWebSocketUri(webSocketUri);
        ValidateMaxMessageBytes(maxMessageBytes);

        var socket = new ClientWebSocket();
        socket.Options.KeepAliveInterval = TimeSpan.FromSeconds(15);

        using var handler = new SocketsHttpHandler
        {
            AllowAutoRedirect = false,
            UseProxy = false,
            ConnectCallback = async (context, token) =>
            {
                if (!IPAddress.TryParse(context.DnsEndPoint.Host.Trim('[', ']'), out IPAddress? targetIp) ||
                    !IPAddress.IsLoopback(targetIp))
                {
                    throw new CdpException(
                        ErrorCode.ERR_NOT_AUTHORIZED,
                        $"禁止连接非数值回环地址的 CDP WebSocket 节点: {context.DnsEndPoint.Host}");
                }

                var tcpSocket = new Socket(targetIp.AddressFamily, SocketType.Stream, ProtocolType.Tcp)
                {
                    NoDelay = true
                };
                try
                {
                    await tcpSocket.ConnectAsync(new IPEndPoint(targetIp, context.DnsEndPoint.Port), token).ConfigureAwait(false);
                    if (tcpSocket.LocalEndPoint is not IPEndPoint localEp ||
                        tcpSocket.RemoteEndPoint is not IPEndPoint remoteEp ||
                        !IPAddress.IsLoopback(remoteEp.Address))
                    {
                        throw new CdpException(
                            ErrorCode.ERR_NOT_AUTHORIZED,
                            "WebSocket TCP 连接端点非有效本地回环地址。");
                    }

                    if (validateConnectedTcpEndpoints is not null &&
                        !validateConnectedTcpEndpoints((localEp, remoteEp)))
                    {
                        throw new CdpException(
                            ErrorCode.ERR_NOT_AUTHORIZED,
                            "WebSocket TCP 建连后四元组进程树归属校验失败，已关闭套接字（零字节发送）。");
                    }

                    return new NetworkStream(tcpSocket, ownsSocket: true);
                }
                catch
                {
                    tcpSocket.Dispose();
                    throw;
                }
            }
        };
        using var invoker = new HttpMessageInvoker(handler, disposeHandler: false);

        TimeSpan effectiveTimeout = connectTimeout is { } t && t > TimeSpan.Zero ? t : DefaultConnectTimeout;
        using var timeoutCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        timeoutCts.CancelAfter(effectiveTimeout);

        try
        {
            await socket.ConnectAsync(webSocketUri, invoker, timeoutCts.Token).ConfigureAwait(false);
            var channel = new WebSocketChannel(socket, leaveOpen: false, maxMessageBytes);
            return new CdpPipeClient(channel, CdpTransportMode.WebSocket, webSocketUri, maxMessageBytes);
        }
        catch (OperationCanceledException ex) when (!ct.IsCancellationRequested)
        {
            socket.Dispose();
            throw new CdpException(
                ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                $"连接本地 CDP WebSocket 超时 ({effectiveTimeout.TotalMilliseconds:F0} ms): {webSocketUri}",
                dispatched: false,
                innerException: ex);
        }
        catch (Exception ex) when (FindInnerCdpException(ex) is { } cdpEx)
        {
            socket.Dispose();
            ExceptionDispatchInfo.Capture(cdpEx).Throw();
            throw;
        }
        catch
        {
            socket.Dispose();
            throw;
        }
    }

    private static CdpException? FindInnerCdpException(Exception ex)
    {
        for (Exception? cur = ex; cur is not null; cur = cur.InnerException)
        {
            if (cur is CdpException cdp)
            {
                return cdp;
            }
        }

        return null;
    }

    /// <summary>包装已连接的 <see cref="WebSocket"/> 实例（便于注入本地测试回环通道）。</summary>
    public static CdpPipeClient FromWebSocket(
        WebSocket webSocket,
        Uri? endpointUri = null,
        bool leaveOpen = false,
        int maxMessageBytes = DefaultMaxMessageBytes)
    {
        ArgumentNullException.ThrowIfNull(webSocket);
        if (endpointUri is not null)
        {
            ValidateLoopbackWebSocketUri(endpointUri);
        }

        ValidateMaxMessageBytes(maxMessageBytes);
        var channel = new WebSocketChannel(webSocket, leaveOpen, maxMessageBytes);
        return new CdpPipeClient(channel, CdpTransportMode.WebSocket, endpointUri, maxMessageBytes);
    }

    /// <summary>校验 WebSocket URI 必须为 <c>ws</c>/<c>wss</c> 且指向本地回环地址。</summary>
    public static void ValidateLoopbackWebSocketUri(Uri uri)
    {
        ArgumentNullException.ThrowIfNull(uri);
        if (!uri.IsAbsoluteUri ||
            (!uri.Scheme.Equals("ws", StringComparison.OrdinalIgnoreCase) &&
             !uri.Scheme.Equals("wss", StringComparison.OrdinalIgnoreCase)))
        {
            throw new CdpException(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"CDP WebSocket URI 必须使用 ws 或 wss 协议: {uri}");
        }

        if (!IsLoopbackHost(uri.Host))
        {
            throw new CdpException(
                ErrorCode.ERR_NOT_AUTHORIZED,
                $"禁止连接非本地回环地址的 CDP WebSocket: {uri.Host}");
        }
    }

    /// <summary>订阅指定 CDP 事件方法（或传入 <c>*</c>/空值订阅全部事件）。</summary>
    public IDisposable SubscribeEvent(string? method, Action<CdpEventMessage> handler)
    {
        ArgumentNullException.ThrowIfNull(handler);
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        long id = Interlocked.Increment(ref _nextSubscriptionId);
        string? normalizedMethod = string.IsNullOrWhiteSpace(method) || method == "*"
            ? null
            : method.Trim();

        var entry = new EventSubscriptionEntry(id, normalizedMethod, handler);
        lock (_subscriptionLock)
        {
            if (normalizedMethod is null)
            {
                _wildcardSubscribers.Add(entry);
            }
            else
            {
                if (!_methodSubscribers.TryGetValue(normalizedMethod, out List<EventSubscriptionEntry>? list))
                {
                    list = [];
                    _methodSubscribers[normalizedMethod] = list;
                }

                list.Add(entry);
            }
        }

        return new SubscriptionHandle(this, entry);
    }

    /// <summary>发送 CDP 命令并异步等待对应关联 ID 的响应。</summary>
    public Task<CdpCommandResult> SendCommandAsync(
        string method,
        object? parameters = null,
        string? sessionId = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        JsonElement? paramElement = parameters switch
        {
            null => null,
            JsonElement je => je,
            JsonDocument jd => jd.RootElement,
            _ => JsonSerializer.SerializeToElement(parameters)
        };

        return SendCommandAsync(method, paramElement, sessionId, timeout, ct);
    }

    /// <summary>发送 CDP 命令（<see cref="JsonElement"/> 参数）并等待关联响应。</summary>
    public async Task<CdpCommandResult> SendCommandAsync(
        string method,
        JsonElement? parameters,
        string? sessionId = null,
        TimeSpan? timeout = null,
        CancellationToken ct = default)
    {
        if (string.IsNullOrWhiteSpace(method))
        {
            throw new CdpException(ErrorCode.ERR_INVALID_ARGUMENT, "CDP 方法名不能为空。");
        }

        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ct.ThrowIfCancellationRequested();

        TimeSpan effectiveTimeout = timeout ?? DefaultCommandTimeout;
        if (effectiveTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(timeout), effectiveTimeout, "命令超时必须为正数。");
        }

        long id = Interlocked.Increment(ref _nextCommandId);
        byte[] payloadBytes = SerializeCommandPayload(id, method.Trim(), parameters, sessionId);

        if (Array.IndexOf(payloadBytes, (byte)0) >= 0)
        {
            throw new CdpException(ErrorCode.ERR_INVALID_ARGUMENT, "CDP 命令载荷禁止包含空字节 \\0。");
        }

        var tcs = new TaskCompletionSource<CdpCommandResult>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pending[id] = tcs;

        using var linkedCts = CancellationTokenSource.CreateLinkedTokenSource(_lifecycleCts.Token, ct);
        linkedCts.CancelAfter(effectiveTimeout);

        bool writeLockAcquired = false;
        bool writeStarted = false;
        bool dispatched = false;

        try
        {
            try
            {
                await _writeLock.WaitAsync(linkedCts.Token).ConfigureAwait(false);
                writeLockAcquired = true;
            }
            catch (OperationCanceledException ex)
            {
                _pending.TryRemove(id, out _);
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ex.Message, ex, ct);
                }

                if (_lifecycleCts.IsCancellationRequested)
                {
                    throw new CdpException(ErrorCode.ERR_INTERNAL, "CDP 客户端在发送前已关闭。", dispatched: false, innerException: ex);
                }

                throw new CdpException(
                    ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                    $"等待 CDP 发送通道超时 ({effectiveTimeout.TotalMilliseconds:F0} ms)，命令 '{method}' 未派发。",
                    dispatched: false,
                    innerException: ex);
            }

            if (IsClosed)
            {
                _pending.TryRemove(id, out _);
                throw new CdpException(ErrorCode.ERR_INTERNAL, "CDP 通道已关闭。", dispatched: false);
            }

            try
            {
                writeStarted = true;
                await _transport.SendFrameAsync(payloadBytes, linkedCts.Token).ConfigureAwait(false);
                dispatched = true;
            }
            catch (OperationCanceledException ex)
            {
                _pending.TryRemove(id, out _);
                if (ct.IsCancellationRequested)
                {
                    throw new OperationCanceledException(ex.Message, ex, ct);
                }

                throw new CdpException(
                    ErrorCode.ERR_TARGET_HUNG,
                    $"写入 CDP 命令 '{method}' 时发生超时或中断，状态未知。",
                    dispatched: writeStarted,
                    innerException: ex);
            }
            catch (Exception ex) when (ex is not CdpException)
            {
                _pending.TryRemove(id, out _);
                throw new CdpException(
                    ErrorCode.ERR_INTERNAL,
                    $"发送 CDP 命令 '{method}' 失败: {ex.Message}",
                    dispatched: writeStarted || dispatched,
                    innerException: ex);
            }
        }
        finally
        {
            if (writeLockAcquired)
            {
                _writeLock.Release();
            }
        }

        try
        {
            return await tcs.Task.WaitAsync(linkedCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException ex) when (!tcs.Task.IsCompleted)
        {
            _pending.TryRemove(id, out _);
            if (ct.IsCancellationRequested)
            {
                throw new OperationCanceledException(ex.Message, ex, ct);
            }

            if (_lifecycleCts.IsCancellationRequested)
            {
                throw new CdpException(
                    ErrorCode.ERR_INTERNAL,
                    $"等待 CDP 命令 '{method}' 响应期间通道被关闭。",
                    dispatched: true,
                    innerException: ex);
            }

            throw new CdpException(
                ErrorCode.ERR_TARGET_HUNG,
                $"CDP 命令 '{method}' (id={id}) 等待响应超时 ({effectiveTimeout.TotalMilliseconds:F0} ms)。",
                dispatched: true,
                innerException: ex);
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _lifecycleCts.Cancel();
        FailAllPending(new CdpException(ErrorCode.ERR_INTERNAL, "CDP 客户端已关闭。", dispatched: true));

        try
        {
            await _transport.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await _receiveLoopTask.WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
        }
        catch
        {
        }

        lock (_subscriptionLock)
        {
            _methodSubscribers.Clear();
            _wildcardSubscribers.Clear();
        }

        _writeLock.Dispose();
        _lifecycleCts.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task ReceiveLoopAsync(CancellationToken ct)
    {
        try
        {
            await _transport.ReadFramesAsync(ProcessIncomingFrame, ct).ConfigureAwait(false);
            FailAllPending(new CdpException(ErrorCode.ERR_INTERNAL, "CDP 传输通道已断开 (EOF)。", dispatched: true));
        }
        catch (OperationCanceledException)
        {
            FailAllPending(new CdpException(ErrorCode.ERR_INTERNAL, "CDP 接收循环已取消。", dispatched: true));
        }
        catch (Exception ex)
        {
            FailAllPending(ex as CdpException ?? new CdpException(
                ErrorCode.ERR_INTERNAL,
                $"CDP 接收循环异常: {ex.Message}",
                dispatched: true,
                innerException: ex));
        }
    }

    private void ProcessIncomingFrame(ReadOnlySpan<byte> utf8Bytes)
    {
        if (utf8Bytes.IsEmpty)
        {
            return;
        }

        string rawJson = Utf8NoBom.GetString(utf8Bytes);
        using JsonDocument doc = JsonDocument.Parse(utf8Bytes.ToArray());
        JsonElement root = doc.RootElement;
        if (root.ValueKind != JsonValueKind.Object)
        {
            return;
        }

        if (root.TryGetProperty("id", out JsonElement idElem) &&
            idElem.ValueKind == JsonValueKind.Number &&
            idElem.TryGetInt64(out long id))
        {
            if (!_pending.TryRemove(id, out TaskCompletionSource<CdpCommandResult>? tcs))
            {
                return;
            }

            if (root.TryGetProperty("error", out JsonElement errorElem) &&
                errorElem.ValueKind == JsonValueKind.Object)
            {
                int cdpCode = errorElem.TryGetProperty("code", out JsonElement codeElem) && codeElem.TryGetInt32(out int parsedCode)
                    ? parsedCode
                    : -1;
                string message = errorElem.TryGetProperty("message", out JsonElement msgElem) && msgElem.ValueKind == JsonValueKind.String
                    ? msgElem.GetString() ?? "Unknown CDP error"
                    : "Unknown CDP error";
                string? dataJson = errorElem.TryGetProperty("data", out JsonElement dataElem)
                    ? dataElem.GetRawText()
                    : null;

                ErrorCode mapped = MapCdpErrorCode(cdpCode);
                tcs.TrySetException(new CdpException(
                    mapped,
                    $"CDP 命令失败 (id={id}, cdpCode={cdpCode}): {message}",
                    dispatched: true,
                    cdpErrorCode: cdpCode,
                    cdpErrorDataJson: dataJson));
                return;
            }

            JsonElement resultClone = root.TryGetProperty("result", out JsonElement resElem)
                ? resElem.Clone()
                : EmptyJsonObject.Clone();

            tcs.TrySetResult(new CdpCommandResult(id, resultClone, rawJson));
            return;
        }

        if (root.TryGetProperty("method", out JsonElement methodElem) &&
            methodElem.ValueKind == JsonValueKind.String)
        {
            string? method = methodElem.GetString();
            if (string.IsNullOrWhiteSpace(method))
            {
                return;
            }

            JsonElement eventParams = root.TryGetProperty("params", out JsonElement paramsElem)
                ? paramsElem.Clone()
                : EmptyJsonObject.Clone();

            string? sessionId = root.TryGetProperty("sessionId", out JsonElement sessionElem) &&
                                sessionElem.ValueKind == JsonValueKind.String
                ? sessionElem.GetString()
                : null;

            DispatchEvent(new CdpEventMessage(method, eventParams, sessionId, rawJson));
        }
    }

    private void DispatchEvent(CdpEventMessage eventMessage)
    {
        List<Action<CdpEventMessage>>? targets = null;

        lock (_subscriptionLock)
        {
            if (_methodSubscribers.TryGetValue(eventMessage.Method, out List<EventSubscriptionEntry>? methodList))
            {
                targets ??= [];
                foreach (EventSubscriptionEntry entry in methodList)
                {
                    targets.Add(entry.Handler);
                }
            }

            if (_wildcardSubscribers.Count > 0)
            {
                targets ??= [];
                foreach (EventSubscriptionEntry entry in _wildcardSubscribers)
                {
                    targets.Add(entry.Handler);
                }
            }
        }

        if (targets is null)
        {
            return;
        }

        foreach (Action<CdpEventMessage> handler in targets)
        {
            try
            {
                handler(eventMessage);
            }
            catch
            {
                // 单个事件订阅方异常不得中断 CDP 帧接收主循环。
            }
        }
    }

    private void Unsubscribe(EventSubscriptionEntry entry)
    {
        lock (_subscriptionLock)
        {
            if (entry.Method is null)
            {
                _wildcardSubscribers.Remove(entry);
                return;
            }

            if (_methodSubscribers.TryGetValue(entry.Method, out List<EventSubscriptionEntry>? list))
            {
                list.Remove(entry);
                if (list.Count == 0)
                {
                    _methodSubscribers.Remove(entry.Method);
                }
            }
        }
    }

    private void FailAllPending(Exception exception)
    {
        foreach (KeyValuePair<long, TaskCompletionSource<CdpCommandResult>> kvp in _pending)
        {
            if (_pending.TryRemove(kvp.Key, out TaskCompletionSource<CdpCommandResult>? tcs))
            {
                tcs.TrySetException(exception);
            }
        }
    }

    private static byte[] SerializeCommandPayload(long id, string method, JsonElement? parameters, string? sessionId)
    {
        var buffer = new ArrayBufferWriter<byte>(256);
        using (var writer = new Utf8JsonWriter(buffer))
        {
            writer.WriteStartObject();
            writer.WriteNumber("id", id);
            writer.WriteString("method", method);
            if (!string.IsNullOrWhiteSpace(sessionId))
            {
                writer.WriteString("sessionId", sessionId);
            }

            if (parameters.HasValue && parameters.Value.ValueKind != JsonValueKind.Undefined)
            {
                writer.WritePropertyName("params");
                parameters.Value.WriteTo(writer);
            }
            else
            {
                writer.WriteStartObject("params");
                writer.WriteEndObject();
            }

            writer.WriteEndObject();
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static ErrorCode MapCdpErrorCode(int cdpCode) => cdpCode switch
    {
        -32602 => ErrorCode.ERR_INVALID_ARGUMENT,
        -32601 => ErrorCode.ERR_PATTERN_UNAVAILABLE,
        -32000 => ErrorCode.ERR_STALE_TARGET,
        _ => ErrorCode.ERR_INTERNAL
    };

    private static bool IsLoopbackHost(string host)
    {
        if (string.Equals(host, "localhost", StringComparison.OrdinalIgnoreCase))
        {
            return true;
        }

        string trimmed = host.Trim('[', ']');
        return IPAddress.TryParse(trimmed, out IPAddress? ip) && IPAddress.IsLoopback(ip);
    }

    private static void ValidateMaxMessageBytes(int maxMessageBytes)
    {
        if (maxMessageBytes < 1024)
        {
            throw new ArgumentOutOfRangeException(nameof(maxMessageBytes), maxMessageBytes, "最大帧大小至少为 1024 字节。");
        }
    }

    private static JsonElement CreateEmptyJsonObject()
    {
        using JsonDocument doc = JsonDocument.Parse("{}");
        return doc.RootElement.Clone();
    }

    private sealed record EventSubscriptionEntry(long Id, string? Method, Action<CdpEventMessage> Handler);

    private sealed class SubscriptionHandle(CdpPipeClient owner, EventSubscriptionEntry entry) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) == 0)
            {
                owner.Unsubscribe(entry);
            }
        }
    }

    private interface ITransportChannel : IAsyncDisposable
    {
        bool IsClosed { get; }
        Task SendFrameAsync(ReadOnlyMemory<byte> utf8Json, CancellationToken ct);
        Task ReadFramesAsync(Action<ReadOnlySpan<byte>> onFrame, CancellationToken ct);
    }

    private sealed class PipeStreamChannel(
        Stream readStream,
        Stream writeStream,
        bool leaveOpen,
        int maxMessageBytes) : ITransportChannel
    {
        private static readonly byte[] ZeroTerminator = [0];
        private int _closed;

        public bool IsClosed => Volatile.Read(ref _closed) != 0;

        public async Task SendFrameAsync(ReadOnlyMemory<byte> utf8Json, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            await writeStream.WriteAsync(utf8Json, ct).ConfigureAwait(false);
            await writeStream.WriteAsync(ZeroTerminator, ct).ConfigureAwait(false);
            await writeStream.FlushAsync(ct).ConfigureAwait(false);
        }

        public async Task ReadFramesAsync(Action<ReadOnlySpan<byte>> onFrame, CancellationToken ct)
        {
            byte[] readBuffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
            var accumulator = new ArrayBufferWriter<byte>(ReadChunkSize);

            try
            {
                while (!ct.IsCancellationRequested)
                {
                    int bytesRead = await readStream.ReadAsync(readBuffer.AsMemory(0, ReadChunkSize), ct).ConfigureAwait(false);
                    if (bytesRead == 0)
                    {
                        if (accumulator.WrittenCount > 0)
                        {
                            throw new CdpException(
                                ErrorCode.ERR_INTERNAL,
                                "CDP 匿名管道意外结束，末尾存在未以 \\0 终止的不完整帧。",
                                dispatched: true);
                        }

                        return;
                    }

                    ReadOnlySpan<byte> chunk = readBuffer.AsSpan(0, bytesRead);
                    while (!chunk.IsEmpty)
                    {
                        int nullIndex = chunk.IndexOf((byte)0);
                        if (nullIndex < 0)
                        {
                            AppendChecked(accumulator, chunk, maxMessageBytes);
                            break;
                        }

                        if (accumulator.WrittenCount == 0)
                        {
                            if (nullIndex > 0)
                            {
                                if (nullIndex > maxMessageBytes)
                                {
                                    throw CreateFrameOverflowException(nullIndex, maxMessageBytes);
                                }

                                onFrame(chunk[..nullIndex]);
                            }
                        }
                        else
                        {
                            AppendChecked(accumulator, chunk[..nullIndex], maxMessageBytes);
                            onFrame(accumulator.WrittenSpan);
                            accumulator.Clear();
                        }

                        chunk = chunk[(nullIndex + 1)..];
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(readBuffer);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            if (!leaveOpen)
            {
                try
                {
                    await writeStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }

                try
                {
                    await readStream.DisposeAsync().ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        private static void AppendChecked(ArrayBufferWriter<byte> writer, ReadOnlySpan<byte> slice, int maxBytes)
        {
            if (slice.IsEmpty)
            {
                return;
            }

            long nextLength = (long)writer.WrittenCount + slice.Length;
            if (nextLength > maxBytes)
            {
                throw CreateFrameOverflowException(nextLength, maxBytes);
            }

            Span<byte> dest = writer.GetSpan(slice.Length);
            slice.CopyTo(dest);
            writer.Advance(slice.Length);
        }
    }

    private sealed class WebSocketChannel(
        WebSocket socket,
        bool leaveOpen,
        int maxMessageBytes) : ITransportChannel
    {
        private int _closed;

        public bool IsClosed => Volatile.Read(ref _closed) != 0 ||
                                socket.State is WebSocketState.Closed or WebSocketState.Aborted;

        public async Task SendFrameAsync(ReadOnlyMemory<byte> utf8Json, CancellationToken ct)
        {
            ObjectDisposedException.ThrowIf(IsClosed, this);
            await socket.SendAsync(utf8Json, WebSocketMessageType.Text, endOfMessage: true, ct).ConfigureAwait(false);
        }

        public async Task ReadFramesAsync(Action<ReadOnlySpan<byte>> onFrame, CancellationToken ct)
        {
            byte[] buffer = ArrayPool<byte>.Shared.Rent(ReadChunkSize);
            var accumulator = new ArrayBufferWriter<byte>(ReadChunkSize);

            try
            {
                while (!ct.IsCancellationRequested &&
                       socket.State is WebSocketState.Open or WebSocketState.CloseSent)
                {
                    ValueWebSocketReceiveResult result = await socket.ReceiveAsync(buffer.AsMemory(0, ReadChunkSize), ct).ConfigureAwait(false);
                    if (result.MessageType == WebSocketMessageType.Close)
                    {
                        if (socket.State == WebSocketState.CloseReceived)
                        {
                            try
                            {
                                await socket.CloseOutputAsync(WebSocketCloseStatus.NormalClosure, "Closing", CancellationToken.None).ConfigureAwait(false);
                            }
                            catch
                            {
                            }
                        }

                        return;
                    }

                    long nextLength = (long)accumulator.WrittenCount + result.Count;
                    if (nextLength > maxMessageBytes)
                    {
                        throw CreateFrameOverflowException(nextLength, maxMessageBytes);
                    }

                    if (result.EndOfMessage && accumulator.WrittenCount == 0)
                    {
                        if (result.Count > 0)
                        {
                            onFrame(buffer.AsSpan(0, result.Count));
                        }

                        continue;
                    }

                    if (result.Count > 0)
                    {
                        Span<byte> dest = accumulator.GetSpan(result.Count);
                        buffer.AsSpan(0, result.Count).CopyTo(dest);
                        accumulator.Advance(result.Count);
                    }

                    if (result.EndOfMessage)
                    {
                        if (accumulator.WrittenCount > 0)
                        {
                            onFrame(accumulator.WrittenSpan);
                            accumulator.Clear();
                        }
                    }
                }
            }
            finally
            {
                ArrayPool<byte>.Shared.Return(buffer);
            }
        }

        public async ValueTask DisposeAsync()
        {
            if (Interlocked.Exchange(ref _closed, 1) != 0)
            {
                return;
            }

            try
            {
                if (socket.State is WebSocketState.Open or WebSocketState.CloseReceived)
                {
                    using var closeCts = new CancellationTokenSource(TimeSpan.FromMilliseconds(500));
                    await socket.CloseAsync(WebSocketCloseStatus.NormalClosure, "Dispose", closeCts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }

            if (!leaveOpen)
            {
                socket.Dispose();
            }
        }
    }

    private static CdpException CreateFrameOverflowException(long length, int maxBytes) =>
        new(
            ErrorCode.ERR_INTERNAL,
            $"CDP 消息大小 ({length} bytes) 超过上限 ({maxBytes} bytes)。",
            dispatched: true);
}
