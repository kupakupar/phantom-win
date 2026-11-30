using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32.Foundation;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// V4 扩展纯后台鼠标与滚轮消息派发器（零物理光标移动、零前景切换）：
/// 支持 Click / DoubleClick / RightClick / MiddleClick / Hover / ScrollWheel / Drag，
/// 复用 <see cref="BackgroundCoordinateTargetValidator"/> 完整前置安全与几何校验及 CursorSafetyProbe 守卫闭环；
/// 按键按下后若中途序列失败（如拖拽途中消息超时），自动补发配对抬起消息防止目标窗口按键卡死（P2-12）。
/// </summary>
public sealed class ExtendedBackgroundInputDispatcher
{
    internal const uint WmMouseMove = 0x0200;
    internal const uint WmLButtonDown = 0x0201;
    internal const uint WmLButtonUp = 0x0202;
    internal const uint WmLButtonDblClk = 0x0203;
    internal const uint WmRButtonDown = 0x0204;
    internal const uint WmRButtonUp = 0x0205;
    internal const uint WmMButtonDown = 0x0207;
    internal const uint WmMButtonUp = 0x0208;
    internal const uint WmMouseWheel = 0x020A;
    internal const uint WmMouseHWheel = 0x020E;

    private const nuint MkLButton = 0x0001;
    private const nuint MkRButton = 0x0002;
    private const nuint MkMButton = 0x0010;
    private const int WheelDeltaUnit = 120;

    internal delegate bool SendMessageDelegate(uint msg, nuint wp, nint lp, out ErrorCode err, out string detail);

    public static bool IsSupportedAction(ActionKind action) =>
        action is ActionKind.Click
            or ActionKind.DoubleClick
            or ActionKind.RightClick
            or ActionKind.MiddleClick
            or ActionKind.Hover
            or ActionKind.ScrollWheel
            or ActionKind.Drag;

    public static uint PackWheelWParamValue(ushort keyState, int wheelDelta)
    {
        short clamped = (short)Math.Clamp(wheelDelta, short.MinValue, short.MaxValue);
        return ((uint)(ushort)clamped << 16) | keyState;
    }

    internal static WPARAM PackWheelWParam(ushort keyState, int wheelDelta) =>
        new(PackWheelWParamValue(keyState, wheelDelta));

