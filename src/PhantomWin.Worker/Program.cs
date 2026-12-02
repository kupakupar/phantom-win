using System.Diagnostics;
using PhantomWin.Capture;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Ocr;
using PhantomWin.Uia;

namespace PhantomWin.Worker;

/// <summary>
/// Worker 请求分发委托，由 Program 与 M1-04 UIA 及 M2 Capture/OCR 引擎接入。
/// </summary>
public delegate Task<IpcResponse> WorkerRequestHandler(IpcRequest request, CancellationToken ct);

public static class Program
{
    public static async Task<int> Main(string[] args)
    {
        // 先绑定二进制管道，再重定向标准输出到标准错误，避免误写日志污染协议帧。
        Stream inputStream = Console.OpenStandardInput();
        Stream outputStream = Console.OpenStandardOutput();
        Console.SetOut(Console.Error);

        WorkerStartupOptions options = WorkerStartupOptions.Parse(args);
        DateTimeOffset startedAt = DateTimeOffset.UtcNow;

        if (string.Equals(options.Mode, "browser-host", StringComparison.OrdinalIgnoreCase))
        {
            return await RunBrowserHostModeAsync(inputStream, outputStream, options, startedAt).ConfigureAwait(false);
        }

        using var uiaEngine = new UiaEngine(options.Epoch, options.InitialSequenceBase);
        using var captureEngine = new WgcCaptureEngine(workerEpoch: options.Epoch);
        using var ocrEngine = new WindowsMediaOcrEngine();
        var ocrMapper = new OcrToElementMapper();
        var bgraDeltaCache = new WorkerBgraDeltaCache(maxEntries: 4);
        using CancellationTokenSource shutdownCts = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        Task? parentWatchdog = options.ParentPid > 0
            ? WatchParentProcessAsync(options.ParentPid, shutdownCts)
            : null;

        long requestGeneration = 0;
        CancellationTokenSource? pendingRefreshCts = null;
        Task? pendingRefreshTask = null;
        WindowIdentity? lastSuccessfulActionTarget = null;

        try
        {
            await RunFrameLoopAsync(
                inputStream,
                outputStream,
                (request, ct) =>
                {
                    lastSuccessfulActionTarget = null;
                    return WorkerIpcDispatcher.HandleRequestAsync(
                        request,
                        options.Epoch,
                        startedAt,
                        uiaEngine,
                        captureEngine,
                        ocrEngine,
                        ocrMapper,
                        bgraDeltaCache,
                        shutdownCts,
                        target => lastSuccessfulActionTarget = target,
                        ct);
                },
                shutdownCts.Token,
                onBeforeRequest: _ =>
                {
                    Interlocked.Increment(ref requestGeneration);
                    try
                    {
                        pendingRefreshCts?.Cancel();
                    }
                    catch
                    {
                    }
                },
                onResponseWritten: (request, response) =>
                {
                    if (request.Method != IpcMethod.ExecuteAction ||
                        !response.Success ||
                        !response.Dispatched ||
                        lastSuccessfulActionTarget is null)
                    {
                        return;
                    }

                    WindowIdentity refreshTarget = lastSuccessfulActionTarget;
                    long capturedGen = Volatile.Read(ref requestGeneration);

                    try
                    {
                        pendingRefreshCts?.Cancel();
                        pendingRefreshCts?.Dispose();
                    }
                    catch
                    {
                    }

                    var refreshCts = CancellationTokenSource.CreateLinkedTokenSource(shutdownCts.Token);
                    CancellationToken refreshToken = refreshCts.Token;
                    pendingRefreshCts = refreshCts;
                    pendingRefreshTask = Task.Run(async () =>
                    {
                        try
                        {
                            // 短暂空闲防抖（35ms）：连续高频动作（permissive / run_flow）会在 1-5ms 内取消本次预刷，
                            // 彻底避免后台全树刷新抢占主 UIA 线程阻塞下一条前景指令；严格模式 100ms 守卫尾窗内仍会正常预热。
                            await Task.Delay(35, refreshToken).ConfigureAwait(false);
                            if (Volatile.Read(ref requestGeneration) == capturedGen &&
                                !refreshToken.IsCancellationRequested)
                            {
                                await uiaEngine.RefreshSubscribedCacheAsync(refreshTarget, allowRetry: false, refreshToken).ConfigureAwait(false);
                            }
                        }
                        catch
                        {
                        }
                    });
                }).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (EndOfStreamException)
        {
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[PhantomWin.Worker] Fatal error: {ex}").ConfigureAwait(false);
            return 1;
        }
        finally
        {
            shutdownCts.Cancel();

            try { pendingRefreshCts?.Cancel(); } catch { }
            if (pendingRefreshTask is not null)
            {
                try { await pendingRefreshTask.WaitAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false); } catch { }
            }
            try { pendingRefreshCts?.Dispose(); } catch { }
            if (parentWatchdog is not null)
            {
                try { await parentWatchdog.ConfigureAwait(false); } catch { }
            }
        }

        return 0;
    }

