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
    [McpServerTool(Name = "act", Destructive = true, UseStructuredContent = true)]
    [Description("对目标窗口执行语义、视觉编号(SoM)、坐标或键盘动作（Invoke/SetText/Toggle/Select/Expand/Collapse/Scroll/ScrollIntoView/Click/PressKey/DoubleClick/RightClick/ScrollWheel/Drag/Hover/MiddleClick）；支持 deliveryMode(auto/background/foreground)、markId 直接命中、textMode=paste 备份还原粘贴，以及动作后自动视觉差异与截图闭环。")]
    public async Task<CallToolResult> ActAsync(
        [Description("目标窗口的不透明引用标识（windowRef）。")] string windowRef,
        [Description("来自 observe 的目标控件引用（如 s1:e3；使用 markId、坐标动作、直达 SetText/PressKey 或 CDP 时可置空）。")] string? elementRef = null,
        [Description("动作类型：Invoke / SetText / Toggle / Select / Expand / Collapse / Scroll / ScrollIntoView / Click / PressKey / DoubleClick / RightClick / ScrollWheel / Drag / Hover / MiddleClick。")] string action = "",
        [Description("SetText 要写入的文本值，或 PressKey 要发送的按键/组合键（如 Enter、Tab、Ctrl+S、Escape）。")] string? value = null,
        [Description("Toggle 动作期望的目标开关状态（可选；一致时幂等跳过）。")] bool? toggleState = null,
        [Description("Scroll 动作的水平滚动百分比（0..100，可选）。")] double? scrollHorizontalPercent = null,
        [Description("Scroll 动作的垂直滚动百分比（0..100，可选）。")] double? scrollVerticalPercent = null,
        [Description("附加后置条件期待表达式（可选）。")] string? expect = null,
        [Description("高危敏感操作的一次性确认令牌（首次触发 ERR_CONFIRMATION_REQUIRED 时返回，15s 内有效）。")] string? confirmToken = null,
        [Description("单次操作超时毫秒数（默认 5000）。")] int timeoutMs = DefaultActTimeoutMs,
        [Description("幂等重入键：同一 idempotencyKey 成功或完成派发后再次请求直接返回原账本结果，不重复执行。")] string? idempotencyKey = null,
        [Description("最近一次 observe(image/som/ocr/hybrid) 返回的帧标识 frameId（坐标或 markId 动作必填）。")] string? frameId = null,
        [Description("目标在捕获帧内的 X 像素坐标（若 coordSpace=\"image\" 则按缩放后图像坐标自动换算）。")] double? frameX = null,
        [Description("目标在捕获帧内的 Y 像素坐标（若 coordSpace=\"image\" 则按缩放后图像坐标自动换算）。")] double? frameY = null,
        [Description("显式指定执行通道：uia、win32msg、cdp 或 direct（瞬时聚焦直达，需策略允许）。")] string? adapter = null,
        [Description("文本投递模式：em_replacesel（默认）、wm_char、replace_all、paste（备份-粘贴-还原剪贴板）或 replace_all_paste。")] string? textMode = null,
        [Description("Chromium CDP 目标元素 CSS 选择器（仅受管浏览器可选）。")] string? cssSelector = null,
        [Description("Chromium CDP 允许列表内的目标导航 URL（仅受管浏览器可选）。")] string? targetUrl = null,
        [Description("来自 observe(mode=\"som\") 的视觉编号（如 7），与 frameId 搭配免手算坐标。")] int? markId = null,
        [Description("投递模式：auto（默认，真后台优先+按策略瞬时聚焦兜底）、background（严格不碰焦点，不支持直返错误）或 foreground（强制瞬时聚焦直达）。")] string? deliveryMode = null,
        [Description("传入坐标的空间：frame（默认，原始帧像素）或 image（缩放图像素，自动除以 imageScale 还原）。")] string? coordSpace = null,
        [Description("Drag 拖拽终点的 X 像素坐标（可选）。")] double? toFrameX = null,
        [Description("Drag 拖拽终点的 Y 像素坐标（可选）。")] double? toFrameY = null,
        [Description("ScrollWheel 垂直滚轮刻度（负值向下滚，正值向上滚，如 -3 表示向下滚 3 格）。")] int? wheelDelta = null,
        [Description("ScrollWheel 水平滚轮刻度（正值向右，负值向左，可选）。")] int? wheelDeltaX = null,
        [Description("Drag 平滑插值步数（默认 10，范围 2..60）。")] int dragSteps = 10,
        [Description("Drag 拖拽持续毫秒数（默认 120，范围 0..2000）。")] int dragDurationMs = 120,
        [Description("动作后自动附带原生结果图：none（默认）、roi（操作点周边局部特写）或 window（整窗缩略图）。")] string? returnAfterImage = null,
        [Description("是否自动比对动作前后像素帧变化并回报 visualDelta（默认 false）。")] bool verifyVisualDelta = false,
        CancellationToken ct = default)
    {
        (CallToolResult result, _) = await ExecuteActCoreAsync(
            windowRef,
            elementRef,
            action,
            value,
            toggleState,
            scrollHorizontalPercent,
            scrollVerticalPercent,
            expect,
            confirmToken,
            timeoutMs,
            idempotencyKey,
            frameId,
            frameX,
            frameY,
            adapter,
            textMode,
            cssSelector,
            targetUrl,
            overrideTargetLabel: null,
            allowCrossSnapshotConfirmMatch: false,
            markId: markId,
            deliveryMode: deliveryMode,
            coordSpace: coordSpace,
            toFrameX: toFrameX,
            toFrameY: toFrameY,
            wheelDelta: wheelDelta,
            wheelDeltaX: wheelDeltaX,
            dragSteps: dragSteps,
            dragDurationMs: dragDurationMs,
            returnAfterImage: returnAfterImage,
            verifyVisualDelta: verifyVisualDelta,
            ct: ct).ConfigureAwait(false);
        return result;
    }

    internal async Task<(CallToolResult ToolResult, ActToolResponse Dto)> ExecuteActCoreAsync(
        string windowRef,
        string? elementRef = null,
        string action = "",
        string? value = null,
        bool? toggleState = null,
        double? scrollHorizontalPercent = null,
        double? scrollVerticalPercent = null,
        string? expect = null,
        string? confirmToken = null,
        int timeoutMs = DefaultActTimeoutMs,
        string? idempotencyKey = null,
        string? frameId = null,
        double? frameX = null,
        double? frameY = null,
        string? adapter = null,
        string? textMode = null,
        string? cssSelector = null,
        string? targetUrl = null,
        string? overrideTargetLabel = null,
        bool allowCrossSnapshotConfirmMatch = false,
        int? markId = null,
        string? deliveryMode = null,
        string? coordSpace = null,
        double? toFrameX = null,
        double? toFrameY = null,
        int? wheelDelta = null,
        int? wheelDeltaX = null,
        int dragSteps = 10,
        int dragDurationMs = 120,
        string? returnAfterImage = null,
        bool verifyVisualDelta = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        using IDisposable policyBatch = _policy.BeginEvaluationBatch();
        string opId = NextOperationId("act");
        WindowRef? parsedWindowRef = string.IsNullOrWhiteSpace(windowRef) ? null : new WindowRef(windowRef.Trim());

        if (!ActInputNormalizerAndRouter.TryNormalizeAdapter(adapter, out string? normalizedAdapter))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, action, elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"不支持的 adapter 参数 '{adapter}'，合法值为 uia、win32msg、cdp、direct。");
        }

        if (!ActInputNormalizerAndRouter.TryNormalizeDeliveryMode(deliveryMode, out string normalizedDeliveryMode))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, action, elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"不支持的 deliveryMode 参数 '{deliveryMode}'，合法值为 auto、background、foreground。");
        }

        if (!ActInputNormalizerAndRouter.TryNormalizeCoordSpace(coordSpace, out string normalizedCoordSpace))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, action, elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"不支持的 coordSpace 参数 '{coordSpace}'，合法值为 frame 或 image。");
        }

        if (!ActInputNormalizerAndRouter.TryNormalizeAfterImageMode(returnAfterImage, out string normalizedAfterImageMode))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, action, elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"不支持的 returnAfterImage 参数 '{returnAfterImage}'，合法值为 none、roi 或 window。");
        }

        string initialTierHint = normalizedAdapter switch
        {
            "cdp" => ExecutionTiers.Tier3ChromiumCdp,
            "win32msg" => ExecutionTiers.Tier2Win32Msg,
            "direct" => ExecutionTiers.Tier4DirectFallback,
            _ => normalizedDeliveryMode == "foreground" ? ExecutionTiers.Tier4DirectFallback : ExecutionTiers.Tier1Uia
        };

        if (parsedWindowRef is null || !ActInputNormalizerAndRouter.TryParseEnumStrict(action, out ActionKind parsedAction))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, action, elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "参数无效：请检查 windowRef 与 action 枚举值。", tier: initialTierHint);
        }

        if (normalizedAdapter is null && normalizedDeliveryMode != "foreground" && parsedAction == ActionKind.Click)
        {
            initialTierHint = ExecutionTiers.Tier2Win32Msg;
        }

        bool hasElementRef = !string.IsNullOrWhiteSpace(elementRef);
        ElementRef parsedElementRef = default;
        if (hasElementRef && !ElementRef.TryParse(elementRef, out parsedElementRef))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"参数无效：无法解析 elementRef '{elementRef}'（预期格式如 s1:e1）。", tier: initialTierHint);
        }

        if (frameX.HasValue != frameY.HasValue ||
            (frameX.HasValue && (!double.IsFinite(frameX.Value) || !double.IsFinite(frameY!.Value))))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "frameX 与 frameY 必须成对提供且为有限数值。", tier: initialTierHint);
        }

        if (toFrameX.HasValue != toFrameY.HasValue ||
            (toFrameX.HasValue && (!double.IsFinite(toFrameX.Value) || !double.IsFinite(toFrameY!.Value))))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "toFrameX 与 toFrameY 必须成对提供且为有限数值。", tier: initialTierHint);
        }

        if (markId.HasValue && markId.Value <= 0)
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"markId 必须为正整数（当前 {markId.Value}）。", tier: initialTierHint);
        }

        FramePx? parsedFramePoint = frameX.HasValue
            ? new FramePx(
                checked((int)Math.Round(frameX.Value, MidpointRounding.AwayFromZero)),
                checked((int)Math.Round(frameY!.Value, MidpointRounding.AwayFromZero)))
            : null;

        FramePx? parsedEndFramePoint = toFrameX.HasValue
            ? new FramePx(
                checked((int)Math.Round(toFrameX.Value, MidpointRounding.AwayFromZero)),
                checked((int)Math.Round(toFrameY!.Value, MidpointRounding.AwayFromZero)))
            : null;

        if (!string.IsNullOrWhiteSpace(textMode) && !ActInputNormalizerAndRouter.IsValidWin32TextMode(textMode))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, parsedWindowRef, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, $"不支持的 textMode '{textMode}'，合法值为 em_replacesel、wm_char、replace_all、paste 或 replace_all_paste。", tier: initialTierHint);
        }

        WindowRef wref = parsedWindowRef.Value;
        string? normalizedFrameId = string.IsNullOrWhiteSpace(frameId) ? null : frameId.Trim();
        string? normalizedTextMode = string.IsNullOrWhiteSpace(textMode) ? null : textMode.Trim().ToLowerInvariant();
        string? normalizedCssSelector = string.IsNullOrWhiteSpace(cssSelector) ? null : cssSelector.Trim();
        string? normalizedTargetUrl = string.IsNullOrWhiteSpace(targetUrl) ? null : targetUrl.Trim();

        bool hasSelectorParam = normalizedCssSelector is not null;
        bool hasTargetUrlParam = normalizedTargetUrl is not null;
        bool hasFrameParam = parsedFramePoint.HasValue || normalizedFrameId is not null || markId.HasValue;
        if ((hasSelectorParam && hasTargetUrlParam) ||
            ((hasSelectorParam || hasTargetUrlParam) && (hasFrameParam || hasElementRef)))
        {
            sw.Stop();
            return BuildActRejectionTuple(opId, wref, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                sw.Elapsed.TotalMilliseconds, "targetUrl、cssSelector、frameId/frameX/frameY/markId 与 elementRef 不可混用，请仅指定单一目标定位方式。", tier: initialTierHint);
        }

        int effectiveWheelY = wheelDelta ?? 0;
        int effectiveWheelX = wheelDeltaX ?? 0;

        string actionParametersHash = ActInputNormalizerAndRouter.ComputeActParametersHash(
            parsedAction,
            value,
            toggleState,
            scrollHorizontalPercent,
            scrollVerticalPercent,
            expect,
            normalizedAdapter,
            normalizedFrameId,
            frameX,
            frameY,
            normalizedTextMode,
            normalizedCssSelector,
            normalizedTargetUrl);
        string requestDigest = ActInputNormalizerAndRouter.ComputeActRequestDigest(
            wref,
            parsedElementRef,
            normalizedAdapter,
            normalizedFrameId,
            actionParametersHash);

        // 1. 原子预占 idempotencyKey（必须在消费 confirmToken 与进写锁前，防止并发双写或同键异参误复用）
        string? reservedIdempotencyKey = null;
        if (!string.IsNullOrWhiteSpace(idempotencyKey))
        {
            IdempotencyReserveOutcome reserveOutcome = _ledger.TryReserveIdempotencyKey(
                idempotencyKey,
                opId,
                requestDigest,
                out string? cachedJson,
                out string? existingOpId);

            if (reserveOutcome == IdempotencyReserveOutcome.CompletedHit && !string.IsNullOrWhiteSpace(cachedJson))
            {
                sw.Stop();
                _auditLogger.Log("act", null, wref.Value, parsedAction.ToString(), elementRef,
                    SanitizeNonPasswordAuditParam(value), false,
                    "IdempotentReplay", nameof(ErrorCode.None), sw.Elapsed.TotalMilliseconds,
                    $"keyLen={idempotencyKey.Trim().Length}");
                ActToolResponse? cachedDto = JsonSerializer.Deserialize<ActToolResponse>(cachedJson, CompactFormatter.JsonOptions);
                cachedDto ??= new ActToolResponse(
                    new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, existingOpId ?? opId, wref, 0, _supervisor.CurrentEpoch),
                    true, true, initialTierHint, GuardVerdict.Clean, null, null, null, null);
                return (CompactFormatter.FromSerializedJson(cachedJson), cachedDto);
            }

            if (reserveOutcome == IdempotencyReserveOutcome.ParameterMismatch)
            {
                sw.Stop();
                return BuildActRejectionTuple(opId, wref, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                    sw.Elapsed.TotalMilliseconds, $"idempotencyKey 与先前的操作 '{existingOpId}' 请求参数不一致，拒绝重放。", tier: initialTierHint);
            }

            if (reserveOutcome == IdempotencyReserveOutcome.InFlightDuplicate)
            {
                sw.Stop();
                string trackedOpId = existingOpId ?? opId;
                var inFlightEnvelope = new OperationEnvelope(
                    OperationStatus.UnknownOutcome,
                    ErrorCode.ERR_TARGET_HUNG,
                    trackedOpId,
                    wref,
                    0,
                    _supervisor.CurrentEpoch);
                var inFlightDto = new ActToolResponse(
                    Envelope: inFlightEnvelope,
                    Dispatched: true,
                    Confirmed: false,
                    Tier: initialTierHint,
                    Guard: GuardVerdict.Unobserved,
                    Postcondition: $"相同 idempotencyKey 的操作 '{trackedOpId}' 正在执行或处于未知结果状态，禁止重复派发。",
                    ConfirmToken: null,
                    GuardEvents: null,
                    Candidates: null);
                _auditLogger.Log("act", trackedOpId, wref.Value, parsedAction.ToString(), elementRef,
                    SanitizeNonPasswordAuditParam(value), false,
                    nameof(OperationStatus.UnknownOutcome), nameof(ErrorCode.ERR_TARGET_HUNG),
                    sw.Elapsed.TotalMilliseconds, "in_flight_idempotency_conflict");
                return (CompactFormatter.ToToolResult(inFlightDto), inFlightDto);
            }

            reservedIdempotencyKey = idempotencyKey.Trim();
        }

        int effectiveTimeoutMs = Math.Clamp(timeoutMs > 0 ? timeoutMs : DefaultActTimeoutMs, 1, 30_000);
        bool gateAcquired = false;
        bool committedOrReleasedKey = false;
        IDisposable? guardScope = null;
        bool scopeTransferred = false;

        try
        {
            try
            {
                gateAcquired = await _actExecutionGate.WaitAsync(effectiveTimeoutMs, ct).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                gateAcquired = false;
            }

            if (!gateAcquired)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, 0, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                    sw.Elapsed.TotalMilliseconds, $"等待全局写操作串行门超时 ({effectiveTimeoutMs}ms)，动作未派发。", tier: initialTierHint);
            }

            // 2. 在全局串行门内部校验两级熔断（防止排队期间被其他请求冻结而绕过；个人直通关闭熔断时放行）
            if (!_policy.IsGuardFreezeDisabled && !_circuitBreaker.IsToolAllowed("act", wref, out ErrorCode breakerError))
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, 0, parsedAction.ToString(), elementRef, value, false, breakerError,
                    sw.Elapsed.TotalMilliseconds, "写操作已被两级熔断器冻结（ERR_WRITES_FROZEN）。", tier: initialTierHint);
            }

            // 3. 实时窗口身份与 ReadWrite 授权检查
            if (!_registry.TryResolveAuthorized(wref, _policy, out WindowIdentity? identity, out AuthorizedWindowInfo? winInfo, out ErrorCode resolveErr) ||
                identity is null ||
                winInfo is null)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, 0, parsedAction.ToString(), elementRef, value, false, resolveErr,
                    sw.Elapsed.TotalMilliseconds, "目标窗口不存在或句柄已过期。", tier: initialTierHint);
            }

            if (winInfo.AuthorizedScope != AuthorizationScope.ReadWrite)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_NOT_AUTHORIZED,
                    sw.Elapsed.TotalMilliseconds, $"窗口作用域 '{winInfo.AuthorizedScope}' 不允许写操作。", tier: initialTierHint);
            }

            int currentWorkerEpoch = _supervisor.CurrentEpoch;
            int? activeWorkerPid = _supervisor.ActiveWorkerPid;
            ScreenRect? elementScreenBounds = null;
            ScreenPx? endScreenPoint = null;

            // 3.5 解析 SoM 视觉编号 (markId) -> 自动回填 frameX/frameY、elementRef 与目标标签
            if (markId.HasValue)
            {
                FrameCacheMissReason markMiss = FrameCacheMissReason.NotFound;
                if (string.IsNullOrWhiteSpace(normalizedFrameId) || currentWorkerEpoch <= 0 ||
                    !_frameCache.TryGet(wref, normalizedFrameId, identity.Generation, currentWorkerEpoch, out CachedObservedFrame? markFrame, out markMiss) ||
                    markFrame is null)
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_FRAME_STALE,
                        sw.Elapsed.TotalMilliseconds, $"使用 markId 必须提供有效且未过期的 observe(mode=\"som\") frameId ({(string.IsNullOrWhiteSpace(normalizedFrameId) ? "missing" : markMiss.ToString())})。",
                        tier: initialTierHint);
                }

                if (markFrame.SomMarks is null || !markFrame.SomMarks.TryGetValue(markId.Value, out SomMarkEntry? resolvedMark))
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_STALE_TARGET,
                        sw.Elapsed.TotalMilliseconds, $"捕获帧 '{normalizedFrameId}' 中不存在 SoM 编号 [{markId.Value}]，请检查 marks 清单或重新 observe(mode=\"som\")。",
                        tier: initialTierHint);
                }

                overrideTargetLabel ??= resolvedMark.Label;
                elementScreenBounds ??= resolvedMark.ScreenBounds;
                if (!parsedFramePoint.HasValue)
                {
                    parsedFramePoint = resolvedMark.FrameCenter;
                    hasFrameParam = true;
                }

                bool preferUiaFromMark =
                    resolvedMark.ElementRef.HasValue &&
                    !hasElementRef &&
                    !ActInputNormalizerAndRouter.IsExtendedMouseAction(parsedAction) &&
                    parsedAction != ActionKind.PressKey &&
                    !string.Equals(normalizedAdapter, "direct", StringComparison.Ordinal) &&
                    !string.Equals(normalizedDeliveryMode, "foreground", StringComparison.Ordinal);
                if (preferUiaFromMark)
                {
                    parsedElementRef = resolvedMark.ElementRef!.Value;
                    hasElementRef = true;
                    elementRef = parsedElementRef.ToString();
                }
            }

            // 3.6 若调用方传入的是缩放图坐标 (coordSpace="image")，按帧缓存中的 ImageScale 精确还原到原始 FramePx
            if (string.Equals(normalizedCoordSpace, "image", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(normalizedFrameId) &&
                currentWorkerEpoch > 0 &&
                _frameCache.TryGet(wref, normalizedFrameId, identity.Generation, currentWorkerEpoch, out CachedObservedFrame? scaleFrame, out _) &&
                scaleFrame is not null &&
                scaleFrame.ImageScale > 0 &&
                Math.Abs(scaleFrame.ImageScale - 1.0) > 1e-6)
            {
                if (frameX.HasValue && !markId.HasValue)
                {
                    int origX = Math.Clamp((int)Math.Round(frameX.Value / scaleFrame.ImageScale, MidpointRounding.AwayFromZero), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Width - 1));
                    int origY = Math.Clamp((int)Math.Round(frameY!.Value / scaleFrame.ImageScale, MidpointRounding.AwayFromZero), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Height - 1));
                    parsedFramePoint = new FramePx(origX, origY);
                }

                if (toFrameX.HasValue)
                {
                    int origEndX = Math.Clamp((int)Math.Round(toFrameX.Value / scaleFrame.ImageScale, MidpointRounding.AwayFromZero), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Width - 1));
                    int origEndY = Math.Clamp((int)Math.Round(toFrameY!.Value / scaleFrame.ImageScale, MidpointRounding.AwayFromZero), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Height - 1));
                    parsedEndFramePoint = new FramePx(origEndX, origEndY);
                }
            }

            // 4. 路由决策（Tier1-UIA / Tier2-Win32Msg / Tier3-ChromiumCDP / Tier4-DirectFallback）
            bool canBackgroundMouse = !winInfo.IsManagedBrowser &&
                                      hasFrameParam &&
                                      parsedFramePoint.HasValue &&
                                      (winInfo.AllowBackgroundClick || winInfo.Framework == WindowFramework.Win32Raw);
            string routeTier = ActInputNormalizerAndRouter.ResolveActTier(
                normalizedAdapter,
                normalizedDeliveryMode,
                parsedAction,
                winInfo.IsManagedBrowser,
                hasElementRef,
                canBackgroundMouse,
                _policy.IsFocusFallbackAllowed);
            bool cdpRequestedExplicitly = string.Equals(normalizedAdapter, "cdp", StringComparison.Ordinal) ||
                                          normalizedCssSelector is not null ||
                                          normalizedTargetUrl is not null;

            if (cdpRequestedExplicitly && !winInfo.IsManagedBrowser)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_NOT_AUTHORIZED,
                    sw.Elapsed.TotalMilliseconds, "非托管浏览器或普通桌面窗口禁止进入 Chromium CDP 通道（仅 launch_managed 创建的受管会话允许）。",
                    tier: ExecutionTiers.Tier3ChromiumCdp);
            }

            if (winInfo.IsManagedBrowser && !string.Equals(routeTier, ExecutionTiers.Tier3ChromiumCdp, StringComparison.Ordinal))
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    sw.Elapsed.TotalMilliseconds, $"受管浏览器会话必须通过 Tier3-ChromiumCDP 执行，严禁退回 {routeTier}。",
                    tier: routeTier);
            }

            if (string.Equals(routeTier, ExecutionTiers.Tier3ChromiumCdp, StringComparison.Ordinal))
            {
                if (!winInfo.IsManagedBrowser ||
                    !_managedBrowserRegistry.TryResolveSessionForWindow(identity, out ManagedBrowserRecord? managedRecord) ||
                    managedRecord is null)
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_NOT_AUTHORIZED,
                        sw.Elapsed.TotalMilliseconds, "目标窗口未绑定活跃的托管浏览器会话，拒绝通过 Tier3-ChromiumCDP 执行。",
                        tier: ExecutionTiers.Tier3ChromiumCdp);
                }

                return await ExecuteActTier3ChromiumCdpAsync(
                    opId,
                    wref,
                    identity,
                    winInfo,
                    managedRecord,
                    parsedAction,
                    elementRef,
                    value,
                    expect,
                    confirmToken,
                    normalizedFrameId,
                    parsedFramePoint,
                    normalizedTextMode,
                    normalizedCssSelector,
                    normalizedTargetUrl,
                    actionParametersHash,
                    requestDigest,
                    reservedIdempotencyKey,
                    effectiveTimeoutMs,
                    sw,
                    state => committedOrReleasedKey = state,
                    scope => guardScope = scope,
                    transferred => scopeTransferred = transferred,
                    ct).ConfigureAwait(false);
            }

            // V4.1: 在 deliveryMode="auto" + allowFocusFallback 下，若目标缓存帧为 UntrustedOccluded（如被遮挡 CEF/Electron 窗口），
            // 直接升级路由为毫秒级 Tier4-DirectFallback，避免后台拒绝后再浪费一轮 LLM 重试。
            if (string.Equals(routeTier, ExecutionTiers.Tier2Win32Msg, StringComparison.Ordinal) &&
                normalizedAdapter is null &&
                string.Equals(normalizedDeliveryMode, "auto", StringComparison.Ordinal) &&
                _policy.IsFocusFallbackAllowed &&
                !winInfo.IsManagedBrowser &&
                !hasElementRef &&
                hasFrameParam &&
                !string.IsNullOrWhiteSpace(normalizedFrameId) &&
                currentWorkerEpoch > 0 &&
                _frameCache.TryGet(wref, normalizedFrameId, identity.Generation, currentWorkerEpoch, out CachedObservedFrame? probeOccludedFrame, out _) &&
                probeOccludedFrame is { Trust: FrameTrust.UntrustedOccluded })
            {
                routeTier = ExecutionTiers.Tier4DirectFallback;
            }

            bool isWin32MsgRoute = string.Equals(routeTier, ExecutionTiers.Tier2Win32Msg, StringComparison.Ordinal);
            bool isDirectRoute = string.Equals(routeTier, ExecutionTiers.Tier4DirectFallback, StringComparison.Ordinal);
            bool isExtendedBackgroundClick = false;
            bool allowWorkerFocusFallback = _policy.IsFocusFallbackAllowed &&
                                            !string.Equals(normalizedDeliveryMode, "background", StringComparison.Ordinal);

            if (isDirectRoute && !allowWorkerFocusFallback)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                string bgReason = string.Equals(normalizedDeliveryMode, "background", StringComparison.Ordinal)
                    ? $"deliveryMode=\"background\" 严格禁止切换焦点，动作 '{parsedAction}' 当前无法纯后台执行（background_unavailable）。"
                    : $"动作 '{parsedAction}' 或 direct 通道需要策略开启 allowFocusFallback 或 mode=permissive。";
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    sw.Elapsed.TotalMilliseconds, bgReason,
                    tier: ExecutionTiers.Tier4DirectFallback);
            }

            if (!isWin32MsgRoute && !isDirectRoute && parsedAction == ActionKind.Click)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    sw.Elapsed.TotalMilliseconds, "Click 坐标动作不支持 Tier1-UIA 通道，请使用 Tier2-Win32Msg 或托管浏览器 Tier3-ChromiumCDP。",
                    tier: ExecutionTiers.Tier1Uia);
            }

            if (isWin32MsgRoute)
            {
                // 框架预检必须在帧校验之前执行，保证未授权后台点击的非 Win32Raw 窗口明确返回 ERR_UNSUPPORTED_BACKGROUND。
                if (winInfo.Framework != WindowFramework.Win32Raw)
                {
                    if (!winInfo.AllowBackgroundClick || !ActInputNormalizerAndRouter.IsExtendedMouseAction(parsedAction) || winInfo.IsManagedBrowser)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                            sw.Elapsed.TotalMilliseconds, $"Tier2-Win32Msg 仅支持标准 Win32Raw（EDIT/BUTTON）窗口，已拒绝框架 {winInfo.Framework}（策略未开启 allowBackgroundClick 或动作不受支持）。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    isExtendedBackgroundClick = true;
                }
                else if (parsedAction is ActionKind.Click or ActionKind.Invoke or ActionKind.SetText)
                {
                    // 标准 Win32Raw 走原严格路径（EDIT/BUTTON 白名单）
                }
                else if (ActInputNormalizerAndRouter.IsExtendedMouseAction(parsedAction))
                {
                    isExtendedBackgroundClick = true;
                }
                else
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                        sw.Elapsed.TotalMilliseconds, $"Tier2-Win32Msg 不支持动作 '{parsedAction}'。",
                        tier: ExecutionTiers.Tier2Win32Msg);
                }
            }

            CachedObservedFrame? cachedFrame = null;
            ScreenPx? clickScreenPoint = null;
            WindowIdentityResolver.Win32ChildControlInfo? expectedWin32Control = null;
            string controlType;
            string targetLabel;
            string targetFingerprintHash;
            string controlSignature;
            ElementRef confirmElementRef;

            if (isDirectRoute)
            {
                if (hasFrameParam)
                {
                    if (!parsedFramePoint.HasValue)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                            sw.Elapsed.TotalMilliseconds, "直达坐标动作必须成对提供 frameX 与 frameY（或提供 markId）。", tier: routeTier);
                    }

                    if (!TryValidateCachedFrameForAct(
                            wref,
                            identity,
                            normalizedFrameId,
                            parsedFramePoint.Value,
                            out cachedFrame,
                            out ScreenPx resolvedDirectPt,
                            out ErrorCode frameErr,
                            out string frameDetail,
                            allowOccludedForDirect: true) ||
                        cachedFrame is null)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, frameErr,
                            sw.Elapsed.TotalMilliseconds, frameDetail, tier: routeTier);
                    }

                    if (_snapshotCache.IsPointInsideCachedPasswordElement(wref, identity.Generation, currentWorkerEpoch, resolvedDirectPt))
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                            sw.Elapsed.TotalMilliseconds, "目标坐标落于密码控件（IsPassword=true）范围内，已被安全策略无条件阻断。", tier: routeTier);
                    }

                    if (parsedAction == ActionKind.Drag)
                    {
                        if (!parsedEndFramePoint.HasValue)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                                sw.Elapsed.TotalMilliseconds, "Drag 动作必须成对提供终点坐标 toFrameX 与 toFrameY。", tier: routeTier);
                        }

                        ScreenPx resolvedDirectEnd = CoordinateConverter.FrameToScreen(parsedEndFramePoint.Value, cachedFrame.Geometry);
                        if (_snapshotCache.IsPointInsideCachedPasswordElement(wref, identity.Generation, currentWorkerEpoch, resolvedDirectEnd))
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                                sw.Elapsed.TotalMilliseconds, "拖拽终点落于密码控件（IsPassword=true）范围内，已被安全策略无条件阻断。", tier: routeTier);
                        }

                        endScreenPoint = resolvedDirectEnd;
                    }

                    clickScreenPoint = resolvedDirectPt;
                    controlType = "Canvas";
                    targetLabel = ResolveLandingCoordinateLabel(
                        wref,
                        identity,
                        currentWorkerEpoch,
                        cachedFrame,
                        parsedFramePoint.Value,
                        resolvedDirectPt,
                        overrideTargetLabel);
                    confirmElementRef = default;
                    controlSignature = ActInputNormalizerAndRouter.BuildControlSignature(null, null, winInfo.Framework, controlType);
                    targetFingerprintHash = ActInputNormalizerAndRouter.ComputeSha256Hex($"{identity.Generation}|direct|{resolvedDirectPt.X},{resolvedDirectPt.Y}|{parsedAction}");
                }
                else if (hasElementRef)
                {
                    if (activeWorkerPid is null || currentWorkerEpoch <= 0 ||
                        !_snapshotCache.TryGet(wref, identity.Generation, parsedElementRef, out ObservedElement? directEl, out _, expectedWorkerEpoch: currentWorkerEpoch, out _) ||
                        directEl is null)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_STALE_TARGET,
                            sw.Elapsed.TotalMilliseconds, $"控件引用 '{parsedElementRef}' 不在当前有效快照中，请重新 observe。", tier: routeTier);
                    }

                    if (directEl.IsPassword)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                            sw.Elapsed.TotalMilliseconds, "密码输入控件（IsPassword=true）已被安全策略无条件阻断。", tier: routeTier);
                    }

                    elementScreenBounds = directEl.Fingerprint.Bounds;
                    controlType = ActInputNormalizerAndRouter.NormalizeControlType(directEl.Fingerprint.ControlType);
                    targetLabel = !string.IsNullOrWhiteSpace(directEl.Fingerprint.Name)
                        ? directEl.Fingerprint.Name
                        : (directEl.Fingerprint.AutomationId ?? overrideTargetLabel ?? string.Empty);
                    confirmElementRef = parsedElementRef;
                    controlSignature = ActInputNormalizerAndRouter.BuildControlSignature(directEl, null, winInfo.Framework, controlType);
                    targetFingerprintHash = ActInputNormalizerAndRouter.ComputeElementFingerprintHash(directEl.Fingerprint);
                }
                else
                {
                    if (parsedAction is not (ActionKind.SetText or ActionKind.PressKey or ActionKind.ScrollWheel))
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                            sw.Elapsed.TotalMilliseconds, $"直达动作 '{parsedAction}' 需要提供 elementRef、markId 或 frameId+frameX+frameY；仅 SetText / PressKey / ScrollWheel 可直接向窗口投递。", tier: routeTier);
                    }

                    controlType = "Window";
                    targetLabel = overrideTargetLabel ?? winInfo.ExeName;
                    confirmElementRef = default;
                    controlSignature = $"direct:{winInfo.Framework}:{parsedAction}";
                    targetFingerprintHash = ActInputNormalizerAndRouter.ComputeSha256Hex($"{identity.Generation}|direct-win|{parsedAction}|{targetLabel}");
                }
            }
            else if (isWin32MsgRoute && !hasElementRef)
            {
                if (!ActInputNormalizerAndRouter.IsExtendedMouseAction(parsedAction))
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                        sw.Elapsed.TotalMilliseconds, $"Tier2-Win32Msg 动作 '{parsedAction}' 必须提供有效的 elementRef。",
                        tier: ExecutionTiers.Tier2Win32Msg);
                }

                if (!parsedFramePoint.HasValue)
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                        sw.Elapsed.TotalMilliseconds, $"坐标动作 '{parsedAction}' 必须成对提供 frameX 与 frameY（或提供 markId）。",
                        tier: ExecutionTiers.Tier2Win32Msg);
                }

                if (!TryValidateCachedFrameForAct(
                        wref,
                        identity,
                        normalizedFrameId,
                        parsedFramePoint.Value,
                        out cachedFrame,
                        out ScreenPx resolvedScreenPoint,
                        out ErrorCode frameErr,
                        out string frameDetail) ||
                    cachedFrame is null)
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, frameErr,
                        sw.Elapsed.TotalMilliseconds, frameDetail,
                        tier: ExecutionTiers.Tier2Win32Msg);
                }

                if (parsedAction == ActionKind.Drag)
                {
                    if (!parsedEndFramePoint.HasValue)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                            sw.Elapsed.TotalMilliseconds, "Drag 动作必须成对提供终点坐标 toFrameX 与 toFrameY。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    ScreenPx resolvedBgEnd = CoordinateConverter.FrameToScreen(parsedEndFramePoint.Value, cachedFrame.Geometry);
                    if (_snapshotCache.IsPointInsideCachedPasswordElement(wref, identity.Generation, currentWorkerEpoch, resolvedBgEnd))
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                            sw.Elapsed.TotalMilliseconds, "拖拽终点落于密码控件（IsPassword=true）范围内，已被安全策略无条件阻断。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    endScreenPoint = resolvedBgEnd;
                }

                clickScreenPoint = resolvedScreenPoint;

                if (isExtendedBackgroundClick)
                {
                    if (_snapshotCache.IsPointInsideCachedPasswordElement(wref, identity.Generation, currentWorkerEpoch, resolvedScreenPoint))
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                            sw.Elapsed.TotalMilliseconds, "目标坐标落于密码控件（IsPassword=true）范围内，已被安全策略无条件阻断。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    WindowIdentityResolver.Win32ChildControlInfo? extChildInfo =
                        WindowIdentityResolver.FindDeepestVisibleSameProcessChildAtScreenPoint(identity.Hwnd, resolvedScreenPoint);
                    if (extChildInfo is null)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                            sw.Elapsed.TotalMilliseconds, $"屏幕坐标 ({resolvedScreenPoint.X},{resolvedScreenPoint.Y}) 未命中目标窗口可见同进程客户区。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    if (extChildInfo.IsPasswordStyle)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                            sw.Elapsed.TotalMilliseconds, "目标区域命中密码控件（ES_PASSWORD），已被安全策略无条件阻断。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    if (!extChildInfo.IsEnabled)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_ELEMENT_DISABLED,
                            sw.Elapsed.TotalMilliseconds, $"目标窗口或控件 '{extChildInfo.ClassName}' 当前处于禁用状态。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    controlType = "Canvas";
                    targetLabel = ResolveLandingCoordinateLabel(
                        wref,
                        identity,
                        currentWorkerEpoch,
                        cachedFrame,
                        parsedFramePoint.Value,
                        resolvedScreenPoint,
                        overrideTargetLabel,
                        extChildInfo.Text);
                    confirmElementRef = default;
                    controlSignature = ActInputNormalizerAndRouter.BuildControlSignature(null, null, winInfo.Framework, controlType);
                    targetFingerprintHash = ActInputNormalizerAndRouter.ComputeSha256Hex($"{identity.Generation}|ext|{extChildInfo.Hwnd}|{winInfo.Framework}|{targetLabel}");
                }
                else
                {
                    WindowIdentityResolver.Win32ChildControlInfo? childInfo =
                        WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(identity.Hwnd, resolvedScreenPoint);
                    if (childInfo is null)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                            sw.Elapsed.TotalMilliseconds, $"屏幕坐标 ({resolvedScreenPoint.X},{resolvedScreenPoint.Y}) 未命中标准 Win32 EDIT/BUTTON 控件。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    if (childInfo.IsPasswordStyle)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                            sw.Elapsed.TotalMilliseconds, "目标区域命中密码框（ES_PASSWORD），已被安全策略无条件阻断。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    if (!childInfo.IsEnabled)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_ELEMENT_DISABLED,
                            sw.Elapsed.TotalMilliseconds, $"目标 Win32 控件 '{childInfo.ClassName}' 或其父容器当前处于禁用状态。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    expectedWin32Control = childInfo;
                    controlType = string.Equals(childInfo.ClassName, "EDIT", StringComparison.OrdinalIgnoreCase)
                        ? "Edit"
                        : "Button";
                    targetLabel = !string.IsNullOrWhiteSpace(childInfo.Text)
                        ? childInfo.Text
                        : (overrideTargetLabel ?? string.Empty);
                    confirmElementRef = default;
                    controlSignature = ActInputNormalizerAndRouter.BuildControlSignature(null, childInfo, winInfo.Framework, controlType);
                    targetFingerprintHash = ActInputNormalizerAndRouter.ComputeSha256Hex($"{identity.Generation}|hwnd={childInfo.Hwnd}|{childInfo.ClassName}|{targetLabel}");
                }
            }
            else
            {
                if (!hasElementRef)
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                        sw.Elapsed.TotalMilliseconds, $"动作 '{parsedAction}' 需要有效的 elementRef。",
                        tier: routeTier);
                }

                // 快照元素缓存存在性、Generation 与当前活跃 WorkerEpoch 严格校验
                if (activeWorkerPid is null || currentWorkerEpoch <= 0)
                {
                    sw.Stop();
                    _snapshotCache.Invalidate(wref);
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_STALE_TARGET,
                        sw.Elapsed.TotalMilliseconds, "Worker 已回收或尚未建立当前会话，旧元素引用已失效，请重新 observe。",
                        tier: routeTier);
                }

                if (!_snapshotCache.TryGet(
                        wref,
                        identity.Generation,
                        parsedElementRef,
                        out ObservedElement? observedElement,
                        out _,
                        expectedWorkerEpoch: currentWorkerEpoch,
                        out int snapshotWorkerEpoch) ||
                    observedElement is null)
                {
                    sw.Stop();
                    if (snapshotWorkerEpoch > 0 && snapshotWorkerEpoch != currentWorkerEpoch)
                    {
                        _snapshotCache.InvalidateOlderEpochs(currentWorkerEpoch);
                    }

                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_STALE_TARGET,
                        sw.Elapsed.TotalMilliseconds, $"控件引用 '{parsedElementRef}' 不在当前有效快照中、窗口已变更或 Worker 已换代。",
                        tier: routeTier);
                }

                // 密码控件无条件阻断
                if (observedElement.IsPassword)
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                        sw.Elapsed.TotalMilliseconds, "密码输入控件（IsPassword=true）已被安全策略无条件阻断。",
                        tier: routeTier);
                }

                elementScreenBounds = observedElement.Fingerprint.Bounds;
                controlType = ActInputNormalizerAndRouter.NormalizeControlType(observedElement.Fingerprint.ControlType);
                targetLabel = !string.IsNullOrWhiteSpace(observedElement.Fingerprint.Name)
                    ? observedElement.Fingerprint.Name
                    : !string.IsNullOrWhiteSpace(observedElement.Fingerprint.AutomationId)
                        ? observedElement.Fingerprint.AutomationId
                        : (overrideTargetLabel ?? string.Empty);
                targetFingerprintHash = ActInputNormalizerAndRouter.ComputeElementFingerprintHash(observedElement.Fingerprint);
                confirmElementRef = parsedElementRef;

                // 若 Win32Msg Click 同时附带 frameId + frameX/Y，确保帧有效并计算坐标
                if (isWin32MsgRoute && parsedAction == ActionKind.Click)
                {
                    if (!parsedFramePoint.HasValue)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_INVALID_ARGUMENT,
                            sw.Elapsed.TotalMilliseconds, "Click 动作必须成对提供 frameX 与 frameY。",
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    if (!TryValidateCachedFrameForAct(
                            wref,
                            identity,
                            normalizedFrameId,
                            parsedFramePoint.Value,
                            out cachedFrame,
                            out ScreenPx resolvedClickPt,
                            out ErrorCode frameErr,
                            out string frameDetail) ||
                        cachedFrame is null)
                    {
                        sw.Stop();
                        ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                        return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, frameErr,
                            sw.Elapsed.TotalMilliseconds, frameDetail,
                            tier: ExecutionTiers.Tier2Win32Msg);
                    }

                    clickScreenPoint = resolvedClickPt;

                    if (isExtendedBackgroundClick)
                    {
                        if (_snapshotCache.IsPointInsideCachedPasswordElement(wref, identity.Generation, currentWorkerEpoch, resolvedClickPt))
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                                sw.Elapsed.TotalMilliseconds, "目标坐标落于密码控件（IsPassword=true）范围内，已被安全策略无条件阻断。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        WindowIdentityResolver.Win32ChildControlInfo? extChild =
                            WindowIdentityResolver.FindDeepestVisibleSameProcessChildAtScreenPoint(identity.Hwnd, resolvedClickPt);
                        if (extChild is null)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                                sw.Elapsed.TotalMilliseconds, "elementRef + Click 命中点不在目标窗口可见同进程客户区内。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        if (extChild.IsPasswordStyle)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                                sw.Elapsed.TotalMilliseconds, "目标区域命中密码控件（ES_PASSWORD），已被安全策略无条件阻断。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        if (!extChild.IsEnabled)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_ELEMENT_DISABLED,
                                sw.Elapsed.TotalMilliseconds, $"目标控件 '{extChild.ClassName}' 当前处于禁用状态。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }
                    }
                    else
                    {
                        WindowIdentityResolver.Win32ChildControlInfo? childInfo =
                            WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(identity.Hwnd, resolvedClickPt);
                        if (childInfo is null)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                                sw.Elapsed.TotalMilliseconds, "elementRef + Click 命中点在最新 Z-order 中不存在或已被同窗口其他控件遮挡。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        if (childInfo.IsPasswordStyle)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, isSensitivePassword: true, ErrorCode.ERR_SENSITIVE_TARGET,
                                sw.Elapsed.TotalMilliseconds, "目标区域命中密码框（ES_PASSWORD），已被安全策略无条件阻断。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        if (!childInfo.IsEnabled)
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_ELEMENT_DISABLED,
                                sw.Elapsed.TotalMilliseconds, $"目标 Win32 控件 '{childInfo.ClassName}' 或其父容器当前处于禁用状态。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        string mappedChildType = string.Equals(childInfo.ClassName, "EDIT", StringComparison.OrdinalIgnoreCase)
                            ? "Edit"
                            : "Button";
                        if ((string.Equals(controlType, "Edit", StringComparison.OrdinalIgnoreCase) ||
                             string.Equals(controlType, "Button", StringComparison.OrdinalIgnoreCase)) &&
                            !string.Equals(controlType, mappedChildType, StringComparison.OrdinalIgnoreCase))
                        {
                            sw.Stop();
                            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                            return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_STALE_TARGET,
                                sw.Elapsed.TotalMilliseconds, $"elementRef 类型 '{controlType}' 与坐标实时命中的 Z-order 控件类型 '{mappedChildType}' 不一致。",
                                tier: ExecutionTiers.Tier2Win32Msg);
                        }

                        expectedWin32Control = childInfo;
                    }
                }

                controlSignature = ActInputNormalizerAndRouter.BuildControlSignature(observedElement, expectedWin32Control, winInfo.Framework, controlType);
            }

            // 6. 能力准入矩阵 + 动态学习黑名单校验
            var admissionKey = new AdmissionKey(
                winInfo.Framework,
                controlType,
                parsedAction,
                winInfo.State,
                winInfo.ExeName,
                winInfo.ExeVersion,
                ControlSignature: controlSignature);

            AdmissionState admissionState = CheckEffectiveAdmissionState(
                admissionKey,
                routeTier,
                parsedAction,
                winInfo.IsManagedBrowser,
                winInfo.AllowBackgroundClick);
            if (admissionState == AdmissionState.Rejected)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    sw.Elapsed.TotalMilliseconds, $"组合 ({winInfo.Framework}/{controlType}/{parsedAction}/{winInfo.State}) 在准入表或学习库中被标为不支持安全后台执行。",
                    tier: routeTier);
            }

            if (admissionState == AdmissionState.Unverified && !winInfo.AllowUnverified)
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_UNVERIFIED_COMBINATION,
                    sw.Elapsed.TotalMilliseconds, $"组合 ({winInfo.Framework}/{controlType}/{parsedAction}/{winInfo.State}) 尚未验证且策略未开启 allowUnverified。",
                    tier: routeTier);
            }

            // 7. 高危不可逆动作两步一次性强绑定令牌确认
            int tokenEpoch = currentWorkerEpoch > 0 ? currentWorkerEpoch : 0;
            if (_policy.RequiresConfirmation(targetLabel, winInfo.ConfirmKeywords))
            {
                if (string.IsNullOrWhiteSpace(confirmToken))
                {
                    string issuedToken = _confirmTokens.IssueToken(
                        wref,
                        confirmElementRef,
                        parsedAction,
                        targetLabel,
                        identity.Generation,
                        tokenEpoch,
                        targetFingerprintHash,
                        actionParametersHash);
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_CONFIRMATION_REQUIRED,
                        sw.Elapsed.TotalMilliseconds, $"目标 '{targetLabel}' 命中高危确认关键词，请携带返回的 confirmToken 重新确认执行。", issuedToken, tier: routeTier);
                }

                if (!_confirmTokens.TryConsumeToken(
                        confirmToken,
                        wref,
                        confirmElementRef,
                        parsedAction,
                        targetLabel,
                        identity.Generation,
                        tokenEpoch,
                        targetFingerprintHash,
                        actionParametersHash,
                        out string? tokenErr,
                        allowCrossSnapshotFingerprintMatch: allowCrossSnapshotConfirmMatch))
                {
                    sw.Stop();
                    ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                    return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, ErrorCode.ERR_CONFIRMATION_REQUIRED,
                        sw.Elapsed.TotalMilliseconds, tokenErr ?? "确认令牌无效或已过期。", tier: routeTier);
                }
            }

            // 8. 派发前再次复核熔断器并建账 + 启动 Guard 观测
            if (!_policy.IsGuardFreezeDisabled && !_circuitBreaker.IsToolAllowed("act", wref, out ErrorCode preDispatchBreakerErr))
            {
                sw.Stop();
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                return BuildActRejectionTuple(opId, wref, identity.Generation, parsedAction.ToString(), elementRef, value, false, preDispatchBreakerErr,
                    sw.Elapsed.TotalMilliseconds, "写操作在派发前已被两级熔断器冻结（ERR_WRITES_FROZEN）。", tier: routeTier);
            }

            string? preActionBaselineHash = null;
            if (verifyVisualDelta && winInfo.AllowCapture && !winInfo.IsManagedBrowser)
            {
                preActionBaselineHash = await CaptureBaselineFrameHashAsync(wref, identity, winInfo, ct).ConfigureAwait(false);
            }

            int dispatchEpoch = currentWorkerEpoch;
            var initialEnvelope = new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, opId, wref, identity.Generation, dispatchEpoch);
            _ledger.Create(opId, initialEnvelope, _circuitBreaker.IsGlobalFrozen);
            _ledger.MarkAdmitted(opId, initialEnvelope, _circuitBreaker.IsGlobalFrozen);

            HashSet<long> preExistingProcessHwnds = WindowIdentityResolver.EnumerateProcessTopLevelHwnds(identity.Pid, identity.ContentPid);
            guardScope = _guardMonitor.BeginObservation(opId, identity);
            _ledger.MarkDispatched(opId, dispatchEpoch, _circuitBreaker.IsGlobalFrozen);
            if (reservedIdempotencyKey is not null)
            {
                _ledger.MarkIdempotencyDispatched(reservedIdempotencyKey, opId, requestDigest);
            }

            var ipcPayload = new ExecuteActionPayload(
                identity,
                parsedElementRef,
                parsedAction,
                value,
                toggleState,
                scrollHorizontalPercent,
                scrollVerticalPercent,
                expect,
                FrameId: cachedFrame?.Geometry.FrameId,
                GeometryVersion: cachedFrame?.Geometry.GeometryVersion,
                FrameGeometry: cachedFrame?.Geometry,
                FramePoint: parsedFramePoint,
                ScreenPoint: clickScreenPoint,
                AdapterHint: isDirectRoute ? "direct" : (isWin32MsgRoute ? "win32msg" : null),
                DeclaredFramework: winInfo.Framework,
                TextMode: normalizedTextMode,
                ExpectedControlHwnd: expectedWin32Control?.Hwnd ?? 0,
                ExpectedControlClass: expectedWin32Control?.ClassName,
                ExpectedControlLabel: expectedWin32Control?.Text,
                AllowBackgroundClick: isExtendedBackgroundClick,
                AllowFocusFallback: allowWorkerFocusFallback,
                RestoreFocus: true,
                ElementScreenBounds: elementScreenBounds,
                DeliveryMode: normalizedDeliveryMode,
                EndFramePoint: parsedEndFramePoint,
                EndScreenPoint: endScreenPoint,
                WheelDeltaY: effectiveWheelY,
                WheelDeltaX: effectiveWheelX,
                DragSteps: Math.Clamp(dragSteps, 2, 60),
                DragDurationMs: Math.Clamp(dragDurationMs, 0, 2000));

            string payloadJson = FrameCodec.SerializePayload(ipcPayload, PhantomWinJsonContext.Default.ExecuteActionPayload);
            WorkerCallResult callResult;
            try
            {
                callResult = await _supervisor.SendRequestAsync(
                    IpcMethod.ExecuteAction,
                    opId,
                    payloadJson,
                    writeLockTarget: identity,
                    timeoutMs: effectiveTimeoutMs,
                    ct: ct,
                    expectedWorkerEpoch: dispatchEpoch).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
                OperationEnvelope cancelEnv = new(OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED, opId, wref, identity.Generation, dispatchEpoch);
                _ledger.Complete(opId, LedgerState.Failed, cancelEnv, dispatched: false, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
                throw;
            }

            (CallToolResult finalizedResult, ActToolResponse finalizedDto) = await FinalizeDispatchedActAsync(
                callResult,
                opId,
                wref,
                identity,
                parsedAction,
                elementRef,
                value,
                admissionKey,
                routeTier,
                dispatchEpoch,
                requestDigest,
                reservedIdempotencyKey,
                guardScope,
                sw,
                preExistingProcessHwnds,
                invalidateFramesOnEpochTimeout: cachedFrame is not null || ActInputNormalizerAndRouter.IsExtendedMouseAction(parsedAction),
                state => committedOrReleasedKey = state,
                transferred => scopeTransferred = transferred).ConfigureAwait(false);

            bool needPostVisual = (verifyVisualDelta || !string.Equals(normalizedAfterImageMode, "none", StringComparison.Ordinal)) &&
                                  winInfo.AllowCapture &&
                                  !winInfo.IsManagedBrowser &&
                                  finalizedDto.Dispatched;
            if (needPostVisual)
            {
                (VisualDeltaReport? postDelta, byte[]? afterPngBytes) = await CapturePostActionVisualAsync(
                    wref,
                    identity,
                    winInfo,
                    preActionBaselineHash,
                    normalizedAfterImageMode,
                    parsedFramePoint,
                    ct).ConfigureAwait(false);

                if (postDelta is not null || afterPngBytes is { Length: > 0 })
                {
                    ActToolResponse enriched = finalizedDto with
                    {
                        VisualDelta = postDelta,
                        AfterImageAttached = afterPngBytes is { Length: > 0 } ? true : null
                    };
                    return (CompactFormatter.ToToolResultWithImage(enriched, afterPngBytes), enriched);
                }
            }

            return (finalizedResult, finalizedDto);
        }
        finally
        {
            if (!committedOrReleasedKey && reservedIdempotencyKey is not null)
            {
                try
                {
                    _ledger.ReleaseIdempotencyReservation(reservedIdempotencyKey, opId);
                }
                catch
                {
                }
            }

            if (!scopeTransferred && guardScope is not null)
            {
                try
                {
                    guardScope.Dispose();
                }
                catch
                {
                }
            }

            if (gateAcquired)
            {
                _actExecutionGate.Release();
            }
        }
    }
}
