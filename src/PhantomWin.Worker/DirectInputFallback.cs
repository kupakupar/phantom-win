using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;

namespace PhantomWin.Worker;

/// <summary>
/// V4 毫秒级瞬时聚焦与单次租约批处理执行器（仅在策略显式开启 allowFocusFallback / permissive 模式时启用）：
/// 1. 始终保持密码控件 (ES_PASSWORD) 与 UIPI 完整性边界无条件硬阻断；
/// 2. 支持单步与多步微批处理（ExecuteBatch），在单次焦点租约内原子完成连续点击/输入/按键/拖拽/滚轮，将 N 次闪烁压缩为最多 1 次；
/// 3. 默认纯 Unicode SendInput 零剪贴板污染；仅在显式指定 textMode="paste"/"replace_all_paste" 时走“备份-粘贴-还原”高速通道；
/// 4. 租约退出时毫秒级还原原物理光标坐标与原前台窗口。
/// </summary>
internal static class DirectInputFallback
{
    private const string TierName = ExecutionTiers.Tier4DirectFallback;

    private const int SwRestore = 9;
    private const int SmXVirtualScreen = 76;
    private const int SmYVirtualScreen = 77;
    private const int SmCxVirtualScreen = 78;
    private const int SmCyVirtualScreen = 79;

    private const uint InputMouse = 0;
    private const uint InputKeyboard = 1;

    private const uint MouseEventfMove = 0x0001;
    private const uint MouseEventfLeftDown = 0x0002;
    private const uint MouseEventfLeftUp = 0x0004;
    private const uint MouseEventfRightDown = 0x0008;
    private const uint MouseEventfRightUp = 0x0010;
    private const uint MouseEventfMiddleDown = 0x0020;
    private const uint MouseEventfMiddleUp = 0x0040;
    private const uint MouseEventfWheel = 0x0800;
    private const uint MouseEventfHWheel = 0x01000;
    private const uint MouseEventfVirtualDesk = 0x4000;
    private const uint MouseEventfAbsolute = 0x8000;

    private const int WheelDeltaUnit = 120;

    private const uint KeyEventfExtendedKey = 0x0001;
    private const uint KeyEventfKeyUp = 0x0002;
    private const uint KeyEventfUnicode = 0x0004;

    private const uint CfText = 1;
    private const uint CfOemText = 7;
    private const uint CfUnicodeText = 13;
    private const uint CfLocale = 16;
    private const uint GmemMoveable = 0x0002;
    private const uint GaRoot = 2;
    private const int GwlStyle = -16;

