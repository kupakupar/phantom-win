using System.Text.Json;
using System.Text.Json.Serialization.Metadata;
using PhantomWin.Capture;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Ocr;
using PhantomWin.Uia;

namespace PhantomWin.Worker;

/// <summary>
/// UIA/Capture/OCR Worker 的 IPC 请求分发器：
/// 负责载荷反序列化、委托至各领域服务、单帧体积防超限封装及异常到规范错误码的映射。
/// </summary>
internal static class WorkerIpcDispatcher
{
    internal static async Task<IpcResponse> HandleRequestAsync(
        IpcRequest request,
        int epoch,
        DateTimeOffset startedAt,
        UiaEngine uiaEngine,
        WgcCaptureEngine captureEngine,
        WindowsMediaOcrEngine ocrEngine,
        OcrToElementMapper ocrMapper,
        WorkerBgraDeltaCache bgraDeltaCache,
        CancellationTokenSource shutdownCts,
        Action<WindowIdentity> onActionDispatched,
        CancellationToken ct)
    {
        try
        {
            switch (request.Method)
            {
                case IpcMethod.Ping:
                {
                    string payload = FrameCodec.SerializePayload(
                        new PingResult(
                            Environment.ProcessId,
                            epoch,
                            startedAt,
                            PhantomWinBuildInfo.CurrentVersion,
                            PhantomWinBuildInfo.IpcProtocolVersion),
                        PhantomWinJsonContext.Default.PingResult);
                    return new IpcResponse(request.RequestId, true, ErrorCode.None, null, true, payload);
                }

                case IpcMethod.Shutdown:
                {
                    shutdownCts.CancelAfter(50);
                    return new IpcResponse(request.RequestId, true, ErrorCode.None, null, true, null);
                }

                case IpcMethod.ObserveTree:
                {
                    ObserveTreePayload payload = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.ObserveTreePayload);

                    ElementSnapshotSummary summary = await uiaEngine.ObserveTreeAsync(
                        payload.Target,
                        payload.Query,
                        payload.ElementRef,
                        payload.SinceSnapshotId,
                        payload.MaxNodes,
                        payload.MaxDepth,
                        windowRef: null,
                        ct).ConfigureAwait(false);

                    if (payload.InteractiveOnly)
                    {
                        IReadOnlyList<ObservedElement> filtered = VisionObservationService.FilterInteractiveElements(summary.Elements);
                        summary = summary with { Elements = filtered };
                    }

                    return CreateBoundedSuccessResponse(
                        request.RequestId,
                        summary,
                        PhantomWinJsonContext.Default.ElementSnapshotSummary);
                }

                case IpcMethod.ExecuteAction:
                {
                    ExecuteActionPayload payload = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.ExecuteActionPayload);

                    return await ActionExecutionRouter.ExecuteActionAsync(
                        request,
                        payload,
                        epoch,
                        uiaEngine,
                        onActionDispatched,
                        ct).ConfigureAwait(false);
                }

                case IpcMethod.ExecuteActionBatch:
                {
                    ExecuteActionBatchPayload batchPayload = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.ExecuteActionBatchPayload);

                    return ActionExecutionRouter.ExecuteActionBatch(
                        request,
                        batchPayload,
                        epoch,
                        uiaEngine);
                }

                case IpcMethod.WaitFor:
                {
                    WaitForPayload payload = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.WaitForPayload);

                    WaitForResult waitResult = await uiaEngine.WaitForAsync(
                        payload.Target,
                        payload.Condition,
                        payload.QueryOrProperty,
                        payload.ExpectedValue,
                        payload.TimeoutMs,
                        ct).ConfigureAwait(false);

                    string resultJson = FrameCodec.SerializePayload(
                        waitResult,
                        PhantomWinJsonContext.Default.WaitForResult);

