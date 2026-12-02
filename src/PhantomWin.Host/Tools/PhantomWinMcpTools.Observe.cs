using System.ComponentModel;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Text.Json;
using ModelContextProtocol.Protocol;
using ModelContextProtocol.Server;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using PhantomWin.Guard;
using PhantomWin.Host.Audit;
using PhantomWin.Host.Ledger;
using PhantomWin.Host.Registry;
using PhantomWin.Host.Supervision;
using PhantomWin.Policy;

namespace PhantomWin.Host.Tools;

public sealed partial class PhantomWinMcpTools
{
    [McpServerTool(Name = "observe", ReadOnly = true, UseStructuredContent = true)]
    [Description("在后台读取授权窗口的 UIA 语义树（tree）、WGC 原生画面（image）、Set-of-Mark 带编号视觉标注图（som）、视觉 OCR 与 UIA 交叉绑定结果（ocr）或融合视图（hybrid）；image/som/hybrid(includeImage=true) 自动输出 MCP 原生图像块供大模型直视。")]
    public async Task<CallToolResult> ObserveAsync(
        [Description("目标窗口的不透明引用标识（windowRef）。")] string windowRef,
        [Description("观测模式：tree（UIA 语义树，默认）、image（WGC 原生看图）、som（Set-of-Mark 带编号框图+可交互清单）、ocr（截图直连 OCR 并交叉绑定 UIA）或 hybrid（OCR + UIA 树融合）。")] string mode = "tree",
        [Description("按控件 Name/AutomationId/ControlType 或 OCR 文本过滤的不区分大小写子串（可选）。")] string? query = null,
        [Description("局部作用域锚点元素引用（如 s1:e3，仅 tree 模式可选）。")] string? elementRef = null,
        [Description("用于计算轻量增量差异的基准快照 ID（仅 tree 模式可选）。")] string? sinceSnapshotId = null,
        [Description("最大返回节点数（默认 150，上限 500）。")] int maxNodes = DefaultObserveMaxNodes,
        [Description("最大遍历深度（默认 12，上限 32）。")] int maxDepth = DefaultObserveMaxDepth,
        [Description("可选抓屏物理屏幕裁剪区域（\"left,top,right,bottom\" 或 JSON 对象；仅 image/som/ocr/hybrid 模式生效）。")] string? region = null,
        [Description("在 ocr 模式下是否同步附带 UIA 快照列表（默认 false；hybrid 模式自动为 true）。")] bool includeTree = false,
        [Description("仅返回可交互 UIA 控件并过滤无名布局容器，显著减少树体积（tree/hybrid 有效，默认 false）。")] bool interactiveOnly = false,
        [Description("返回图像长边最大像素上限，自动等比缩放并回传 imageScale 坐标映射（默认 1280，传 0 保留原始 1:1 尺寸）。")] int maxImageEdge = 1280,
        [Description("在 hybrid 模式下是否同时附带原生缩放图像块（默认 false）。")] bool includeImage = false,
        [Description("在 ocr/hybrid/som 模式下强制开启 2x 双线性放大识别极小字号（默认 false；局部裁剪 region 会自动启用）。")] bool upscale2x = false,
        CancellationToken ct = default)
    {
        (CallToolResult result, _) = await ExecuteObserveCoreAsync(
            windowRef,
            mode,
            query,
            elementRef,
            sinceSnapshotId,
            maxNodes,
            maxDepth,
            region,
            includeTree,
            interactiveOnly,
            maxImageEdge,
            includeImage,
            upscale2x,
            ct).ConfigureAwait(false);
        return result;
    }