    private static readonly Lazy<uint> ExcludeClipboardMonitorFormat = new(() => RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"));
    private static readonly Lazy<uint> CanIncludeInClipboardHistoryFormat = new(() => RegisterClipboardFormatW("CanIncludeInClipboardHistory"));

    private const ushort VkShift = 0x10;
    private const ushort VkControl = 0x11;
    private const ushort VkMenu = 0x12;
    private const ushort VkLWin = 0x5B;
    private const ushort VkBack = 0x08;
    private const ushort VkTab = 0x09;
    private const ushort VkReturn = 0x0D;
    private const ushort VkEscape = 0x1B;
    private const ushort VkSpace = 0x20;
    private const ushort VkPrior = 0x21;
    private const ushort VkNext = 0x22;
    private const ushort VkEnd = 0x23;
    private const ushort VkHome = 0x24;
    private const ushort VkLeft = 0x25;
    private const ushort VkUp = 0x26;
    private const ushort VkRight = 0x27;
    private const ushort VkDown = 0x28;
    private const ushort VkInsert = 0x2D;
    private const ushort VkDelete = 0x2E;

    private static readonly IntegrityLevel SelfIntegrity =
        WindowIdentityResolver.GetIntegrityLevel(Environment.ProcessId);

    private readonly record struct ValidatedDirectStep(
        ExecuteActionPayload Payload,
        ScreenPx? StartPoint,
        ScreenPx? EndPoint,
        List<ushort>? KeyModifiers,
        ushort MainVk);

    private sealed class DirectStepBlockedException(ErrorCode error, string message) : Exception(message)
    {
        public ErrorCode Error { get; } = error;
    }

    public static OperationResult Execute(
        string operationId,
        int workerEpoch,
        ExecuteActionPayload payload,
        string? fallbackReason = null,
        Func<bool>? isUiaFocusedPassword = null)
    {
        OperationResult Build(OperationStatus status, ErrorCode err, bool dispatched, bool confirmed, string detail)
        {
            var env = new OperationEnvelope(status, err, operationId, null, payload.Target.Generation, workerEpoch);
            return new OperationResult(env, dispatched, confirmed, TierName, GuardVerdict.Clean, detail);
        }

        if (!payload.AllowFocusFallback)
        {
            return Build(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, false, false,
                "当前策略未开启 allowFocusFallback / permissive 模式，拒绝瞬时聚焦执行。");
        }

        if (!TryValidateTargetWindow(payload.Target, out ErrorCode targetErr, out string targetErrMsg))
        {
            return Build(OperationStatus.Rejected, targetErr, false, false, targetErrMsg);
        }

        if (!TryValidateStep(payload, out ValidatedDirectStep validated, out ErrorCode stepErr, out string stepErrMsg))
        {
            return Build(OperationStatus.Rejected, stepErr, false, false, stepErrMsg);
        }

        nint targetHwnd = (nint)payload.Target.Hwnd;
        nint contentHwnd = (nint)payload.Target.ContentHwnd;
        using var lease = new DirectFocusLease(targetHwnd, contentHwnd, payload.RestoreFocus);

        bool dispatched = false;
        try
        {
            if (!lease.Acquire(out bool restoredFromMinimized))
            {
                return Build(OperationStatus.Rejected, ErrorCode.ERR_GUARD_BLOCKED, false, false,
                    "无法将目标窗口短暂切换至前景，放弃直达输入以避免误伤其他窗口。");
            }

            if (restoredFromMinimized && !validated.StartPoint.HasValue)
            {
                validated = validated with { StartPoint = ResolveTargetScreenPoint(payload) };
            }

            ExecuteStepInLease(validated, lease, isUiaFocusedPassword, out dispatched, out string actionExtra);

            // 等待目标窗口消息队列消费刚投递的输入，再还原前台窗口
            Thread.Sleep(35);

            string detailPrefix = string.IsNullOrWhiteSpace(fallbackReason)
                ? "直达执行成功"
                : $"后台通道未命中 ({fallbackReason})，已自动瞬时聚焦回退执行成功";
            string coordInfo = validated.StartPoint.HasValue
                ? $" @({validated.StartPoint.Value.X},{validated.StartPoint.Value.Y})"
                : string.Empty;
            string restoreInfo = lease.WillRestoreForeground ? "，已还原原前台窗口" : string.Empty;
            return Build(OperationStatus.Ok, ErrorCode.None, dispatched, true,
                $"{detailPrefix}: {payload.Action}{coordInfo}{actionExtra}{restoreInfo}。");
        }
        catch (DirectStepBlockedException blocked)
        {
            return Build(
                dispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                blocked.Error,
                dispatched,
                false,
                blocked.Message);
        }
        catch (Exception ex)
        {
            return Build(
                dispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                ErrorCode.ERR_INTERNAL,
                dispatched,
                false,
                $"直达执行器异常: {ex.Message}");
        }
    }

    /// <summary>
    /// 在单次焦点租约内顺序执行多步直达微动作与短暂停顿，将连续动作的窗口切换次数压缩为最多 1 次。
    /// </summary>
    public static ExecuteActionBatchResult ExecuteBatch(
        string batchOperationId,
        int workerEpoch,
        ExecuteActionBatchPayload batchPayload,
        Func<bool>? isUiaFocusedPassword = null)
    {
        ArgumentNullException.ThrowIfNull(batchPayload);

        if (batchPayload.Steps is null || batchPayload.Steps.Count == 0)
        {
            return new ExecuteActionBatchResult(
                AllSucceeded: false,
                CompletedCount: 0,
                FocusSwitchCount: 0,
                Results: [],
                Detail: "批量执行步骤列表不能为空。");
        }

        if (!batchPayload.AllowFocusFallback)
        {
            var rejected = new OperationResult(
                new OperationEnvelope(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, batchOperationId, null, batchPayload.Target.Generation, workerEpoch),
                Dispatched: false,
                Confirmed: false,
                Tier: TierName,
                Guard: GuardVerdict.Clean,
                Postcondition: "当前策略未开启 allowFocusFallback / permissive 模式，拒绝批量瞬时聚焦执行。");
            return new ExecuteActionBatchResult(false, 0, 0, [rejected], rejected.Postcondition);
        }

        if (!TryValidateTargetWindow(batchPayload.Target, out ErrorCode targetErr, out string targetErrMsg))
        {
            var rejected = new OperationResult(
                new OperationEnvelope(OperationStatus.Rejected, targetErr, batchOperationId, null, batchPayload.Target.Generation, workerEpoch),
                Dispatched: false,
                Confirmed: false,
                Tier: TierName,
                Guard: GuardVerdict.Clean,
                Postcondition: targetErrMsg);
            return new ExecuteActionBatchResult(false, 0, 0, [rejected], targetErrMsg);
        }

        // 先全量预检所有步骤参数与密码框红线，确保任一步骤违规时绝不切前台
        var prepared = new List<(BatchActionStep Raw, ValidatedDirectStep? Validated)>(batchPayload.Steps.Count);
        for (int i = 0; i < batchPayload.Steps.Count; i++)
        {
            BatchActionStep step = batchPayload.Steps[i];
            if (step.Action is null)
            {
                if (step.DelayMs < 0 || step.DelayMs > 5000)
                {
                    var badDelay = new OperationResult(
                        new OperationEnvelope(OperationStatus.Rejected, ErrorCode.ERR_INVALID_ARGUMENT, step.StepOperationId, null, batchPayload.Target.Generation, workerEpoch),
                        false, false, TierName, GuardVerdict.Clean,
                        $"批处理步骤 {i} 的 delayMs ({step.DelayMs}) 超出允许范围 [0, 5000]。");
                    return new ExecuteActionBatchResult(false, 0, 0, [badDelay], badDelay.Postcondition);
                }

                prepared.Add((step, null));
                continue;
            }

            if (!TryValidateStep(step.Action, out ValidatedDirectStep validStep, out ErrorCode stepErr, out string stepErrMsg))
            {
                var badStep = new OperationResult(
                    new OperationEnvelope(OperationStatus.Rejected, stepErr, step.StepOperationId, null, batchPayload.Target.Generation, workerEpoch),
                    false, false, TierName, GuardVerdict.Clean,
                    $"批处理步骤 {i} 预检拒绝: {stepErrMsg}");
                return new ExecuteActionBatchResult(false, 0, 0, [badStep], badStep.Postcondition);
            }

            prepared.Add((step, validStep));
        }

        nint targetHwnd = (nint)batchPayload.Target.Hwnd;
        nint contentHwnd = (nint)batchPayload.Target.ContentHwnd;
        var results = new List<OperationResult>(prepared.Count);
        int completed = 0;
        int focusSwitches = 0;

        using var lease = new DirectFocusLease(targetHwnd, contentHwnd, batchPayload.RestoreFocus);

        if (!lease.Acquire(out bool restoredFromMinimized))
        {
            var failActivate = new OperationResult(
                new OperationEnvelope(OperationStatus.Rejected, ErrorCode.ERR_GUARD_BLOCKED, batchOperationId, null, batchPayload.Target.Generation, workerEpoch),
                false, false, TierName, GuardVerdict.Clean,
                "批处理无法将目标窗口短暂切换至前景，已中止执行。");
            return new ExecuteActionBatchResult(false, 0, 0, [failActivate], failActivate.Postcondition);
        }

        focusSwitches = lease.FocusSwitchCount;

        for (int i = 0; i < prepared.Count; i++)
        {
            (BatchActionStep rawStep, ValidatedDirectStep? validOpt) = prepared[i];
            if (validOpt is null)
            {
                int delay = Math.Clamp(rawStep.DelayMs, 0, 5000);
                if (delay > 0)
                {
                    Thread.Sleep(delay);
                }

                completed++;
                results.Add(new OperationResult(
                    new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, rawStep.StepOperationId, null, batchPayload.Target.Generation, workerEpoch),
                    Dispatched: true,
                    Confirmed: true,
                    Tier: TierName,
                    Guard: GuardVerdict.Clean,
                    Postcondition: $"单次焦点租约内等待 {delay}ms 完成。"));
                continue;
            }

            ValidatedDirectStep stepToRun = validOpt.Value;
            if (restoredFromMinimized && !stepToRun.StartPoint.HasValue)
            {
                stepToRun = stepToRun with { StartPoint = ResolveTargetScreenPoint(stepToRun.Payload) };
            }

            bool dispatched = false;
            try
            {
                ExecuteStepInLease(stepToRun, lease, isUiaFocusedPassword, out dispatched, out string extra);
                // 连续微动作之间留出极短消息队列落盘间隔，最后一步结束后统一留足 35ms 再还焦点
                Thread.Sleep(i < prepared.Count - 1 ? 18 : 35);

                completed++;
                string coordInfo = stepToRun.StartPoint.HasValue
                    ? $" @({stepToRun.StartPoint.Value.X},{stepToRun.StartPoint.Value.Y})"
                    : string.Empty;
                results.Add(new OperationResult(
                    new OperationEnvelope(OperationStatus.Ok, ErrorCode.None, rawStep.StepOperationId, null, batchPayload.Target.Generation, workerEpoch),
                    Dispatched: dispatched,
                    Confirmed: true,
                    Tier: TierName,
                    Guard: GuardVerdict.Clean,
                    Postcondition: $"单次焦点批处理执行成功: {stepToRun.Payload.Action}{coordInfo}{extra}。"));
            }
            catch (DirectStepBlockedException blocked)
            {
                results.Add(new OperationResult(
                    new OperationEnvelope(
                        dispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                        blocked.Error,
                        rawStep.StepOperationId,
                        null,
                        batchPayload.Target.Generation,
                        workerEpoch),
                    Dispatched: dispatched,
                    Confirmed: false,
                    Tier: TierName,
                    Guard: GuardVerdict.Clean,
                    Postcondition: $"批处理步骤 {i} 拦截: {blocked.Message}"));
                return new ExecuteActionBatchResult(
                    AllSucceeded: false,
                    CompletedCount: completed,
                    FocusSwitchCount: focusSwitches,
                    Results: results,
                    Detail: $"批处理在第 {i} 步被拦截 ({blocked.Error})：{blocked.Message}");
            }
            catch (Exception ex)
            {
                results.Add(new OperationResult(
                    new OperationEnvelope(
                        dispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected,
                        ErrorCode.ERR_INTERNAL,
                        rawStep.StepOperationId,
                        null,
                        batchPayload.Target.Generation,
                        workerEpoch),
                    Dispatched: dispatched,
                    Confirmed: false,
                    Tier: TierName,
                    Guard: GuardVerdict.Clean,
                    Postcondition: $"批处理步骤 {i} 异常: {ex.Message}"));
                return new ExecuteActionBatchResult(
                    AllSucceeded: false,
                    CompletedCount: completed,
                    FocusSwitchCount: focusSwitches,
                    Results: results,
                    Detail: $"批处理在第 {i} 步中断（已完成 {completed}/{prepared.Count} 步，焦点切换 {focusSwitches} 次）。");
            }
        }

        return new ExecuteActionBatchResult(
            AllSucceeded: true,
            CompletedCount: completed,
            FocusSwitchCount: focusSwitches,
            Results: results,
            Detail: $"单次焦点租约批处理全部完成（{completed}/{prepared.Count} 步，焦点切换 {focusSwitches} 次{(lease.WillRestoreForeground ? "，已还原原前台" : string.Empty)}）。");
    }

