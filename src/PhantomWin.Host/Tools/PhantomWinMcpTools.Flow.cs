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
    private const int MaxFlowSteps = 24;

    private static readonly JsonSerializerOptions FlowJsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true,
        ReadCommentHandling = JsonCommentHandling.Skip,
        AllowTrailingCommas = true
    };

    [McpServerTool(Name = "run_flow", Destructive = true, UseStructuredContent = true)]
    [Description("在单次调用内按顺序执行多步桌面自动化流水线（launch_app / find_and_act / ocr_click / act / wait / wait_ms / observe / switch_window），支持帧号自动衔接、optional 可选步骤、switch_window 等待轮询、连续直达微动作单次焦点租约批处理，以及收尾自动视觉差异验证与原生结果图。")]
    public async Task<CallToolResult> RunFlowAsync(
        [Description("起始目标窗口引用 windowRef（若第 0 步为 launch_app 则可为空）。")] string? windowRef = null,
        [Description("按进程名或已授权窗口标题匹配唯一窗口的过滤子串（可选）。")] string? windowFilter = null,
        [Description("JSON 步骤数组，单次最多 24 步；每步含 kind（launch_app/find_and_act/ocr_click/act/wait/wait_ms/observe/switch_window）及对应参数（支持 optional:true 忽略非安全类可选失败）。")] string stepsJson = "[]",
        [Description("一次性高危确认令牌（首次遇 ERR_CONFIRMATION_REQUIRED 暂停后携带重放）。")] string? confirmToken = null,
        [Description("流水线总超时毫秒数（默认 15000，上限 60000）。")] int timeoutMs = 15000,
        [Description("流水线结束后是否自动附带原生结果图：none（默认）、roi（最后操作点周边特写）或 window（整窗缩略图）。")] string? returnAfterImage = null,
        [Description("是否自动比对流水线执行前后的像素帧变化并回报 visualDelta（默认 false）。")] bool verifyVisualDelta = false,
        CancellationToken ct = default)
    {
        var sw = Stopwatch.StartNew();
        string flowOpId = NextOperationId("flow");

        if (!ActInputNormalizerAndRouter.TryNormalizeAfterImageMode(returnAfterImage, out string normalizedAfterImageMode))
        {
            sw.Stop();
            return BuildFlowFailure(
                flowOpId,
                activeWindowRef: null,
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                completedSteps: 0,
                totalSteps: 0,
                stoppedAtStep: null,
                sw.Elapsed.TotalMilliseconds,
                $"不支持的 returnAfterImage 参数 '{returnAfterImage}'，合法值为 none、roi 或 window。");
        }

        if (!TryParseFlowSteps(stepsJson, out FlowStepSpec[]? steps, out string? parseError) || steps is null)
        {
            sw.Stop();
            return BuildFlowFailure(
                flowOpId,
                activeWindowRef: null,
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                completedSteps: 0,
                totalSteps: 0,
                stoppedAtStep: null,
                sw.Elapsed.TotalMilliseconds,
                parseError ?? "stepsJson 格式无效。");
        }

        WindowRef activeRef;
        AuthorizedWindowInfo? activeInfo;
        WindowIdentity? activeIdentity;

        if (!string.IsNullOrWhiteSpace(windowRef))
        {
            var candidateRef = new WindowRef(windowRef.Trim());
            if (!_registry.TryResolveAuthorized(candidateRef, _policy, out activeIdentity, out activeInfo, out ErrorCode resolveErr) ||
                activeIdentity is null ||
                activeInfo is null)
            {
                sw.Stop();
                return BuildFlowFailure(
                    flowOpId,
                    candidateRef,
                    OperationStatus.Rejected,
                    resolveErr,
                    0,
                    steps.Length,
                    null,
                    sw.Elapsed.TotalMilliseconds,
                    "起始目标窗口不存在或句柄已过期。");
            }

            if (activeInfo.AuthorizedScope == AuthorizationScope.Denied)
            {
                sw.Stop();
                return BuildFlowFailure(
                    flowOpId,
                    candidateRef,
                    OperationStatus.Rejected,
                    ErrorCode.ERR_NOT_AUTHORIZED,
                    0,
                    steps.Length,
                    null,
                    sw.Elapsed.TotalMilliseconds,
                    $"进程 '{activeInfo.ExeName}' 未被授权访问。");
            }

            if (!string.IsNullOrWhiteSpace(windowFilter))
            {
                string trimmedFilter = windowFilter.Trim();
                bool matchesExe = activeInfo.ExeName.Contains(trimmedFilter, StringComparison.OrdinalIgnoreCase);
                string? title = _registry.ListWindows(trimmedFilter, includeUnauthorized: false, _policy, includeProfile: false)
                    .FirstOrDefault(w => w.WindowRef == candidateRef)?.Title;
                if (!matchesExe && title is null)
                {
                    sw.Stop();
                    return BuildFlowFailure(
                        flowOpId,
                        candidateRef,
                        OperationStatus.Rejected,
                        ErrorCode.ERR_INVALID_ARGUMENT,
                        0,
                        steps.Length,
                        null,
                        sw.Elapsed.TotalMilliseconds,
                        $"windowRef '{candidateRef}' 与 windowFilter '{trimmedFilter}' 不匹配。");
                }
            }

            activeRef = candidateRef;
        }
        else if (!string.IsNullOrWhiteSpace(windowFilter))
        {
            IReadOnlyList<WindowSummary> matched = _registry.ListWindows(
                windowFilter.Trim(),
                includeUnauthorized: false,
                _policy,
                includeProfile: true,
                _admissions);

            if (matched.Count == 0)
            {
                sw.Stop();
                return BuildFlowFailure(
                    flowOpId,
                    null,
                    OperationStatus.Rejected,
                    ErrorCode.ERR_WINDOW_NOT_FOUND,
                    0,
                    steps.Length,
                    null,
                    sw.Elapsed.TotalMilliseconds,
                    $"未找到匹配 '{windowFilter.Trim()}' 的已授权窗口。");
            }

            if (matched.Count > 1)
            {
                sw.Stop();
                return BuildFlowFailure(
                    flowOpId,
                    null,
                    OperationStatus.Rejected,
                    ErrorCode.ERR_AMBIGUOUS_TARGET,
                    0,
                    steps.Length,
                    null,
                    sw.Elapsed.TotalMilliseconds,
                    $"匹配 '{windowFilter.Trim()}' 的已授权窗口有 {matched.Count} 个，请改用明确 windowRef 或更精确过滤词。",
                    matchedWindows: matched);
            }

            activeRef = matched[0].WindowRef;
            if (!_registry.TryResolveAuthorized(activeRef, _policy, out activeIdentity, out activeInfo, out ErrorCode resolveErr) ||
                activeIdentity is null ||
                activeInfo is null)
            {
                sw.Stop();
                return BuildFlowFailure(
                    flowOpId,
                    activeRef,
                    OperationStatus.Rejected,
                    resolveErr,
                    0,
                    steps.Length,
                    null,
                    sw.Elapsed.TotalMilliseconds,
                    "解析匹配窗口身份失败。");
            }
        }
        else if (steps.Length > 0 &&
                 string.Equals(steps[0].Kind.Trim(), "launch_app", StringComparison.OrdinalIgnoreCase))
        {
            activeRef = default;
            activeIdentity = null;
            activeInfo = null;
        }
        else
        {
            sw.Stop();
            return BuildFlowFailure(
                flowOpId,
                null,
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                0,
                steps.Length,
                null,
                sw.Elapsed.TotalMilliseconds,
                "必须提供 windowRef 或 windowFilter 之一定位起始窗口（或将第 0 步设为 launch_app）。");
        }

        int effectiveFlowTimeoutMs = Math.Clamp(timeoutMs > 0 ? timeoutMs : 15000, 1000, 60000);
        using var flowCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        flowCts.CancelAfter(effectiveFlowTimeoutMs);

        HashSet<long> knownProcessHwnds = activeIdentity is not null
            ? WindowIdentityResolver.EnumerateProcessTopLevelHwnds(activeIdentity.Pid, activeIdentity.ContentPid)
            : [];
        string? pendingConfirmToken = string.IsNullOrWhiteSpace(confirmToken) ? null : confirmToken.Trim();
        var stepResults = new List<FlowStepResult>(steps.Length);
        var allSpawnedWindows = new List<WindowSummary>();
        var seenSpawnedRefs = new HashSet<string>(StringComparer.Ordinal);
        int completedSteps = 0;
        GuardVerdict worstGuard = GuardVerdict.Clean;
        int totalFocusSwitches = 0;
        string? flowBaselineHash = null;
        FramePx? lastFocusFramePoint = null;
        string? activeFrameId = null;
        // A-1：当可选 switch_window 失败时进入“所属窗口缺失”隔离态，直到下一次成功的 switch_window 或 launch_app 重新绑定窗口，
        // 彻底杜绝后续步骤（哪怕也带 optional:true）错误落到上一个主窗口上。
        bool activeWindowMissingDueToOptionalSwitch = false;

        if (verifyVisualDelta && activeIdentity is not null && activeInfo is not null && activeInfo.AllowCapture && !activeInfo.IsManagedBrowser)
        {
            flowBaselineHash = await CaptureBaselineFrameHashAsync(activeRef, activeIdentity, activeInfo, flowCts.Token).ConfigureAwait(false);
        }

        try
        {
            for (int stepIndex = 0; stepIndex < steps.Length; stepIndex++)
            {
                long remainingFlowMs = effectiveFlowTimeoutMs - sw.ElapsedMilliseconds;
                if (remainingFlowMs <= 0 || flowCts.IsCancellationRequested)
                {
                    sw.Stop();
                    return CompleteFlowResponse(
                        flowOpId,
                        activeRef,
                        OperationStatus.Rejected,
                        ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                        completedSteps,
                        steps.Length,
                        stepIndex,
                        worstGuard,
                        confirmTokenOut: null,
                        allSpawnedWindows,
                        matchedWindows: null,
                        candidates: null,
                        stepResults,
                        sw.Elapsed.TotalMilliseconds,
                        $"流水线总超时 ({effectiveFlowTimeoutMs}ms) 已耗尽。",
                        focusSwitchCount: totalFocusSwitches);
                }

                // 单次焦点租约微批处理折叠：当连续 >= 2 步直达 act / wait_ms 且至少 1 步需要直达聚焦时，合并为单次 Worker ExecuteActionBatch（最多切前 1 次）。
                if (_policy.IsFocusFallbackAllowed &&
                    !activeWindowMissingDueToOptionalSwitch &&
                    string.IsNullOrWhiteSpace(pendingConfirmToken) &&
                    !string.IsNullOrEmpty(activeRef.Value))
                {
                    int batchLen = CountCoalescableDirectBatchLength(steps, stepIndex);
                    if (batchLen >= 2)
                    {
                        int batchTimeoutMs = (int)Math.Clamp(remainingFlowMs, 500, 30_000);
                        BatchCoalesceOutcome? batchOutcome = await TryExecuteCoalescedDirectBatchAsync(
                            flowOpId,
                            activeRef,
                            steps,
                            stepIndex,
                            batchLen,
                            batchTimeoutMs,
                            activeFrameId,
                            flowCts.Token).ConfigureAwait(false);

                        if (batchOutcome is not null)
                        {
                            totalFocusSwitches += batchOutcome.FocusSwitchCount;
                            if (batchOutcome.LastFramePoint.HasValue)
                            {
                                lastFocusFramePoint = batchOutcome.LastFramePoint;
                            }

                            stepResults.AddRange(batchOutcome.StepResults);
                            completedSteps += batchOutcome.CompletedCount;

                            if (!batchOutcome.AllSucceeded)
                            {
                                sw.Stop();
                                return CompleteFlowResponse(
                                    flowOpId,
                                    activeRef,
                                    batchOutcome.Status,
                                    batchOutcome.Reason,
                                    completedSteps,
                                    steps.Length,
                                    batchOutcome.FailedStepIndex ?? stepIndex,
                                    worstGuard,
                                    confirmTokenOut: null,
                                    allSpawnedWindows,
                                    matchedWindows: null,
                                    candidates: null,
                                    stepResults,
                                    sw.Elapsed.TotalMilliseconds,
                                    batchOutcome.Detail,
                                    focusSwitchCount: totalFocusSwitches);
                            }

                            stepIndex += batchLen - 1;
                            continue;
                        }
                    }
                }

                FlowStepSpec step = steps[stepIndex];
                string kind = step.Kind.Trim().ToLowerInvariant();
                int stepBudgetMs = (int)Math.Clamp(
                    step.TimeoutMs is > 0 ? Math.Min(step.TimeoutMs.Value, remainingFlowMs) : Math.Min(DefaultActTimeoutMs, remainingFlowMs),
                    100,
                    60000);

                // A-1：若前置可选切窗失败导致当前窗口作用域缺失，对非切窗/非启动步骤立即隔离处理，严禁作用在旧窗口。
                if (activeWindowMissingDueToOptionalSwitch &&
                    kind is not ("launch_app" or "switch_window" or "wait_ms"))
                {
                    if (step.Optional)
                    {
                        stepResults.Add(new FlowStepResult(
                            StepIndex: stepIndex,
                            Kind: kind,
                            WindowRef: null,
                            Status: OperationStatus.Rejected,
                            Reason: ErrorCode.ERR_WINDOW_NOT_FOUND,
                            OperationId: null,
                            Detail: "[optional 跳过] 前置可选切窗未命中，当前所属窗口缺失，已隔离跳过避免误操作原窗口。"));
                        completedSteps++;
                        continue;
                    }

                    sw.Stop();
                    return CompleteFlowResponse(
                        flowOpId,
                        null,
                        OperationStatus.Rejected,
                        ErrorCode.ERR_WINDOW_NOT_FOUND,
                        completedSteps,
                        steps.Length,
                        stepIndex,
                        worstGuard,
                        confirmTokenOut: null,
                        allSpawnedWindows,
                        matchedWindows: null,
                        candidates: null,
                        stepResults,
                        sw.Elapsed.TotalMilliseconds,
                        "前置可选切窗失败导致当前所属窗口缺失，拒绝将必选步骤误作用在原窗口。请先通过 switch_window 或 launch_app 重新绑定窗口。",
                        focusSwitchCount: totalFocusSwitches);
                }

                if (kind == "launch_app")
                {
                    (_, LaunchAppToolResponse launchDto) = await ExecuteLaunchAppCoreAsync(
                        target: step.Target ?? step.Value ?? string.Empty,
                        arguments: step.Arguments,
                        workingDirectory: step.WorkingDirectory,
                        waitForWindow: step.WaitForWindow ?? true,
                        windowFilter: step.WindowFilter,
                        reuseExisting: step.ReuseExisting ?? false,
                        timeoutMs: stepBudgetMs,
                        ct: flowCts.Token).ConfigureAwait(false);

                    bool launchOptionalSkip = launchDto.Status != OperationStatus.Ok &&
                                              CanSwallowOptionalFailure(step, launchDto.Status, launchDto.Reason, dispatched: false);
                    stepResults.Add(new FlowStepResult(
                        StepIndex: stepIndex,
                        Kind: "launch_app",
                        WindowRef: launchDto.WindowRef?.Value,
                        Status: launchDto.Status,
                        Reason: launchDto.Reason,
                        OperationId: launchDto.OperationId,
                        Detail: launchOptionalSkip ? $"[optional 跳过] {launchDto.Detail}" : launchDto.Detail));

                    if (launchDto.Status != OperationStatus.Ok)
                    {
                        if (launchOptionalSkip)
                        {
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            string.IsNullOrEmpty(activeRef.Value) ? null : activeRef,
                            launchDto.Status,
                            launchDto.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            confirmTokenOut: null,
                            allSpawnedWindows,
                            matchedWindows: null,
                            candidates: null,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            launchDto.Detail,
                            focusSwitchCount: totalFocusSwitches);
                    }

                    if (launchDto.WindowRef is { } launchedRef)
                    {
                        activeRef = launchedRef;
                        activeFrameId = null;
                        activeWindowMissingDueToOptionalSwitch = false;
                        if (launchDto.Window is not null && seenSpawnedRefs.Add(launchedRef.Value))
                        {
                            allSpawnedWindows.Add(launchDto.Window);
                        }

                        if (_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? launchedId, out AuthorizedWindowInfo? launchedInfo, out _) &&
                            launchedId is not null)
                        {
                            knownProcessHwnds = WindowIdentityResolver.EnumerateProcessTopLevelHwnds(launchedId.Pid, launchedId.ContentPid);
                            if (verifyVisualDelta && flowBaselineHash is null && launchedInfo is { AllowCapture: true, IsManagedBrowser: false })
                            {
                                flowBaselineHash = await CaptureBaselineFrameHashAsync(activeRef, launchedId, launchedInfo, flowCts.Token).ConfigureAwait(false);
                            }
                        }
                    }

                    completedSteps++;
                }
                else if (kind == "wait_ms")
                {
                    int delay = ResolveWaitMs(step, defaultMs: 150);
                    if (delay > 0)
                    {
                        await Task.Delay(delay, flowCts.Token).ConfigureAwait(false);
                    }

                    stepResults.Add(new FlowStepResult(
                        StepIndex: stepIndex,
                        Kind: "wait_ms",
                        WindowRef: string.IsNullOrEmpty(activeRef.Value) ? null : activeRef.Value,
                        Status: OperationStatus.Ok,
                        Reason: ErrorCode.None,
                        OperationId: NextOperationId("w"),
                        Detail: $"已等待 {delay}ms。"));
                    completedSteps++;
                }
                else if (kind == "act")
                {
                    if (string.IsNullOrEmpty(activeRef.Value))
                    {
                        if (step.Optional)
                        {
                            stepResults.Add(new FlowStepResult(stepIndex, "act", null, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND, null, "[optional 跳过] 当前尚无活跃目标窗口。"));
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return BuildFlowFailure(flowOpId, null, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND,
                            completedSteps, steps.Length, stepIndex, sw.Elapsed.TotalMilliseconds,
                            "当前尚无活跃目标窗口，无法执行 act 步骤。");
                    }

                    if (step.FrameX.HasValue && step.FrameY.HasValue)
                    {
                        lastFocusFramePoint = new FramePx(
                            (int)Math.Round(step.FrameX.Value),
                            (int)Math.Round(step.FrameY.Value));
                    }

                    string? effectiveFrameId = !string.IsNullOrWhiteSpace(step.FrameId)
                        ? step.FrameId
                        : ((step.FrameX.HasValue || step.MarkId.HasValue) ? activeFrameId : null);

                    (_, ActToolResponse directActDto) = await ExecuteActCoreAsync(
                        windowRef: activeRef.Value,
                        elementRef: step.ElementRef,
                        action: step.Action ?? string.Empty,
                        value: step.Value,
                        toggleState: step.ToggleState,
                        scrollHorizontalPercent: step.ScrollHorizontalPercent,
                        scrollVerticalPercent: step.ScrollVerticalPercent,
                        expect: step.Expect,
                        confirmToken: pendingConfirmToken,
                        timeoutMs: stepBudgetMs,
                        idempotencyKey: step.IdempotencyKey,
                        frameId: effectiveFrameId,
                        frameX: step.FrameX,
                        frameY: step.FrameY,
                        adapter: step.Adapter,
                        textMode: step.TextMode,
                        overrideTargetLabel: null,
                        allowCrossSnapshotConfirmMatch: true,
                        markId: step.MarkId,
                        deliveryMode: step.DeliveryMode,
                        coordSpace: step.CoordSpace,
                        toFrameX: step.ToFrameX,
                        toFrameY: step.ToFrameY,
                        wheelDelta: step.WheelDelta,
                        wheelDeltaX: step.WheelDeltaX,
                        dragSteps: step.DragSteps,
                        dragDurationMs: step.DragDurationMs,
                        ct: flowCts.Token).ConfigureAwait(false);

                    if (string.Equals(directActDto.Tier, ExecutionTiers.Tier4DirectFallback, StringComparison.Ordinal) && directActDto.Dispatched)
                    {
                        totalFocusSwitches++;
                    }

                    if (!string.IsNullOrWhiteSpace(pendingConfirmToken))
                    {
                        pendingConfirmToken = null;
                    }

                    bool actOptionalSkip = directActDto.Envelope.Status != OperationStatus.Ok &&
                                           CanSwallowOptionalFailure(step, directActDto.Envelope.Status, directActDto.Envelope.Reason, directActDto.Dispatched);
                    stepResults.Add(new FlowStepResult(
                        StepIndex: stepIndex,
                        Kind: "act",
                        WindowRef: activeRef.Value,
                        Status: directActDto.Envelope.Status,
                        Reason: directActDto.Envelope.Reason,
                        OperationId: directActDto.Envelope.OperationId,
                        Detail: actOptionalSkip ? $"[optional 跳过] {directActDto.Postcondition}" : directActDto.Postcondition,
                        Tier: directActDto.Tier,
                        Guard: directActDto.Guard,
                        SpawnedWindows: directActDto.SpawnedWindows,
                        ElementRef: step.ElementRef));

                    worstGuard = GuardEventClassifier.MergeWorstGuard(worstGuard, directActDto.Guard);
                    if (directActDto.SpawnedWindows is { Count: > 0 })
                    {
                        foreach (WindowSummary spawned in directActDto.SpawnedWindows)
                        {
                            if (seenSpawnedRefs.Add(spawned.WindowRef.Value))
                            {
                                allSpawnedWindows.Add(spawned);
                            }
                        }
                    }

                    if (directActDto.Envelope.Status != OperationStatus.Ok)
                    {
                        if (actOptionalSkip)
                        {
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            activeRef,
                            directActDto.Envelope.Status,
                            directActDto.Envelope.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            directActDto.ConfirmToken,
                            allSpawnedWindows,
                            matchedWindows: null,
                            directActDto.Candidates,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            directActDto.Postcondition);
                    }

                    completedSteps++;
                    if (step.AutoSwitchSpawnedWindow && directActDto.SpawnedWindows is [WindowSummary directSpawned])
                    {
                        activeRef = directSpawned.WindowRef;
                        activeFrameId = null;
                    }
                }
                else if (kind == "ocr_click")
                {
                    if (string.IsNullOrEmpty(activeRef.Value))
                    {
                        if (step.Optional)
                        {
                            stepResults.Add(new FlowStepResult(stepIndex, "ocr_click", null, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND, null, "[optional 跳过] 当前尚无活跃目标窗口。"));
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return BuildFlowFailure(flowOpId, null, OperationStatus.Rejected, ErrorCode.ERR_WINDOW_NOT_FOUND,
                            completedSteps, steps.Length, stepIndex, sw.Elapsed.TotalMilliseconds,
                            "当前尚无活跃目标窗口，无法执行 ocr_click 步骤。");
                    }

                    FlowStepOutcome ocrClickOutcome = await ExecuteFlowOcrClickStepAsync(
                        stepIndex,
                        step,
                        activeRef,
                        stepBudgetMs,
                        pendingConfirmToken,
                        flowCts.Token).ConfigureAwait(false);

                    if (ocrClickOutcome.UsedConfirmToken)
                    {
                        pendingConfirmToken = null;
                    }

                    if (string.Equals(ocrClickOutcome.StepResult.Tier, ExecutionTiers.Tier4DirectFallback, StringComparison.Ordinal) &&
                        ocrClickOutcome.Status == OperationStatus.Ok)
                    {
                        totalFocusSwitches++;
                    }

                    if (!string.IsNullOrWhiteSpace(ocrClickOutcome.StepResult.FrameId))
                    {
                        activeFrameId = ocrClickOutcome.StepResult.FrameId;
                    }

                    bool ocrOptionalSkip = ocrClickOutcome.Status != OperationStatus.Ok &&
                                           CanSwallowOptionalFailure(step, ocrClickOutcome.Status, ocrClickOutcome.Reason, ocrClickOutcome.Dispatched);
                    stepResults.Add(ocrOptionalSkip
                        ? ocrClickOutcome.StepResult with { Detail = $"[optional 跳过] {ocrClickOutcome.StepResult.Detail}" }
                        : ocrClickOutcome.StepResult);
                    worstGuard = GuardEventClassifier.MergeWorstGuard(worstGuard, ocrClickOutcome.Guard);

                    if (ocrClickOutcome.SpawnedWindows is { Count: > 0 })
                    {
                        foreach (WindowSummary spawned in ocrClickOutcome.SpawnedWindows)
                        {
                            if (seenSpawnedRefs.Add(spawned.WindowRef.Value))
                            {
                                allSpawnedWindows.Add(spawned);
                            }
                        }
                    }

                    if (ocrClickOutcome.Status != OperationStatus.Ok)
                    {
                        if (ocrOptionalSkip)
                        {
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            activeRef,
                            ocrClickOutcome.Status,
                            ocrClickOutcome.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            ocrClickOutcome.ConfirmToken,
                            allSpawnedWindows,
                            matchedWindows: null,
                            ocrClickOutcome.Candidates,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            ocrClickOutcome.Detail);
                    }

                    completedSteps++;
                    if (step.AutoSwitchSpawnedWindow && ocrClickOutcome.SpawnedWindows is [WindowSummary ocrSpawned])
                    {
                        activeRef = ocrSpawned.WindowRef;
                        activeFrameId = null;
                        if (_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? switchedId, out _, out _) &&
                            switchedId is not null)
                        {
                            knownProcessHwnds.Add(switchedId.Hwnd);
                        }
                    }
                }
                else if (kind == "find_and_act")
                {
                    FlowStepOutcome outcome = await ExecuteFlowFindAndActStepAsync(
                        stepIndex,
                        step,
                        activeRef,
                        stepBudgetMs,
                        pendingConfirmToken,
                        flowCts.Token).ConfigureAwait(false);

                    if (outcome.UsedConfirmToken)
                    {
                        pendingConfirmToken = null;
                    }

                    bool findOptionalSkip = outcome.Status != OperationStatus.Ok &&
                                            CanSwallowOptionalFailure(step, outcome.Status, outcome.Reason, outcome.Dispatched);
                    stepResults.Add(findOptionalSkip
                        ? outcome.StepResult with { Detail = $"[optional 跳过] {outcome.StepResult.Detail}" }
                        : outcome.StepResult);
                    worstGuard = GuardEventClassifier.MergeWorstGuard(worstGuard, outcome.Guard);

                    if (outcome.SpawnedWindows is { Count: > 0 })
                    {
                        foreach (WindowSummary spawned in outcome.SpawnedWindows)
                        {
                            if (seenSpawnedRefs.Add(spawned.WindowRef.Value))
                            {
                                allSpawnedWindows.Add(spawned);
                            }
                        }
                    }

                    if (outcome.Status != OperationStatus.Ok)
                    {
                        if (findOptionalSkip)
                        {
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            activeRef,
                            outcome.Status,
                            outcome.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            outcome.ConfirmToken,
                            allSpawnedWindows,
                            matchedWindows: null,
                            outcome.Candidates,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            outcome.Detail);
                    }

                    completedSteps++;
                    if (step.AutoSwitchSpawnedWindow && outcome.SpawnedWindows is [WindowSummary singleSpawned])
                    {
                        activeRef = singleSpawned.WindowRef;
                        activeFrameId = null;
                        if (_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? switchedId, out _, out _) &&
                            switchedId is not null)
                        {
                            knownProcessHwnds.Add(switchedId.Hwnd);
                        }
                    }
                }
                else if (kind == "wait")
                {
                    FlowStepOutcome waitOutcome = await ExecuteFlowWaitStepAsync(
                        stepIndex,
                        step,
                        activeRef,
                        stepBudgetMs,
                        knownProcessHwnds,
                        flowCts.Token).ConfigureAwait(false);

                    bool waitOptionalSkip = waitOutcome.Status != OperationStatus.Ok &&
                                            CanSwallowOptionalFailure(step, waitOutcome.Status, waitOutcome.Reason, dispatched: false);
                    stepResults.Add(waitOptionalSkip
                        ? waitOutcome.StepResult with { Detail = $"[optional 跳过] {waitOutcome.StepResult.Detail}" }
                        : waitOutcome.StepResult);
                    if (waitOutcome.SpawnedWindows is { Count: > 0 })
                    {
                        foreach (WindowSummary spawned in waitOutcome.SpawnedWindows)
                        {
                            if (seenSpawnedRefs.Add(spawned.WindowRef.Value))
                            {
                                allSpawnedWindows.Add(spawned);
                            }
                        }
                    }

                    if (waitOutcome.Status != OperationStatus.Ok)
                    {
                        if (waitOptionalSkip)
                        {
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            activeRef,
                            waitOutcome.Status,
                            waitOutcome.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            confirmTokenOut: null,
                            allSpawnedWindows,
                            waitOutcome.MatchedWindows,
                            candidates: null,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            waitOutcome.Detail);
                    }

                    if (waitOutcome.SwitchedWindowRef is { } newRef)
                    {
                        activeRef = newRef;
                        activeFrameId = null;
                        if (_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? newId, out _, out _) &&
                            newId is not null)
                        {
                            knownProcessHwnds.Add(newId.Hwnd);
                        }
                    }

                    completedSteps++;
                }
                else if (kind == "observe")
                {
                    string obsMode = string.IsNullOrWhiteSpace(step.Mode) ? "hybrid" : step.Mode.Trim();
                    (_, ObserveToolResponse obsDto) = await ExecuteObserveCoreAsync(
                        activeRef.Value,
                        obsMode,
                        step.Query,
                        elementRef: null,
                        sinceSnapshotId: null,
                        step.MaxNodes > 0 ? step.MaxNodes : DefaultObserveMaxNodes,
                        step.MaxDepth > 0 ? step.MaxDepth : DefaultObserveMaxDepth,
                        region: null,
                        includeTree: true,
                        interactiveOnly: step.InteractiveOnly,
                        maxImageEdge: step.MaxImageEdge,
                        includeImage: step.IncludeImage,
                        upscale2x: step.Upscale2x,
                        ct: flowCts.Token).ConfigureAwait(false);

                    string obsSummaryDetail = obsDto.Status == OperationStatus.Ok
                        ? $"mode={obsDto.Mode};elements={obsDto.Snapshot?.Elements.Count ?? 0};ocrLines={obsDto.Untrusted?.Lines?.Count ?? 0};frameId={obsDto.FrameId ?? "none"}"
                        : (obsDto.Detail ?? obsDto.Reason.ToString());

                    bool obsOptionalSkip = obsDto.Status != OperationStatus.Ok &&
                                           CanSwallowOptionalFailure(step, obsDto.Status, obsDto.Reason, dispatched: false);
                    stepResults.Add(new FlowStepResult(
                        StepIndex: stepIndex,
                        Kind: "observe",
                        WindowRef: activeRef.Value,
                        Status: obsDto.Status,
                        Reason: obsDto.Reason,
                        OperationId: obsDto.OperationId,
                        Detail: SanitizeMcpDiagnosticText(obsOptionalSkip ? $"[optional 跳过] {obsSummaryDetail}" : obsSummaryDetail),
                        SnapshotId: obsDto.Snapshot?.SnapshotId ?? obsDto.Untrusted?.SnapshotId,
                        FrameId: obsDto.FrameId,
                        ElementCount: obsDto.Snapshot?.Elements.Count,
                        OcrFullText: obsDto.Untrusted?.FullText));

                    if (obsDto.Status != OperationStatus.Ok)
                    {
                        if (obsOptionalSkip)
                        {
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            activeRef,
                            obsDto.Status,
                            obsDto.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            confirmTokenOut: null,
                            allSpawnedWindows,
                            matchedWindows: null,
                            candidates: null,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            obsDto.Detail);
                    }

                    if (!string.IsNullOrWhiteSpace(obsDto.FrameId))
                    {
                        activeFrameId = obsDto.FrameId;
                    }

                    completedSteps++;
                }
                else if (kind == "switch_window")
                {
                    FlowStepOutcome switchOutcome = await ExecuteFlowSwitchWindowStepAsync(
                        stepIndex,
                        step,
                        stepBudgetMs,
                        flowCts.Token).ConfigureAwait(false);

                    bool switchOptionalSkip = (switchOutcome.Status != OperationStatus.Ok || switchOutcome.SwitchedWindowRef is null) &&
                                              CanSwallowOptionalFailure(step, switchOutcome.Status, switchOutcome.Reason, dispatched: false);
                    stepResults.Add(switchOptionalSkip
                        ? switchOutcome.StepResult with { Detail = $"[optional 跳过] {switchOutcome.StepResult.Detail}" }
                        : switchOutcome.StepResult);

                    if (switchOutcome.Status != OperationStatus.Ok || switchOutcome.SwitchedWindowRef is null)
                    {
                        if (switchOptionalSkip)
                        {
                            // A-1：标记当前窗口作用域缺失，防止后续步骤落到旧窗口
                            activeWindowMissingDueToOptionalSwitch = true;
                            activeFrameId = null;
                            completedSteps++;
                            continue;
                        }

                        sw.Stop();
                        return CompleteFlowResponse(
                            flowOpId,
                            activeRef,
                            switchOutcome.Status,
                            switchOutcome.Reason,
                            completedSteps,
                            steps.Length,
                            stepIndex,
                            worstGuard,
                            confirmTokenOut: null,
                            allSpawnedWindows,
                            switchOutcome.MatchedWindows,
                            candidates: null,
                            stepResults,
                            sw.Elapsed.TotalMilliseconds,
                            switchOutcome.Detail);
                    }

                    activeRef = switchOutcome.SwitchedWindowRef.Value;
                    activeFrameId = null;
                    activeWindowMissingDueToOptionalSwitch = false;
                    if (_registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? swId, out _, out _) &&
                        swId is not null)
                    {
                        knownProcessHwnds = WindowIdentityResolver.EnumerateProcessTopLevelHwnds(swId.Pid, swId.ContentPid);
                    }

                    completedSteps++;
                }
            }

            VisualDeltaReport? postFlowDelta = null;
            byte[]? postFlowPngBytes = null;
            if ((verifyVisualDelta || !string.Equals(normalizedAfterImageMode, "none", StringComparison.Ordinal)) &&
                !string.IsNullOrEmpty(activeRef.Value) &&
                _registry.TryResolveAuthorized(activeRef, _policy, out WindowIdentity? finalId, out AuthorizedWindowInfo? finalInfo, out _) &&
                finalId is not null &&
                finalInfo is { AllowCapture: true, IsManagedBrowser: false })
            {
                (postFlowDelta, postFlowPngBytes) = await CapturePostActionVisualAsync(
                    activeRef,
                    finalId,
                    finalInfo,
                    flowBaselineHash,
                    normalizedAfterImageMode,
                    lastFocusFramePoint,
                    flowCts.Token).ConfigureAwait(false);
            }

            sw.Stop();
            return CompleteFlowResponse(
                flowOpId,
                activeRef,
                OperationStatus.Ok,
                ErrorCode.None,
                completedSteps,
                steps.Length,
                stoppedAtStep: null,
                worstGuard,
                confirmTokenOut: null,
                allSpawnedWindows,
                matchedWindows: null,
                candidates: null,
                stepResults,
                sw.Elapsed.TotalMilliseconds,
                $"流水线已全部完成（{completedSteps}/{steps.Length} 步{(totalFocusSwitches > 0 ? $"，焦点切换 {totalFocusSwitches} 次" : string.Empty)}）。",
                focusSwitchCount: totalFocusSwitches,
                visualDelta: postFlowDelta,
                afterPngBytes: postFlowPngBytes);
        }
        catch (OperationCanceledException) when (!ct.IsCancellationRequested)
        {
            sw.Stop();
            return CompleteFlowResponse(
                flowOpId,
                activeRef,
                OperationStatus.Rejected,
                ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                completedSteps,
                steps.Length,
                stoppedAtStep: completedSteps < steps.Length ? completedSteps : steps.Length - 1,
                worstGuard,
                confirmTokenOut: null,
                allSpawnedWindows,
                matchedWindows: null,
                candidates: null,
                stepResults,
                sw.Elapsed.TotalMilliseconds,
                $"流水线执行达到总超时 ({effectiveFlowTimeoutMs}ms) 并已中止。");
        }
    }

    private static bool TryParseFlowSteps(string? stepsJson, out FlowStepSpec[]? steps, out string? error)
    {
        steps = null;
        error = null;
        if (string.IsNullOrWhiteSpace(stepsJson))
        {
            error = "stepsJson 不能为空。";
            return false;
        }

        try
        {
            steps = JsonSerializer.Deserialize<FlowStepSpec[]>(stepsJson, FlowJsonOptions);
        }
        catch (JsonException ex)
        {
            error = $"stepsJson 解析失败：{ex.Message}";
            return false;
        }

        if (steps is null || steps.Length == 0)
        {
            error = "stepsJson 必须包含至少 1 个步骤。";
            return false;
        }

        if (steps.Length > MaxFlowSteps)
        {
            error = $"stepsJson 单次最多允许 {MaxFlowSteps} 步（当前 {steps.Length} 步）。";
            return false;
        }

        for (int i = 0; i < steps.Length; i++)
        {
            FlowStepSpec? step = steps[i];
            if (step is null || string.IsNullOrWhiteSpace(step.Kind))
            {
                error = $"步骤 {i} 缺少 kind 字段。";
                return false;
            }

            string normalizedKind = step.Kind.Trim().ToLowerInvariant();
            if (normalizedKind is not ("launch_app" or "find_and_act" or "ocr_click" or "act" or "wait" or "wait_ms" or "observe" or "switch_window"))
            {
                error = $"步骤 {i} 的 kind '{step.Kind}' 不受支持，合法值为 launch_app / find_and_act / ocr_click / act / wait / wait_ms / observe / switch_window。";
                return false;
            }
        }

        return true;
    }

    internal static int ResolveWaitMs(FlowStepSpec step, int defaultMs) =>
        Math.Clamp(step.DelayMs ?? step.Ms ?? step.DurationMs ?? step.TimeoutMs ?? defaultMs, 0, 5000);

    /// <summary>
    /// A-2 严格白名单：仅允许吞掉“未派发、非 UnknownOutcome、属于目标缺失/等待超时类”的可选步骤失败，
    /// 绝不吞掉已派发未知结果、歧义目标、权限拦截、密码框、高危确认、守卫阻断或内部错误。
    /// </summary>
    internal static bool CanSwallowOptionalFailure(
        FlowStepSpec step,
        OperationStatus status,
        ErrorCode reason,
        bool dispatched) =>
        step.Optional &&
        !dispatched &&
        status != OperationStatus.UnknownOutcome &&
        reason is ErrorCode.ERR_WINDOW_NOT_FOUND
            or ErrorCode.ERR_STALE_TARGET
            or ErrorCode.ERR_POSTCONDITION_FAILED
            or ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED;

    private CallToolResult CompleteFlowResponse(
        string flowOpId,
        WindowRef? activeRef,
        OperationStatus status,
        ErrorCode reason,
        int completedSteps,
        int totalSteps,
        int? stoppedAtStep,
        GuardVerdict guard,
        string? confirmTokenOut,
        IReadOnlyList<WindowSummary> spawnedWindows,
        IReadOnlyList<WindowSummary>? matchedWindows,
        IReadOnlyList<ObservedElement>? candidates,
        IReadOnlyList<FlowStepResult> stepResults,
        double durationMs,
        string? detail,
        int? focusSwitchCount = null,
        VisualDeltaReport? visualDelta = null,
        byte[]? afterPngBytes = null)
    {
        string safeDetail = SanitizeMcpDiagnosticText(detail);
        FlowStepReceipt[] stepReceipts = BuildFlowStepReceipts(stepResults);
        bool flowDispatched = stepReceipts.Any(r => r.Dispatched);
        bool flowConfirmed = status == OperationStatus.Ok &&
                             stepReceipts.Length == totalSteps &&
                             stepReceipts.All(r => !r.SkippedOptional && r.Status == OperationStatus.Ok && r.Confirmed);
        LedgerState flowLedgerState = status switch
        {
            OperationStatus.Ok => LedgerState.Confirmed,
            OperationStatus.UnknownOutcome => LedgerState.Unknown,
            _ => LedgerState.Failed
        };
        var flowEnvelope = new OperationEnvelope(
            Status: status,
            Reason: reason,
            OperationId: flowOpId,
            WindowRef: activeRef is { Value.Length: > 0 } ? activeRef : null,
            Generation: 0,
            WorkerEpoch: _supervisor.CurrentEpoch);
        _ledger.Complete(
            flowOpId,
            flowLedgerState,
            flowEnvelope,
            dispatched: flowDispatched,
            confirmed: flowConfirmed,
            guardEvents: null,
            globalFrozen: _circuitBreaker.IsGlobalFrozen,
            persistToDisk: true,
            flowSteps: stepReceipts);

        _auditLogger.Log(
            "run_flow",
            flowOpId,
            activeRef?.Value,
            $"steps={totalSteps}",
            null,
            null,
            isSensitivePassword: reason == ErrorCode.ERR_SENSITIVE_TARGET,
            status.ToString(),
            reason.ToString(),
            durationMs,
            $"completed={completedSteps}/{totalSteps};stoppedAt={stoppedAtStep?.ToString() ?? "none"};focusSwitches={focusSwitchCount ?? 0};{SanitizeAuditDetail(safeDetail)}");

        var dto = new RunFlowResponse(
            Status: status,
            Reason: reason,
            OperationId: flowOpId,
            ActiveWindowRef: activeRef,
            CompletedSteps: completedSteps,
            TotalSteps: totalSteps,
            StoppedAtStep: stoppedAtStep,
            Guard: guard,
            ConfirmToken: confirmTokenOut,
            SpawnedWindows: spawnedWindows.Count > 0 ? spawnedWindows : null,
            MatchedWindows: matchedWindows,
            Candidates: candidates,
            StepResults: stepResults,
            UntrustedBanner: CompactFormatter.UntrustedBannerText,
            Detail: safeDetail,
            FocusSwitchCount: focusSwitchCount,
            VisualDelta: visualDelta,
            AfterImageAttached: afterPngBytes is { Length: > 0 } ? true : null);

        return afterPngBytes is { Length: > 0 }
            ? CompactFormatter.ToToolResultWithImage(dto, afterPngBytes)
            : CompactFormatter.ToToolResult(dto);
    }

    private FlowStepReceipt[] BuildFlowStepReceipts(IReadOnlyList<FlowStepResult> stepResults)
    {
        if (stepResults.Count == 0)
        {
            return [];
        }

        var receipts = new FlowStepReceipt[stepResults.Count];
        for (int i = 0; i < stepResults.Count; i++)
        {
            FlowStepResult s = stepResults[i];
            bool skippedOptional = s.Detail is not null &&
                                   s.Detail.StartsWith("[optional 跳过]", StringComparison.Ordinal);
            bool dispatched;
            bool confirmed;
            if (!string.IsNullOrWhiteSpace(s.OperationId) &&
                _ledger.TryGet(s.OperationId, out OperationLedgerEntry? subEntry) &&
                subEntry is not null)
            {
                dispatched = subEntry.Dispatched;
                confirmed = subEntry.Confirmed && !skippedOptional;
            }
            else
            {
                dispatched = !skippedOptional && s.Status is OperationStatus.Ok or OperationStatus.UnknownOutcome;
                confirmed = !skippedOptional && s.Status == OperationStatus.Ok;
            }

            receipts[i] = new FlowStepReceipt(
                StepIndex: s.StepIndex,
                Kind: s.Kind,
                WindowRef: s.WindowRef,
                Status: s.Status,
                Reason: s.Reason,
                Dispatched: dispatched,
                Confirmed: confirmed,
                SkippedOptional: skippedOptional,
                StepOperationId: s.OperationId,
                Tier: s.Tier);
        }

        return receipts;
    }

    private CallToolResult BuildFlowFailure(
        string flowOpId,
        WindowRef? activeWindowRef,
        OperationStatus status,
        ErrorCode reason,
        int completedSteps,
        int totalSteps,
        int? stoppedAtStep,
        double durationMs,
        string detail,
        IReadOnlyList<WindowSummary>? matchedWindows = null) =>
        CompleteFlowResponse(
            flowOpId,
            activeWindowRef,
            status,
            reason,
            completedSteps,
            totalSteps,
            stoppedAtStep,
            GuardVerdict.Clean,
            confirmTokenOut: null,
            spawnedWindows: [],
            matchedWindows,
            candidates: null,
            stepResults: [],
            durationMs,
            detail);

    private sealed record FlowStepOutcome(
        OperationStatus Status,
        ErrorCode Reason,
        GuardVerdict Guard,
        string? Detail,
        string? ConfirmToken,
        bool UsedConfirmToken,
        IReadOnlyList<ObservedElement>? Candidates,
        IReadOnlyList<WindowSummary>? MatchedWindows,
        IReadOnlyList<WindowSummary>? SpawnedWindows,
        WindowRef? SwitchedWindowRef,
        FlowStepResult StepResult,
        bool Dispatched = false)
    {
        public static FlowStepOutcome Fail(
            int stepIndex,
            string kind,
            WindowRef? wref,
            OperationStatus status,
            ErrorCode reason,
            string detail,
            IReadOnlyList<ObservedElement>? candidates = null,
            IReadOnlyList<WindowSummary>? matchedWindows = null)
        {
            string safe = SanitizeMcpDiagnosticText(detail);
            return new FlowStepOutcome(
                Status: status,
                Reason: reason,
                Guard: GuardVerdict.Clean,
                Detail: safe,
                ConfirmToken: null,
                UsedConfirmToken: false,
                Candidates: candidates,
                MatchedWindows: matchedWindows,
                SpawnedWindows: null,
                SwitchedWindowRef: null,
                StepResult: new FlowStepResult(stepIndex, kind, wref?.Value, status, reason, null, safe),
                Dispatched: false);
        }

        public static FlowStepOutcome FromAct(int stepIndex, WindowRef wref, ActToolResponse dto, bool usedConfirmToken, string? elementRef = null) =>
            new(
                Status: dto.Envelope.Status,
                Reason: dto.Envelope.Reason,
                Guard: dto.Guard,
                Detail: dto.Postcondition,
                ConfirmToken: dto.ConfirmToken,
                UsedConfirmToken: usedConfirmToken,
                Candidates: dto.Candidates,
                MatchedWindows: null,
                SpawnedWindows: dto.SpawnedWindows,
                SwitchedWindowRef: null,
                StepResult: new FlowStepResult(
                    StepIndex: stepIndex,
                    Kind: "find_and_act",
                    WindowRef: wref.Value,
                    Status: dto.Envelope.Status,
                    Reason: dto.Envelope.Reason,
                    OperationId: dto.Envelope.OperationId,
                    Detail: dto.Postcondition,
                    Tier: dto.Tier,
                    Guard: dto.Guard,
                    SpawnedWindows: dto.SpawnedWindows,
                    ElementRef: elementRef),
                Dispatched: dto.Dispatched);
    }

    internal sealed record FlowStepSpec(
        string Kind,
        string? Query = null,
        string? AutomationId = null,
        string? ControlType = null,
        string? Action = null,
        string? Value = null,
        bool? ToggleState = null,
        double? ScrollHorizontalPercent = null,
        double? ScrollVerticalPercent = null,
        string? Expect = null,
        string? LocateBy = null,
        bool AllowOcrFallback = false,
        bool AutoSwitchSpawnedWindow = false,
        string? Adapter = null,
        string? TextMode = null,
        string? Condition = null,
        string? ExpectedValue = null,
        string? Mode = null,
        string? WindowFilter = null,
        string? WindowRef = null,
        string? IdempotencyKey = null,
        int? TimeoutMs = null,
        int MaxNodes = DefaultObserveMaxNodes,
        int MaxDepth = DefaultObserveMaxDepth,
        string? Target = null,
        string? Arguments = null,
        string? WorkingDirectory = null,
        bool? WaitForWindow = null,
        bool? ReuseExisting = null,
        string? ElementRef = null,
        string? FrameId = null,
        double? FrameX = null,
        double? FrameY = null,
        int? MarkId = null,
        string? DeliveryMode = null,
        string? CoordSpace = null,
        double? ToFrameX = null,
        double? ToFrameY = null,
        int? WheelDelta = null,
        int? WheelDeltaX = null,
        int DragSteps = 10,
        int DragDurationMs = 120,
        int? DelayMs = null,
        int? Ms = null,
        int? DurationMs = null,
        bool InteractiveOnly = false,
        bool IncludeImage = false,
        int MaxImageEdge = 1280,
        bool Upscale2x = false,
        bool Optional = false,
        double OffsetX = 0,
        double OffsetY = 0);

    internal sealed record FlowStepResult(
        int StepIndex,
        string Kind,
        string? WindowRef,
        OperationStatus Status,
        ErrorCode Reason,
        string? OperationId,
        string? Detail,
        string? Tier = null,
        GuardVerdict? Guard = null,
        IReadOnlyList<WindowSummary>? SpawnedWindows = null,
        string? SnapshotId = null,
        string? FrameId = null,
        int? ElementCount = null,
        string? OcrFullText = null,
        string? ElementRef = null);

    internal sealed record RunFlowResponse(
        OperationStatus Status,
        ErrorCode Reason,
        string OperationId,
        WindowRef? ActiveWindowRef,
        int CompletedSteps,
        int TotalSteps,
        int? StoppedAtStep,
        GuardVerdict Guard,
        string? ConfirmToken,
        IReadOnlyList<WindowSummary>? SpawnedWindows,
        IReadOnlyList<WindowSummary>? MatchedWindows,
        IReadOnlyList<ObservedElement>? Candidates,
        IReadOnlyList<FlowStepResult> StepResults,
        string UntrustedBanner,
        string? Detail,
        int? FocusSwitchCount = null,
        VisualDeltaReport? VisualDelta = null,
        bool? AfterImageAttached = null);
}