    public static async Task RunFrameLoopAsync(
        Stream inputStream,
        Stream outputStream,
        WorkerRequestHandler handler,
        CancellationToken ct,
        Action<IpcRequest>? onBeforeRequest = null,
        Action<IpcRequest, IpcResponse>? onResponseWritten = null)
    {
        using SemaphoreSlim writeLock = new(1, 1);

        while (!ct.IsCancellationRequested)
        {
            IpcRequest? request = await FrameCodec.ReadFrameAsync(
                inputStream,
                PhantomWinJsonContext.Default.IpcRequest,
                ct).ConfigureAwait(false);

            if (request is null)
            {
                break;
            }

            onBeforeRequest?.Invoke(request);

            IpcResponse response;
            try
            {
                int timeoutMs = request.TimeoutMs > 0 ? request.TimeoutMs : 5000;
                using CancellationTokenSource requestCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                requestCts.CancelAfter(timeoutMs);
                response = await handler(request, requestCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                response = new IpcResponse(
                    request.RequestId,
                    Success: false,
                    ErrorCode.ERR_TARGET_HUNG,
                    ErrorMessage: $"Worker request '{request.Method}' exceeded timeout {request.TimeoutMs}ms.",
                    Dispatched: true,
                    PayloadJson: null);
            }
            catch (Exception ex)
            {
                response = new IpcResponse(
                    request.RequestId,
                    Success: false,
                    ErrorCode.ERR_INTERNAL,
                    ErrorMessage: ex.Message,
                    Dispatched: true,
                    PayloadJson: null);
            }

            await writeLock.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                try
                {
                    await FrameCodec.WriteFrameAsync(
                        outputStream,
                        response,
                        PhantomWinJsonContext.Default.IpcResponse,
                        ct).ConfigureAwait(false);
                }
                catch (InvalidDataException ex)
                {
                    Console.Error.WriteLine($"[PhantomWin.Worker] 响应帧超限或编码失败，已降级返回错误帧: {ex.Message}");
                    IpcResponse boundedFallback = new(
                        request.RequestId,
                        Success: false,
                        Error: ErrorCode.ERR_INVALID_ARGUMENT,
                        ErrorMessage: ex.Message,
                        Dispatched: true,
                        PayloadJson: null);
                    await FrameCodec.WriteFrameAsync(
                        outputStream,
                        boundedFallback,
                        PhantomWinJsonContext.Default.IpcResponse,
                        ct).ConfigureAwait(false);
                }
            }
            finally
            {
                writeLock.Release();
            }

            onResponseWritten?.Invoke(request, response);

            if (request.Method == IpcMethod.Shutdown)
            {
                break;
            }
        }
    }

    private static async Task WatchParentProcessAsync(int parentPid, CancellationTokenSource shutdownCts)
    {
        try
        {
            using Process parent = Process.GetProcessById(parentPid);
            await parent.WaitForExitAsync(shutdownCts.Token).ConfigureAwait(false);
        }
        catch (ArgumentException)
        {
        }
        catch (InvalidOperationException)
        {
        }
        catch (OperationCanceledException)
        {
            return;
        }

        shutdownCts.Cancel();
    }

    private static async Task<int> RunBrowserHostModeAsync(
        Stream inputStream,
        Stream outputStream,
        WorkerStartupOptions options,
        DateTimeOffset startedAt)
    {
        await using var browserHost = new BrowserHostService();
        using CancellationTokenSource shutdownCts = new();
        Console.CancelKeyPress += (_, e) =>
        {
            e.Cancel = true;
            shutdownCts.Cancel();
        };

        Task? parentWatchdog = options.ParentPid > 0
            ? WatchParentProcessAsync(options.ParentPid, shutdownCts)
            : null;

        try
        {
            await RunFrameLoopAsync(
                inputStream,
                outputStream,
                (request, ct) => browserHost.HandleRequestAsync(request, options.Epoch, startedAt, shutdownCts, ct),
                shutdownCts.Token).ConfigureAwait(false);
        }
        catch (OperationCanceledException)
        {
        }
        catch (EndOfStreamException)
        {
        }
        catch (Exception ex)
        {
            await Console.Error.WriteLineAsync($"[PhantomWin.Worker browser-host] Fatal error: {ex}").ConfigureAwait(false);
            return 1;
        }
        finally
        {
            shutdownCts.Cancel();
            await browserHost.DisposeAsync().ConfigureAwait(false);

            if (parentWatchdog is not null)
            {
                try
                {
                    await parentWatchdog.ConfigureAwait(false);
                }
                catch
                {
                }
            }
        }

        return 0;
    }

    private sealed record WorkerStartupOptions(int ParentPid, int Epoch, int InitialSequenceBase, string Mode)
    {
        public static WorkerStartupOptions Parse(string[] args)
        {
            int parentPid = 0;
            int epoch = 1;
            int initialSequenceBase = 0;
            string mode = "uia";

            for (int i = 0; i < args.Length; i++)
            {
                if (string.Equals(args[i], "--parent-pid", StringComparison.OrdinalIgnoreCase) &&
                    i + 1 < args.Length &&
                    int.TryParse(args[i + 1], out int parsedPid))
                {
                    parentPid = parsedPid;
                    i++;
                }
                else if (string.Equals(args[i], "--epoch", StringComparison.OrdinalIgnoreCase) &&
                         i + 1 < args.Length &&
                         int.TryParse(args[i + 1], out int parsedEpoch))
                {
                    epoch = parsedEpoch;
                    i++;
                }
                else if (string.Equals(args[i], "--seq-base", StringComparison.OrdinalIgnoreCase) &&
                         i + 1 < args.Length &&
                         int.TryParse(args[i + 1], out int parsedSeqBase))
                {
                    initialSequenceBase = parsedSeqBase;
                    i++;
                }
                else if (string.Equals(args[i], "--mode", StringComparison.OrdinalIgnoreCase) &&
                         i + 1 < args.Length)
                {
                    mode = args[i + 1].Trim();
                    i++;
                }
            }

            return new WorkerStartupOptions(parentPid, epoch, initialSequenceBase, mode);
        }
    }
}
