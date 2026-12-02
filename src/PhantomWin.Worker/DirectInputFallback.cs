using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using static PhantomWin.Worker.DirectInputNative;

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

        using var lease = new DirectFocusLease(targetHwnd, contentHwnd, batchPayload.RestoreFocus);

        if (!lease.Acquire(out bool restoredFromMinimized))
        {
            var failActivate = new OperationResult(
                new OperationEnvelope(OperationStatus.Rejected, ErrorCode.ERR_GUARD_BLOCKED, batchOperationId, null, batchPayload.Target.Generation, workerEpoch),
                false, false, TierName, GuardVerdict.Clean,
                "批处理无法将目标窗口短暂切换至前景，已中止执行。");
            return new ExecuteActionBatchResult(false, 0, 0, [failActivate], failActivate.Postcondition);
        }

        int focusSwitches = lease.FocusSwitchCount;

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
            !DirectInputSynthesizer.TryParseKeyCombo(payload.TextValue, out modifiers, out mainVk, out string? parseErr))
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
                DirectInputSynthesizer.SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: false);
                dispatched = true;
                break;

            case ActionKind.DoubleClick:
                EnsurePointHitsTarget(step.StartPoint!.Value, "双击坐标");
                lease.MarkCursorMoved();
                DirectInputSynthesizer.SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: true);
                dispatched = true;
                break;

            case ActionKind.RightClick:
                EnsurePointHitsTarget(step.StartPoint!.Value, "右键坐标");
                lease.MarkCursorMoved();
                DirectInputSynthesizer.SendMouseClick(step.StartPoint.Value, MouseButtonKind.Right, doubleClick: false);
                dispatched = true;
                break;

            case ActionKind.MiddleClick:
                EnsurePointHitsTarget(step.StartPoint!.Value, "中键坐标");
                lease.MarkCursorMoved();
                DirectInputSynthesizer.SendMouseClick(step.StartPoint.Value, MouseButtonKind.Middle, doubleClick: false);
                dispatched = true;
                break;

            case ActionKind.Hover:
                EnsurePointHitsTarget(step.StartPoint!.Value, "悬停坐标");
                lease.MarkCursorMoved();
                DirectInputSynthesizer.SendMouseMove(step.StartPoint.Value);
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
                    DirectInputSynthesizer.SendMouseMove(step.StartPoint.Value);
                    Thread.Sleep(15);
                }

                DirectInputSynthesizer.SendMouseWheel(payload.WheelDeltaY, payload.WheelDeltaX);
                actionExtra = $" deltaY={payload.WheelDeltaY} deltaX={payload.WheelDeltaX}";
                dispatched = true;
                break;

            case ActionKind.Drag:
                EnsurePointHitsTarget(step.StartPoint!.Value, "拖拽起点");
                EnsurePointHitsTarget(step.EndPoint!.Value, "拖拽终点");
                lease.MarkCursorMoved();
                DirectInputSynthesizer.SendMouseDrag(step.StartPoint.Value, step.EndPoint.Value, payload.DragSteps, payload.DragDurationMs);
                actionExtra = $" -> ({step.EndPoint.Value.X},{step.EndPoint.Value.Y})";
                dispatched = true;
                break;

            case ActionKind.SetText:
            {
                if (step.StartPoint.HasValue)
                {
                    EnsurePointHitsTarget(step.StartPoint.Value, "输入聚焦坐标");
                    lease.MarkCursorMoved();
                    DirectInputSynthesizer.SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: false);
                    dispatched = true;
                    Thread.Sleep(35);
                }

                EnsureFocusedNotPassword();

                string? mode = payload.TextMode?.Trim().ToLowerInvariant();
                bool clearFirst = mode is "replace_all" or "replace_all_paste";
                bool usePaste = mode is "paste" or "replace_all_paste";

                if (clearFirst)
                {
                    DirectInputSynthesizer.SendKeyCombo([VkControl], (ushort)'A');
                    dispatched = true;
                    Thread.Sleep(20);
                    DirectInputSynthesizer.SendKeyCombo([], VkBack);
                    Thread.Sleep(20);
                }

                if (usePaste)
                {
                    if (DirectClipboardGuard.TryPasteUnicodeWithBackupRestore(payload.TextValue!, payload.DeclaredFramework))
                    {
                        actionExtra = " (paste)";
                    }
                    else
                    {
                        DirectInputSynthesizer.SendUnicodeText(payload.TextValue!);
                        actionExtra = " (paste-fallback-unicode)";
                    }
                }
                else
                {
                    DirectInputSynthesizer.SendUnicodeText(payload.TextValue!);
                }

                dispatched = true;
                break;
            }

            case ActionKind.PressKey:
                if (step.StartPoint.HasValue)
                {
                    EnsurePointHitsTarget(step.StartPoint.Value, "按键聚焦坐标");
                    lease.MarkCursorMoved();
                    DirectInputSynthesizer.SendMouseClick(step.StartPoint.Value, MouseButtonKind.Left, doubleClick: false);
                    dispatched = true;
                    Thread.Sleep(25);
                }

                EnsureFocusedNotPassword();
                DirectInputSynthesizer.SendKeyCombo(step.KeyModifiers!, step.MainVk);
                dispatched = true;
                break;

            default:
                throw new NotSupportedException($"直达执行器暂不支持动作 '{payload.Action}'。");
        }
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

    private static void WithAttachedForegroundInput(nint targetHwnd, Action action)
    {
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

            action();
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
    }

    private static bool ActivateTargetWindow(nint targetHwnd, nint contentHwnd)
    {
        if (IsExactTargetForeground(GetForegroundWindow(), targetHwnd, contentHwnd))
        {
            return true;
        }

        WithAttachedForegroundInput(targetHwnd, () =>
        {
            _ = BringWindowToTop(targetHwnd);
            _ = SetForegroundWindow(targetHwnd);
        });

        for (int i = 0; i < 12; i++)
        {
            if (IsExactTargetForeground(GetForegroundWindow(), targetHwnd, contentHwnd))
            {
                return true;
            }

            if (i == 2)
            {
                DirectInputSynthesizer.TapAltUnlock();
                _ = BringWindowToTop(targetHwnd);
                _ = SetForegroundWindow(targetHwnd);
            }

            Thread.Sleep(6);
        }

        return IsExactTargetForeground(GetForegroundWindow(), targetHwnd, contentHwnd);
    }

    private static void TryRestoreForegroundWindow(nint prevFg)
    {
        if (GetForegroundWindow() == prevFg)
        {
            return;
        }

        WithAttachedForegroundInput(prevFg, () => _ = SetForegroundWindow(prevFg));
    }

    private static bool IsHwndPasswordStyle(nint hwnd)
    {
        if (hwnd == 0 || !IsWindow(hwnd))
        {
            return false;
        }

        uint style = unchecked((uint)GetWindowLongPtrW(hwnd, GwlStyle));
        string className = WindowIdentityResolver.GetClassName(hwnd.ToInt64());
        return SecurityPrimitives.IsEditLikePasswordControl(className, style);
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
}