    private static bool TryValidateTargetWindow(WindowIdentity target, out ErrorCode error, out string message)
    {
        if (!WindowIdentityResolver.TryValidateLiveWindowIdentity(target, out ErrorCode liveErr, out string? liveReason))
        {
            error = liveErr != ErrorCode.None ? liveErr : ErrorCode.ERR_STALE_WINDOW;
            message = liveReason ?? "目标窗口已失效或进程已重建。";
            return false;
        }

        IntegrityLevel targetIntegrity = WindowIdentityResolver.GetIntegrityLevel(target.Pid);
        if (SecurityPrimitives.IsIntegrityElevatedOrUnknown(targetIntegrity, SelfIntegrity))
        {
            error = ErrorCode.ERR_UIPI_ELEVATED;
            message = $"目标进程完整性级别 ({targetIntegrity}) 高于当前进程 ({SelfIntegrity}) 或无法核验，按 UIPI fail-closed 拒收。";
            return false;
        }

        if (target.ContentPid > 0 && target.ContentPid != target.Pid)
        {
            IntegrityLevel contentIntegrity = WindowIdentityResolver.GetIntegrityLevel(target.ContentPid);
            if (SecurityPrimitives.IsIntegrityElevatedOrUnknown(contentIntegrity, SelfIntegrity))
            {
                error = ErrorCode.ERR_UIPI_ELEVATED;
                message = $"目标内容进程完整性级别 ({contentIntegrity}) 高于当前进程 ({SelfIntegrity}) 或无法核验，按 UIPI fail-closed 拒收。";
                return false;
            }
        }

        nint targetHwnd = (nint)target.Hwnd;
        if (targetHwnd == 0 || !IsWindow(targetHwnd))
        {
            error = ErrorCode.ERR_STALE_WINDOW;
            message = "目标窗口句柄已失效。";
            return false;
        }

        error = ErrorCode.None;
        message = string.Empty;
        return true;
    }

    private static bool TryValidateStep(
        ExecuteActionPayload payload,
        out ValidatedDirectStep validated,
        out ErrorCode error,
        out string message)
    {
        validated = default;
        ScreenPx? startPt = ResolveTargetScreenPoint(payload);
        ScreenPx? endPt = ResolveEndScreenPoint(payload);

        if (startPt.HasValue && IsPasswordChildAtScreenPoint(payload.Target.Hwnd, startPt.Value))
        {
            error = ErrorCode.ERR_SENSITIVE_TARGET;
            message = "目标坐标命中密码控件（ES_PASSWORD），已被无条件阻断。";
            return false;
        }

        if (endPt.HasValue && IsPasswordChildAtScreenPoint(payload.Target.Hwnd, endPt.Value))
        {
            error = ErrorCode.ERR_SENSITIVE_TARGET;
            message = "拖拽终点坐标命中密码控件（ES_PASSWORD），已被无条件阻断。";
            return false;
        }

        if (payload.Action is ActionKind.Click or ActionKind.DoubleClick or ActionKind.RightClick or ActionKind.MiddleClick or ActionKind.Hover or ActionKind.Invoke &&
            !startPt.HasValue)
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            message = $"动作 '{payload.Action}' 在直达通道需要有效的帧坐标、屏幕坐标或 UIA 元素边界。";
            return false;
        }

