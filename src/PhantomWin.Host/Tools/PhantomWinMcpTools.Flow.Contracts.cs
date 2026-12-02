using System.Text.Json;
using ModelContextProtocol.Protocol;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Host.Ledger;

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
