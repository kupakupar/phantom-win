using System.Diagnostics.CodeAnalysis;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// 通过后台坐标前置安全与几何核验后的投递目标上下文。
/// </summary>
internal sealed record ValidatedBackgroundCoordinateTarget(
    HWND TargetHandle,
    WindowIdentityResolver.Win32ChildControlInfo TargetInfo,
    Win32ControlTarget ControlTarget,
    ScreenPx ScreenPoint,
    TargetLogical StartLogical,
    TargetLogical? EndLogical,
    CursorSafetyReport PreProbe);

/// <summary>
/// Win32Msg 双坐标派发器（<see cref="CoordinateClickDispatcher"/> 与 <see cref="ExtendedBackgroundInputDispatcher"/>）
/// 的单一权威前置安全与几何校验器（Single Source of Truth）：
/// 统一执行帧元数据、帧边界、实时窗口身份、PID/根窗归属、UIPI fail-closed、ES_PASSWORD、
/// 控件启用态、帧新鲜度、客户区矩形、逻辑坐标换算以及光标物理位置零侵入探针校验。
/// </summary>
internal static unsafe class BackgroundCoordinateTargetValidator
{
    internal static bool TryValidate(
        WindowFramework declaredFramework,
        long targetHwnd,
        FrameGeometry? geometry,
        string expectedFrameId,
        long expectedGeometryVersion,
        FramePx framePoint,
        WindowIdentity expectedWindowIdentity,
        FramePx? endFramePoint,
        [NotNullWhen(true)] out ValidatedBackgroundCoordinateTarget? validated,
        [NotNullWhen(false)] out Win32MessageDispatchResult? failure)
    {
        validated = null;
        failure = null;

        if (!CoordinateClickDispatcher.TryValidateFrameMetadata(
                geometry, expectedFrameId, expectedGeometryVersion, out ErrorCode metaErr, out string metaDetail))
        {
            failure = FailureBeforeDispatch(metaErr, metaDetail);
            return false;
        }

        if (!IsPointInsideFrame(framePoint, geometry))
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"帧坐标 ({framePoint.X},{framePoint.Y}) 超出内容尺寸 ({geometry.ContentSize.Width}x{geometry.ContentSize.Height})。");
            return false;
        }

        if (endFramePoint.HasValue && !IsPointInsideFrame(endFramePoint.Value, geometry))
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"终点帧坐标 ({endFramePoint.Value.X},{endFramePoint.Value.Y}) 超出内容尺寸 ({geometry.ContentSize.Width}x{geometry.ContentSize.Height})。");
            return false;
        }

        if (expectedWindowIdentity is null)
        {
            failure = FailureBeforeDispatch(ErrorCode.ERR_INVALID_ARGUMENT, "缺少目标窗口身份期待值 expectedWindowIdentity。");
            return false;
        }

        if (!WindowIdentityResolver.TryValidateLiveWindowIdentity(
                expectedWindowIdentity, out ErrorCode liveErr, out string? liveReason))
        {
            failure = FailureBeforeDispatch(
                liveErr != ErrorCode.None ? liveErr : ErrorCode.ERR_STALE_WINDOW,
                liveReason ?? "目标窗口句柄已失效或进程已重建。");
            return false;
        }

        if (targetHwnd == 0 || !PInvoke.IsWindow(new HWND((nint)targetHwnd)))
        {
            failure = FailureBeforeDispatch(ErrorCode.ERR_STALE_TARGET, "目标控件或宿主窗口句柄无效或已销毁。");
            return false;
        }

        int targetPid = WindowIdentityResolver.GetWindowProcessId(targetHwnd);
        bool pidMatches = targetPid > 0 &&
                          (targetPid == expectedWindowIdentity.Pid ||
                           (expectedWindowIdentity.ContentPid > 0 && targetPid == expectedWindowIdentity.ContentPid));
        if (!pidMatches)
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_STALE_WINDOW,
                $"目标窗口归属 PID 不一致：期望={expectedWindowIdentity.Pid}, 实测={targetPid}。");
            return false;
        }

        long rootHwnd = WindowIdentityResolver.GetRootWindowHwnd(targetHwnd);
        bool rootMatches = rootHwnd != 0 &&
                           (rootHwnd == expectedWindowIdentity.Hwnd ||
                            (expectedWindowIdentity.ContentHwnd != 0 && rootHwnd == expectedWindowIdentity.ContentHwnd));
        if (!rootMatches)
        {
            failure = FailureBeforeDispatch(ErrorCode.ERR_STALE_WINDOW, "目标句柄所属顶层根窗口已变更。");
            return false;
        }

        IntegrityLevel targetIntegrity = WindowIdentityResolver.GetIntegrityLevel(targetPid);
        IntegrityLevel selfIntegrity = Win32MessageAllowlist.SelfIntegrityLevel;
        if (SecurityPrimitives.IsIntegrityElevatedOrUnknown(targetIntegrity, selfIntegrity))
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_UIPI_ELEVATED,
                $"目标进程完整性级别 ({targetIntegrity}) 高于当前进程 ({selfIntegrity}) 或无法核验，按 UIPI fail-closed 拒收。");
            return false;
        }

        if (!WindowIdentityResolver.TryGetWin32ChildInfo(targetHwnd, out WindowIdentityResolver.Win32ChildControlInfo? targetInfo) ||
            targetInfo is null)
        {
            failure = FailureBeforeDispatch(ErrorCode.ERR_STALE_TARGET, "无法读取目标控件或窗口实时状态。");
            return false;
        }

        var targetHandle = new HWND((nint)targetHwnd);
        uint targetStyle = unchecked((uint)PInvoke.GetWindowLongPtr(targetHandle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        bool isPasswordEditLike = targetInfo.IsPasswordStyle ||
                                  SecurityPrimitives.IsEditLikePasswordControl(targetInfo.ClassName, targetStyle);
        if (isPasswordEditLike)
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_SENSITIVE_TARGET,
                "目标区域命中密码控件（ES_PASSWORD），已被安全策略无条件阻断。");
            return false;
        }

        if (!targetInfo.IsEnabled)
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_ELEMENT_DISABLED,
                $"目标窗口或子控件 '{targetInfo.ClassName}' 及其父链处于禁用状态。");
            return false;
        }

        if (!CoordinateClickDispatcher.TryValidateFrameFreshness(
                expectedWindowIdentity.Hwnd,
                geometry,
                expectedFrameId,
                expectedGeometryVersion,
                out ErrorCode staleErr,
                out string staleDetail))
        {
            failure = FailureBeforeDispatch(staleErr, staleDetail);
            return false;
        }

        ScreenPx screenPoint = CoordinateConverter.FrameToScreen(framePoint, geometry);
        if (!ContainsScreenPoint(geometry.ExtFrameBounds, screenPoint))
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"屏幕坐标 ({screenPoint.X},{screenPoint.Y}) 超出窗口扩展边界 {geometry.ExtFrameBounds}。");
            return false;
        }

        ScreenPx targetClientOrigin = targetHwnd == expectedWindowIdentity.Hwnd
            ? geometry.ClientOrigin
            : WindowIdentityResolver.GetClientOrigin(targetHwnd);

        if (!PInvoke.GetClientRect(targetHandle, out RECT targetClientRect))
        {
            failure = FailureBeforeDispatch(ErrorCode.ERR_STALE_TARGET, "无法读取目标客户区矩形。");
            return false;
        }

        ClientPx startClientPx = CoordinateConverter.ScreenToClient(screenPoint, targetClientOrigin);
        if (!ContainsClientPoint(targetClientRect, startClientPx))
        {
            failure = FailureBeforeDispatch(
                ErrorCode.ERR_STALE_TARGET,
                $"目标客户区坐标 ({startClientPx.X},{startClientPx.Y}) 不在当前客户区 [{targetClientRect.left},{targetClientRect.top},{targetClientRect.right},{targetClientRect.bottom}] 内。");
            return false;
        }

        TargetLogical startLogical = CoordinateConverter.ClientToTargetLogical(startClientPx, geometry);
        TargetLogical? endLogical = null;
        if (endFramePoint.HasValue)
        {
            ScreenPx endScreen = CoordinateConverter.FrameToScreen(endFramePoint.Value, geometry);
            ClientPx endClient = CoordinateConverter.ScreenToClient(endScreen, targetClientOrigin);
            if (!ContainsClientPoint(targetClientRect, endClient))
            {
                failure = FailureBeforeDispatch(
                    ErrorCode.ERR_STALE_TARGET,
                    $"拖拽终点客户区坐标 ({endClient.X},{endClient.Y}) 不在当前客户区 [{targetClientRect.left},{targetClientRect.top},{targetClientRect.right},{targetClientRect.bottom}] 内。");
                return false;
            }

            endLogical = CoordinateConverter.ClientToTargetLogical(endClient, geometry);
        }

        var controlTarget = new Win32ControlTarget(
            ControlHwnd: targetHwnd,
            RootWindowHwnd: expectedWindowIdentity.Hwnd,
            ProcessId: targetPid,
            ControlClassName: targetInfo.ClassName,
            ControlKind: Win32ControlKind.Button,
            DetectedRootFramework: declaredFramework);

        CursorSafetyReport preProbe = CursorSafetyProbe.ProbeBeforeDispatch(expectedWindowIdentity.Hwnd, targetHwnd);
        if (!preProbe.IsSafe)
        {
            failure = new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_GUARD_BLOCKED,
                Dispatched: false,
                Confirmed: false,
                Detail: preProbe.Detail,
                Target: controlTarget,
                DispatchedLogicalPoint: startLogical,
                CursorProbe: preProbe);
            return false;
        }

        validated = new ValidatedBackgroundCoordinateTarget(
            TargetHandle: targetHandle,
            TargetInfo: targetInfo,
            ControlTarget: controlTarget,
            ScreenPoint: screenPoint,
            StartLogical: startLogical,
            EndLogical: endLogical,
            PreProbe: preProbe);
        return true;
    }

    internal static bool IsPointInsideFrame(FramePx pt, FrameGeometry geometry) =>
        pt.X >= 0 &&
        pt.Y >= 0 &&
        (geometry.ContentSize.Width <= 0 || pt.X < geometry.ContentSize.Width) &&
        (geometry.ContentSize.Height <= 0 || pt.Y < geometry.ContentSize.Height);

    internal static bool ContainsScreenPoint(ScreenRect rect, ScreenPx pt) =>
        pt.X >= rect.Left && pt.X < rect.Right && pt.Y >= rect.Top && pt.Y < rect.Bottom;

    private static bool ContainsClientPoint(RECT rect, ClientPx pt) =>
        pt.X >= rect.left && pt.X < rect.right && pt.Y >= rect.top && pt.Y < rect.bottom;

    internal static Win32MessageDispatchResult FailureBeforeDispatch(ErrorCode error, string detail) =>
        new(
            Success: false,
            Error: error,
            Dispatched: false,
            Confirmed: false,
            Detail: detail);
}
