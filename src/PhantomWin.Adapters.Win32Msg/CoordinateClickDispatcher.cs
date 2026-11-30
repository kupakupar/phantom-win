using System.Diagnostics.CodeAnalysis;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// Win32 坐标点击安全投递器：
/// 1. 严格校验 <see cref="Win32MessageAllowlist"/>（仅 Win32Raw + EDIT/BUTTON）；
/// 2. 强制核验 <see cref="FrameGeometry"/> 与期望 <c>frameId</c>/<c>geometryVersion</c>，并与实时
///    <c>GetExtendedFrameBounds</c> / <c>GetClientOrigin</c> / DPI 信息交叉比对，任一不一致返回 <see cref="ErrorCode.ERR_FRAME_STALE"/>；
/// 3. 经 <see cref="CoordinateConverter"/> 精确换算至目标控件的 <see cref="TargetLogical"/> 坐标；
/// 4. 投递 <c>WM_SETCURSOR</c> 与鼠标消息前先执行只读 <see cref="CursorSafetyProbe"/>，确认无全局 <c>hCursor</c> 与前台污染。
/// </summary>
public sealed class CoordinateClickDispatcher
{
    private const uint WmSetCursor = 0x0020;
    private const uint WmMouseMove = 0x0200;
    private const uint WmLButtonDown = 0x0201;
    private const uint WmLButtonUp = 0x0202;
    private const ushort HtClient = 1;
    private const nuint MkLButton = 0x0001;

    /// <summary>按 <see cref="FramePx"/>（WGC 帧坐标）执行坐标点击投递。</summary>
    public Win32MessageDispatchResult ClickAtFramePoint(
        WindowFramework declaredFramework,
        long controlHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        FramePx framePoint,
        bool sendSetCursor = true,
        WindowIdentity? expectedWindowIdentity = null,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        if (!TryValidateFrameMetadata(geometry, expectedFrameId, expectedGeometryVersion, out ErrorCode metaErr, out string metaDetail))
        {
            return FailureBeforeDispatch(metaErr, metaDetail);
        }

        if (framePoint.X < 0 ||
            framePoint.Y < 0 ||
            (geometry.ContentSize.Width > 0 && framePoint.X >= geometry.ContentSize.Width) ||
            (geometry.ContentSize.Height > 0 && framePoint.Y >= geometry.ContentSize.Height))
        {
            return FailureBeforeDispatch(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"帧坐标 ({framePoint.X},{framePoint.Y}) 超出内容尺寸 ({geometry.ContentSize.Width}x{geometry.ContentSize.Height})。");
        }

        ScreenPx screenPoint = CoordinateConverter.FrameToScreen(framePoint, geometry);
        return ClickAtScreenPoint(
            declaredFramework,
            controlHwnd,
            geometry,
            expectedFrameId,
            expectedGeometryVersion,
            screenPoint,
            sendSetCursor,
            expectedWindowIdentity,
            messageTimeoutMs);
    }

    /// <summary>按顶层窗口 <see cref="ClientPx"/> 执行坐标点击投递。</summary>
    public Win32MessageDispatchResult ClickAtWindowClientPoint(
        WindowFramework declaredFramework,
        long controlHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        ClientPx windowClientPoint,
        bool sendSetCursor = true,
        WindowIdentity? expectedWindowIdentity = null,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        if (!TryValidateFrameMetadata(geometry, expectedFrameId, expectedGeometryVersion, out ErrorCode metaErr, out string metaDetail))
        {
            return FailureBeforeDispatch(metaErr, metaDetail);
        }

        ScreenPx screenPoint = CoordinateConverter.ClientToScreen(windowClientPoint, geometry);
        return ClickAtScreenPoint(
            declaredFramework,
            controlHwnd,
            geometry,
            expectedFrameId,
            expectedGeometryVersion,
            screenPoint,
            sendSetCursor,
            expectedWindowIdentity,
            messageTimeoutMs);
    }