                    return new IpcResponse(request.RequestId, true, ErrorCode.None, null, true, resultJson);
                }

                case IpcMethod.CaptureFrame:
                {
                    CaptureFramePayload payload = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.CaptureFramePayload);

                    CaptureFrameResult captureResult = await VisionObservationService.ExecuteCaptureFrameAsync(
                        payload,
                        captureEngine,
                        bgraDeltaCache,
                        ct).ConfigureAwait(false);

                    return CreateBoundedSuccessResponse(
                        request.RequestId,
                        captureResult,
                        PhantomWinJsonContext.Default.CaptureFrameResult,
                        captureResult.Geometry.GeometryVersion);
                }

                case IpcMethod.ObserveSom:
                {
                    ObserveSomPayload somReq = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.ObserveSomPayload);
                    ObserveSomResult somResp = await VisionObservationService.ExecuteObserveSomAsync(
                        somReq,
                        captureEngine,
                        ocrEngine,
                        uiaEngine,
                        bgraDeltaCache,
                        ct).ConfigureAwait(false);

                    return CreateBoundedSuccessResponse(
                        request.RequestId,
                        somResp,
                        PhantomWinJsonContext.Default.ObserveSomResult,
                        somResp.Geometry.GeometryVersion);
                }

                case IpcMethod.RunOcr:
                {
                    RunOcrPayload payload = FrameCodec.DeserializePayload(
                        request.PayloadJson,
                        PhantomWinJsonContext.Default.RunOcrPayload);
                    RunOcrResult ocrResult = await VisionObservationService.ExecuteRunOcrAsync(
                        payload,
                        captureEngine,
                        ocrEngine,
                        uiaEngine,
                        ocrMapper,
                        ct,
                        bgraDeltaCache: bgraDeltaCache).ConfigureAwait(false);

                    return CreateBoundedSuccessResponse(
                        request.RequestId,
                        ocrResult,
                        PhantomWinJsonContext.Default.RunOcrResult,
                        ocrResult.Geometry.GeometryVersion);
                }

                case IpcMethod.InvalidateWindow:
                {
                    WindowIdentity target = DeserializeInvalidateTarget(request.PayloadJson);
                    uiaEngine.InvalidateWindow(target);
                    captureEngine.InvalidateWindow(target);
                    return new IpcResponse(request.RequestId, true, ErrorCode.None, null, true, null);
                }

                default:
                    return new IpcResponse(
                        request.RequestId,
                        Success: false,
                        ErrorCode.ERR_INTERNAL,
                        ErrorMessage: $"Worker method '{request.Method}' is not wired in current build stage.",
                        Dispatched: true,
                        PayloadJson: null);
            }
        }
        catch (UiaOperationException ex)
        {
            return new IpcResponse(
                request.RequestId,
                Success: false,
                Error: ex.ErrorCode,
                ErrorMessage: ex.Message,
                Dispatched: ex.Dispatched,
                PayloadJson: null);
        }
        catch (CaptureOperationException ex)
        {
            return new IpcResponse(
                request.RequestId,
                Success: false,
                Error: ex.ErrorCode,
                ErrorMessage: ex.Message,
                Dispatched: ex.Dispatched,
                PayloadJson: null,
                LatestGeometryVersion: ex.LatestGeometryVersion);
        }
        catch (OcrOperationException ex)
        {
            return new IpcResponse(
                request.RequestId,
                Success: false,
                Error: ex.ErrorCode,
                ErrorMessage: ex.Message,
                Dispatched: true,
                PayloadJson: null);
        }
        catch (Exception ex) when (ex is InvalidDataException or JsonException or ArgumentException)
        {
            return new IpcResponse(
                request.RequestId,
                Success: false,
                Error: ErrorCode.ERR_INVALID_ARGUMENT,
                ErrorMessage: ex.Message,
                Dispatched: false,
                PayloadJson: null);
        }
    }

    private static IpcResponse CreateBoundedSuccessResponse<T>(
        string requestId,
        T payload,
        JsonTypeInfo<T> jsonTypeInfo,
        long latestGeometryVersion = 0)
    {
        string resultJson = FrameCodec.SerializePayload(payload, jsonTypeInfo);
        var candidate = new IpcResponse(requestId, true, ErrorCode.None, null, true, resultJson, latestGeometryVersion);

        // 常规负载远小于 16 MiB 单帧上限（即使按最坏 JSON 转义膨胀 4 倍仍安全），免除重复 SerializeToUtf8Bytes 探测开销；
        // 仅当超大负载逼近阈值时才精确核算整帧字节数。
        if (resultJson.Length >= (FrameCodec.MaxFrameBytes / 4))
        {
            byte[] frameBytes = JsonSerializer.SerializeToUtf8Bytes(
                candidate,
                PhantomWinJsonContext.Default.IpcResponse);
            if (frameBytes.Length > FrameCodec.MaxFrameBytes)
            {
                return new IpcResponse(
                    requestId,
                    Success: false,
                    Error: ErrorCode.ERR_INVALID_ARGUMENT,
                    ErrorMessage: $"响应负载大小 ({frameBytes.Length} bytes) 超过 IPC 单帧上限 ({FrameCodec.MaxFrameBytes} bytes)，请传入 region 缩小范围或改用 mode=\"ocr\"。",
                    Dispatched: true,
                    PayloadJson: null,
                    LatestGeometryVersion: latestGeometryVersion);
            }
        }

        return candidate;
    }

    private static WindowIdentity DeserializeInvalidateTarget(string? payloadJson)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new InvalidDataException("Missing JSON payload for InvalidateWindow.");
        }

        using JsonDocument doc = JsonDocument.Parse(payloadJson);
        if (doc.RootElement.ValueKind == JsonValueKind.Object &&
            doc.RootElement.TryGetProperty("target", out _))
        {
            ObserveTreePayload wrapped = FrameCodec.DeserializePayload(
                payloadJson,
                PhantomWinJsonContext.Default.ObserveTreePayload);
            return wrapped.Target;
        }

        WindowIdentity? identity = JsonSerializer.Deserialize(
            payloadJson,
            PhantomWinJsonContext.Default.WindowIdentity);
        return identity ?? throw new InvalidDataException("Failed to deserialize WindowIdentity for InvalidateWindow.");
    }
}
