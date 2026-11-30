using System.Buffers;
using System.IO.Pipes;
using System.Net;
using System.Net.Sockets;
using System.Net.WebSockets;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using PhantomWin.Adapters.Chromium.Cdp;
using PhantomWin.Contracts.Errors;
using Xunit;

namespace PhantomWin.Tests.Chromium;

public sealed class CdpPipeClientTests
{
    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    [Fact]
    public async Task PipeTransport_HandlesConcurrentCommandsOutOfOrderResponsesAndEvents()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);

        var receivedEvents = new List<CdpEventMessage>();
        var allEvents = new List<CdpEventMessage>();
        using IDisposable subSpecific = client.SubscribeEvent("Page.frameNavigated", e =>
        {
            lock (receivedEvents)
            {
                receivedEvents.Add(e);
            }
        });
        using IDisposable subWildcard = client.SubscribeEvent("*", e =>
        {
            lock (allEvents)
            {
                allEvents.Add(e);
            }
        });

        using var targetCts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task serverTask = Task.Run(async () =>
        {
            using var reader = new ZeroDelimitedPipeReader(targetRead);
            string frame1 = await reader.ReadNextFrameAsync(targetCts.Token) ?? throw new InvalidOperationException("Missing cmd1");
            string frame2 = await reader.ReadNextFrameAsync(targetCts.Token) ?? throw new InvalidOperationException("Missing cmd2");

            long id1 = JsonDocument.Parse(frame1).RootElement.GetProperty("id").GetInt64();
            long id2 = JsonDocument.Parse(frame2).RootElement.GetProperty("id").GetInt64();

            // 故意先发送事件，再乱序回传 id2 然后回传 id1，同时故意打包粘包写入同一个 Flush
            string evt = """{"method":"Page.frameNavigated","params":{"frame":{"id":"F1","url":"https://allowed.local/home"}}}""";
            string resp2 = JsonSerializer.Serialize(new { id = id2, result = new { value = "中文🚀响应2" } });
            string resp1 = JsonSerializer.Serialize(new { id = id1, result = new { product = "Chromium/Mock" } });

            byte[] coalesced = BuildNullDelimitedBatch(evt, resp2, resp1);
            await targetWrite.WriteAsync(coalesced, targetCts.Token);
            await targetWrite.FlushAsync(targetCts.Token);
        }, targetCts.Token);

        Task<CdpCommandResult> task1 = client.SendCommandAsync("Browser.getVersion", ct: targetCts.Token);
        Task<CdpCommandResult> task2 = client.SendCommandAsync("Runtime.evaluate", new { expression = "1+1" }, ct: targetCts.Token);

        await Task.WhenAll(task1, task2, serverTask);

        CdpCommandResult r1 = await task1;
        CdpCommandResult r2 = await task2;
        Assert.Equal("Chromium/Mock", r1.Result.GetProperty("product").GetString());
        Assert.Equal("中文🚀响应2", r2.Result.GetProperty("value").GetString());

        lock (receivedEvents)
        {
            Assert.Single(receivedEvents);
            Assert.Equal("https://allowed.local/home",
                receivedEvents[0].Params.GetProperty("frame").GetProperty("url").GetString());
        }

        lock (allEvents)
        {
            Assert.Single(allEvents);
        }

        Assert.Equal(0, client.PendingCommandCount);
    }

    [Fact]
    public async Task PipeTransport_ReassemblesChunkedFramesAcrossUtf8MultibyteBoundaries()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);
        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));

        Task serverTask = Task.Run(async () =>
        {
            using var reader = new ZeroDelimitedPipeReader(targetRead);
            string cmd = await reader.ReadNextFrameAsync(cts.Token) ?? throw new InvalidOperationException("Missing cmd");
            long id = JsonDocument.Parse(cmd).RootElement.GetProperty("id").GetInt64();

            string payload = JsonSerializer.Serialize(new { id, result = new { title = "拆包边界测试🎯多字节字符验证" } });
            byte[] bytes = BuildNullDelimitedBatch(payload);

            // 每次只写入 2 字节，故意把 UTF-8 多字节序列与 \0 分隔符切跨多次 ReadAsync
            for (int offset = 0; offset < bytes.Length; offset += 2)
            {
                int count = Math.Min(2, bytes.Length - offset);
                await targetWrite.WriteAsync(bytes.AsMemory(offset, count), cts.Token);
                await targetWrite.FlushAsync(cts.Token);
                await Task.Delay(2, cts.Token);
            }
        }, cts.Token);

        CdpCommandResult res = await client.SendCommandAsync("Page.getTitle", ct: cts.Token);
        await serverTask;

        Assert.Equal("拆包边界测试🎯多字节字符验证", res.Result.GetProperty("title").GetString());
    }

    [Fact]
    public async Task PipeTransport_TimeoutAndCancellationCleanUpPendingCommands()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);

        // 后台持续排空写端防止阻塞，但不回复任何响应
        using var drainCts = new CancellationTokenSource();
        Task drainTask = Task.Run(async () =>
        {
            byte[] buf = new byte[1024];
            while (!drainCts.IsCancellationRequested)
            {
                int read = await targetRead.ReadAsync(buf, drainCts.Token);
                if (read == 0)
                {
                    break;
                }
            }
        }, drainCts.Token);

        CdpException timeoutEx = await Assert.ThrowsAsync<CdpException>(() =>
            client.SendCommandAsync("Page.hang", timeout: TimeSpan.FromMilliseconds(120)));

        Assert.Equal(ErrorCode.ERR_TARGET_HUNG, timeoutEx.ErrorCode);
        Assert.True(timeoutEx.Dispatched);
        Assert.Equal(0, client.PendingCommandCount);

        using var callerCts = new CancellationTokenSource();
        callerCts.Cancel();
        await Assert.ThrowsAnyAsync<OperationCanceledException>(() =>
            client.SendCommandAsync("Page.neverSent", ct: callerCts.Token));
        Assert.Equal(0, client.PendingCommandCount);

        await drainCts.CancelAsync();
        try
        {
            await drainTask;
        }
        catch (OperationCanceledException)
        {
        }
    }

    [Fact]
    public async Task PipeTransport_PropagatesCdpProtocolErrorAndUnsubscribesCleanly()
    {
        using var toTargetServer = new AnonymousPipeServerStream(PipeDirection.Out);
        using var fromTargetServer = new AnonymousPipeServerStream(PipeDirection.In);
        using var targetRead = new AnonymousPipeClientStream(PipeDirection.In, toTargetServer.ClientSafePipeHandle);
        using var targetWrite = new AnonymousPipeClientStream(PipeDirection.Out, fromTargetServer.ClientSafePipeHandle);

        await using var client = CdpPipeClient.FromPipeStreams(fromTargetServer, toTargetServer);

        int eventHits = 0;
        IDisposable sub = client.SubscribeEvent("Target.attachedToTarget", _ => Interlocked.Increment(ref eventHits));
        sub.Dispose();

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task serverTask = Task.Run(async () =>
        {
            using var reader = new ZeroDelimitedPipeReader(targetRead);
            string cmd = await reader.ReadNextFrameAsync(cts.Token) ?? throw new InvalidOperationException();
            long id = JsonDocument.Parse(cmd).RootElement.GetProperty("id").GetInt64();

            string evt = """{"method":"Target.attachedToTarget","params":{"sessionId":"S1"}}""";
            string err = JsonSerializer.Serialize(new { id, error = new { code = -32602, message = "Invalid parameter", data = "detail" } });
            await targetWrite.WriteAsync(BuildNullDelimitedBatch(evt, err), cts.Token);
            await targetWrite.FlushAsync(cts.Token);
        }, cts.Token);

        CdpException ex = await Assert.ThrowsAsync<CdpException>(() =>
            client.SendCommandAsync("DOM.querySelector", new { nodeId = -1 }, ct: cts.Token));
        await serverTask;

        Assert.Equal(ErrorCode.ERR_INVALID_ARGUMENT, ex.ErrorCode);
        Assert.Equal(-32602, ex.CdpErrorCode);
        Assert.Equal(0, Volatile.Read(ref eventHits));
    }

    [Fact]
    public async Task WebSocketTransport_Loopback127001FullDuplexFragmentedAndEvents()
    {
        await using var server = new LoopbackCdpWebSocketServer();
        Uri wsUri = new($"ws://127.0.0.1:{server.Port}/devtools/browser/unit-test");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(10));
        Task<WebSocket> acceptTask = server.AcceptAndServeAsync(async serverSocket =>
        {
            string cmd1Json = await ReceiveTextMessageAsync(serverSocket, cts.Token);
            long id1 = JsonDocument.Parse(cmd1Json).RootElement.GetProperty("id").GetInt64();

            // 发送事件帧
            await SendTextAsync(serverSocket, """{"method":"Page.loadEventFired","sessionId":"sess-99","params":{"timestamp":123.4}}""", fragmentSize: 0, cts.Token);

            // 使用多帧分片发送长响应，测试 ClientWebSocket 分片重组能力
            string longValue = new string('A', 4096) + "中文WebSocket分片验证";
            string resp1 = JsonSerializer.Serialize(new { id = id1, result = new { echo = longValue } });
            await SendTextAsync(serverSocket, resp1, fragmentSize: 128, cts.Token);
        }, cts.Token);

        await using CdpPipeClient client = await CdpPipeClient.ConnectWebSocketAsync(wsUri, ct: cts.Token);
        Assert.Equal(CdpTransportMode.WebSocket, client.TransportMode);
        Assert.Equal(wsUri, client.EndpointUri);

        var navCompletedTcs = new TaskCompletionSource<string>(TaskCreationOptions.RunContinuationsAsynchronously);
        using IDisposable sub = client.SubscribeEvent("Page.loadEventFired", evt =>
        {
            navCompletedTcs.TrySetResult(evt.SessionId ?? string.Empty);
        });

        CdpCommandResult result = await client.SendCommandAsync("Runtime.evaluate", new { expression = "'ok'" }, ct: cts.Token);
        WebSocket serverWs = await acceptTask;

        string? echo = result.Result.GetProperty("echo").GetString();
        Assert.NotNull(echo);
        Assert.EndsWith("中文WebSocket分片验证", echo, StringComparison.Ordinal);
        Assert.Equal(4096 + "中文WebSocket分片验证".Length, echo.Length);

        string sessionFromEvent = await navCompletedTcs.Task.WaitAsync(TimeSpan.FromSeconds(3));
        Assert.Equal("sess-99", sessionFromEvent);

        await client.DisposeAsync();
        serverWs.Dispose();
    }

    [Fact]
    public async Task WebSocketTransport_RejectsNonLoopbackHost()
    {
        CdpException ex = await Assert.ThrowsAsync<CdpException>(() =>
            CdpPipeClient.ConnectWebSocketAsync(new Uri("ws://192.0.2.10:9222/devtools/browser/x")));

        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, ex.ErrorCode);
    }

    [Fact]
    public async Task WebSocketTransport_EndpointValidatorRejectsBeforeAnyHttpUpgradeBytesSent()
    {
        using var tcpListener = new TcpListener(IPAddress.Loopback, 0);
        tcpListener.Start();
        int port = ((IPEndPoint)tcpListener.LocalEndpoint).Port;
        var wsUri = new Uri($"ws://127.0.0.1:{port}/devtools/browser/secret-guid-probe");

        using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
        Task<int> serverBytesReadTask = Task.Run(async () =>
        {
            using TcpClient accepted = await tcpListener.AcceptTcpClientAsync(cts.Token);
            using NetworkStream stream = accepted.GetStream();
            byte[] buf = new byte[1024];
            return await stream.ReadAsync(buf, cts.Token);
        }, cts.Token);

        CdpException ex = await Assert.ThrowsAsync<CdpException>(() =>
            CdpPipeClient.ConnectWebSocketAsync(
                wsUri,
                TimeSpan.FromSeconds(3),
                CdpPipeClient.DefaultMaxMessageBytes,
                validateConnectedTcpEndpoints: _ => false,
                ct: cts.Token));

        Assert.Equal(ErrorCode.ERR_NOT_AUTHORIZED, ex.ErrorCode);
        int bytesReceivedByServer = await serverBytesReadTask;
        Assert.Equal(0, bytesReceivedByServer);
    }

    private static byte[] BuildNullDelimitedBatch(params string[] frames)
    {
        var buffer = new ArrayBufferWriter<byte>();
        foreach (string frame in frames)
        {
            byte[] utf8 = Utf8NoBom.GetBytes(frame);
            Span<byte> dest = buffer.GetSpan(utf8.Length + 1);
            utf8.CopyTo(dest);
            dest[utf8.Length] = 0;
            buffer.Advance(utf8.Length + 1);
        }

        return buffer.WrittenSpan.ToArray();
    }

    private static async Task<string> ReceiveTextMessageAsync(WebSocket socket, CancellationToken ct)
    {
        byte[] buf = new byte[4096];
        using var ms = new MemoryStream();
        while (true)
        {
            ValueWebSocketReceiveResult r = await socket.ReceiveAsync(buf.AsMemory(), ct);
            if (r.MessageType == WebSocketMessageType.Close)
            {
                throw new EndOfStreamException();
            }

            ms.Write(buf, 0, r.Count);
            if (r.EndOfMessage)
            {
                return Utf8NoBom.GetString(ms.ToArray());
            }
        }
    }

    private static async Task SendTextAsync(WebSocket socket, string text, int fragmentSize, CancellationToken ct)
    {
        byte[] bytes = Utf8NoBom.GetBytes(text);
        if (fragmentSize <= 0 || bytes.Length <= fragmentSize)
        {
            await socket.SendAsync(bytes, WebSocketMessageType.Text, endOfMessage: true, ct);
            return;
        }

        for (int offset = 0; offset < bytes.Length; offset += fragmentSize)
        {
            int count = Math.Min(fragmentSize, bytes.Length - offset);
            bool end = offset + count >= bytes.Length;
            await socket.SendAsync(bytes.AsMemory(offset, count), WebSocketMessageType.Text, endOfMessage: end, ct);
        }
    }

    private sealed class ZeroDelimitedPipeReader(Stream stream) : IDisposable
    {
        private readonly MemoryStream _pending = new();

        public async Task<string?> ReadNextFrameAsync(CancellationToken ct)
        {
            byte[] buf = new byte[1024];
            while (true)
            {
                byte[] current = _pending.ToArray();
                int zeroIdx = Array.IndexOf(current, (byte)0);
                if (zeroIdx >= 0)
                {
                    string frame = Utf8NoBom.GetString(current, 0, zeroIdx);
                    _pending.SetLength(0);
                    if (zeroIdx + 1 < current.Length)
                    {
                        _pending.Write(current, zeroIdx + 1, current.Length - zeroIdx - 1);
                    }

                    return frame;
                }

                int read = await stream.ReadAsync(buf, ct);
                if (read == 0)
                {
                    return null;
                }

                _pending.Write(buf, 0, read);
            }
        }

        public void Dispose() => _pending.Dispose();
    }

    private sealed class LoopbackCdpWebSocketServer : IAsyncDisposable
    {
        private readonly TcpListener _listener;

        public LoopbackCdpWebSocketServer()
        {
            _listener = new TcpListener(IPAddress.Loopback, 0);
            _listener.Start();
            Port = ((IPEndPoint)_listener.LocalEndpoint).Port;
        }

        public int Port { get; }

        public async Task<WebSocket> AcceptAndServeAsync(Func<WebSocket, Task> serve, CancellationToken ct)
        {
            TcpClient tcpClient = await _listener.AcceptTcpClientAsync(ct);
            NetworkStream stream = tcpClient.GetStream();
            string rawHeaders = await ReadHttpHeaderBlockAsync(stream, ct);
            string? secKey = null;
            foreach (string line in rawHeaders.Split("\r\n", StringSplitOptions.RemoveEmptyEntries))
            {
                const string prefix = "Sec-WebSocket-Key:";
                if (line.StartsWith(prefix, StringComparison.OrdinalIgnoreCase))
                {
                    secKey = line[prefix.Length..].Trim();
                }
            }

            if (string.IsNullOrEmpty(secKey))
            {
                throw new InvalidOperationException("Missing Sec-WebSocket-Key header.");
            }

            byte[] hash = SHA1.HashData(Encoding.ASCII.GetBytes(secKey + "258EAFA5-E914-47DA-95CA-C5AB0DC85B11"));
            string accept = Convert.ToBase64String(hash);
            string handshake =
                "HTTP/1.1 101 Switching Protocols\r\n" +
                "Upgrade: websocket\r\n" +
                "Connection: Upgrade\r\n" +
                $"Sec-WebSocket-Accept: {accept}\r\n\r\n";

            await stream.WriteAsync(Encoding.ASCII.GetBytes(handshake), ct);
            await stream.FlushAsync(ct);

            WebSocket serverWs = WebSocket.CreateFromStream(stream, isServer: true, subProtocol: null, keepAliveInterval: TimeSpan.FromSeconds(15));
            await serve(serverWs);
            return serverWs;
        }

        private static async Task<string> ReadHttpHeaderBlockAsync(NetworkStream stream, CancellationToken ct)
        {
            var ms = new MemoryStream();
            byte[] one = new byte[1];
            int match = 0;
            while (true)
            {
                int n = await stream.ReadAsync(one, ct);
                if (n == 0)
                {
                    throw new EndOfStreamException("HTTP handshake terminated prematurely.");
                }

                byte b = one[0];
                ms.WriteByte(b);
                match = (match, b) switch
                {
                    (0, (byte)'\r') => 1,
                    (1, (byte)'\n') => 2,
                    (2, (byte)'\r') => 3,
                    (3, (byte)'\n') => 4,
                    (_, (byte)'\r') => 1,
                    _ => 0
                };
                if (match == 4)
                {
                    return Encoding.ASCII.GetString(ms.ToArray());
                }
            }
        }

        public ValueTask DisposeAsync()
        {
            _listener.Stop();
            return ValueTask.CompletedTask;
        }
    }
}