    /// <summary>按 <see cref="ScreenPx"/>（虚拟桌面物理屏幕像素坐标）执行坐标点击投递。</summary>
    public Win32MessageDispatchResult ClickAtScreenPoint(
        WindowFramework declaredFramework,
        long controlHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        ScreenPx screenPoint,
        bool sendSetCursor = true,
        WindowIdentity? expectedWindowIdentity = null,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        Win32AllowlistDecision decision = Win32MessageAllowlist.Validate(
            declaredFramework,
            controlHwnd,
            requiredKind: null,
            expectedWindowIdentity: expectedWindowIdentity,
            requireEnabled: true);

        if (!decision.Allowed || decision.Target is null)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: decision.Error,
                Dispatched: false,
                Confirmed: false,
                Detail: decision.Detail,
                Target: decision.Target);
        }

        Win32ControlTarget target = decision.Target;
        if (!TryValidateFrameFreshness(
                target.RootWindowHwnd,
                geometry,
                expectedFrameId,
                expectedGeometryVersion,
                out ErrorCode staleErr,
                out string staleDetail))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: staleErr,
                Dispatched: false,
                Confirmed: false,
                Detail: staleDetail,
                Target: target);
        }

        FrameGeometry validGeometry = geometry!;
        if (!ContainsScreenPoint(validGeometry.ExtFrameBounds, screenPoint))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_INVALID_ARGUMENT,
                Dispatched: false,
                Confirmed: false,
                Detail: $"屏幕坐标 ({screenPoint.X},{screenPoint.Y}) 超出窗口扩展边界 {validGeometry.ExtFrameBounds}。",
                Target: target);
        }

        ScreenPx controlClientOrigin = target.ControlHwnd == target.RootWindowHwnd
            ? validGeometry.ClientOrigin
            : WindowIdentityResolver.GetClientOrigin(target.ControlHwnd);

        if (!PInvoke.GetClientRect(new HWND((nint)target.ControlHwnd), out RECT ctrlClientRect))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_STALE_TARGET,
                Dispatched: false,
                Confirmed: false,
                Detail: "无法读取目标控件客户区矩形。",
                Target: target);
        }

        ClientPx controlClientPx = CoordinateConverter.ScreenToClient(screenPoint, controlClientOrigin);
        if (controlClientPx.X < ctrlClientRect.left ||
            controlClientPx.X >= ctrlClientRect.right ||
            controlClientPx.Y < ctrlClientRect.top ||
            controlClientPx.Y >= ctrlClientRect.bottom)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_STALE_TARGET,
                Dispatched: false,
                Confirmed: false,
                Detail: $"目标物理客户区坐标 ({controlClientPx.X},{controlClientPx.Y}) 不在控件当前客户区 [{ctrlClientRect.left},{ctrlClientRect.top},{ctrlClientRect.right},{ctrlClientRect.bottom}] 内。",
                Target: target);
        }

        TargetLogical controlLogical = CoordinateConverter.ClientToTargetLogical(controlClientPx, validGeometry);

        CursorSafetyReport preProbe = CursorSafetyProbe.ProbeBeforeDispatch(target.RootWindowHwnd, target.ControlHwnd);
        if (!preProbe.IsSafe)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_GUARD_BLOCKED,
                Dispatched: false,
                Confirmed: false,
                Detail: preProbe.Detail,
                Target: target,
                DispatchedLogicalPoint: controlLogical,
                CursorProbe: preProbe);
        }

        var controlHandle = new HWND((nint)target.ControlHwnd);
        LPARAM mouseLParam = Win32SafeMessenger.PackSignedCoordinates(controlLogical.X, controlLogical.Y);
        bool anyDispatched = false;

        if (sendSetCursor)
        {
            LPARAM setCursorLParam = Win32SafeMessenger.PackSignedCoordinates(HtClient, (int)WmMouseMove);
            if (!Win32SafeMessenger.TrySendTimeout(
                    controlHandle,
                    WmSetCursor,
                    new WPARAM((nuint)target.ControlHwnd),
                    setCursorLParam,
                    messageTimeoutMs,
                    out _,
                    out ErrorCode scErr,
                    out string scDetail))
            {
                CursorSafetyReport afterFail = CursorSafetyProbe.VerifyAfterDispatch(preProbe);
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: scErr,
                    Dispatched: true,
                    Confirmed: false,
                    Detail: $"WM_SETCURSOR 失败: {scDetail}",
                    Target: target,
                    DispatchedLogicalPoint: controlLogical,
                    CursorProbe: afterFail);
            }

            anyDispatched = true;
            CursorSafetyReport midProbe = CursorSafetyProbe.VerifyAfterDispatch(preProbe);
            if (!midProbe.IsSafe)
            {
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: ErrorCode.ERR_GUARD_BLOCKED,
                    Dispatched: true,
                    Confirmed: false,
                    Detail: $"WM_SETCURSOR 触发光标或前台异常，中止后续点击: {midProbe.Detail}",
                    Target: target,
                    DispatchedLogicalPoint: controlLogical,
                    CursorProbe: midProbe);
            }
        }

        (uint Msg, WPARAM WParam)[] sequence =
        [
            (WmMouseMove, default),
            (WmLButtonDown, new WPARAM(MkLButton)),
            (WmLButtonUp, default)
        ];

        bool leftDownSent = false;
        bool leftUpSent = false;
        foreach (var (msg, wParam) in sequence)
        {
            if (!Win32SafeMessenger.TrySendTimeout(
                    controlHandle,
                    msg,
                    wParam,
                    mouseLParam,
                    messageTimeoutMs,
                    out _,
                    out ErrorCode msgErr,
                    out string msgDetail))
            {
                if (msgErr == ErrorCode.ERR_TARGET_HUNG)
                {
                    anyDispatched = true;
                    if (msg == WmLButtonDown)
                    {
                        leftDownSent = true;
                    }
                }

                if (leftDownSent && !leftUpSent && msg != WmLButtonUp)
                {
                    _ = Win32SafeMessenger.TrySendTimeout(
                        controlHandle,
                        WmLButtonUp,
                        default,
                        mouseLParam,
                        messageTimeoutMs,
                        out _,
                        out _,
                        out _);
                }

                CursorSafetyReport afterErr = CursorSafetyProbe.VerifyAfterDispatch(preProbe);
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: msgErr,
                    Dispatched: anyDispatched,
                    Confirmed: false,
                    Detail: $"鼠标消息 0x{msg:X4} 投递失败: {msgDetail}",
                    Target: target,
                    DispatchedLogicalPoint: controlLogical,
                    CursorProbe: afterErr);
            }

            anyDispatched = true;
            if (msg == WmLButtonDown)
            {
                leftDownSent = true;
            }
            else if (msg == WmLButtonUp)
            {
                leftUpSent = true;
            }
        }

        CursorSafetyReport postProbe = CursorSafetyProbe.VerifyAfterDispatch(preProbe);
        if (!postProbe.IsSafe)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_GUARD_BLOCKED,
                Dispatched: true,
                Confirmed: false,
                Detail: postProbe.Detail,
                Target: target,
                DispatchedLogicalPoint: controlLogical,
                CursorProbe: postProbe);
        }

        return new Win32MessageDispatchResult(
            Success: true,
            Error: ErrorCode.None,
            Dispatched: true,
            Confirmed: true,
            Detail: $"坐标点击已安全投递至 {target.ControlClassName} Logical=({controlLogical.X},{controlLogical.Y})，{postProbe.Detail}",
            Target: target,
            DispatchedLogicalPoint: controlLogical,
            CursorProbe: postProbe);
    }

    /// <summary>
    /// 扩展后台坐标点击（V2，仅在策略显式开启 allowBackgroundClick 时调用）：
    /// 支持 WPF / Chromium / CEF / Qt / Canvas 等非标准 Win32Raw 窗口，在跳过光标消息与窗口激活类伪焦点消息的前提下，
    /// 仅发送纯后台鼠标消息 WM_MOUSEMOVE + WM_LBUTTONDOWN + 15ms + WM_LBUTTONUP，并保留完整的 UIPI/密码框/CursorSafetyProbe 安全闭环。
    /// </summary>
    public Win32MessageDispatchResult ClickAtFramePointExtended(
        WindowFramework declaredFramework,
        long targetHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        FramePx framePoint,
        WindowIdentity expectedWindowIdentity,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        if (!BackgroundCoordinateTargetValidator.TryValidate(
                declaredFramework,
                targetHwnd,
                geometry,
                expectedFrameId,
                expectedGeometryVersion,
                framePoint,
                expectedWindowIdentity,
                endFramePoint: null,
                out ValidatedBackgroundCoordinateTarget? validated,
                out Win32MessageDispatchResult? validationFailure))
        {
            return validationFailure!;
        }

        HWND targetHandle = validated.TargetHandle;
        WindowIdentityResolver.Win32ChildControlInfo targetInfo = validated.TargetInfo;
        Win32ControlTarget controlTarget = validated.ControlTarget;
        TargetLogical targetLogical = validated.StartLogical;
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
            if (ok || err == ErrorCode.ERR_TARGET_HUNG)
            {
                anyDispatched = true;
            }

            return ok;
        }

        if (!ExtendedBackgroundInputDispatcher.ExecuteMouseSequence(
                Contracts.Operations.ActionKind.Click,
                targetLogical,
                endLogical: null,
                validated.ScreenPoint,
                wheelDeltaY: 0,
                wheelDeltaX: 0,
                dragSteps: 0,
                dragDurationMs: 0,
                TrySend,
                out ErrorCode clickErr,
                out string clickDetail))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: clickErr,
                Dispatched: anyDispatched,
                Confirmed: false,
                Detail: $"扩展后台点击失败: {clickDetail}",
                Target: controlTarget,
                DispatchedLogicalPoint: targetLogical,
                CursorProbe: CursorSafetyProbe.VerifyAfterDispatch(preProbe));
        }

        CursorSafetyReport postProbe = CursorSafetyProbe.VerifyAfterDispatch(preProbe);
        if (!postProbe.IsSafe)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_GUARD_BLOCKED,
                Dispatched: true,
                Confirmed: false,
                Detail: postProbe.Detail,
                Target: controlTarget,
                DispatchedLogicalPoint: targetLogical,
                CursorProbe: postProbe);
        }

        return new Win32MessageDispatchResult(
            Success: true,
            Error: ErrorCode.None,
            Dispatched: true,
            Confirmed: true,
            Detail: $"扩展后台点击 ({declaredFramework}) 已安全投递至 {targetInfo.ClassName} Logical=({targetLogical.X},{targetLogical.Y})，{postProbe.Detail}",
            Target: controlTarget,
            DispatchedLogicalPoint: targetLogical,
            CursorProbe: postProbe);
    }

    /// <summary>
    /// 纯几何映射辅助函数：经 <see cref="CoordinateConverter"/> 将 <see cref="FramePx"/> 换算为顶层或子控件 <see cref="TargetLogical"/>。
    /// </summary>
    public static TargetLogical MapFramePointToTargetLogical(
        FramePx framePoint,
        FrameGeometry geometry,
        ScreenPx? overrideControlClientOrigin = null)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ScreenPx screen = CoordinateConverter.FrameToScreen(framePoint, geometry);
        ScreenPx origin = overrideControlClientOrigin ?? geometry.ClientOrigin;
        ClientPx client = CoordinateConverter.ScreenToClient(screen, origin);
        return CoordinateConverter.ClientToTargetLogical(client, geometry);
    }

    /// <summary>
    /// 校验 <see cref="FrameGeometry"/>、期望 <c>frameId</c>/<c>geometryVersion</c> 与窗口实时几何一致性。
    /// </summary>
    public static bool TryValidateFrameFreshness(
        long rootWindowHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        out ErrorCode error,
        out string detail)
    {
        if (!TryValidateFrameMetadata(geometry, expectedFrameId, expectedGeometryVersion, out error, out detail))
        {
            return false;
        }

        FrameGeometry valid = geometry!;
        if (rootWindowHwnd == 0 || !WindowIdentityResolver.IsWindowValid(rootWindowHwnd))
        {
            error = ErrorCode.ERR_STALE_WINDOW;
            detail = "顶层目标窗口句柄已失效。";
            return false;
        }

        if (PInvoke.IsIconic(new HWND((nint)rootWindowHwnd)))
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = "目标窗口已最小化，携带的 FrameGeometry 已过期。";
            return false;
        }

        ScreenRect liveBounds = WindowIdentityResolver.GetExtendedFrameBounds(rootWindowHwnd);
        ScreenPx liveOrigin = WindowIdentityResolver.GetClientOrigin(rootWindowHwnd);
        DpiInfo liveDpi = WindowIdentityResolver.GetDpiInfo(rootWindowHwnd);

        if (liveBounds.IsEmpty || liveBounds != valid.ExtFrameBounds)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"窗口扩展边界已变化：帧={valid.ExtFrameBounds}，实时={liveBounds}。";
            return false;
        }

        if (liveOrigin != valid.ClientOrigin)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"窗口客户区原点已变化：帧={valid.ClientOrigin}，实时={liveOrigin}。";
            return false;
        }

        if (liveDpi.MonitorDpi != valid.MonitorDpi ||
            liveDpi.SystemDpi != valid.SystemDpi ||
            liveDpi.Awareness != valid.TargetAwareness)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"窗口 DPI 或感知模式已变化：帧=({valid.MonitorDpi}/{valid.SystemDpi},{valid.TargetAwareness})，实时=({liveDpi.MonitorDpi}/{liveDpi.SystemDpi},{liveDpi.Awareness})。";
            return false;
        }

        error = ErrorCode.None;
        detail = string.Empty;
        return true;
    }

    public static bool TryValidateFrameMetadata(
        [NotNullWhen(true)] FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        out ErrorCode error,
        out string detail)
    {
        if (geometry is null ||
            string.IsNullOrWhiteSpace(geometry.FrameId) ||
            string.IsNullOrWhiteSpace(expectedFrameId) ||
            geometry.GeometryVersion <= 0 ||
            expectedGeometryVersion <= 0)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = "缺少有效的 FrameGeometry、frameId 或 geometryVersion。";
            return false;
        }

        if (!string.Equals(geometry.FrameId, expectedFrameId, StringComparison.Ordinal))
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"frameId 不匹配（帧='{geometry.FrameId}'，期望='{expectedFrameId}'）。";
            return false;
        }

        if (geometry.GeometryVersion != expectedGeometryVersion)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"geometryVersion 已过期（帧={geometry.GeometryVersion}，期望={expectedGeometryVersion}）。";
            return false;
        }

        if (geometry.ExtFrameBounds.IsEmpty ||
            double.IsNaN(geometry.Scale) ||
            double.IsInfinity(geometry.Scale) ||
            geometry.Scale <= 0 ||
            geometry.MonitorDpi <= 0)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = "FrameGeometry 包含无效的边界、缩放比例或 MonitorDpi。";
            return false;
        }

        error = ErrorCode.None;
        detail = string.Empty;
        return true;
    }

    private static bool ContainsScreenPoint(ScreenRect rect, ScreenPx pt) =>
        pt.X >= rect.Left && pt.X < rect.Right && pt.Y >= rect.Top && pt.Y < rect.Bottom;

    private static Win32MessageDispatchResult FailureBeforeDispatch(ErrorCode error, string detail) =>
        new(
            Success: false,
            Error: error,
            Dispatched: false,
            Confirmed: false,
            Detail: detail);
}