    /// <summary>
    /// 按帧坐标在纯后台通道执行扩展鼠标或滚轮动作。
    /// </summary>
    public Win32MessageDispatchResult DispatchAtFramePoint(
        ActionKind action,
        WindowFramework declaredFramework,
        long targetHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        FramePx framePoint,
        WindowIdentity expectedWindowIdentity,
        FramePx? endFramePoint = null,
        int wheelDeltaY = 0,
        int wheelDeltaX = 0,
        int dragSteps = 10,
        int dragDurationMs = 120,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        if (!IsSupportedAction(action))
        {
            return BackgroundCoordinateTargetValidator.FailureBeforeDispatch(
                ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                $"扩展后台鼠标派发器不支持动作 '{action}'。");
        }

        if (action == ActionKind.ScrollWheel && wheelDeltaY == 0 && wheelDeltaX == 0)
        {
            return BackgroundCoordinateTargetValidator.FailureBeforeDispatch(
                ErrorCode.ERR_INVALID_ARGUMENT,
                "ScrollWheel 动作必须提供非零的 wheelDelta（垂直）或 wheelDeltaX（水平）刻度值。");
        }

        if (action == ActionKind.Drag && !endFramePoint.HasValue)
        {
            return BackgroundCoordinateTargetValidator.FailureBeforeDispatch(
                ErrorCode.ERR_INVALID_ARGUMENT,
                "Drag 动作必须成对提供终点坐标 toFrameX / toFrameY。");
        }

        if (!BackgroundCoordinateTargetValidator.TryValidate(
                declaredFramework,
                targetHwnd,
                geometry,
                expectedFrameId,
                expectedGeometryVersion,
                framePoint,
                expectedWindowIdentity,
                endFramePoint,
                out ValidatedBackgroundCoordinateTarget? validated,
                out Win32MessageDispatchResult? validationFailure))
        {
            return validationFailure!;
        }

        HWND targetHandle = validated.TargetHandle;
        WindowIdentityResolver.Win32ChildControlInfo targetInfo = validated.TargetInfo;
        Win32ControlTarget controlTarget = validated.ControlTarget;
        ScreenPx screenPoint = validated.ScreenPoint;
        TargetLogical startLogical = validated.StartLogical;
        TargetLogical? endLogical = validated.EndLogical;
        CursorSafetyReport preProbe = validated.PreProbe;

        bool anyDispatched = false;
        bool TrySend(uint msg, nuint wp, nint lp, out ErrorCode err, out string detail)
        {
            bool ok = Win32SafeMessenger.TrySendTimeout(
                targetHandle,
                msg,
                new WPARAM(wp),
                new LPARAM(lp),
                messageTimeoutMs,
                out _,
                out err,
                out detail);
            // P1-2：SendMessageTimeout 超时（ERR_TARGET_HUNG）时消息已入目标窗口队列、线程恢复后仍可能处理，必须视为已派发。
            if (ok || err == ErrorCode.ERR_TARGET_HUNG)
            {
                anyDispatched = true;
            }

            return ok;
        }

        bool okSequence = ExecuteMouseSequence(
            action,
            startLogical,
            endLogical,
            screenPoint,
            wheelDeltaY,
            wheelDeltaX,
            dragSteps,
            dragDurationMs,
            TrySend,
            out ErrorCode failErr,
            out string failDetail);

        CursorSafetyReport postProbe = CursorSafetyProbe.VerifyAfterDispatch(preProbe);
        if (!okSequence)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: failErr,
                Dispatched: anyDispatched,
                Confirmed: false,
                Detail: $"扩展后台动作 {action} 投递失败: {failDetail}",
                Target: controlTarget,
                DispatchedLogicalPoint: startLogical,
                CursorProbe: postProbe);
        }

        if (!postProbe.IsSafe)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_GUARD_BLOCKED,
                Dispatched: true,
                Confirmed: false,
                Detail: postProbe.Detail,
                Target: controlTarget,
                DispatchedLogicalPoint: startLogical,
                CursorProbe: postProbe);
        }

        string extra = action switch
        {
            ActionKind.ScrollWheel => $" deltaY={wheelDeltaY} deltaX={wheelDeltaX}",
            ActionKind.Drag when endLogical.HasValue => $" -> ({endLogical.Value.X},{endLogical.Value.Y})",
            _ => string.Empty
        };

        return new Win32MessageDispatchResult(
            Success: true,
            Error: ErrorCode.None,
            Dispatched: true,
            Confirmed: true,
            Detail: $"扩展后台动作 {action} ({declaredFramework}) 已安全投递至 {targetInfo.ClassName} Logical=({startLogical.X},{startLogical.Y}){extra}，{postProbe.Detail}",
            Target: controlTarget,
            DispatchedLogicalPoint: startLogical,
            CursorProbe: postProbe);
    }

    internal static bool ExecuteMouseSequence(
        ActionKind action,
        TargetLogical startLogical,
        TargetLogical? endLogical,
        ScreenPx screenPoint,
        int wheelDeltaY,
        int wheelDeltaX,
        int dragSteps,
        int dragDurationMs,
        SendMessageDelegate send,
        out ErrorCode failErr,
        out string failDetail)
    {
        failErr = ErrorCode.None;
        failDetail = string.Empty;
        nint startLParam = Win32SafeMessenger.PackSignedCoordinates(startLogical.X, startLogical.Y).Value;

        switch (action)
        {
            case ActionKind.Hover:
                return send(WmMouseMove, 0, startLParam, out failErr, out failDetail);

            case ActionKind.Click:
                return ExecutePressAndRelease(send, WmLButtonDown, MkLButton, WmLButtonUp, startLParam, 15, out failErr, out failDetail);

            case ActionKind.DoubleClick:
            {
                if (!ExecutePressAndRelease(send, WmLButtonDown, MkLButton, WmLButtonUp, startLParam, 0, out failErr, out failDetail))
                {
                    return false;
                }

                Thread.Sleep(20);
                return ExecuteDownWithGuaranteedRelease(
                    send,
                    WmLButtonDblClk,
                    MkLButton,
                    WmLButtonUp,
                    startLParam,
                    holdMs: 0,
                    out failErr,
                    out failDetail);
            }

            case ActionKind.RightClick:
                return ExecutePressAndRelease(send, WmRButtonDown, MkRButton, WmRButtonUp, startLParam, 15, out failErr, out failDetail);

            case ActionKind.MiddleClick:
                return ExecutePressAndRelease(send, WmMButtonDown, MkMButton, WmMButtonUp, startLParam, 15, out failErr, out failDetail);

            case ActionKind.ScrollWheel:
            {
                // Win32 WM_MOUSEWHEEL / WM_MOUSEHWHEEL 的 lParam 必须使用物理屏幕坐标。
                nint wheelScreenLParam = Win32SafeMessenger.PackSignedCoordinates(screenPoint.X, screenPoint.Y).Value;
                bool ok = SendWheelSteps(
                    send,
                    WmMouseWheel,
                    Math.Clamp(wheelDeltaY, -50, 50),
                    wheelScreenLParam,
                    out failErr,
                    out failDetail);
                if (ok && wheelDeltaX != 0)
                {
                    ok = SendWheelSteps(
                        send,
                        WmMouseHWheel,
                        Math.Clamp(wheelDeltaX, -50, 50),
                        wheelScreenLParam,
                        out failErr,
                        out failDetail);
                }

                return ok;
            }

            case ActionKind.Drag:
            {
                TargetLogical dst = endLogical!.Value;
                int steps = Math.Clamp(dragSteps > 0 ? dragSteps : 10, 2, 60);
                int totalDuration = Math.Clamp(dragDurationMs >= 0 ? dragDurationMs : 120, 0, 2000);
                int perStepDelay = totalDuration > 0 ? Math.Max(1, totalDuration / steps) : 0;

                if (!send(WmMouseMove, 0, startLParam, out failErr, out failDetail))
                {
                    return false;
                }

                bool downOk = send(WmLButtonDown, MkLButton, startLParam, out failErr, out failDetail);
                if (!downOk)
                {
                    // P1-2：DOWN 超时时消息可能稍后在目标线程执行，必须尽力补发配对 WM_LBUTTONUP 防卡键
                    if (failErr == ErrorCode.ERR_TARGET_HUNG)
                    {
                        _ = send(WmLButtonUp, 0, startLParam, out _, out _);
                    }

                    return false;
                }

                // P2-12 / P1-2：左键已按下，无论中途哪一步插值 WM_MOUSEMOVE 失败或异常，均尽力补发 WM_LBUTTONUP 释放左键防止卡键。
                nint lastValidLParam = startLParam;
                bool released = false;
                try
                {
                    if (totalDuration > 0)
                    {
                        Thread.Sleep(20);
                    }

                    for (int i = 1; i <= steps; i++)
                    {
                        double t = (double)i / steps;
                        int ix = (int)Math.Round(startLogical.X + ((dst.X - startLogical.X) * t));
                        int iy = (int)Math.Round(startLogical.Y + ((dst.Y - startLogical.Y) * t));
                        nint stepLParam = Win32SafeMessenger.PackSignedCoordinates(ix, iy).Value;
                        if (!send(WmMouseMove, MkLButton, stepLParam, out failErr, out failDetail))
                        {
                            return false;
                        }

                        lastValidLParam = stepLParam;
                        if (perStepDelay > 0 && i < steps)
                        {
                            Thread.Sleep(perStepDelay);
                        }
                    }

                    if (totalDuration > 0)
                    {
                        Thread.Sleep(20);
                    }

                    nint endLParam = Win32SafeMessenger.PackSignedCoordinates(dst.X, dst.Y).Value;
                    released = true;
                    return send(WmLButtonUp, 0, endLParam, out failErr, out failDetail);
                }
                finally
                {
                    if (!released)
                    {
                        _ = send(WmLButtonUp, 0, lastValidLParam, out _, out _);
                    }
                }
            }

            default:
                failErr = ErrorCode.ERR_UNSUPPORTED_BACKGROUND;
                failDetail = $"不支持的扩展后台动作 '{action}'。";
                return false;
        }
    }

    private static bool ExecutePressAndRelease(
        SendMessageDelegate send,
        uint downMsg,
        nuint downWParam,
        uint upMsg,
        nint lParam,
        int holdMs,
        out ErrorCode failErr,
        out string failDetail)
    {
        if (!send(WmMouseMove, 0, lParam, out failErr, out failDetail))
        {
            return false;
        }

        return ExecuteDownWithGuaranteedRelease(send, downMsg, downWParam, upMsg, lParam, holdMs, out failErr, out failDetail);
    }

    /// <summary>
    /// 统一按下-抬起补偿作用域：只要 DOWN 成功或超时（ERR_TARGET_HUNG），必然在退出前发送配对 UP 消息，防止目标窗口按键卡死。
    /// </summary>
    private static bool ExecuteDownWithGuaranteedRelease(
        SendMessageDelegate send,
        uint downMsg,
        nuint downWParam,
        uint upMsg,
        nint lParam,
        int holdMs,
        out ErrorCode failErr,
        out string failDetail)
    {
        bool downOk = send(downMsg, downWParam, lParam, out failErr, out failDetail);
        if (!downOk)
        {
            if (failErr == ErrorCode.ERR_TARGET_HUNG)
            {
                _ = send(upMsg, 0, lParam, out _, out _);
            }

            return false;
        }

        bool upAttempted = false;
        try
        {
            if (holdMs > 0)
            {
                Thread.Sleep(holdMs);
            }

            upAttempted = true;
            return send(upMsg, 0, lParam, out failErr, out failDetail);
        }
        finally
        {
            if (!upAttempted)
            {
                _ = send(upMsg, 0, lParam, out _, out _);
            }
        }
    }

    private static bool SendWheelSteps(
        SendMessageDelegate send,
        uint wheelMsg,
        int totalDetents,
        nint screenLParam,
        out ErrorCode failErr,
        out string failDetail)
    {
        failErr = ErrorCode.None;
        failDetail = string.Empty;
        if (totalDetents == 0)
        {
            return true;
        }

        int remaining = Math.Abs(totalDetents);
        int sign = Math.Sign(totalDetents);
        while (remaining > 0)
        {
            int chunk = Math.Min(3, remaining);
            nuint wp = PackWheelWParamValue(0, sign * chunk * WheelDeltaUnit);
            if (!send(wheelMsg, wp, screenLParam, out failErr, out failDetail))
            {
                return false;
            }

            remaining -= chunk;
            if (remaining > 0)
            {
                Thread.Sleep(10);
            }
        }

        return true;
    }
}
