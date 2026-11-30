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
    private async Task<FlowStepOutcome> ExecuteFlowFindAndActStepAsync(
        int stepIndex,
        FlowStepSpec step,
        WindowRef activeRef,
        int stepTimeoutMs,
        string? availableConfirmToken,
        CancellationToken ct)
    {
        if (!ActInputNormalizerAndRouter.TryParseEnumStrict(step.Action, out ActionKind stepAction))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                $"步骤 {stepIndex} 的 action '{step.Action}' 无效。");
        }

        string locateBy = string.IsNullOrWhiteSpace(step.LocateBy)
            ? "auto"
            : step.LocateBy.Trim().ToLowerInvariant();
        if (locateBy is not ("auto" or "uia" or "ocr"))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                $"步骤 {stepIndex} 的 locateBy '{step.LocateBy}' 无效，合法值为 auto / uia / ocr。");
        }

        if (string.IsNullOrWhiteSpace(step.Query) &&
            string.IsNullOrWhiteSpace(step.AutomationId) &&
            string.IsNullOrWhiteSpace(step.ControlType))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                $"步骤 {stepIndex} 的 find_and_act 必须至少提供 query、automationId 或 controlType 之一。");
        }

        if (!_policy.IsGuardFreezeDisabled && !_circuitBreaker.IsToolAllowed("act", activeRef, out ErrorCode breakerErr))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, breakerErr,
                "写操作已被两级熔断器冻结（ERR_WRITES_FROZEN）。");
        }

        if (!_registry.TryResolveAuthorized(activeRef, _policy, out _, out AuthorizedWindowInfo? winInfo, out ErrorCode resolveErr) ||
            winInfo is null)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, resolveErr,
                $"步骤 {stepIndex} 目标窗口 '{activeRef}' 已失效。");
        }

        if (winInfo.AuthorizedScope != AuthorizationScope.ReadWrite)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                $"窗口作用域 '{winInfo.AuthorizedScope}' 不允许写操作。");
        }

        List<ObservedElement> uiaMatches = [];
        if (locateBy != "ocr")
        {
            string? treeQueryHint = !string.IsNullOrWhiteSpace(step.Query)
                ? step.Query.Trim()
                : !string.IsNullOrWhiteSpace(step.AutomationId)
                    ? step.AutomationId.Trim()
                    : step.ControlType?.Trim();

            (_, ObserveToolResponse treeObs) = await ExecuteObserveCoreAsync(
                activeRef.Value,
                "tree",
                query: treeQueryHint,
                maxNodes: step.MaxNodes > 0 ? Math.Clamp(step.MaxNodes, 1, MaxAllowedObserveNodes) : 250,
                maxDepth: step.MaxDepth > 0 ? Math.Clamp(step.MaxDepth, 1, MaxAllowedObserveDepth) : DefaultObserveMaxDepth,
                ct: ct).ConfigureAwait(false);

            if (treeObs.Status != OperationStatus.Ok || treeObs.Snapshot is null)
            {
                return FlowStepOutcome.Fail(
                    stepIndex, "find_and_act", activeRef, treeObs.Status, treeObs.Reason,
                    treeObs.Detail ?? "UIA 树观测失败。");
            }

            uiaMatches = FilterMatchingUiaElements(treeObs.Snapshot.Elements, step, stepAction, winInfo);

            if (uiaMatches.Count > 1)
            {
                return FlowStepOutcome.Fail(
                    stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"UIA 树命中 {uiaMatches.Count} 个匹配的歧义控件，拒绝自动择一操作。",
                    candidates: uiaMatches.Take(10).ToArray());
            }
        }

        if (uiaMatches.Count == 1)
        {
            ObservedElement targetEl = uiaMatches[0];
            string? fId = null;
            double? fX = null;
            double? fY = null;
            string? effectiveAdapter = step.Adapter;

            if (stepAction == ActionKind.Click)
            {
                if (targetEl.IsPassword)
                {
                    return FlowStepOutcome.Fail(
                        stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET,
                        "目标控件为密码框（IsPassword=true），已无条件阻断。");
                }

                if (!winInfo.AllowCapture)
                {
                    return FlowStepOutcome.Fail(
                        stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                        $"Click 动作需要 WGC 抓屏帧坐标，但策略未对 '{winInfo.ExeName}' 开启 AllowCapture。");
                }

                // V4.1: find_and_act(Click) 仅需原始 1:1 FrameGeometry 与 frameId，使用 64px 缩略图避免 28ms 整帧 PNG 编码开销
                (_, ObserveToolResponse imgObs) = await ExecuteObserveCoreAsync(
                    activeRef.Value, "image", maxImageEdge: 64, ct: ct).ConfigureAwait(false);
                if (imgObs.Status != OperationStatus.Ok ||
                    imgObs.FrameTrust != FrameTrust.Trusted ||
                    string.IsNullOrWhiteSpace(imgObs.FrameId) ||
                    imgObs.Geometry is null)
                {
                    ErrorCode frameFailErr = imgObs.Status != OperationStatus.Ok
                        ? imgObs.Reason
                        : ErrorCode.ERR_UNSUPPORTED_BACKGROUND;
                    return FlowStepOutcome.Fail(
                        stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, frameFailErr,
                        imgObs.Detail ?? $"无法获取可信抓屏帧用于 Click (trust={imgObs.FrameTrust})。");
                }

                ScreenRect bounds = targetEl.Fingerprint.Bounds;
                var centerScreen = new ScreenPx(
                    (bounds.Left + bounds.Right) / 2,
                    (bounds.Top + bounds.Bottom) / 2);
                FramePx frameCenter = CoordinateConverter.ScreenToFrame(centerScreen, imgObs.Geometry);
                fId = imgObs.FrameId;
                fX = frameCenter.X;
                fY = frameCenter.Y;
                effectiveAdapter ??= "win32msg";
            }

            (_, ActToolResponse actDto) = await ExecuteActCoreAsync(
                windowRef: activeRef.Value,
                elementRef: targetEl.Ref.ToString(),
                action: stepAction.ToString(),
                value: step.Value,
                toggleState: step.ToggleState,
                scrollHorizontalPercent: step.ScrollHorizontalPercent,
                scrollVerticalPercent: step.ScrollVerticalPercent,
                expect: step.Expect,
                confirmToken: availableConfirmToken,
                timeoutMs: stepTimeoutMs,
                idempotencyKey: step.IdempotencyKey,
                frameId: fId,
                frameX: fX,
                frameY: fY,
                adapter: effectiveAdapter,
                textMode: step.TextMode,
                overrideTargetLabel: null,
                allowCrossSnapshotConfirmMatch: true,
                ct: ct).ConfigureAwait(false);

            return FlowStepOutcome.FromAct(stepIndex, activeRef, actDto, usedConfirmToken: !string.IsNullOrWhiteSpace(availableConfirmToken), elementRef: targetEl.Ref.ToString());
        }

        // UIA 未命中：判断是否可进入 OCR 定位路径
        bool canAttemptOcr = locateBy == "ocr" ||
                             (locateBy == "auto" &&
                              winInfo.AllowCapture &&
                              winInfo.State != WindowVisualState.Minimized &&
                              (stepAction == ActionKind.Click || step.AllowOcrFallback));

        if (!canAttemptOcr)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET,
                $"未在 UIA 树中找到匹配控件（query='{step.Query}', automationId='{step.AutomationId}', controlType='{step.ControlType}'）。");
        }

        if (string.IsNullOrWhiteSpace(step.Query))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                "OCR 定位需要提供非空 query 文本。");
        }

        (_, ObserveToolResponse ocrObs) = await ExecuteObserveCoreAsync(
            activeRef.Value,
            "ocr",
            query: step.Query.Trim(),
            maxNodes: step.MaxNodes > 0 ? Math.Clamp(step.MaxNodes, 1, MaxAllowedObserveNodes) : 250,
            maxDepth: step.MaxDepth > 0 ? Math.Clamp(step.MaxDepth, 1, MaxAllowedObserveDepth) : DefaultObserveMaxDepth,
            ct: ct).ConfigureAwait(false);

        if (ocrObs.Status != OperationStatus.Ok)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, ocrObs.Status, ocrObs.Reason,
                ocrObs.Detail ?? "OCR 观测失败。");
        }

        IReadOnlyList<OcrBoundTargetPayload> actionableTargets = ocrObs.Untrusted?.Targets?
            .Where(t => t.IsActionable && t.Target is not null)
            .ToArray() ?? [];

        if (actionableTargets.Count > 1)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                $"OCR 交叉绑定命中 {actionableTargets.Count} 个可操作候选目标，拒绝歧义操作。",
                candidates: actionableTargets.Select(t => t.Target!).ToArray());
        }

        if (actionableTargets.Count == 1)
        {
            OcrBoundTargetPayload bound = actionableTargets[0];
            ObservedElement boundEl = bound.Target!;
            bool useClick = stepAction == ActionKind.Click;
            (_, ActToolResponse boundActDto) = await ExecuteActCoreAsync(
                windowRef: activeRef.Value,
                elementRef: boundEl.Ref.ToString(),
                action: stepAction.ToString(),
                value: step.Value,
                toggleState: step.ToggleState,
                scrollHorizontalPercent: step.ScrollHorizontalPercent,
                scrollVerticalPercent: step.ScrollVerticalPercent,
                expect: step.Expect,
                confirmToken: availableConfirmToken,
                timeoutMs: stepTimeoutMs,
                idempotencyKey: step.IdempotencyKey,
                frameId: useClick ? ocrObs.FrameId : null,
                frameX: useClick ? (bound.FrameTopLeft.X + bound.FrameBottomRight.X) / 2.0 : null,
                frameY: useClick ? (bound.FrameTopLeft.Y + bound.FrameBottomRight.Y) / 2.0 : null,
                adapter: useClick ? (step.Adapter ?? "win32msg") : step.Adapter,
                textMode: step.TextMode,
                overrideTargetLabel: bound.Text,
                allowCrossSnapshotConfirmMatch: true,
                ct: ct).ConfigureAwait(false);

            return FlowStepOutcome.FromAct(stepIndex, activeRef, boundActDto, usedConfirmToken: !string.IsNullOrWhiteSpace(availableConfirmToken), elementRef: boundEl.Ref.ToString());
        }

        // 无可用 UIA 交叉绑定目标时，仅在 Trusted 帧 + 非托管浏览器 + 策略显式开启 allowBackgroundClick 下，通过 OCR 文本坐标执行 Click
        List<OcrLinePayload> matchedLines = FilterMatchingOcrLines(ocrObs.Untrusted?.Lines, step.Query.Trim());
        if (matchedLines.Count == 0)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET,
                $"OCR 未识别到包含 '{step.Query.Trim()}' 的文本区域。");
        }

        if (matchedLines.Count > 1)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                $"OCR 识别到 {matchedLines.Count} 处包含 '{step.Query.Trim()}' 的文本区域，拒绝自动择一点击。");
        }

        if (!winInfo.AllowBackgroundClick || winInfo.IsManagedBrowser)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                $"OCR 找到 '{matchedLines[0].Text}' 但目标无对应 UIA 控件且未开启策略 allowBackgroundClick（{winInfo.Framework}）。");
        }

        bool allowDirectOccludedOcr = ocrObs.FrameTrust == FrameTrust.UntrustedOccluded &&
                                      _policy.IsFocusFallbackAllowed &&
                                      !string.Equals(step.DeliveryMode?.Trim(), "background", StringComparison.OrdinalIgnoreCase);

        if ((ocrObs.FrameTrust != FrameTrust.Trusted && !allowDirectOccludedOcr) || string.IsNullOrWhiteSpace(ocrObs.FrameId))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "find_and_act", activeRef, OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                $"OCR 帧可信度为 {ocrObs.FrameTrust}（非 Trusted），拒绝纯坐标后台点击。");
        }

        OcrLinePayload line = matchedLines[0];
        bool hasNonZeroOffset = Math.Abs(step.OffsetX) > 1e-6 || Math.Abs(step.OffsetY) > 1e-6;
        double clickX = (line.TopLeft.X + line.BottomRight.X) / 2.0 + step.OffsetX;
        double clickY = (line.TopLeft.Y + line.BottomRight.Y) / 2.0 + step.OffsetY;
        if (ocrObs.Geometry is { ContentSize.Width: > 0, ContentSize.Height: > 0 } geo)
        {
            clickX = Math.Clamp(clickX, 0, geo.ContentSize.Width - 1);
            clickY = Math.Clamp(clickY, 0, geo.ContentSize.Height - 1);
        }

        (_, ActToolResponse coordActDto) = await ExecuteActCoreAsync(
            windowRef: activeRef.Value,
            elementRef: null,
            action: nameof(ActionKind.Click),
            value: null,
            toggleState: null,
            scrollHorizontalPercent: null,
            scrollVerticalPercent: null,
            expect: step.Expect,
            confirmToken: availableConfirmToken,
            timeoutMs: stepTimeoutMs,
            idempotencyKey: step.IdempotencyKey,
            frameId: ocrObs.FrameId,
            frameX: clickX,
            frameY: clickY,
            adapter: allowDirectOccludedOcr ? "direct" : (step.Adapter ?? "win32msg"),
            textMode: null,
            cssSelector: null,
            targetUrl: null,
            // A-5：存在非零偏移时绝不把锚点文字充当落点标签，交由 Host 按最终落点反查真实标签
            overrideTargetLabel: hasNonZeroOffset ? null : line.Text,
            deliveryMode: step.DeliveryMode,
            ct: ct).ConfigureAwait(false);

        return FlowStepOutcome.FromAct(stepIndex, activeRef, coordActDto, usedConfirmToken: !string.IsNullOrWhiteSpace(availableConfirmToken));
    }

    private async Task<FlowStepOutcome> ExecuteFlowOcrClickStepAsync(
        int stepIndex,
        FlowStepSpec step,
        WindowRef activeRef,
        int stepTimeoutMs,
        string? availableConfirmToken,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(step.Query))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                $"步骤 {stepIndex} 的 ocr_click 必须提供非空 query 文本。");
        }

        string actionName = string.IsNullOrWhiteSpace(step.Action) ? nameof(ActionKind.Click) : step.Action.Trim();
        if (!ActInputNormalizerAndRouter.TryParseEnumStrict(actionName, out ActionKind stepAction) || !ActInputNormalizerAndRouter.IsExtendedMouseAction(stepAction))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                $"步骤 {stepIndex} 的 ocr_click action '{actionName}' 必须是鼠标坐标动作（Click/DoubleClick/RightClick/MiddleClick/Hover）。");
        }

        if (!_policy.IsGuardFreezeDisabled && !_circuitBreaker.IsToolAllowed("act", activeRef, out ErrorCode breakerErr))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, breakerErr,
                "写操作已被两级熔断器冻结（ERR_WRITES_FROZEN）。");
        }

        if (!_registry.TryResolveAuthorized(activeRef, _policy, out _, out AuthorizedWindowInfo? winInfo, out ErrorCode resolveErr) ||
            winInfo is null)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, resolveErr,
                $"步骤 {stepIndex} 目标窗口 '{activeRef}' 已失效。");
        }

        if (winInfo.AuthorizedScope != AuthorizationScope.ReadWrite)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                $"窗口作用域 '{winInfo.AuthorizedScope}' 不允许写操作。");
        }

        if (!winInfo.AllowCapture || winInfo.IsManagedBrowser)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                $"ocr_click 需要开启 AllowCapture 且目标非托管浏览器（{winInfo.ExeName}）。");
        }

        string trimmedQuery = step.Query.Trim();
        int pollBudgetMs = step.TimeoutMs is > 0 ? Math.Clamp(step.TimeoutMs.Value, 200, Math.Max(200, stepTimeoutMs)) : 0;
        var pollSw = Stopwatch.StartNew();

        ObserveToolResponse? lastOcrObs = null;
        List<OcrLinePayload> matchedLines = [];

        while (true)
        {
            (_, ObserveToolResponse ocrObs) = await ExecuteObserveCoreAsync(
                activeRef.Value,
                "ocr",
                query: trimmedQuery,
                maxNodes: step.MaxNodes > 0 ? Math.Clamp(step.MaxNodes, 1, MaxAllowedObserveNodes) : 120,
                maxDepth: step.MaxDepth > 0 ? Math.Clamp(step.MaxDepth, 1, MaxAllowedObserveDepth) : 10,
                upscale2x: step.Upscale2x,
                ct: ct).ConfigureAwait(false);

            lastOcrObs = ocrObs;
            if (ocrObs.Status != OperationStatus.Ok)
            {
                if (pollBudgetMs <= 0 || pollSw.ElapsedMilliseconds >= pollBudgetMs)
                {
                    return FlowStepOutcome.Fail(
                        stepIndex, "ocr_click", activeRef, ocrObs.Status, ocrObs.Reason,
                        ocrObs.Detail ?? "OCR 观测失败。");
                }
            }
            else
            {
                matchedLines = FilterMatchingOcrLines(ocrObs.Untrusted?.Lines, trimmedQuery);
                if (matchedLines.Count > 0 || pollBudgetMs <= 0 || pollSw.ElapsedMilliseconds >= pollBudgetMs)
                {
                    break;
                }
            }

            long rem = pollBudgetMs - pollSw.ElapsedMilliseconds;
            if (rem <= 0)
            {
                break;
            }

            await Task.Delay((int)Math.Min(250, rem), ct).ConfigureAwait(false);
        }

        if (lastOcrObs is null || lastOcrObs.Status != OperationStatus.Ok)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, lastOcrObs?.Status ?? OperationStatus.Failed, lastOcrObs?.Reason ?? ErrorCode.ERR_INTERNAL,
                lastOcrObs?.Detail ?? "OCR 观测失败。");
        }

        if (matchedLines.Count == 0)
        {
            return FlowStepOutcome.Fail(
                stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, ErrorCode.ERR_STALE_TARGET,
                $"OCR 未识别到包含 '{trimmedQuery}' 的文本区域。");
        }

        // 若多处包含子串，优先以精确文本匹配消歧
        if (matchedLines.Count > 1)
        {
            string compactQ = CompactTextForMatch(trimmedQuery);
            List<OcrLinePayload> exactMatches = matchedLines
                .Where(l => string.Equals(CompactTextForMatch(l.Text ?? string.Empty), compactQ, StringComparison.OrdinalIgnoreCase))
                .ToList();
            if (exactMatches.Count == 1)
            {
                matchedLines = exactMatches;
            }
            else
            {
                return FlowStepOutcome.Fail(
                    stepIndex, "ocr_click", activeRef, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                    $"OCR 识别到 {matchedLines.Count} 处包含 '{trimmedQuery}' 的文本区域，拒绝自动择一点击。");
            }
        }

        OcrLinePayload targetLine = matchedLines[0];
        bool hasNonZeroOffset = Math.Abs(step.OffsetX) > 1e-6 || Math.Abs(step.OffsetY) > 1e-6;
        double clickX = (targetLine.TopLeft.X + targetLine.BottomRight.X) / 2.0 + step.OffsetX;
        double clickY = (targetLine.TopLeft.Y + targetLine.BottomRight.Y) / 2.0 + step.OffsetY;
        if (lastOcrObs.Geometry is { ContentSize.Width: > 0, ContentSize.Height: > 0 } geo)
        {
            clickX = Math.Clamp(clickX, 0, geo.ContentSize.Width - 1);
            clickY = Math.Clamp(clickY, 0, geo.ContentSize.Height - 1);
        }

        (_, ActToolResponse actDto) = await ExecuteActCoreAsync(
            windowRef: activeRef.Value,
            elementRef: null,
            action: stepAction.ToString(),
            value: step.Value,
            toggleState: null,
            scrollHorizontalPercent: null,
            scrollVerticalPercent: null,
            expect: step.Expect,
            confirmToken: availableConfirmToken,
            timeoutMs: stepTimeoutMs,
            idempotencyKey: step.IdempotencyKey,
            frameId: lastOcrObs.FrameId,
            frameX: clickX,
            frameY: clickY,
            adapter: step.Adapter,
            textMode: null,
            // A-5：存在非零偏移时绝不用锚点文本充当目标标签，避免偏移点击到高危按钮绕过确认
            overrideTargetLabel: hasNonZeroOffset ? null : targetLine.Text,
            allowCrossSnapshotConfirmMatch: true,
            deliveryMode: step.DeliveryMode ?? "auto",
            ct: ct).ConfigureAwait(false);

        return new FlowStepOutcome(
            Status: actDto.Envelope.Status,
            Reason: actDto.Envelope.Reason,
            Guard: actDto.Guard,
            Detail: actDto.Postcondition,
            ConfirmToken: actDto.ConfirmToken,
            UsedConfirmToken: !string.IsNullOrWhiteSpace(availableConfirmToken),
            Candidates: actDto.Candidates,
            MatchedWindows: null,
            SpawnedWindows: actDto.SpawnedWindows,
            SwitchedWindowRef: null,
            StepResult: new FlowStepResult(
                StepIndex: stepIndex,
                Kind: "ocr_click",
                WindowRef: activeRef.Value,
                Status: actDto.Envelope.Status,
                Reason: actDto.Envelope.Reason,
                OperationId: actDto.Envelope.OperationId,
                Detail: actDto.Postcondition,
                Tier: actDto.Tier,
                Guard: actDto.Guard,
                SpawnedWindows: actDto.SpawnedWindows,
                FrameId: lastOcrObs.FrameId),
            Dispatched: actDto.Dispatched);
    }

    private async Task<FlowStepOutcome> ExecuteFlowWaitStepAsync(
        int stepIndex,
        FlowStepSpec step,
        WindowRef activeRef,
        int stepBudgetMs,
        IReadOnlySet<long> knownProcessHwnds,
        CancellationToken ct)
    {
        if (string.IsNullOrWhiteSpace(step.Condition))
        {
            return FlowStepOutcome.Fail(
                stepIndex, "wait", activeRef, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
                "wait 步骤必须指定 condition。");
        }

        if (string.Equals(step.Condition.Trim(), "NewWindow", StringComparison.OrdinalIgnoreCase))
        {
            if (!_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? baseId, out _, out ErrorCode baseErr) ||
                baseId is null)
            {
                return FlowStepOutcome.Fail(
                    stepIndex, "wait", activeRef, OperationStatus.Rejected, baseErr,
                    "等待新窗口时基线窗口已失效。");
            }

            var waitSw = Stopwatch.StartNew();
            string? titleOrExeFilter = string.IsNullOrWhiteSpace(step.WindowFilter) ? null : step.WindowFilter.Trim();
            while (true)
            {
                ct.ThrowIfCancellationRequested();

                IReadOnlyList<WindowSummary> discovered = _registry.DiscoverNewAuthorizedWindowsForProcess(
                    baseId.Pid,
                    baseId.ContentPid,
                    baseId.ProcessStartTimeUtcTicks,
                    knownProcessHwnds,
                    _policy);

                List<WindowSummary> filtered = titleOrExeFilter is null
                    ? [.. discovered]
                    : discovered.Where(w =>
                        w.ExeName.Contains(titleOrExeFilter, StringComparison.OrdinalIgnoreCase) ||
                        (!string.IsNullOrEmpty(w.Title) && w.Title.Contains(titleOrExeFilter, StringComparison.OrdinalIgnoreCase)))
                        .ToList();

                if (filtered.Count == 1)
                {
                    WindowSummary newWin = filtered[0];
                    return new FlowStepOutcome(
                        Status: OperationStatus.Ok,
                        Reason: ErrorCode.None,
                        Guard: GuardVerdict.Clean,
                        Detail: $"捕获并切换至新窗口 '{newWin.Title}' ({newWin.WindowRef})。",
                        ConfirmToken: null,
                        UsedConfirmToken: false,
                        Candidates: null,
                        MatchedWindows: null,
                        SpawnedWindows: [newWin],
                        SwitchedWindowRef: newWin.WindowRef,
                        StepResult: new FlowStepResult(
                            stepIndex,
                            "wait",
                            newWin.WindowRef.Value,
                            OperationStatus.Ok,
                            ErrorCode.None,
                            null,
                            $"NewWindow 已就绪: {newWin.WindowRef} ({newWin.Title})"));
                }

                if (filtered.Count > 1)
                {
                    return FlowStepOutcome.Fail(
                        stepIndex, "wait", activeRef, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                        $"发现 {filtered.Count} 个新弹窗，无法自动择一切换，请补充 windowFilter。",
                        matchedWindows: filtered);
                }

                long remaining = stepBudgetMs - waitSw.ElapsedMilliseconds;
                if (remaining <= 0)
                {
                    return FlowStepOutcome.Fail(
                        stepIndex, "wait", activeRef, OperationStatus.Failed, ErrorCode.ERR_POSTCONDITION_FAILED,
                        $"在 {stepBudgetMs}ms 内未检测到符合条件的新弹出窗口。");
                }

                await Task.Delay((int)Math.Min(100, remaining), ct).ConfigureAwait(false);
            }
        }

        (_, WaitForToolResponse waitDto) = await ExecuteWaitForCoreAsync(
            activeRef.Value,
            step.Condition,
            step.Query,
            step.ExpectedValue,
            stepBudgetMs,
            ct).ConfigureAwait(false);

        bool matched = waitDto.Status == OperationStatus.Ok && waitDto.Result?.Matched == true;
        OperationStatus finalStatus = matched
            ? OperationStatus.Ok
            : (waitDto.Status == OperationStatus.Ok ? OperationStatus.Failed : waitDto.Status);
        ErrorCode finalReason = matched
            ? ErrorCode.None
            : (waitDto.Reason == ErrorCode.None ? ErrorCode.ERR_POSTCONDITION_FAILED : waitDto.Reason);

        return new FlowStepOutcome(
            Status: finalStatus,
            Reason: finalReason,
            Guard: GuardVerdict.Clean,
            Detail: waitDto.Result?.Detail,
            ConfirmToken: null,
            UsedConfirmToken: false,
            Candidates: null,
            MatchedWindows: null,
            SpawnedWindows: null,
            SwitchedWindowRef: null,
            StepResult: new FlowStepResult(
                stepIndex,
                "wait",
                activeRef.Value,
                finalStatus,
                finalReason,
                waitDto.OperationId,
                SanitizeMcpDiagnosticText(waitDto.Result?.Detail)));
    }

    private async Task<FlowStepOutcome> ExecuteFlowSwitchWindowStepAsync(
        int stepIndex,
        FlowStepSpec step,
        int stepBudgetMs,
        CancellationToken ct)
    {
        if (!string.IsNullOrWhiteSpace(step.WindowRef))
        {
            var targetRef = new WindowRef(step.WindowRef.Trim());
            if (!_registry.TryResolveAuthorized(targetRef, _policy, out _, out AuthorizedWindowInfo? winInfo, out ErrorCode err) ||
                winInfo is null)
            {
                return FlowStepOutcome.Fail(
                    stepIndex, "switch_window", targetRef, OperationStatus.Rejected, err,
                    $"目标窗口 '{targetRef}' 不存在或已失效。");
            }

            if (winInfo.AuthorizedScope == AuthorizationScope.Denied)
            {
                return FlowStepOutcome.Fail(
                    stepIndex, "switch_window", targetRef, OperationStatus.Rejected, ErrorCode.ERR_NOT_AUTHORIZED,
                    $"进程 '{winInfo.ExeName}' 未被授权访问。");
            }

            return new FlowStepOutcome(
                OperationStatus.Ok, ErrorCode.None, GuardVerdict.Clean, $"已切换至 {targetRef}",
                null, false, null, null, null, targetRef,
                new FlowStepResult(stepIndex, "switch_window", targetRef.Value, OperationStatus.Ok, ErrorCode.None, null, $"已切换至 {targetRef}"));
        }

        if (!string.IsNullOrWhiteSpace(step.WindowFilter))
        {
            string trimmedFilter = step.WindowFilter.Trim();
            int pollBudgetMs = step.TimeoutMs is > 0 ? Math.Clamp(step.TimeoutMs.Value, 50, Math.Max(50, stepBudgetMs)) : 0;
            var waitSw = Stopwatch.StartNew();

            while (true)
            {
                IReadOnlyList<WindowSummary> matched = _registry.ListWindows(trimmedFilter, includeUnauthorized: false, _policy);
                if (matched.Count == 1)
                {
                    WindowSummary target = matched[0];
                    return new FlowStepOutcome(
                        OperationStatus.Ok, ErrorCode.None, GuardVerdict.Clean, $"已切换至 {target.WindowRef}",
                        null, false, null, null, null, target.WindowRef,
                        new FlowStepResult(stepIndex, "switch_window", target.WindowRef.Value, OperationStatus.Ok, ErrorCode.None, null, $"已切换至 {target.WindowRef} ({target.Title})"));
                }

                long remaining = pollBudgetMs - waitSw.ElapsedMilliseconds;
                if (matched.Count > 1)
                {
                    // P2-10：在旧窗关闭、新窗刚出现的瞬态重叠期继续轮询，仅在预算耗尽仍歧义时拒绝
                    if (remaining <= 0)
                    {
                        return FlowStepOutcome.Fail(
                            stepIndex, "switch_window", null, OperationStatus.Rejected, ErrorCode.ERR_AMBIGUOUS_TARGET,
                            $"匹配 '{trimmedFilter}' 的窗口有 {matched.Count} 个，请收窄过滤条件。",
                            matchedWindows: matched);
                    }

                    await Task.Delay((int)Math.Min(50, remaining), ct).ConfigureAwait(false);
                    continue;
                }

                if (remaining <= 0)
                {
                    return FlowStepOutcome.Fail(
                        stepIndex, "switch_window", null, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND,
                        $"未找到匹配 '{trimmedFilter}' 的已授权窗口。");
                }

                await Task.Delay((int)Math.Min(50, remaining), ct).ConfigureAwait(false);
            }
        }

        return FlowStepOutcome.Fail(
            stepIndex, "switch_window", null, OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT,
            "switch_window 步骤必须提供 windowRef 或 windowFilter。");
    }

    private static List<ObservedElement> FilterMatchingUiaElements(
        IReadOnlyList<ObservedElement> elements,
        FlowStepSpec step,
        ActionKind stepAction,
        AuthorizedWindowInfo winInfo)
    {
        string? autoIdFilter = string.IsNullOrWhiteSpace(step.AutomationId) ? null : step.AutomationId.Trim();
        string? ctrlTypeFilter = string.IsNullOrWhiteSpace(step.ControlType) ? null : ActInputNormalizerAndRouter.NormalizeControlType(step.ControlType);
        string? queryFilter = string.IsNullOrWhiteSpace(step.Query) ? null : step.Query.Trim();
        bool explicitWin32Msg = string.Equals(step.Adapter?.Trim(), "win32msg", StringComparison.OrdinalIgnoreCase);

        var matches = new List<ObservedElement>();
        foreach (ObservedElement el in elements)
        {
            if (el.IsOffscreen || !el.IsEnabled)
            {
                continue;
            }

            string ctrl = ActInputNormalizerAndRouter.NormalizeControlType(el.Fingerprint.ControlType);
            if (autoIdFilter is not null &&
                !string.Equals(el.Fingerprint.AutomationId, autoIdFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (ctrlTypeFilter is not null &&
                !string.Equals(ctrl, ctrlTypeFilter, StringComparison.OrdinalIgnoreCase))
            {
                continue;
            }

            if (queryFilter is not null && !MatchesUiaElementQuery(el, queryFilter))
            {
                continue;
            }

            if (!el.IsPassword)
            {
                if (stepAction == ActionKind.Click)
                {
                    bool clickOk = (winInfo.Framework == WindowFramework.Win32Raw && (ctrl.Equals("Edit", StringComparison.OrdinalIgnoreCase) || ctrl.Equals("Button", StringComparison.OrdinalIgnoreCase))) ||
                                   (winInfo.AllowBackgroundClick && !winInfo.IsManagedBrowser && el.SupportedActions.Count > 0);
                    if (!clickOk)
                    {
                        continue;
                    }
                }
                else
                {
                    bool semanticOk = el.SupportedActions.Contains(stepAction) ||
                                      (explicitWin32Msg &&
                                       winInfo.Framework == WindowFramework.Win32Raw &&
                                       ((ctrl.Equals("Edit", StringComparison.OrdinalIgnoreCase) && stepAction == ActionKind.SetText) ||
                                        (ctrl.Equals("Button", StringComparison.OrdinalIgnoreCase) && stepAction == ActionKind.Invoke)));
                    if (!semanticOk)
                    {
                        continue;
                    }
                }
            }

            matches.Add(el);
        }

        return matches;
    }

    private static bool MatchesUiaElementQuery(ObservedElement el, string query)
    {
        string ctrl = ActInputNormalizerAndRouter.NormalizeControlType(el.Fingerprint.ControlType);
        return (!string.IsNullOrEmpty(el.Fingerprint.Name) && el.Fingerprint.Name.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrEmpty(el.Fingerprint.AutomationId) && el.Fingerprint.AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
               (!string.IsNullOrEmpty(el.SafeValuePreview) && el.SafeValuePreview.Contains(query, StringComparison.OrdinalIgnoreCase)) ||
               ctrl.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    private static List<OcrLinePayload> FilterMatchingOcrLines(IReadOnlyList<OcrLinePayload>? lines, string query)
    {
        if (lines is null || lines.Count == 0 || string.IsNullOrWhiteSpace(query))
        {
            return [];
        }

        string trimmedQuery = query.Trim();
        string compactQuery = CompactTextForMatch(trimmedQuery);
        var matched = new List<OcrLinePayload>();

        foreach (OcrLinePayload line in lines)
        {
            string lineText = line.Text ?? string.Empty;
            string compactLine = CompactTextForMatch(lineText);
            if (lineText.Contains(trimmedQuery, StringComparison.OrdinalIgnoreCase) ||
                (!string.IsNullOrEmpty(compactQuery) && compactLine.Contains(compactQuery, StringComparison.OrdinalIgnoreCase)))
            {
                matched.Add(line);
            }
        }

        return matched;
    }

    private static string CompactTextForMatch(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return string.Empty;
        }

        var sb = new StringBuilder(text.Length);
        foreach (char c in text)
        {
            if (!char.IsWhiteSpace(c))
            {
                sb.Append(c);
            }
        }

        return sb.ToString();
    }

    private sealed record BatchCoalesceOutcome(
        bool AllSucceeded,
        int CompletedCount,
        int FocusSwitchCount,
        int? FailedStepIndex,
        OperationStatus Status,
        ErrorCode Reason,
        string? Detail,
        FramePx? LastFramePoint,
        List<FlowStepResult> StepResults);

    internal static int CountCoalescableDirectBatchLength(FlowStepSpec[] steps, int startIndex)
    {
        // P2-7：前导 wait_ms 不应被拉进焦点租约占着前台
        if (startIndex < steps.Length &&
            string.Equals(steps[startIndex].Kind.Trim(), "wait_ms", StringComparison.OrdinalIgnoreCase))
        {
            return 0;
        }

        int count = 0;
        bool hasDirectFocusStep = false;

        for (int i = startIndex; i < steps.Length; i++)
        {
            FlowStepSpec step = steps[i];
            string kind = step.Kind.Trim().ToLowerInvariant();
            if (kind == "wait_ms")
            {
                count++;
                continue;
            }

            if (kind != "act")
            {
                break;
            }

            if (step.Optional ||
                !string.IsNullOrWhiteSpace(step.IdempotencyKey) ||
                !string.IsNullOrWhiteSpace(step.Expect) ||
                step.AutoSwitchSpawnedWindow)
            {
                break;
            }

            string? adapter = step.Adapter?.Trim().ToLowerInvariant();
            string? dMode = step.DeliveryMode?.Trim().ToLowerInvariant();
            if (adapter is "uia" or "cdp" or "win32msg" || dMode == "background")
            {
                break;
            }

            if (!ActInputNormalizerAndRouter.TryParseEnumStrict(step.Action, out ActionKind action) ||
                action is not (ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick or ActionKind.MiddleClick
                    or ActionKind.Hover or ActionKind.ScrollWheel or ActionKind.Drag or ActionKind.SetText
                    or ActionKind.PressKey or ActionKind.Invoke))
            {
                break;
            }

            bool explicitDirect = adapter == "direct" || dMode == "foreground";
            // A-6：带 elementRef 且未显式指定 direct/foreground 的步骤（如 Invoke / SetText）原本走 Tier1-UIA（含实时指纹核验与整体替换），
            // 绝不可被折叠成前台物理点击而静默改变执行语义。
            if (!string.IsNullOrWhiteSpace(step.ElementRef) && !explicitDirect && action != ActionKind.PressKey)
            {
                break;
            }

            bool stepNeedsDirectFocus =
                explicitDirect ||
                action == ActionKind.PressKey ||
                (action == ActionKind.SetText && string.IsNullOrWhiteSpace(step.ElementRef));

            if (stepNeedsDirectFocus)
            {
                hasDirectFocusStep = true;
            }

            count++;
        }

        // P2-7：裁剪末尾 wait_ms，避免释放焦点前白占前台
        while (count > 0 &&
               string.Equals(steps[startIndex + count - 1].Kind.Trim(), "wait_ms", StringComparison.OrdinalIgnoreCase))
        {
            count--;
        }

        return count >= 2 && hasDirectFocusStep ? count : 0;
    }

    private async Task<BatchCoalesceOutcome?> TryExecuteCoalescedDirectBatchAsync(
        string flowOpId,
        WindowRef activeRef,
        FlowStepSpec[] steps,
        int startIndex,
        int length,
        int batchTimeoutMs,
        string? inheritedFrameId,
        CancellationToken ct)
    {
        if (!_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? identity, out AuthorizedWindowInfo? winInfo, out _) ||
            identity is null ||
            winInfo is null ||
            winInfo.AuthorizedScope != AuthorizationScope.ReadWrite ||
            winInfo.IsManagedBrowser)
        {
            return null;
        }

        if (!_policy.IsGuardFreezeDisabled && !_circuitBreaker.IsToolAllowed("act", activeRef, out _))
        {
            return null;
        }

        int currentEpoch = _supervisor.CurrentEpoch;
        var batchSteps = new List<BatchActionStep>(length);
        var stepIndices = new List<int>(length);
        var opIdToStepIdx = new Dictionary<string, int>(length, StringComparer.Ordinal);
        FramePx? lastFramePt = null;

        for (int offset = 0; offset < length; offset++)
        {
            int idx = startIndex + offset;
            FlowStepSpec step = steps[idx];
            string kind = step.Kind.Trim().ToLowerInvariant();
            string stepOpId = NextOperationId("bact");
            opIdToStepIdx[stepOpId] = idx;

            if (kind == "wait_ms")
            {
                int delay = ResolveWaitMs(step, defaultMs: 100);
                batchSteps.Add(new BatchActionStep(stepOpId, Action: null, DelayMs: delay));
                stepIndices.Add(idx);
                continue;
            }

            if (!ActInputNormalizerAndRouter.TryParseEnumStrict(step.Action, out ActionKind action))
            {
                return null;
            }

            if (!string.IsNullOrWhiteSpace(step.TextMode) && !ActInputNormalizerAndRouter.IsValidWin32TextMode(step.TextMode))
            {
                return null;
            }

            if (!ActInputNormalizerAndRouter.TryNormalizeCoordSpace(step.CoordSpace, out string coordSpace))
            {
                return null;
            }

            string? normFrameId = !string.IsNullOrWhiteSpace(step.FrameId)
                ? step.FrameId.Trim()
                : ((step.FrameX.HasValue || step.MarkId.HasValue) && !string.IsNullOrWhiteSpace(inheritedFrameId)
                    ? inheritedFrameId.Trim()
                    : null);
            FramePx? startFramePt = step.FrameX.HasValue && step.FrameY.HasValue
                ? new FramePx((int)Math.Round(step.FrameX.Value), (int)Math.Round(step.FrameY.Value))
                : null;
            FramePx? endFramePt = step.ToFrameX.HasValue && step.ToFrameY.HasValue
                ? new FramePx((int)Math.Round(step.ToFrameX.Value), (int)Math.Round(step.ToFrameY.Value))
                : null;
            ScreenRect? elementBounds = null;
            ElementRef parsedElRef = default;
            CachedObservedFrame? cachedFrame = null;
            ScreenPx? resolvedScreenPt = null;
            ScreenPx? resolvedEndScreenPt = null;
            string labelForConfirm = winInfo.ExeName;

            if (step.MarkId.HasValue)
            {
                if (string.IsNullOrWhiteSpace(normFrameId) || currentEpoch <= 0 ||
                    !_frameCache.TryGet(activeRef, normFrameId, identity.Generation, currentEpoch, out CachedObservedFrame? markFrame, out _) ||
                    markFrame?.SomMarks is null ||
                    !markFrame.SomMarks.TryGetValue(step.MarkId.Value, out SomMarkEntry? mark))
                {
                    return null;
                }

                startFramePt ??= mark.FrameCenter;
                elementBounds ??= mark.ScreenBounds;
                labelForConfirm = mark.Label;
            }

            if (string.Equals(coordSpace, "image", StringComparison.Ordinal) &&
                !string.IsNullOrWhiteSpace(normFrameId) &&
                currentEpoch > 0 &&
                _frameCache.TryGet(activeRef, normFrameId, identity.Generation, currentEpoch, out CachedObservedFrame? scaleFrame, out _) &&
                scaleFrame is not null &&
                scaleFrame.ImageScale > 0 &&
                Math.Abs(scaleFrame.ImageScale - 1.0) > 1e-6)
            {
                if (step.FrameX.HasValue && !step.MarkId.HasValue)
                {
                    startFramePt = new FramePx(
                        Math.Clamp((int)Math.Round(step.FrameX.Value / scaleFrame.ImageScale), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Width - 1)),
                        Math.Clamp((int)Math.Round(step.FrameY!.Value / scaleFrame.ImageScale), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Height - 1)));
                }

                if (step.ToFrameX.HasValue)
                {
                    endFramePt = new FramePx(
                        Math.Clamp((int)Math.Round(step.ToFrameX.Value / scaleFrame.ImageScale), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Width - 1)),
                        Math.Clamp((int)Math.Round(step.ToFrameY!.Value / scaleFrame.ImageScale), 0, Math.Max(0, scaleFrame.Geometry.ContentSize.Height - 1)));
                }
            }

            if (!string.IsNullOrWhiteSpace(step.ElementRef))
            {
                if (!ElementRef.TryParse(step.ElementRef, out parsedElRef) ||
                    currentEpoch <= 0 ||
                    !_snapshotCache.TryGet(activeRef, identity.Generation, parsedElRef, out ObservedElement? el, out _, expectedWorkerEpoch: currentEpoch, out _) ||
                    el is null)
                {
                    return null;
                }

                if (el.IsPassword)
                {
                    return new BatchCoalesceOutcome(
                        false, 0, 0, idx, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET,
                        "批处理步骤命中密码控件（IsPassword=true），已无条件阻断。",
                        lastFramePt,
                        [new FlowStepResult(idx, "act", activeRef.Value, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET, stepOpId, "密码控件已阻断。")]);
                }

                elementBounds = el.Fingerprint.Bounds;
                labelForConfirm = !string.IsNullOrWhiteSpace(el.Fingerprint.Name) ? el.Fingerprint.Name : labelForConfirm;
            }
            else if (startFramePt.HasValue)
            {
                if (!TryValidateCachedFrameForAct(
                        activeRef, identity, normFrameId, startFramePt.Value,
                        out cachedFrame, out ScreenPx pt, out _, out _, allowOccludedForDirect: true) ||
                    cachedFrame is null)
                {
                    return null;
                }

                if (_snapshotCache.IsPointInsideCachedPasswordElement(activeRef, identity.Generation, currentEpoch, pt))
                {
                    return new BatchCoalesceOutcome(
                        false, 0, 0, idx, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET,
                        "批处理坐标落于密码控件范围内，已无条件阻断。",
                        lastFramePt,
                        [new FlowStepResult(idx, "act", activeRef.Value, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET, stepOpId, "密码控件已阻断。")]);
                }

                resolvedScreenPt = pt;
                lastFramePt = startFramePt;

                if (endFramePt.HasValue)
                {
                    ScreenPx endPt = CoordinateConverter.FrameToScreen(endFramePt.Value, cachedFrame.Geometry);
                    if (_snapshotCache.IsPointInsideCachedPasswordElement(activeRef, identity.Generation, currentEpoch, endPt))
                    {
                        return new BatchCoalesceOutcome(
                            false, 0, 0, idx, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET,
                            "批处理拖拽终点落于密码控件范围内，已无条件阻断。",
                            lastFramePt,
                            [new FlowStepResult(idx, "act", activeRef.Value, OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET, stepOpId, "密码控件已阻断。")]);
                    }

                    resolvedEndScreenPt = endPt;
                }
            }

            if (_policy.RequiresConfirmation(labelForConfirm, winInfo.ConfirmKeywords))
            {
                return null;
            }

            var stepPayload = new ExecuteActionPayload(
                Target: identity,
                ElementRef: parsedElRef,
                Action: action,
                TextValue: step.Value,
                FrameId: cachedFrame?.Geometry.FrameId,
                GeometryVersion: cachedFrame?.Geometry.GeometryVersion,
                FrameGeometry: cachedFrame?.Geometry,
                FramePoint: startFramePt,
                ScreenPoint: resolvedScreenPt,
                AdapterHint: "direct",
                DeclaredFramework: winInfo.Framework,
                TextMode: string.IsNullOrWhiteSpace(step.TextMode) ? null : step.TextMode.Trim().ToLowerInvariant(),
                AllowBackgroundClick: false,
                AllowFocusFallback: true,
                RestoreFocus: true,
                ElementScreenBounds: elementBounds,
                DeliveryMode: "foreground",
                EndFramePoint: endFramePt,
                EndScreenPoint: resolvedEndScreenPt,
                WheelDeltaY: step.WheelDelta ?? 0,
                WheelDeltaX: step.WheelDeltaX ?? 0,
                DragSteps: Math.Clamp(step.DragSteps, 2, 60),
                DragDurationMs: Math.Clamp(step.DragDurationMs, 0, 2000));

            batchSteps.Add(new BatchActionStep(stepOpId, Action: stepPayload, DelayMs: 0));
            stepIndices.Add(idx);
        }

        bool gateAcquired = false;
        try
        {
            gateAcquired = await _actExecutionGate.WaitAsync(batchTimeoutMs, ct).ConfigureAwait(false);
            if (!gateAcquired)
            {
                return new BatchCoalesceOutcome(
                    false, 0, 0, startIndex, OperationStatus.Rejected, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                    $"等待写操作串行门超时 ({batchTimeoutMs}ms)。",
                    lastFramePt,
                    []);
            }

            var batchReq = new ExecuteActionBatchPayload(
                Target: identity,
                Steps: batchSteps,
                AllowFocusFallback: true,
                RestoreFocus: true,
                DeliveryMode: "foreground");
            string batchJson = FrameCodec.SerializePayload(batchReq, PhantomWinJsonContext.Default.ExecuteActionBatchPayload);

            WorkerCallResult call = await _supervisor.SendRequestAsync(
                IpcMethod.ExecuteActionBatch,
                $"{flowOpId}_batch_{startIndex}",
                batchJson,
                writeLockTarget: identity,
                timeoutMs: batchTimeoutMs,
                ct: ct).ConfigureAwait(false);

            if (string.IsNullOrWhiteSpace(call.Response.PayloadJson))
            {
                ErrorCode err = call.Response.Error != ErrorCode.None ? call.Response.Error : ErrorCode.ERR_INTERNAL;
                OperationStatus failStatus = call.Response.Dispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected;
                string msg = call.Response.ErrorMessage ?? "批处理执行未返回结果负载。";
                return new BatchCoalesceOutcome(
                    false, 0, 0, startIndex, failStatus, err, msg, lastFramePt,
                    [new FlowStepResult(startIndex, steps[startIndex].Kind, activeRef.Value, failStatus, err, null, msg, Tier: ExecutionTiers.Tier4DirectFallback)]);
            }

            ExecuteActionBatchResult batchRes = FrameCodec.DeserializePayload(
                call.Response.PayloadJson,
                PhantomWinJsonContext.Default.ExecuteActionBatchResult);

            var outSteps = new List<FlowStepResult>(batchRes.Results.Count);
            int? failedIdx = null;
            OperationStatus lastStatus = OperationStatus.Ok;
            ErrorCode lastReason = ErrorCode.None;

            for (int i = 0; i < batchRes.Results.Count; i++)
            {
                OperationResult r = batchRes.Results[i];
                // P2-5：优先按 Worker 回传的 StepOperationId 反查真实失败步号，避免预检失败错标为批次第一步
                int origStepIdx = !string.IsNullOrWhiteSpace(r.Envelope.OperationId) &&
                                  opIdToStepIdx.TryGetValue(r.Envelope.OperationId, out int mappedIdx)
                    ? mappedIdx
                    : (i < stepIndices.Count ? stepIndices[i] : startIndex + i);
                string origKind = origStepIdx < steps.Length ? steps[origStepIdx].Kind.Trim().ToLowerInvariant() : "act";
                outSteps.Add(new FlowStepResult(
                    StepIndex: origStepIdx,
                    Kind: origKind,
                    WindowRef: activeRef.Value,
                    Status: r.Envelope.Status,
                    Reason: r.Envelope.Reason,
                    OperationId: r.Envelope.OperationId,
                    Detail: SanitizeMcpDiagnosticText(r.Postcondition),
                    Tier: r.Tier ?? ExecutionTiers.Tier4DirectFallback,
                    Guard: r.Guard));

                if (r.Envelope.Status != OperationStatus.Ok && failedIdx is null)
                {
                    failedIdx = origStepIdx;
                    lastStatus = r.Envelope.Status;
                    lastReason = r.Envelope.Reason;
                }
            }

            return new BatchCoalesceOutcome(
                AllSucceeded: batchRes.AllSucceeded,
                CompletedCount: batchRes.CompletedCount,
                FocusSwitchCount: batchRes.FocusSwitchCount,
                FailedStepIndex: failedIdx,
                Status: batchRes.AllSucceeded ? OperationStatus.Ok : lastStatus,
                Reason: batchRes.AllSucceeded ? ErrorCode.None : lastReason,
                Detail: batchRes.Detail,
                LastFramePoint: lastFramePt,
                StepResults: outSteps);
        }
        finally
        {
            if (gateAcquired)
            {
                _actExecutionGate.Release();
            }
        }
    }
}