        if (payload.Action == ActionKind.Drag && (!startPt.HasValue || !endPt.HasValue))
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            message = "Drag 动作必须同时提供有效的起点坐标与终点坐标。";
            return false;
        }

        if (payload.Action == ActionKind.ScrollWheel && payload.WheelDeltaY == 0 && payload.WheelDeltaX == 0)
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            message = "ScrollWheel 动作必须提供非零的 wheelDelta（垂直）或 wheelDeltaX（水平）。";
            return false;
        }

        List<ushort>? modifiers = null;
        ushort mainVk = 0;
        if (payload.Action == ActionKind.PressKey &&
            !TryParseKeyCombo(payload.TextValue, out modifiers, out mainVk, out string? parseErr))
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            message = parseErr ?? $"无法解析按键表达式 '{payload.TextValue}'。";
            return false;
        }

        if (payload.Action == ActionKind.SetText && payload.TextValue is null)
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            message = "SetText 动作必须提供非空 value 文本。";
            return false;
        }

        if (payload.Action is not (ActionKind.Click or ActionKind.Invoke or ActionKind.DoubleClick or ActionKind.RightClick
            or ActionKind.MiddleClick or ActionKind.Hover or ActionKind.ScrollWheel or ActionKind.Drag
            or ActionKind.SetText or ActionKind.PressKey))
        {
            error = ErrorCode.ERR_UNSUPPORTED_BACKGROUND;
            message = $"直达执行器暂不支持动作 '{payload.Action}'。";
            return false;
        }

        validated = new ValidatedDirectStep(payload, startPt, endPt, modifiers, mainVk);
        error = ErrorCode.None;
        message = string.Empty;
        return true;
    }

    private static bool IsPasswordChildAtScreenPoint(long rootHwnd, ScreenPx pt)
    {
        WindowIdentityResolver.Win32ChildControlInfo? childInfo =
            WindowIdentityResolver.FindDeepestVisibleSameProcessChildAtScreenPoint(rootHwnd, pt);
        return childInfo is not null && childInfo.IsPasswordStyle;
    }

    private static void ExecuteStepInLease(
        ValidatedDirectStep step,
        DirectFocusLease lease,
        Func<bool>? isUiaFocusedPassword,
        out bool dispatched,
        out string actionExtra)
    {
        ExecuteActionPayload payload = step.Payload;
        nint targetHwnd = (nint)payload.Target.Hwnd;
        nint contentHwnd = (nint)payload.Target.ContentHwnd;
        actionExtra = string.Empty;
        dispatched = false;

        void EnsurePointHitsTarget(ScreenPx pt, string role)
        {
            if (!VerifyScreenPointHitsTarget(targetHwnd, contentHwnd, pt))
            {
                throw new DirectStepBlockedException(
                    ErrorCode.ERR_GUARD_BLOCKED,
                    $"A-3 命中校验失败：{role} ({pt.X},{pt.Y}) 当前被同进程弹窗或其他顶层窗口遮挡，拒绝注入鼠标输入。");
            }
        }

        void EnsureFocusedNotPassword()
        {
            if (IsFocusedControlPassword(targetHwnd, isUiaFocusedPassword))
            {
                throw new DirectStepBlockedException(
                    ErrorCode.ERR_SENSITIVE_TARGET,
                    "A-4 焦点安全校验命中密码控件（ES_PASSWORD / IsPassword=true），已无条件阻断键盘注入。");
            }
        }

        switch (payload.Action)
        {
            case ActionKind.Click:
            case ActionKind.Invoke:
                EnsurePointHitsTarget(step.StartPoint!.Value, "点击坐标");
                lease.MarkCursorMoved();
                SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: false);
                dispatched = true;
                break;

            case ActionKind.DoubleClick:
                EnsurePointHitsTarget(step.StartPoint!.Value, "双击坐标");
                lease.MarkCursorMoved();
                SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: true);
                dispatched = true;
                break;

            case ActionKind.RightClick:
                EnsurePointHitsTarget(step.StartPoint!.Value, "右键坐标");
                lease.MarkCursorMoved();
                SendMouseClick(step.StartPoint.Value, MouseButtonKind.Right, doubleClick: false);
                dispatched = true;
                break;

            case ActionKind.MiddleClick:
                EnsurePointHitsTarget(step.StartPoint!.Value, "中键坐标");
                lease.MarkCursorMoved();
                SendMouseClick(step.StartPoint.Value, MouseButtonKind.Middle, doubleClick: false);
                dispatched = true;
                break;

            case ActionKind.Hover:
                EnsurePointHitsTarget(step.StartPoint!.Value, "悬停坐标");
                lease.MarkCursorMoved();
                SendMouseMove(step.StartPoint.Value);
                if (payload.HoldMs > 0)
                {
                    Thread.Sleep(Math.Clamp(payload.HoldMs, 1, 2000));
                }

                dispatched = true;
                break;

            case ActionKind.ScrollWheel:
                if (step.StartPoint.HasValue)
                {
                    EnsurePointHitsTarget(step.StartPoint.Value, "滚轮坐标");
                    lease.MarkCursorMoved();
                    SendMouseMove(step.StartPoint.Value);
                    Thread.Sleep(15);
                }

                SendMouseWheel(payload.WheelDeltaY, payload.WheelDeltaX);
                actionExtra = $" deltaY={payload.WheelDeltaY} deltaX={payload.WheelDeltaX}";
                dispatched = true;
                break;

            case ActionKind.Drag:
                EnsurePointHitsTarget(step.StartPoint!.Value, "拖拽起点");
                EnsurePointHitsTarget(step.EndPoint!.Value, "拖拽终点");
                lease.MarkCursorMoved();
                SendMouseDrag(step.StartPoint.Value, step.EndPoint.Value, payload.DragSteps, payload.DragDurationMs);
                actionExtra = $" -> ({step.EndPoint.Value.X},{step.EndPoint.Value.Y})";
                dispatched = true;
                break;

            case ActionKind.SetText:
            {
                if (step.StartPoint.HasValue)
                {
                    EnsurePointHitsTarget(step.StartPoint.Value, "输入聚焦坐标");
                    lease.MarkCursorMoved();
                    SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: false);
                    dispatched = true;
                    Thread.Sleep(35);
                }

                EnsureFocusedNotPassword();

                string? mode = payload.TextMode?.Trim().ToLowerInvariant();
                bool clearFirst = mode is "replace_all" or "replace_all_paste";
                bool usePaste = mode is "paste" or "replace_all_paste";

                if (clearFirst)
                {
                    SendKeyCombo([VkControl], (ushort)'A');
                    dispatched = true;
                    Thread.Sleep(20);
                    SendKeyCombo([], VkBack);
                    Thread.Sleep(20);
                }

                if (usePaste)
                {
                    if (TryPasteUnicodeWithBackupRestore(payload.TextValue!, payload.DeclaredFramework))
                    {
                        actionExtra = " (paste)";
                    }
                    else
                    {
                        SendUnicodeText(payload.TextValue!);
                        actionExtra = " (paste-fallback-unicode)";
                    }
                }
                else
                {
                    SendUnicodeText(payload.TextValue!);
                }

                dispatched = true;
                break;
            }

            case ActionKind.PressKey:
                if (step.StartPoint.HasValue)
                {
                    EnsurePointHitsTarget(step.StartPoint.Value, "按键聚焦坐标");
                    lease.MarkCursorMoved();
                    SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: false);
                    dispatched = true;
                    Thread.Sleep(25);
                }

                EnsureFocusedNotPassword();
                SendKeyCombo(step.KeyModifiers!, step.MainVk);
                dispatched = true;
                break;

            default:
                throw new NotSupportedException($"直达执行器暂不支持动作 '{payload.Action}'。");
        }
    }

    private sealed class DirectFocusLease : IDisposable
    {
        private readonly nint _targetHwnd;
        private readonly nint _contentHwnd;
        private readonly bool _restoreFocus;
        private readonly nint _prevFg;
        private readonly bool _hasPrevCursor;
        private readonly NativePoint _prevCursor;
        private bool _movedCursor;
        private bool _acquired;
        private bool _disposed;

        public DirectFocusLease(nint targetHwnd, nint contentHwnd, bool restoreFocus)
        {
            _targetHwnd = targetHwnd;
            _contentHwnd = contentHwnd;
            _restoreFocus = restoreFocus;
            _prevFg = GetForegroundWindow();
            _hasPrevCursor = GetCursorPos(out _prevCursor);
        }

        public int FocusSwitchCount { get; private set; }

        public bool WillRestoreForeground =>
            _restoreFocus && _prevFg != 0 && _prevFg != _targetHwnd;

        public void MarkCursorMoved() => _movedCursor = true;

        public bool Acquire(out bool restoredFromMinimized)
        {
            restoredFromMinimized = false;
            if (IsIconic(_targetHwnd))
            {
                _ = ShowWindow(_targetHwnd, SwRestore);
                Thread.Sleep(70);
                restoredFromMinimized = true;
            }

            bool alreadyFg = IsExactTargetForeground(GetForegroundWindow(), _targetHwnd, _contentHwnd);
            if (!ActivateTargetWindow(_targetHwnd, _contentHwnd))
            {
                return false;
            }

            FocusSwitchCount = alreadyFg ? 0 : 1;
            _acquired = true;
            return true;
        }

        public void Dispose()
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            if (_movedCursor && _hasPrevCursor)
            {
                _ = SetCursorPos(_prevCursor.X, _prevCursor.Y);
            }

            if (_acquired && _restoreFocus && _prevFg != 0 && _prevFg != _targetHwnd && IsWindow(_prevFg))
            {
                TryRestoreForegroundWindow(_prevFg);
            }
        }
    }

    private enum MouseButtonKind
    {
        Left,
        Right,
        Middle
    }

    private static ScreenPx? ResolveTargetScreenPoint(ExecuteActionPayload payload)
    {
        if (payload.ScreenPoint.HasValue)
        {
            return payload.ScreenPoint.Value;
        }

        if (payload.FrameGeometry is not null && payload.FramePoint.HasValue)
        {
            return CoordinateConverter.FrameToScreen(payload.FramePoint.Value, payload.FrameGeometry);
        }

        if (payload.ElementScreenBounds is { IsEmpty: false } b)
        {
            return new ScreenPx((b.Left + b.Right) / 2, (b.Top + b.Bottom) / 2);
        }

        return null;
    }

    private static ScreenPx? ResolveEndScreenPoint(ExecuteActionPayload payload)
    {
        if (payload.EndScreenPoint.HasValue)
        {
            return payload.EndScreenPoint.Value;
        }

        if (payload.FrameGeometry is not null && payload.EndFramePoint.HasValue)
        {
            return CoordinateConverter.FrameToScreen(payload.EndFramePoint.Value, payload.FrameGeometry);
        }

        return null;
    }

    private static bool ActivateTargetWindow(nint targetHwnd, nint contentHwnd)
    {
        if (IsExactTargetForeground(GetForegroundWindow(), targetHwnd, contentHwnd))
        {
            return true;
        }

        nint currentFg = GetForegroundWindow();
        uint curTid = GetCurrentThreadId();
        uint fgTid = currentFg != 0 ? GetWindowThreadProcessId(currentFg, out _) : 0;
        uint tgtTid = GetWindowThreadProcessId(targetHwnd, out _);

        bool attachedFg = false;
        bool attachedTgt = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
            {
                attachedFg = AttachThreadInput(curTid, fgTid, true);
            }

            if (tgtTid != 0 && tgtTid != curTid && tgtTid != fgTid)
            {
                attachedTgt = AttachThreadInput(curTid, tgtTid, true);
            }

            _ = BringWindowToTop(targetHwnd);
            _ = SetForegroundWindow(targetHwnd);
        }
        finally
        {
            if (attachedTgt)
            {
                _ = AttachThreadInput(curTid, tgtTid, false);
            }

            if (attachedFg)
            {
                _ = AttachThreadInput(curTid, fgTid, false);
            }
        }

        for (int i = 0; i < 12; i++)
        {
            if (IsExactTargetForeground(GetForegroundWindow(), targetHwnd, contentHwnd))
            {
                return true;
            }

            if (i == 2)
            {
                TapAltUnlock();
                _ = BringWindowToTop(targetHwnd);
                _ = SetForegroundWindow(targetHwnd);
            }

            Thread.Sleep(6);
        }

        return IsExactTargetForeground(GetForegroundWindow(), targetHwnd, contentHwnd);
    }

    private static void TryRestoreForegroundWindow(nint prevFg)
    {
        nint currentFg = GetForegroundWindow();
        if (currentFg == prevFg)
        {
            return;
        }

        uint curTid = GetCurrentThreadId();
        uint fgTid = currentFg != 0 ? GetWindowThreadProcessId(currentFg, out _) : 0;
        uint prevTid = GetWindowThreadProcessId(prevFg, out _);

        bool attachedFg = false;
        bool attachedPrev = false;
        try
        {
            if (fgTid != 0 && fgTid != curTid)
            {
                attachedFg = AttachThreadInput(curTid, fgTid, true);
            }

            if (prevTid != 0 && prevTid != curTid && prevTid != fgTid)
            {
                attachedPrev = AttachThreadInput(curTid, prevTid, true);
            }

            _ = SetForegroundWindow(prevFg);
        }
        finally
        {
            if (attachedPrev)
            {
                _ = AttachThreadInput(curTid, prevTid, false);
            }

            if (attachedFg)
            {
                _ = AttachThreadInput(curTid, fgTid, false);
            }
        }
    }

    /// <summary>
    /// A-3 精确前台根窗判定：仅当前台根窗口等于目标 HWND（或 UWP ContentHwnd）时返回 true，
    /// 绝不把同进程的其他弹窗（如通告弹窗）误判为目标主窗口已就绪。
    /// </summary>
    internal static bool IsExactTargetForeground(nint fgHwnd, nint targetHwnd, nint contentHwnd = 0)
    {
        if (fgHwnd == 0 || targetHwnd == 0)
        {
            return false;
        }

        if (fgHwnd == targetHwnd || (contentHwnd != 0 && fgHwnd == contentHwnd))
        {
            return true;
        }

        nint root = GetAncestor(fgHwnd, GaRoot);
        return root != 0 && (root == targetHwnd || (contentHwnd != 0 && root == contentHwnd));
    }

    /// <summary>
    /// A-3 物理注入前逐点命中校验：确认屏幕坐标当前最顶层命中的根窗口即目标窗口，防止点击落到遮挡弹窗或其他置顶程序。
    /// </summary>
    internal static bool VerifyScreenPointHitsTarget(nint targetHwnd, nint contentHwnd, ScreenPx pt)
    {
        nint hit = WindowFromPoint(new NativePoint { X = pt.X, Y = pt.Y });
        if (hit == 0)
        {
            return false;
        }

        if (hit == targetHwnd || (contentHwnd != 0 && hit == contentHwnd))
        {
            return true;
        }

        nint hitRoot = GetAncestor(hit, GaRoot);
        return hitRoot != 0 && (hitRoot == targetHwnd || (contentHwnd != 0 && hitRoot == contentHwnd));
    }

    /// <summary>
    /// A-4 键盘注入前实时焦点密码检测：综合 Win32 GetGUIThreadInfo(ES_PASSWORD) 与 UIA 焦点元素 IsPassword。
    /// </summary>
    internal static bool IsFocusedControlPassword(nint targetHwnd, Func<bool>? isUiaFocusedPassword)
    {
        uint tid = targetHwnd != 0 ? GetWindowThreadProcessId(targetHwnd, out _) : 0;
        var gui = new GuiThreadInfo { CbSize = (uint)Marshal.SizeOf<GuiThreadInfo>() };
        if (tid != 0 && GetGUIThreadInfo(tid, ref gui))
        {
            if (IsHwndPasswordStyle(gui.HwndFocus) || (gui.HwndCaret != 0 && gui.HwndCaret != gui.HwndFocus && IsHwndPasswordStyle(gui.HwndCaret)))
            {
                return true;
            }
        }

        return isUiaFocusedPassword is not null && isUiaFocusedPassword();
    }

    private static bool IsHwndPasswordStyle(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd))
        {
            return false;
        }

        uint style = unchecked((uint)GetWindowLongPtrW(hwnd, GwlStyle));
        if (SecurityPrimitives.HasPasswordWindowStyle(style))
        {
            return true;
        }

        return WindowIdentityResolver.TryGetWin32ChildInfo(hwnd.ToInt64(), out WindowIdentityResolver.Win32ChildControlInfo? info) &&
               info is not null &&
               info.IsPasswordStyle;
    }

    private static void TapAltUnlock()
    {
        Input[] inputs =
        [
            MakeKeyInput(VkMenu, 0, KeyEventfExtendedKey),
            MakeKeyInput(VkMenu, 0, KeyEventfExtendedKey | KeyEventfKeyUp)
        ];
        _ = SendInput((uint)inputs.Length, inputs, Marshal.SizeOf<Input>());
    }

    private static (int NormX, int NormY) ToVirtualDesktopNormalized(ScreenPx screenPt)
    {
        int vx = GetSystemMetrics(SmXVirtualScreen);
        int vy = GetSystemMetrics(SmYVirtualScreen);
        int vw = Math.Max(1, GetSystemMetrics(SmCxVirtualScreen));
        int vh = Math.Max(1, GetSystemMetrics(SmCyVirtualScreen));

        int normX = (int)Math.Round(((screenPt.X - vx) * 65535.0) / Math.Max(1, vw - 1));
        int normY = (int)Math.Round(((screenPt.Y - vy) * 65535.0) / Math.Max(1, vh - 1));
        return (Math.Clamp(normX, 0, 65535), Math.Clamp(normY, 0, 65535));
    }

    private static void SendMouseMove(ScreenPx screenPt)
    {
        (int normX, int normY) = ToVirtualDesktopNormalized(screenPt);
        uint moveFlags = MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk;
        Input[] move = [MakeMouseInput(normX, normY, moveFlags)];
        _ = SendInput(1, move, Marshal.SizeOf<Input>());
    }

    private static void SendMouseClick(ScreenPx screenPt, MouseButtonKind button, bool doubleClick)
    {
        (int normX, int normY) = ToVirtualDesktopNormalized(screenPt);
        (uint downFlag, uint upFlag) = button switch
        {
            MouseButtonKind.Right => (MouseEventfRightDown, MouseEventfRightUp),
            MouseButtonKind.Middle => (MouseEventfMiddleDown, MouseEventfMiddleUp),
            _ => (MouseEventfLeftDown, MouseEventfLeftUp)
        };
        uint moveFlags = MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk;

        Input[] moveAndDown =
        [
            MakeMouseInput(normX, normY, moveFlags),
            MakeMouseInput(normX, normY, moveFlags | downFlag)
        ];
        _ = SendInput((uint)moveAndDown.Length, moveAndDown, Marshal.SizeOf<Input>());
        Thread.Sleep(15);

        Input[] up = [MakeMouseInput(normX, normY, moveFlags | upFlag)];
        _ = SendInput(1, up, Marshal.SizeOf<Input>());

        if (doubleClick)
        {
            Thread.Sleep(30);
            Input[] second =
            [
                MakeMouseInput(normX, normY, moveFlags | downFlag),
                MakeMouseInput(normX, normY, moveFlags | upFlag)
            ];
            _ = SendInput((uint)second.Length, second, Marshal.SizeOf<Input>());
        }
    }

    private static void SendMouseWheel(int wheelDeltaY, int wheelDeltaX)
    {
        int clampedY = Math.Clamp(wheelDeltaY, -50, 50);
        if (clampedY != 0)
        {
            int remaining = Math.Abs(clampedY);
            int sign = Math.Sign(clampedY);
            while (remaining > 0)
            {
                int chunk = Math.Min(3, remaining);
                Input[] wheel = [MakeMouseInput(0, 0, MouseEventfWheel, unchecked((uint)(sign * chunk * WheelDeltaUnit)))];
                _ = SendInput(1, wheel, Marshal.SizeOf<Input>());
                remaining -= chunk;
                if (remaining > 0)
                {
                    Thread.Sleep(10);
                }
            }
        }

        int clampedX = Math.Clamp(wheelDeltaX, -50, 50);
        if (clampedX != 0)
        {
            int remaining = Math.Abs(clampedX);
            int sign = Math.Sign(clampedX);
            while (remaining > 0)
            {
                int chunk = Math.Min(3, remaining);
                Input[] hwheel = [MakeMouseInput(0, 0, MouseEventfHWheel, unchecked((uint)(sign * chunk * WheelDeltaUnit)))];
                _ = SendInput(1, hwheel, Marshal.SizeOf<Input>());
                remaining -= chunk;
                if (remaining > 0)
                {
                    Thread.Sleep(10);
                }
            }
        }
    }

    private static void SendMouseDrag(ScreenPx startPt, ScreenPx endPt, int dragSteps, int dragDurationMs)
    {
        int steps = Math.Clamp(dragSteps > 0 ? dragSteps : 10, 2, 60);
        int totalMs = Math.Clamp(dragDurationMs >= 0 ? dragDurationMs : 120, 0, 2000);
        int perStepMs = totalMs > 0 ? Math.Max(1, totalMs / steps) : 0;
        uint moveFlags = MouseEventfMove | MouseEventfAbsolute | MouseEventfVirtualDesk;

        (int sx, int sy) = ToVirtualDesktopNormalized(startPt);
        Input[] startSeq =
        [
            MakeMouseInput(sx, sy, moveFlags),
            MakeMouseInput(sx, sy, moveFlags | MouseEventfLeftDown)
        ];
        _ = SendInput((uint)startSeq.Length, startSeq, Marshal.SizeOf<Input>());
        Thread.Sleep(25);

        for (int i = 1; i <= steps; i++)
        {
            double t = (double)i / steps;
            int px = (int)Math.Round(startPt.X + ((endPt.X - startPt.X) * t));
            int py = (int)Math.Round(startPt.Y + ((endPt.Y - startPt.Y) * t));
            (int nx, int ny) = ToVirtualDesktopNormalized(new ScreenPx(px, py));
            Input[] stepMove = [MakeMouseInput(nx, ny, moveFlags)];
            _ = SendInput(1, stepMove, Marshal.SizeOf<Input>());
            if (perStepMs > 0 && i < steps)
            {
                Thread.Sleep(perStepMs);
            }
        }

        Thread.Sleep(25);
        (int ex, int ey) = ToVirtualDesktopNormalized(endPt);
        Input[] upSeq = [MakeMouseInput(ex, ey, moveFlags | MouseEventfLeftUp)];
        _ = SendInput(1, upSeq, Marshal.SizeOf<Input>());
    }

    /// <summary>
    /// A-10 加固版显式粘贴通道：
    /// 1. 对异步处理剪贴板的 Chromium/Electron/Cef/WebView2 族禁用 paste，自动回退纯 Unicode 投递杜绝还原竞态与剪贴板泄露；
    /// 2. 若用户剪贴板含图片/文件/RTF/HTML 等非纯文本格式，绝不清空破坏，直接返回 false 回退 Unicode；
    /// 3. 写入临时文本时附加 ExcludeClipboardContentFromMonitorProcessing / CanIncludeInClipboardHistory=0 避免污染历史与云同步；
    /// 4. 写入失败立即还原备份，粘贴后等待 120ms 再恢复原剪贴板内容。
    /// </summary>
    internal static bool TryPasteUnicodeWithBackupRestore(string text, WindowFramework declaredFramework)
    {
        if (declaredFramework.IsChromiumEngine())
        {
            return false;
        }

        if (!TryBackupTextOnlyClipboard(out string? originalText, out bool hadText))
        {
            return false;
        }

        if (!TryWriteClipboardUnicodeText(text, excludeFromHistory: true))
        {
            RestoreBackedUpClipboard(originalText, hadText);
            return false;
        }

        try
        {
            SendKeyCombo([VkControl], (ushort)'V');
            Thread.Sleep(120);
            return true;
        }
        finally
        {
            RestoreBackedUpClipboard(originalText, hadText);
        }
    }

    private static void RestoreBackedUpClipboard(string? originalText, bool hadText)
    {
        if (hadText && originalText is not null)
        {
            _ = TryWriteClipboardUnicodeText(originalText, excludeFromHistory: false);
        }
        else if (!hadText)
        {
            _ = TryClearClipboard();
        }
    }

    private static bool TryOpenClipboardWithRetry()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0))
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return false;
    }

    private static bool TryBackupTextOnlyClipboard(out string? text, out bool hadText)
    {
        text = null;
        hadText = false;
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            // A-10：枚举全部剪贴板格式，只要存在任意非纯文本格式（图片、文件、RTF、HTML 等）就放弃 paste 保护用户内容。
            uint fmt = 0;
            while ((fmt = EnumClipboardFormats(fmt)) != 0)
            {
                if (fmt is not (CfText or CfOemText or CfUnicodeText or CfLocale))
                {
                    return false;
                }
            }

            if (!IsClipboardFormatAvailable(CfUnicodeText))
            {
                return true;
            }

            nint handle = GetClipboardData(CfUnicodeText);
            if (handle == 0)
            {
                return false;
            }

            nint ptr = GlobalLock(handle);
            if (ptr == 0)
            {
                return false;
            }

            try
            {
                text = Marshal.PtrToStringUni(ptr);
                hadText = text is not null;
                return true;
            }
            finally
            {
                _ = GlobalUnlock(handle);
            }
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    private static bool TryWriteClipboardUnicodeText(string text, bool excludeFromHistory)
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            if (!EmptyClipboard())
            {
                return false;
            }

            nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
            nint hGlobal = GlobalAlloc(GmemMoveable, bytes);
            if (hGlobal == 0)
            {
                return false;
            }

            nint ptr = GlobalLock(hGlobal);
            if (ptr == 0)
            {
                _ = GlobalFree(hGlobal);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * sizeof(char), 0);
            }
            finally
            {
                _ = GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CfUnicodeText, hGlobal) == 0)
            {
                _ = GlobalFree(hGlobal);
                return false;
            }

            if (excludeFromHistory)
            {
                TryAttachZeroDwordClipboardFormat(ExcludeClipboardMonitorFormat.Value);
                TryAttachZeroDwordClipboardFormat(CanIncludeInClipboardHistoryFormat.Value);
            }

            return true;
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    private static void TryAttachZeroDwordClipboardFormat(uint format)
    {
        if (format == 0)
        {
            return;
        }

        nint hMem = GlobalAlloc(GmemMoveable, sizeof(uint));
        if (hMem == 0)
        {
            return;
        }

        nint p = GlobalLock(hMem);
        if (p == 0)
        {
            _ = GlobalFree(hMem);
            return;
        }

        try
        {
            Marshal.WriteInt32(p, 0);
        }
        finally
        {
            _ = GlobalUnlock(hMem);
        }

        if (SetClipboardData(format, hMem) == 0)
        {
            _ = GlobalFree(hMem);
        }
    }

    private static bool TryClearClipboard()
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            return EmptyClipboard();
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    private static void SendUnicodeText(string text)
    {
        if (string.IsNullOrEmpty(text))
        {
            return;
        }

        const int maxChunkChars = 64;
        var buffer = new List<Input>(maxChunkChars * 2);

        void Flush()
        {
            if (buffer.Count == 0)
            {
                return;
            }

            Input[] arr = buffer.ToArray();
            _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<Input>());
            buffer.Clear();
        }

        for (int i = 0; i < text.Length; i++)
        {
            char ch = text[i];
            if (ch == '\r')
            {
                if (i + 1 < text.Length && text[i + 1] == '\n')
                {
                    i++;
                }

                Flush();
                SendKeyCombo([], VkReturn);
                Thread.Sleep(15);
                continue;
            }

            if (ch == '\n')
            {
                Flush();
                SendKeyCombo([], VkReturn);
                Thread.Sleep(15);
                continue;
            }

            if (ch == '\t')
            {
                Flush();
                SendKeyCombo([], VkTab);
                Thread.Sleep(15);
                continue;
            }

            buffer.Add(MakeKeyInput(0, ch, KeyEventfUnicode));
            buffer.Add(MakeKeyInput(0, ch, KeyEventfUnicode | KeyEventfKeyUp));

            if (buffer.Count >= maxChunkChars * 2)
            {
                Flush();
                Thread.Sleep(8);
            }
        }

        Flush();
    }

    private static void SendKeyCombo(IReadOnlyList<ushort> modifiers, ushort mainVk)
    {
        var list = new List<Input>((modifiers.Count * 2) + 2);
        foreach (ushort mod in modifiers)
        {
            list.Add(MakeKeyInput(mod, 0, IsExtendedVirtualKey(mod) ? KeyEventfExtendedKey : 0u));
        }

        uint mainFlags = IsExtendedVirtualKey(mainVk) ? KeyEventfExtendedKey : 0u;
        list.Add(MakeKeyInput(mainVk, 0, mainFlags));
        list.Add(MakeKeyInput(mainVk, 0, mainFlags | KeyEventfKeyUp));

        for (int i = modifiers.Count - 1; i >= 0; i--)
        {
            ushort mod = modifiers[i];
            list.Add(MakeKeyInput(mod, 0, (IsExtendedVirtualKey(mod) ? KeyEventfExtendedKey : 0u) | KeyEventfKeyUp));
        }

        Input[] arr = list.ToArray();
        _ = SendInput((uint)arr.Length, arr, Marshal.SizeOf<Input>());
    }

    internal static bool TryParseKeyCombo(string? raw, out List<ushort> modifiers, out ushort mainVk, out string? error)
    {
        modifiers = [];
        mainVk = 0;
        error = null;

        if (string.IsNullOrWhiteSpace(raw))
        {
            error = "PressKey 需要提供按键名称或组合键（例如 Enter、Tab、Ctrl+S、Escape）。";
            return false;
        }

        string[] parts = raw.Split('+', StringSplitOptions.RemoveEmptyEntries | StringSplitOptions.TrimEntries);
        if (parts.Length == 0)
        {
            error = $"无效的按键表达式 '{raw}'。";
            return false;
        }

        for (int i = 0; i < parts.Length; i++)
        {
            string token = parts[i];
            bool isLast = i == parts.Length - 1;

            if (!isLast && TryMapModifier(token, out ushort modVk))
            {
                if (!modifiers.Contains(modVk))
                {
                    modifiers.Add(modVk);
                }

                continue;
            }

            if (!isLast)
            {
                error = $"按键组合 '{raw}' 中的修饰键 '{token}' 无效（支持 Ctrl / Shift / Alt / Win）。";
                return false;
            }

            if (!TryMapVirtualKey(token, out mainVk))
            {
                error = $"不支持的主按键名称 '{token}'。";
                return false;
            }
        }

        return mainVk != 0;
    }

    private static bool TryMapModifier(string token, out ushort vk)
    {
        switch (token.ToLowerInvariant())
        {
            case "ctrl":
            case "control":
                vk = VkControl;
                return true;
            case "shift":
                vk = VkShift;
                return true;
            case "alt":
            case "menu":
                vk = VkMenu;
                return true;
            case "win":
            case "meta":
            case "super":
                vk = VkLWin;
                return true;
            default:
                vk = 0;
                return false;
        }
    }

    private static bool TryMapVirtualKey(string token, out ushort vk)
    {
        string lower = token.ToLowerInvariant();
        switch (lower)
        {
            case "enter":
            case "return":
                vk = VkReturn;
                return true;
            case "tab":
                vk = VkTab;
                return true;
            case "esc":
            case "escape":
                vk = VkEscape;
                return true;
            case "space":
                vk = VkSpace;
                return true;
            case "backspace":
            case "back":
                vk = VkBack;
                return true;
            case "delete":
            case "del":
                vk = VkDelete;
                return true;
            case "insert":
            case "ins":
                vk = VkInsert;
                return true;
            case "home":
                vk = VkHome;
                return true;
            case "end":
                vk = VkEnd;
                return true;
            case "pageup":
            case "pgup":
                vk = VkPrior;
                return true;
            case "pagedown":
            case "pgdn":
                vk = VkNext;
                return true;
            case "up":
                vk = VkUp;
                return true;
            case "down":
                vk = VkDown;
                return true;
            case "left":
                vk = VkLeft;
                return true;
            case "right":
                vk = VkRight;
                return true;
            case "ctrl":
            case "control":
                vk = VkControl;
                return true;
            case "shift":
                vk = VkShift;
                return true;
            case "alt":
            case "menu":
                vk = VkMenu;
                return true;
            case "win":
                vk = VkLWin;
                return true;
        }

        if (lower.Length is 2 or 3 && lower[0] == 'f' &&
            int.TryParse(lower.AsSpan(1), out int fNum) && fNum is >= 1 and <= 24)
        {
            vk = (ushort)(0x70 + (fNum - 1));
            return true;
        }

        if (token.Length == 1)
        {
            char upper = char.ToUpperInvariant(token[0]);
            if (upper is (>= 'A' and <= 'Z') or (>= '0' and <= '9'))
            {
                vk = upper;
                return true;
            }
        }

        vk = 0;
        return false;
    }

    private static bool IsExtendedVirtualKey(ushort vk) =>
        vk is VkInsert or VkDelete or VkHome or VkEnd or VkPrior or VkNext or VkLeft or VkUp or VkRight or VkDown or VkLWin;

    private static Input MakeMouseInput(int dx, int dy, uint flags, uint mouseData = 0) => new()
    {
        Type = InputMouse,
        Data = new InputUnion
        {
            Mouse = new MouseInput
            {
                Dx = dx,
                Dy = dy,
                MouseData = mouseData,
                Flags = flags,
                Time = 0,
                ExtraInfo = 0
            }
        }
    };

    private static Input MakeKeyInput(ushort vk, ushort scan, uint flags) => new()
    {
        Type = InputKeyboard,
        Data = new InputUnion
        {
            Keyboard = new KeyboardInput
            {
                Vk = vk,
                Scan = scan,
                Flags = flags,
                Time = 0,
                ExtraInfo = 0
            }
        }
    };

    [StructLayout(LayoutKind.Sequential)]
    private struct NativePoint
    {
        public int X;
        public int Y;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct Input
    {
        public uint Type;
        public InputUnion Data;
    }

    [StructLayout(LayoutKind.Explicit)]
    private struct InputUnion
    {
        [FieldOffset(0)]
        public MouseInput Mouse;

        [FieldOffset(0)]
        public KeyboardInput Keyboard;

        [FieldOffset(0)]
        public HardwareInput Hardware;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct MouseInput
    {
        public int Dx;
        public int Dy;
        public uint MouseData;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct KeyboardInput
    {
        public ushort Vk;
        public ushort Scan;
        public uint Flags;
        public uint Time;
        public nuint ExtraInfo;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct HardwareInput
    {
        public uint Msg;
        public ushort ParamL;
        public ushort ParamH;
    }

    [DllImport("user32.dll")]
    private static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ShowWindow(nint hWnd, int nCmdShow);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    private static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetCursorPos(out NativePoint lpPoint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetCursorPos(int x, int y);

    [DllImport("user32.dll")]
    private static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern uint SendInput(uint nInputs, [In] Input[] pInputs, int cbSize);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool OpenClipboard(nint hWndNewOwner);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool CloseClipboard();

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool EmptyClipboard();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool IsClipboardFormatAvailable(uint format);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint GetClipboardData(uint uFormat);

    [DllImport("user32.dll", SetLastError = true)]
    private static extern nint SetClipboardData(uint uFormat, nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalAlloc(uint uFlags, nuint dwBytes);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalFree(nint hMem);

    [DllImport("kernel32.dll", SetLastError = true)]
    private static extern nint GlobalLock(nint hMem);

    [StructLayout(LayoutKind.Sequential)]
    private struct NativeRect
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    private struct GuiThreadInfo
    {
        public uint CbSize;
        public uint Flags;
        public nint HwndActive;
        public nint HwndFocus;
        public nint HwndCapture;
        public nint HwndMenuOwner;
        public nint HwndMoveSize;
        public nint HwndCaret;
        public NativeRect RcCaret;
    }

    [DllImport("user32.dll")]
    private static extern nint WindowFromPoint(NativePoint point);

    [DllImport("user32.dll")]
    private static extern nint GetAncestor(nint hwnd, uint gaFlags);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetGUIThreadInfo(uint idThread, ref GuiThreadInfo lpgui);

    [DllImport("user32.dll", EntryPoint = "GetWindowLongPtrW")]
    private static extern nint GetWindowLongPtrW(nint hWnd, int nIndex);

    [DllImport("user32.dll")]
    private static extern uint EnumClipboardFormats(uint format);

    [DllImport("user32.dll", CharSet = CharSet.Unicode)]
    private static extern uint RegisterClipboardFormatW(string lpszFormat);

    [DllImport("kernel32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GlobalUnlock(nint hMem);
}