    internal async Task<(CallToolResult ToolResult, ObserveToolResponse Dto)> ExecuteObserveCoreAsync(
        string windowRef,
        string mode = "tree",
        string? query = null,
        string? elementRef = null,
        string? sinceSnapshotId = null,
        int maxNodes = DefaultObserveMaxNodes,
        int maxDepth = DefaultObserveMaxDepth,
        string? region = null,
        bool includeTree = false,
        bool interactiveOnly = false,
        int maxImageEdge = 1280,
        bool includeImage = false,
        bool upscale2x = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using IDisposable policyBatch = _policy.BeginEvaluationBatch();
        string opId = NextOperationId("obs");

        if (string.IsNullOrWhiteSpace(windowRef))
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, null, mode, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, "windowRef 不能为空。");
        }

        var wref = new WindowRef(windowRef.Trim());
        string normalizedMode = string.IsNullOrWhiteSpace(mode)
            ? "tree"
            : mode.Trim().ToLowerInvariant();

        if (normalizedMode is not ("tree" or "image" or "som" or "ocr" or "hybrid"))
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, mode, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, $"不支持的 observe 模式 '{mode}'，合法值为 tree、image、som、ocr、hybrid。");
        }

        bool isHybridMode = normalizedMode == "hybrid";
        bool effectiveIncludeTree = isHybridMode || (normalizedMode == "ocr" && includeTree);

        if (normalizedMode != "tree")
        {
            return await ObserveVisionCoreAsync(
                opId,
                wref,
                normalizedMode,
                isHybridMode,
                effectiveIncludeTree,
                query,
                elementRef,
                sinceSnapshotId,
                maxNodes,
                maxDepth,
                region,
                interactiveOnly,
                maxImageEdge,
                includeImage,
                upscale2x,
                sw,
                ct).ConfigureAwait(false);
        }

        if (!string.IsNullOrWhiteSpace(region))
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, "tree", OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, "region 参数仅支持 image / som / ocr / hybrid 观测模式。");
        }

        return await ExecuteObserveTreeCoreAsync(
            opId,
            wref,
            reportedMode: "tree",
            query,
            elementRef,
            sinceSnapshotId,
            maxNodes,
            maxDepth,
            interactiveOnly,
            fallbackNote: null,
            sw,
            ct).ConfigureAwait(false);
    }

    private async Task<(CallToolResult ToolResult, ObserveToolResponse Dto)> ExecuteObserveTreeCoreAsync(
        string opId,
        WindowRef wref,
        string reportedMode,
        string? query,
        string? elementRef,
        string? sinceSnapshotId,
        int maxNodes,
        int maxDepth,
        bool interactiveOnly,
        string? fallbackNote,
        Stopwatch sw,
        CancellationToken ct)
    {
        ElementRef? parsedScope = null;
        if (!string.IsNullOrWhiteSpace(elementRef))
        {
            if (!ElementRef.TryParse(elementRef.Trim(), out ElementRef tmpScope))
            {
                sw.Stop();
                return BuildObserveFailureTuple(opId, wref, reportedMode, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, $"无效的 elementRef 格式: '{elementRef}'。");
            }

            parsedScope = tmpScope;
        }

        if (!_registry.TryResolveAuthorized(wref, _policy, out WindowIdentity? identity, out AuthorizedWindowInfo? winInfo, out ErrorCode resolveErr) ||
            identity is null ||
            winInfo is null)
        {
            if (resolveErr is ErrorCode.ERR_STALE_WINDOW or ErrorCode.ERR_WINDOW_NOT_FOUND)
            {
                _frameCache.Invalidate(wref);
            }

            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, reportedMode, OperationStatus.Rejected, resolveErr, sw.Elapsed.TotalMilliseconds, "窗口不存在或已失效。");
        }

        if (winInfo.AuthorizedScope == AuthorizationScope.Denied)
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, reportedMode, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED, sw.Elapsed.TotalMilliseconds, $"进程 '{winInfo.ExeName}' 未被授权访问。");
        }

        int clampedNodes = Math.Clamp(maxNodes > 0 ? maxNodes : DefaultObserveMaxNodes, 1, MaxAllowedObserveNodes);
        int clampedDepth = Math.Clamp(maxDepth > 0 ? maxDepth : DefaultObserveMaxDepth, 1, MaxAllowedObserveDepth);

        var envelope = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, opId, wref, identity.Generation, _supervisor.CurrentEpoch);

        int epochBeforeObserve = _supervisor.CurrentEpoch;
        var ipcPayload = new ObserveTreePayload(identity, query, parsedScope, sinceSnapshotId, clampedNodes, clampedDepth, interactiveOnly);
        string payloadJson = FrameCodec.SerializePayload(ipcPayload, PhantomWinJsonContext.Default.ObserveTreePayload);

        WorkerCallResult callResult = await SendObserveWithSingleCrashRetryAsync(
            IpcMethod.ObserveTree,
            opId,
            payloadJson,
            DefaultActTimeoutMs,
            allowCrashRetry: !parsedScope.HasValue,
            ct).ConfigureAwait(false);
        sw.Stop();

        if (!callResult.Response.Success)
        {
            OperationStatus failStatus = callResult.TimedOut && callResult.Response.Dispatched
                ? OperationStatus.UnknownOutcome
                : callResult.Response.Error is ErrorCode.ERR_STALE_TARGET or ErrorCode.ERR_STALE_WINDOW
                    ? OperationStatus.Rejected
                    : OperationStatus.Failed;

            ErrorCode err = callResult.Response.Error != ErrorCode.None
                ? callResult.Response.Error
                : ErrorCode.ERR_INTERNAL;

            LedgerState ledgerState = failStatus == OperationStatus.UnknownOutcome
                ? LedgerState.Unknown
                : LedgerState.Failed;

            OperationEnvelope failEnvelope = envelope with
            {
                Status = failStatus,
                Reason = err,
                WorkerEpoch = callResult.WorkerEpoch
            };

            _ledger.Complete(opId, ledgerState, failEnvelope, callResult.Response.Dispatched, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
            _auditLogger.Log("observe", opId, wref.Value, null, elementRef, SanitizeNonPasswordAuditParam(query), false, failStatus.ToString(), err.ToString(), sw.Elapsed.TotalMilliseconds, callResult.Response.ErrorMessage);

            var failDto = new ObserveToolResponse(
                Status: failStatus,
                Reason: err,
                OperationId: opId,
                WindowRef: wref,
                Mode: reportedMode,
                UntrustedBanner: CompactFormatter.UntrustedBannerText,
                Snapshot: null,
                Detail: callResult.Response.ErrorMessage);
            return (CompactFormatter.ToToolResult(failDto), failDto);
        }

        ElementSnapshotSummary rawSummary = FrameCodec.DeserializePayload(
            callResult.Response.PayloadJson,
            PhantomWinJsonContext.Default.ElementSnapshotSummary);

        ElementSnapshotSummary fixedSummary = rawSummary with
        {
            WindowRef = wref,
            WorkerEpoch = callResult.WorkerEpoch > 0 ? callResult.WorkerEpoch : rawSummary.WorkerEpoch
        };

        _supervisor.RecordObservedSnapshotSeq(fixedSummary.SnapshotSeq);
        int latestEpoch = _supervisor.CurrentEpoch;

        if (fixedSummary.WorkerEpoch > epochBeforeObserve || callResult.WorkerRestarted)
        {
            _snapshotCache.InvalidateOlderEpochs(fixedSummary.WorkerEpoch);
        }

        if (fixedSummary.WorkerEpoch <= 0 || latestEpoch <= 0 || fixedSummary.WorkerEpoch >= latestEpoch)
        {
            _snapshotCache.Store(wref, fixedSummary);
        }

        OperationEnvelope okEnvelope = envelope with { WorkerEpoch = fixedSummary.WorkerEpoch };
        _ledger.Complete(opId, LedgerState.Confirmed, okEnvelope, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen, persistToDisk: false);
        _auditLogger.Log("observe", opId, wref.Value, reportedMode, elementRef, SanitizeNonPasswordAuditParam(query), false, nameof(OperationStatus.Ok), nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
            detail: $"snapshot={fixedSummary.SnapshotId};elements={fixedSummary.Elements.Count};truncated={fixedSummary.Truncated}" + (fallbackNote is null ? string.Empty : $";fallback={fallbackNote}"));

        var okDto = new ObserveToolResponse(
            Status: OperationStatus.Ok,
            Reason: ErrorCode.None,
            OperationId: opId,
            WindowRef: wref,
            Mode: reportedMode,
            UntrustedBanner: CompactFormatter.UntrustedBannerText,
            Snapshot: fixedSummary,
            Detail: fallbackNote);
        return (CompactFormatter.ToToolResult(okDto), okDto);
    }

    private async Task<(CallToolResult ToolResult, ObserveToolResponse Dto)> ObserveVisionCoreAsync(
        string opId,
        WindowRef wref,
        string normalizedMode,
        bool isHybridMode,
        bool includeTree,
        string? query,
        string? elementRef,
        string? sinceSnapshotId,
        int maxNodes,
        int maxDepth,
        string? region,
        bool interactiveOnly,
        int maxImageEdge,
        bool includeImage,
        bool upscale2x,
        Stopwatch sw,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(elementRef))
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, $"{normalizedMode} 模式不支持 elementRef 参数。");
        }

        if (!string.IsNullOrWhiteSpace(sinceSnapshotId))
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, $"{normalizedMode} 模式不支持 sinceSnapshotId 参数。");
        }

        if (!ActInputNormalizerAndRouter.TryParseObserveRegion(region, out ScreenRect? parsedRegion, out string? regionErr))
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, sw.Elapsed.TotalMilliseconds, regionErr ?? "region 参数格式无效。");
        }

        if (!_registry.TryResolveAuthorized(wref, _policy, out WindowIdentity? identity, out AuthorizedWindowInfo? winInfo, out ErrorCode resolveErr) ||
            identity is null ||
            winInfo is null)
        {
            if (resolveErr is ErrorCode.ERR_STALE_WINDOW or ErrorCode.ERR_WINDOW_NOT_FOUND)
            {
                _frameCache.Invalidate(wref);
            }

            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, resolveErr, sw.Elapsed.TotalMilliseconds, "窗口不存在或已失效。");
        }

        if (winInfo.AuthorizedScope == AuthorizationScope.Denied)
        {
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED, sw.Elapsed.TotalMilliseconds, $"进程 '{winInfo.ExeName}' 未被授权访问。");
        }

        if (!winInfo.AllowCapture)
        {
            if (isHybridMode)
            {
                return await ExecuteObserveTreeCoreAsync(
                    opId, wref, "hybrid", query, null, null, maxNodes, maxDepth, interactiveOnly,
                    fallbackNote: $"已降级为纯 UIA 树观测：策略未对 '{winInfo.ExeName}' 开启抓屏权限（AllowCapture=false）。",
                    sw, ct).ConfigureAwait(false);
            }

            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED, sw.Elapsed.TotalMilliseconds, $"策略未对进程 '{winInfo.ExeName}' 开启抓屏权限（AllowCapture=false）。");
        }

        if (!WindowIdentityResolver.TryValidateLiveWindowIdentity(identity, out ErrorCode liveIdentityErr, out string? liveIdentityReason))
        {
            _frameCache.Invalidate(wref);
            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, liveIdentityErr, sw.Elapsed.TotalMilliseconds, liveIdentityReason ?? "目标窗口或内容子窗口身份已失效。");
        }

        WindowVisualState liveVisualState = SecurityPrimitives.ResolveEffectiveVisualState(identity);
        if (winInfo.State == WindowVisualState.Minimized ||
            liveVisualState == WindowVisualState.Minimized)
        {
            _frameCache.Invalidate(wref);
            if (isHybridMode)
            {
                return await ExecuteObserveTreeCoreAsync(
                    opId, wref, "hybrid", query, null, null, maxNodes, maxDepth, interactiveOnly,
                    fallbackNote: "已降级为纯 UIA 树观测：目标窗口当前处于最小化状态。",
                    sw, ct).ConfigureAwait(false);
            }

            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_MINIMIZED, sw.Elapsed.TotalMilliseconds, $"目标窗口当前处于最小化状态，无法执行 {normalizedMode} 观测。");
        }

        if (SecurityPrimitives.IsEffectiveCaptureProtected(identity))
        {
            _frameCache.Invalidate(wref);
            if (isHybridMode)
            {
                return await ExecuteObserveTreeCoreAsync(
                    opId, wref, "hybrid", query, null, null, maxNodes, maxDepth, interactiveOnly,
                    fallbackNote: "已降级为纯 UIA 树观测：目标窗口开启了防截屏保护（SetWindowDisplayAffinity）。",
                    sw, ct).ConfigureAwait(false);
            }

            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_CAPTURE_PROTECTED, sw.Elapsed.TotalMilliseconds, "目标窗口开启了防截屏保护（SetWindowDisplayAffinity），禁止捕获视觉画面。");
        }

        if (winInfo.State == WindowVisualState.Cloaked ||
            liveVisualState == WindowVisualState.Cloaked)
        {
            _frameCache.Invalidate(wref);
            if (isHybridMode)
            {
                return await ExecuteObserveTreeCoreAsync(
                    opId, wref, "hybrid", query, null, null, maxNodes, maxDepth, interactiveOnly,
                    fallbackNote: "已降级为纯 UIA 树观测：目标窗口当前处于隐藏或 DWM Cloaked 状态。",
                    sw, ct).ConfigureAwait(false);
            }

            sw.Stop();
            return BuildObserveFailureTuple(opId, wref, normalizedMode, OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, sw.Elapsed.TotalMilliseconds, $"目标窗口当前处于隐藏（!IsWindowVisible）或 DWM Cloaked 状态，禁止执行 {normalizedMode} 观测。");
        }

        int clampedNodes = Math.Clamp(maxNodes > 0 ? maxNodes : DefaultObserveMaxNodes, 1, MaxAllowedObserveNodes);
        int clampedDepth = Math.Clamp(maxDepth > 0 ? maxDepth : DefaultObserveMaxDepth, 1, MaxAllowedObserveDepth);
        int clampedMaxEdge = Math.Clamp(maxImageEdge, 0, 4096);

        var envelope = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, opId, wref, identity.Generation, _supervisor.CurrentEpoch);
        int epochBeforeObserve = _supervisor.CurrentEpoch;

        IpcMethod ipcMethod = normalizedMode switch
        {
            "image" => IpcMethod.CaptureFrame,
            "som" => IpcMethod.ObserveSom,
            _ => IpcMethod.RunOcr
        };

        string payloadJson = normalizedMode switch
        {
            "image" => FrameCodec.SerializePayload(
                new CaptureFramePayload(
                    Target: identity,
                    Region: parsedRegion,
                    WindowRef: wref,
                    KnownFramework: winInfo.Framework,
                    IsManagedBrowser: winInfo.IsManagedBrowser,
                    MaxImageEdge: clampedMaxEdge,
                    EncodeImage: true),
                PhantomWinJsonContext.Default.CaptureFramePayload),
            "som" => FrameCodec.SerializePayload(
                new ObserveSomPayload(
                    Target: identity,
                    Region: parsedRegion,
                    WindowRef: wref,
                    KnownFramework: winInfo.Framework,
                    IsManagedBrowser: winInfo.IsManagedBrowser,
                    Query: query,
                    MaxNodes: clampedNodes,
                    MaxDepth: clampedDepth,
                    MaxMarks: 60,
                    MaxImageEdge: clampedMaxEdge > 0 ? clampedMaxEdge : 1280,
                    ForceUpscale2x: upscale2x),
                PhantomWinJsonContext.Default.ObserveSomPayload),
            _ => FrameCodec.SerializePayload(
                new RunOcrPayload(
                    Target: identity,
                    Region: parsedRegion,
                    WindowRef: wref,
                    KnownFramework: winInfo.Framework,
                    IsManagedBrowser: winInfo.IsManagedBrowser,
                    Query: query,
                    LanguageTag: null,
                    MaxNodes: clampedNodes,
                    MaxDepth: clampedDepth,
                    IncludeUiaCrossConfirm: true,
                    ForceUpscale2x: upscale2x,
                    IncludeImage: isHybridMode && includeImage,
                    MaxImageEdge: clampedMaxEdge > 0 ? clampedMaxEdge : 1280,
                    InteractiveOnly: interactiveOnly),
                PhantomWinJsonContext.Default.RunOcrPayload)
        };

        WorkerCallResult callResult = await SendObserveWithSingleCrashRetryAsync(
            ipcMethod,
            opId,
            payloadJson,
            DefaultVisionObserveTimeoutMs,
            allowCrashRetry: true,
            ct).ConfigureAwait(false);

        if (!callResult.Response.Success)
        {
            ErrorCode err = callResult.Response.Error != ErrorCode.None
                ? callResult.Response.Error
                : ErrorCode.ERR_INTERNAL;

            int failEpoch = callResult.WorkerEpoch > 0 ? callResult.WorkerEpoch : _supervisor.CurrentEpoch;
            if (callResult.Response.LatestGeometryVersion > 0 && failEpoch > 0)
            {
                _frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(
                    wref,
                    identity.Generation,
                    failEpoch,
                    callResult.Response.LatestGeometryVersion);
            }
            else if (err == ErrorCode.ERR_FRAME_STALE)
            {
                _frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(
                    wref,
                    identity.Generation,
                    failEpoch,
                    latestGeometryVersion: 0);
            }
            else if (err is ErrorCode.ERR_STALE_WINDOW
                or ErrorCode.ERR_WINDOW_MINIMIZED
                or ErrorCode.ERR_CAPTURE_PROTECTED)
            {
                _frameCache.Invalidate(wref);
            }

            if (isHybridMode && err is ErrorCode.ERR_WINDOW_MINIMIZED
                or ErrorCode.ERR_CAPTURE_PROTECTED
                or ErrorCode.ERR_CAPTURE_TIMEOUT
                or ErrorCode.ERR_OCR_LANGUAGE_MISSING
                or ErrorCode.ERR_UNSUPPORTED_BACKGROUND)
            {
                return await ExecuteObserveTreeCoreAsync(
                    NextOperationId("obs"),
                    wref,
                    "hybrid",
                    query,
                    null,
                    null,
                    maxNodes,
                    maxDepth,
                    interactiveOnly,
                    fallbackNote: $"已降级为纯 UIA 树观测：{callResult.Response.ErrorMessage ?? err.ToString()}",
                    sw,
                    ct).ConfigureAwait(false);
            }

            sw.Stop();
            OperationStatus failStatus = callResult.TimedOut && callResult.Response.Dispatched
                ? OperationStatus.UnknownOutcome
                : err is ErrorCode.ERR_STALE_TARGET
                    or ErrorCode.ERR_STALE_WINDOW
                    or ErrorCode.ERR_WINDOW_MINIMIZED
                    or ErrorCode.ERR_CAPTURE_PROTECTED
                    or ErrorCode.ERR_UNSUPPORTED_BACKGROUND
                    or ErrorCode.ERR_INVALID_ARGUMENT
                    or ErrorCode.ERR_NOT_AUTHORIZED
                    ? OperationStatus.Rejected
                    : OperationStatus.Failed;

            LedgerState ledgerState = failStatus == OperationStatus.UnknownOutcome
                ? LedgerState.Unknown
                : LedgerState.Failed;

            OperationEnvelope failEnvelope = envelope with
            {
                Status = failStatus,
                Reason = err,
                WorkerEpoch = callResult.WorkerEpoch
            };

            string safeErrMsg = SanitizeMcpDiagnosticText(callResult.Response.ErrorMessage);
            _ledger.Complete(opId, ledgerState, failEnvelope, callResult.Response.Dispatched, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
            _auditLogger.Log("observe", opId, wref.Value, normalizedMode, null, SanitizeNonPasswordAuditParam(query ?? region), false, failStatus.ToString(), err.ToString(), sw.Elapsed.TotalMilliseconds, safeErrMsg);

            var failDto = new ObserveToolResponse(
                Status: failStatus,
                Reason: err,
                OperationId: opId,
                WindowRef: wref,
                Mode: normalizedMode,
                UntrustedBanner: CompactFormatter.UntrustedBannerText,
                Snapshot: null,
                Detail: safeErrMsg);
            return (CompactFormatter.ToToolResult(failDto), failDto);
        }

        sw.Stop();

        if (normalizedMode == "image")
        {
            CaptureFrameResult capture = FrameCodec.DeserializePayload(
                callResult.Response.PayloadJson,
                PhantomWinJsonContext.Default.CaptureFrameResult);

            FrameGeometry fixedGeometry = capture.Geometry with { WindowRef = wref };
            int effectiveEpoch = callResult.WorkerEpoch > 0 ? callResult.WorkerEpoch : _supervisor.CurrentEpoch;
            if (effectiveEpoch > epochBeforeObserve || callResult.WorkerRestarted)
            {
                _frameCache.InvalidateOlderEpochs(effectiveEpoch);
            }

            if (effectiveEpoch > 0)
            {
                _frameCache.RecordObservedGeometryVersion(wref, identity.Generation, effectiveEpoch, fixedGeometry.GeometryVersion);
            }

            double imgScale = capture.ImageScale > 0 ? capture.ImageScale : 1.0;
            int imgW = capture.ImageWidth > 0 ? capture.ImageWidth : fixedGeometry.ContentSize.Width;
            int imgH = capture.ImageHeight > 0 ? capture.ImageHeight : fixedGeometry.ContentSize.Height;

            int latestImageEpoch = _supervisor.CurrentEpoch;
            if (effectiveEpoch > 0 && (latestImageEpoch <= 0 || effectiveEpoch >= latestImageEpoch))
            {
                _frameCache.Store(wref, identity.Generation, effectiveEpoch, fixedGeometry, capture.Trust, capture.FrameHash, imgScale, imgW, imgH);
            }

            OperationEnvelope okEnvelope = envelope with { WorkerEpoch = effectiveEpoch };

            _ledger.Complete(opId, LedgerState.Confirmed, okEnvelope, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen, persistToDisk: false);
            _auditLogger.Log(
                "observe",
                opId,
                wref.Value,
                "image",
                null,
                SanitizeNonPasswordAuditParam(region),
                false,
                nameof(OperationStatus.Ok),
                nameof(ErrorCode.None),
                sw.Elapsed.TotalMilliseconds,
                detail: $"mode=image;frameId={fixedGeometry.FrameId};trust={capture.Trust};border={capture.Border};img={imgW}x{imgH};scale={imgScale:F3};pngLen={capture.ImageBase64Png?.Length ?? 0}");

            string trustNote = capture.Trust == FrameTrust.UntrustedOccluded
                ? "FRAME_UNTRUSTED_OCCLUDED: 非托管浏览器/遮挡帧仅作参考，不可用于自动化验证与坐标点击。"
                : CompactFormatter.UntrustedBannerText;

            byte[]? pngBytes = ActInputNormalizerAndRouter.TryDecodeBase64Bytes(capture.ImageBase64Png);
            var structuredImgDto = new ObserveToolResponse(
                Status: OperationStatus.Ok,
                Reason: ErrorCode.None,
                OperationId: opId,
                WindowRef: wref,
                Mode: "image",
                UntrustedBanner: CompactFormatter.UntrustedBannerText,
                Snapshot: null,
                Detail: null,
                FrameId: fixedGeometry.FrameId,
                Border: capture.Border,
                FrameTrust: capture.Trust,
                Geometry: fixedGeometry,
                FrameHash: capture.FrameHash,
                ImageBase64Png: capture.ImageBase64Png,
                Untrusted: new UntrustedVisionPayload(Note: trustNote),
                ImageAttached: pngBytes is { Length: > 0 },
                ImageWidth: imgW,
                ImageHeight: imgH,
                ImageScale: imgScale);

            // TextContentBlock 剥离巨型 Base64 字符串、改为附带原生 ImageContentBlock，避免撑爆大模型文本上下文，同时保留 StructuredContent 100% 向后兼容。
            ObserveToolResponse textImgDto = pngBytes is { Length: > 0 }
                ? structuredImgDto with { ImageBase64Png = null }
                : structuredImgDto;
            return (CompactFormatter.ToToolResultWithImage(textImgDto, structuredImgDto, pngBytes), structuredImgDto);
        }

        if (normalizedMode == "som")
        {
            ObserveSomResult somResult = FrameCodec.DeserializePayload(
                callResult.Response.PayloadJson,
                PhantomWinJsonContext.Default.ObserveSomResult);

            int somEffectiveEpoch = callResult.WorkerEpoch > 0
                ? callResult.WorkerEpoch
                : somResult.Snapshot?.WorkerEpoch > 0
                    ? somResult.Snapshot.WorkerEpoch
                    : _supervisor.CurrentEpoch;

            ElementSnapshotSummary? fixedSomSnap = null;
            if (somResult.Snapshot is { } rawSomSnap)
            {
                fixedSomSnap = rawSomSnap with
                {
                    WindowRef = wref,
                    WorkerEpoch = somEffectiveEpoch
                };
                _supervisor.RecordObservedSnapshotSeq(fixedSomSnap.SnapshotSeq);
                int latestEpoch = _supervisor.CurrentEpoch;
                if (fixedSomSnap.WorkerEpoch > epochBeforeObserve || callResult.WorkerRestarted)
                {
                    _snapshotCache.InvalidateOlderEpochs(fixedSomSnap.WorkerEpoch);
                }

                if (fixedSomSnap.WorkerEpoch <= 0 || latestEpoch <= 0 || fixedSomSnap.WorkerEpoch >= latestEpoch)
                {
                    _snapshotCache.Store(wref, fixedSomSnap);
                }
            }

            FrameGeometry fixedSomGeometry = somResult.Geometry with { WindowRef = wref };
            if (somEffectiveEpoch > epochBeforeObserve || callResult.WorkerRestarted)
            {
                _frameCache.InvalidateOlderEpochs(somEffectiveEpoch);
            }

            if (somEffectiveEpoch > 0)
            {
                _frameCache.RecordObservedGeometryVersion(wref, identity.Generation, somEffectiveEpoch, fixedSomGeometry.GeometryVersion);
            }

            double somScale = somResult.ImageScale > 0 ? somResult.ImageScale : 1.0;
            int somW = somResult.ImageWidth > 0 ? somResult.ImageWidth : fixedSomGeometry.ContentSize.Width;
            int somH = somResult.ImageHeight > 0 ? somResult.ImageHeight : fixedSomGeometry.ContentSize.Height;

            int latestSomEpoch = _supervisor.CurrentEpoch;
            if (somEffectiveEpoch > 0 && (latestSomEpoch <= 0 || somEffectiveEpoch >= latestSomEpoch))
            {
                _frameCache.Store(
                    wref,
                    identity.Generation,
                    somEffectiveEpoch,
                    fixedSomGeometry,
                    somResult.Trust,
                    somResult.FrameHash,
                    somScale,
                    somW,
                    somH,
                    somResult.Marks);
            }

            OperationEnvelope somOkEnv = envelope with { WorkerEpoch = somEffectiveEpoch };
            _ledger.Complete(opId, LedgerState.Confirmed, somOkEnv, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen, persistToDisk: false);
            _auditLogger.Log(
                "observe",
                opId,
                wref.Value,
                "som",
                null,
                SanitizeNonPasswordAuditParam(query ?? region),
                false,
                nameof(OperationStatus.Ok),
                nameof(ErrorCode.None),
                sw.Elapsed.TotalMilliseconds,
                detail: $"mode=som;frameId={fixedSomGeometry.FrameId};marks={somResult.Marks.Count};ocrFallback={somResult.UsedOcrFallback};img={somW}x{somH};scale={somScale:F3}");

            byte[]? somPngBytes = ActInputNormalizerAndRouter.TryDecodeBase64Bytes(somResult.ImageBase64Png);
            var somDto = new ObserveToolResponse(
                Status: OperationStatus.Ok,
                Reason: ErrorCode.None,
                OperationId: opId,
                WindowRef: wref,
                Mode: "som",
                UntrustedBanner: CompactFormatter.UntrustedBannerText,
                Snapshot: null,
                Detail: $"已生成 {somResult.Marks.Count} 个 SoM 标注目标{(somResult.UsedOcrFallback ? "（含 OCR 视觉补位）" : string.Empty)}，后续 act 可直接传 frameId + markId 精准操作。",
                FrameId: fixedSomGeometry.FrameId,
                Border: somResult.Border,
                FrameTrust: somResult.Trust,
                Geometry: fixedSomGeometry,
                FrameHash: somResult.FrameHash,
                ImageBase64Png: null,
                Untrusted: new UntrustedVisionPayload(
                    Note: CompactFormatter.UntrustedBannerText,
                    SnapshotId: fixedSomSnap?.SnapshotId),
                ImageAttached: somPngBytes is { Length: > 0 },
                ImageWidth: somW,
                ImageHeight: somH,
                ImageScale: somScale,
                Marks: somResult.Marks);

            return (CompactFormatter.ToToolResultWithImage(somDto, somPngBytes), somDto);
        }

        RunOcrResult ocrResult = FrameCodec.DeserializePayload(
            callResult.Response.PayloadJson,
            PhantomWinJsonContext.Default.RunOcrResult);

        int ocrEffectiveEpoch = callResult.WorkerEpoch > 0
            ? callResult.WorkerEpoch
            : ocrResult.Snapshot?.WorkerEpoch > 0
                ? ocrResult.Snapshot.WorkerEpoch
                : _supervisor.CurrentEpoch;

        ElementSnapshotSummary? fixedSnapForReturn = null;
        if (ocrResult.Snapshot is { } rawSnapshot)
        {
            ElementSnapshotSummary fixedSnap = rawSnapshot with
            {
                WindowRef = wref,
                WorkerEpoch = ocrEffectiveEpoch
            };

            _supervisor.RecordObservedSnapshotSeq(fixedSnap.SnapshotSeq);
            int latestEpoch = _supervisor.CurrentEpoch;
            if (fixedSnap.WorkerEpoch > epochBeforeObserve || callResult.WorkerRestarted)
            {
                _snapshotCache.InvalidateOlderEpochs(fixedSnap.WorkerEpoch);
            }

            if (fixedSnap.WorkerEpoch <= 0 || latestEpoch <= 0 || fixedSnap.WorkerEpoch >= latestEpoch)
            {
                _snapshotCache.Store(wref, fixedSnap);
            }

            if (includeTree)
            {
                fixedSnapForReturn = string.IsNullOrWhiteSpace(query)
                    ? fixedSnap
                    : ActInputNormalizerAndRouter.FilterSnapshotSummaryByQuery(fixedSnap, query.Trim());
            }
        }

        FrameGeometry fixedOcrGeometry = ocrResult.Geometry with { WindowRef = wref };
        if (ocrEffectiveEpoch > epochBeforeObserve || callResult.WorkerRestarted)
        {
            _frameCache.InvalidateOlderEpochs(ocrEffectiveEpoch);
        }

        if (ocrEffectiveEpoch > 0)
        {
            _frameCache.RecordObservedGeometryVersion(wref, identity.Generation, ocrEffectiveEpoch, fixedOcrGeometry.GeometryVersion);
        }

        double hybridImgScale = ocrResult.ImageScale > 0 ? ocrResult.ImageScale : 1.0;
        int hybridImgW = ocrResult.ImageWidth > 0 ? ocrResult.ImageWidth : fixedOcrGeometry.ContentSize.Width;
        int hybridImgH = ocrResult.ImageHeight > 0 ? ocrResult.ImageHeight : fixedOcrGeometry.ContentSize.Height;

        int latestOcrEpoch = _supervisor.CurrentEpoch;
        if (ocrEffectiveEpoch > 0 && (latestOcrEpoch <= 0 || ocrEffectiveEpoch >= latestOcrEpoch))
        {
            CachedOcrLineBounds[]? cachedOcrLines = ocrResult.Lines.Count > 0
                ? ocrResult.Lines.Select(l => new CachedOcrLineBounds(l.Text, l.TopLeft, l.BottomRight)).ToArray()
                : null;
            _frameCache.Store(
                wref,
                identity.Generation,
                ocrEffectiveEpoch,
                fixedOcrGeometry,
                ocrResult.Trust,
                ocrResult.FrameHash,
                hybridImgScale,
                hybridImgW,
                hybridImgH,
                somMarks: null,
                ocrLines: cachedOcrLines);
        }

        OperationEnvelope ocrOkEnvelope = envelope with { WorkerEpoch = ocrEffectiveEpoch };
        int actionableCount = ocrResult.Targets.Count(t => t.IsActionable);

        _ledger.Complete(opId, LedgerState.Confirmed, ocrOkEnvelope, dispatched: true, confirmed: true, guardEvents: null, _circuitBreaker.IsGlobalFrozen, persistToDisk: false);
        _auditLogger.Log(
            "observe",
            opId,
            wref.Value,
            normalizedMode,
            null,
            SanitizeNonPasswordAuditParam(query ?? region),
            false,
            nameof(OperationStatus.Ok),
            nameof(ErrorCode.None),
            sw.Elapsed.TotalMilliseconds,
            detail: $"mode={normalizedMode};includeTree={includeTree};includeImage={isHybridMode && includeImage};frameId={fixedOcrGeometry.FrameId};trust={ocrResult.Trust};border={ocrResult.Border};lines={ocrResult.Lines.Count};actionable={actionableCount}");

        string ocrNote = ocrResult.Trust == FrameTrust.UntrustedOccluded
            ? "FRAME_UNTRUSTED_OCCLUDED: 非托管浏览器/遮挡帧严禁生成可操作目标，OCR 文本仅作不可信数据返回。"
            : CompactFormatter.UntrustedBannerText;

        byte[]? hybridPngBytes = isHybridMode && includeImage
            ? ActInputNormalizerAndRouter.TryDecodeBase64Bytes(ocrResult.ImageBase64Png)
            : null;

        var ocrDto = new ObserveToolResponse(
            Status: OperationStatus.Ok,
            Reason: ErrorCode.None,
            OperationId: opId,
            WindowRef: wref,
            Mode: normalizedMode,
            UntrustedBanner: CompactFormatter.UntrustedBannerText,
            Snapshot: fixedSnapForReturn,
            Detail: null,
            FrameId: fixedOcrGeometry.FrameId,
            Border: ocrResult.Border,
            FrameTrust: ocrResult.Trust,
            Geometry: fixedOcrGeometry,
            FrameHash: ocrResult.FrameHash,
            ImageBase64Png: null,
            Untrusted: new UntrustedVisionPayload(
                Note: ocrNote,
                SnapshotId: ocrResult.Snapshot?.SnapshotId,
                LanguageTag: ocrResult.LanguageTag,
                FullText: ocrResult.NormalizedFullText,
                UsedTiling: ocrResult.UsedTiling,
                TileCount: ocrResult.TileCount,
                UsedSmallTextUpscale: ocrResult.UsedSmallTextUpscale,
                UpscaledRegionCount: ocrResult.UpscaledRegionCount,
                Lines: ocrResult.Lines,
                Targets: ocrResult.Targets),
            ImageAttached: hybridPngBytes is { Length: > 0 } ? true : null,
            ImageWidth: hybridPngBytes is { Length: > 0 } ? hybridImgW : null,
            ImageHeight: hybridPngBytes is { Length: > 0 } ? hybridImgH : null,
            ImageScale: hybridPngBytes is { Length: > 0 } ? hybridImgScale : null);

        return hybridPngBytes is { Length: > 0 }
            ? (CompactFormatter.ToToolResultWithImage(ocrDto, hybridPngBytes), ocrDto)
            : (CompactFormatter.ToToolResult(ocrDto), ocrDto);
    }

    private int ResolveVisualWorkerEpoch(
        CachedObservedFrame? cachedFrame = null,
        string? routeTier = null,
        int callWorkerEpoch = 0,
        int fallbackEpoch = 0,
        int? cachedFrameEpoch = null)
    {
        if (cachedFrame?.WorkerEpoch > 0)
        {
            return cachedFrame.WorkerEpoch;
        }

        if (cachedFrameEpoch is > 0)
        {
            return cachedFrameEpoch.Value;
        }

        if (routeTier is null || string.Equals(routeTier, ExecutionTiers.Tier3ChromiumCdp, StringComparison.Ordinal))
        {
            return _supervisor.CurrentEpoch;
        }

        return callWorkerEpoch > 0 ? callWorkerEpoch : fallbackEpoch;
    }

    private async Task<string?> CaptureBaselineFrameHashAsync(
        WindowRef wref,
        WindowIdentity identity,
        AuthorizedWindowInfo winInfo,
        CancellationToken ct)
    {
        try
        {
            string reqJson = FrameCodec.SerializePayload(
                new CaptureFramePayload(
                    Target: identity,
                    Region: null,
                    WindowRef: wref,
                    KnownFramework: winInfo.Framework,
                    IsManagedBrowser: winInfo.IsManagedBrowser,
                    MaxImageEdge: 0,
                    EncodeImage: false),
                PhantomWinJsonContext.Default.CaptureFramePayload);

            WorkerCallResult call = await _supervisor.SendRequestAsync(
                IpcMethod.CaptureFrame,
                NextOperationId("vbase"),
                reqJson,
                writeLockTarget: null,
                timeoutMs: 3000,
                ct: ct).ConfigureAwait(false);
            if (!call.Response.Success || string.IsNullOrWhiteSpace(call.Response.PayloadJson))
            {
                return null;
            }

            CaptureFrameResult res = FrameCodec.DeserializePayload(
                call.Response.PayloadJson,
                PhantomWinJsonContext.Default.CaptureFrameResult);
            return res.FrameHash;
        }
        catch
        {
            return null;
        }
    }

    private async Task<(VisualDeltaReport? Delta, byte[]? AfterPngBytes)> CapturePostActionVisualAsync(
        WindowRef wref,
        WindowIdentity identity,
        AuthorizedWindowInfo winInfo,
        string? baselineHash,
        string afterImageMode,
        FramePx? focusPoint,
        CancellationToken ct)
    {
        try
        {
            // 等待 DWM 渲染至少 1~2 帧后再抓屏对比
            await Task.Delay(45, ct).ConfigureAwait(false);

            bool encodeImage = !string.Equals(afterImageMode, "none", StringComparison.Ordinal);
            ScreenRect? roiCrop = null;
            if (string.Equals(afterImageMode, "roi", StringComparison.Ordinal) && focusPoint.HasValue)
            {
                const int halfW = 240;
                const int halfH = 160;
                roiCrop = new ScreenRect(
                    Math.Max(0, focusPoint.Value.X - halfW),
                    Math.Max(0, focusPoint.Value.Y - halfH),
                    focusPoint.Value.X + halfW,
                    focusPoint.Value.Y + halfH);
            }

            string reqJson = FrameCodec.SerializePayload(
                new CaptureFramePayload(
                    Target: identity,
                    Region: null,
                    WindowRef: wref,
                    KnownFramework: winInfo.Framework,
                    IsManagedBrowser: winInfo.IsManagedBrowser,
                    MaxImageEdge: encodeImage ? 1280 : 0,
                    EncodeImage: encodeImage,
                    CompareBaselineHash: baselineHash,
                    RoiCropInFrame: roiCrop),
                PhantomWinJsonContext.Default.CaptureFramePayload);

            WorkerCallResult call = await _supervisor.SendRequestAsync(
                IpcMethod.CaptureFrame,
                NextOperationId("vpost"),
                reqJson,
                writeLockTarget: null,
                timeoutMs: 4000,
                ct: ct).ConfigureAwait(false);
            if (!call.Response.Success || string.IsNullOrWhiteSpace(call.Response.PayloadJson))
            {
                return (null, null);
            }

            CaptureFrameResult res = FrameCodec.DeserializePayload(
                call.Response.PayloadJson,
                PhantomWinJsonContext.Default.CaptureFrameResult);

            FrameGeometry fixedGeo = res.Geometry with { WindowRef = wref };
            int effectiveEpoch = call.WorkerEpoch > 0 ? call.WorkerEpoch : _supervisor.CurrentEpoch;
            double imgScale = res.ImageScale > 0 ? res.ImageScale : 1.0;
            int imgW = res.ImageWidth > 0 ? res.ImageWidth : fixedGeo.ContentSize.Width;
            int imgH = res.ImageHeight > 0 ? res.ImageHeight : fixedGeo.ContentSize.Height;
            if (effectiveEpoch > 0)
            {
                _frameCache.RecordObservedGeometryVersion(wref, identity.Generation, effectiveEpoch, fixedGeo.GeometryVersion);
                _frameCache.Store(wref, identity.Generation, effectiveEpoch, fixedGeo, res.Trust, res.FrameHash, imgScale, imgW, imgH);
            }

            byte[]? pngBytes = encodeImage ? ActInputNormalizerAndRouter.TryDecodeBase64Bytes(res.ImageBase64Png) : null;
            VisualDeltaReport? delta = res.VisualDelta;
            if (delta is null && encodeImage)
            {
                delta = new VisualDeltaReport(
                    Compared: false,
                    VisualChanged: false,
                    ChangedPixelRatio: 0.0,
                    AfterFrameHash: res.FrameHash,
                    AfterFrameId: fixedGeo.FrameId,
                    AfterImageWidth: imgW,
                    AfterImageHeight: imgH,
                    AfterImageScale: imgScale,
                    Detail: "已捕获动作后最新画面（未请求动作前基线比对）。");
            }

            return (delta, pngBytes);
        }
        catch
        {
            return (null, null);
        }
    }

    private async Task<WorkerCallResult> SendObserveWithSingleCrashRetryAsync(
        IpcMethod method,
        string opId,
        string payloadJson,
        int timeoutMs,
        bool allowCrashRetry,
        CancellationToken ct)
    {
        WorkerCallResult first = await _supervisor.SendRequestAsync(
            method,
            opId,
            payloadJson,
            writeLockTarget: null,
            timeoutMs: timeoutMs,
            ct: ct).ConfigureAwait(false);

        if (allowCrashRetry &&
            !first.Response.Success &&
            !first.TimedOut &&
            first.Response.Error == ErrorCode.ERR_WORKER_RESTARTED)
        {
            return await _supervisor.SendRequestAsync(
                method,
                opId,
                payloadJson,
                writeLockTarget: null,
                timeoutMs: timeoutMs,
                ct: ct).ConfigureAwait(false);
        }

        return first;
    }
}
