using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Geometry;
using PhantomWin.Core.Identity;
using PhantomWin.Uia;

namespace PhantomWin.Worker;

/// <summary>
/// Worker 动作执行路由器：负责在 Tier1-UIA、Tier2-Win32Msg（严格消息与扩展后台鼠标）
/// 及 Tier4-DirectFallback（单步/微批焦点租约）之间完成安全校验、通道路由与失败回退。
/// </summary>
internal static class ActionExecutionRouter
{
    internal static async Task<IpcResponse> ExecuteActionAsync(
        IpcRequest request,
        ExecuteActionPayload payload,
        int epoch,
        UiaEngine uiaEngine,
        Action<WindowIdentity> onActionDispatched,
        CancellationToken ct)
    {
        string deliveryMode = string.IsNullOrWhiteSpace(payload.DeliveryMode)
            ? "auto"
            : payload.DeliveryMode.Trim().ToLowerInvariant();
        bool effectiveAllowFocusFallback = payload.AllowFocusFallback &&
                                           !string.Equals(deliveryMode, "background", StringComparison.Ordinal);

        bool directExplicit =
            string.Equals(deliveryMode, "foreground", StringComparison.Ordinal) ||
            string.Equals(payload.AdapterHint, "direct", StringComparison.OrdinalIgnoreCase) ||
            payload.Action == ActionKind.PressKey ||
            (payload.ElementRef == default && payload.Action == ActionKind.SetText && effectiveAllowFocusFallback);

        bool isExtendedMouseAction = ExtendedBackgroundInputDispatcher.IsSupportedAction(payload.Action);
        bool canTryBackgroundMouse =
            !directExplicit &&
            isExtendedMouseAction &&
            payload.FrameGeometry is not null &&
            payload.FramePoint.HasValue &&
            (payload.AllowBackgroundClick || payload.DeclaredFramework == WindowFramework.Win32Raw);

        bool routeWin32Msg = !directExplicit &&
                             (payload.Action == ActionKind.Click ||
                              string.Equals(payload.AdapterHint, "win32msg", StringComparison.OrdinalIgnoreCase) ||
                              canTryBackgroundMouse);

        OperationResult result;
        if (directExplicit)
        {
            ExecuteActionPayload directPayload = effectiveAllowFocusFallback == payload.AllowFocusFallback
                ? payload
                : payload with { AllowFocusFallback = effectiveAllowFocusFallback };
            result = DirectInputFallback.Execute(
                request.OperationId,
                epoch,
                directPayload,
                isUiaFocusedPassword: () => uiaEngine.IsFocusedElementPassword());
            if (result.Dispatched)
            {
                uiaEngine.InvalidateWindow(payload.Target);
            }
        }
        else if (routeWin32Msg)
        {
            bool useStrictWin32ClickOrText =
                payload.DeclaredFramework == WindowFramework.Win32Raw &&
                payload.Action is ActionKind.Click or ActionKind.Invoke or ActionKind.SetText &&
                (!payload.AllowBackgroundClick || payload.Action is ActionKind.Invoke or ActionKind.SetText || payload.ElementRef != default);

            result = useStrictWin32ClickOrText
                ? await ExecuteWin32MsgActionAsync(
                    request.OperationId,
                    epoch,
                    payload,
                    uiaEngine,
                    ct).ConfigureAwait(false)
                : await ExecuteExtendedBackgroundMouseAsync(
                    request.OperationId,
                    epoch,
                    payload,
                    uiaEngine,
                    ct).ConfigureAwait(false);

            if (ShouldFallbackFromTier2ToDirect(result, effectiveAllowFocusFallback))
            {
                result = DirectInputFallback.Execute(
                    request.OperationId,
                    epoch,
                    payload,
                    fallbackReason: result.Envelope.Reason.ToString(),
                    isUiaFocusedPassword: () => uiaEngine.IsFocusedElementPassword());
                if (result.Dispatched)
                {
                    uiaEngine.InvalidateWindow(payload.Target);
                }
            }
        }
        else if (isExtendedMouseAction)
        {
            if (effectiveAllowFocusFallback)
            {
                result = DirectInputFallback.Execute(
                    request.OperationId,
                    epoch,
                    payload,
                    fallbackReason: "无后台帧坐标通道",
                    isUiaFocusedPassword: () => uiaEngine.IsFocusedElementPassword());
                if (result.Dispatched)
                {
                    uiaEngine.InvalidateWindow(payload.Target);
                }
            }
            else
            {
                var env = new OperationEnvelope(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, request.OperationId, null, payload.Target.Generation, epoch);
                result = new OperationResult(env, false, false, ExecutionTiers.Tier2Win32Msg, GuardVerdict.Clean,
                    $"动作 '{payload.Action}' 在严格后台模式下需要有效的帧坐标与后台点击授权。");
            }
        }
        else
        {
            result = await uiaEngine.ExecuteAsync(
                request.OperationId,
                default,
                payload.Target,
                epoch,
                payload.ElementRef,
                payload.Action,
                payload.TextValue,
                payload.DesiredToggleState,
                payload.ScrollHorizontalPercent,
                payload.ScrollVerticalPercent,
                payload.ExpectCondition,
                ct).ConfigureAwait(false);

            // A-7：严禁在 UIA 返回 ERR_STALE_TARGET 或已派发副作用时按旧边界物理点击，仅对未派发且 Pattern 不可用或不支持后台的情况回退
            if (result.Envelope.Status != OperationStatus.Ok &&
                !result.Dispatched &&
                effectiveAllowFocusFallback &&
                payload.Action is ActionKind.Invoke or ActionKind.Click or ActionKind.SetText &&
                result.Envelope.Reason is ErrorCode.ERR_PATTERN_UNAVAILABLE or ErrorCode.ERR_UNSUPPORTED_BACKGROUND)
            {
                result = DirectInputFallback.Execute(
                    request.OperationId,
                    epoch,
                    payload,
                    fallbackReason: result.Envelope.Reason.ToString(),
                    isUiaFocusedPassword: () => uiaEngine.IsFocusedElementPassword());
                if (result.Dispatched)
                {
                    uiaEngine.InvalidateWindow(payload.Target);
                }
            }
        }

        string resultJson = FrameCodec.SerializePayload(
            result,
            PhantomWinJsonContext.Default.OperationResult);

        bool ok = result.Envelope.Status == OperationStatus.Ok;
        if (ok && result.Dispatched && !routeWin32Msg && !directExplicit && !isExtendedMouseAction)
        {
            onActionDispatched(payload.Target);
        }

        return new IpcResponse(
            request.RequestId,
            Success: ok,
            Error: ok ? ErrorCode.None : result.Envelope.Reason,
            ErrorMessage: ok ? null : result.Postcondition,
            Dispatched: result.Dispatched,
            PayloadJson: resultJson);
    }

    internal static IpcResponse ExecuteActionBatch(
        IpcRequest request,
        ExecuteActionBatchPayload batchPayload,
        int epoch,
        UiaEngine uiaEngine)
    {
        ExecuteActionBatchResult batchResult = DirectInputFallback.ExecuteBatch(
            request.OperationId,
            epoch,
            batchPayload,
            isUiaFocusedPassword: () => uiaEngine.IsFocusedElementPassword());

        if (batchResult.CompletedCount > 0 || batchResult.Results.Any(r => r.Dispatched))
        {
            uiaEngine.InvalidateWindow(batchPayload.Target);
        }

        string batchJson = FrameCodec.SerializePayload(
            batchResult,
            PhantomWinJsonContext.Default.ExecuteActionBatchResult);
        ErrorCode failingErr = batchResult.AllSucceeded
            ? ErrorCode.None
            : batchResult.Results.LastOrDefault(r => r.Envelope.Status != OperationStatus.Ok)?.Envelope.Reason ?? ErrorCode.ERR_INTERNAL;
        bool anyDispatched = batchResult.Results.Any(r => r.Dispatched);

        return new IpcResponse(
            request.RequestId,
            Success: batchResult.AllSucceeded,
            Error: failingErr,
            ErrorMessage: batchResult.AllSucceeded ? null : batchResult.Detail,
            Dispatched: anyDispatched,
            PayloadJson: batchJson);
    }

    /// <summary>
    /// P1-1 安全不变量：Tier2 一旦已派发（<c>Dispatched=true</c>）或因守卫拦截/后置校验失败/窗口挂起超时中止，
    /// 严禁升级为 Tier4 前台直投，杜绝破坏性写操作重复执行或绕过守卫拦截。
    /// </summary>
    internal static bool ShouldFallbackFromTier2ToDirect(OperationResult result, bool effectiveAllowFocusFallback)
    {
        if (!effectiveAllowFocusFallback ||
            result.Envelope.Status == OperationStatus.Ok ||
            result.Dispatched)
        {
            return false;
        }

        return result.Envelope.Reason is not (
            ErrorCode.ERR_SENSITIVE_TARGET
            or ErrorCode.ERR_UIPI_ELEVATED
            or ErrorCode.ERR_STALE_WINDOW
            or ErrorCode.ERR_ELEMENT_DISABLED
            or ErrorCode.ERR_INVALID_ARGUMENT
            or ErrorCode.ERR_FRAME_STALE
            or ErrorCode.ERR_GUARD_BLOCKED
            or ErrorCode.ERR_POSTCONDITION_FAILED
            or ErrorCode.ERR_TARGET_HUNG);
    }

    private static async Task<OperationResult> ExecuteExtendedBackgroundMouseAsync(
        string operationId,
        int workerEpoch,
        ExecuteActionPayload payload,
        UiaEngine uiaEngine,
        CancellationToken ct)
    {
        const string tierName = ExecutionTiers.Tier2Win32Msg;

        OperationResult Build(OperationStatus status, ErrorCode error, bool dispatched, bool confirmed, string? detail)
        {
            var env = new OperationEnvelope(status, error, operationId, null, payload.Target.Generation, workerEpoch);
            return new OperationResult(env, dispatched, confirmed, tierName, GuardVerdict.Unobserved, detail);
        }

        if (!payload.AllowBackgroundClick && payload.DeclaredFramework != WindowFramework.Win32Raw)
        {
            return Build(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, false, false,
                $"扩展纯后台鼠标动作 '{payload.Action}' 需要策略开启 allowBackgroundClick 或目标为 Win32Raw 窗口。");
        }

        if (!WindowIdentityResolver.TryValidateLiveWindowIdentity(payload.Target, out ErrorCode liveErr, out string? liveReason))
        {
            return Build(OperationStatus.Rejected, liveErr != ErrorCode.None ? liveErr : ErrorCode.ERR_STALE_WINDOW, false, false,
                liveReason ?? "目标窗口已关闭或进程已更换。");
        }

        if (payload.FrameGeometry is null || !payload.FramePoint.HasValue)
        {
            return Build(OperationStatus.Rejected, ErrorCode.ERR_FRAME_STALE, false, false,
                $"扩展纯后台动作 '{payload.Action}' 必须携带有效的 FrameGeometry 与 FramePoint。");
        }

        string expectedFrameId = payload.FrameId ?? payload.FrameGeometry.FrameId;
        long expectedGeoVer = payload.GeometryVersion ?? payload.FrameGeometry.GeometryVersion;

        ScreenPx screenPt = CoordinateConverter.FrameToScreen(payload.FramePoint.Value, payload.FrameGeometry);
        WindowIdentityResolver.Win32ChildControlInfo? targetChild =
            WindowIdentityResolver.FindDeepestVisibleSameProcessChildAtScreenPoint(payload.Target.Hwnd, screenPt);
        if (targetChild is null)
        {
            return Build(OperationStatus.Rejected, ErrorCode.ERR_UNSUPPORTED_BACKGROUND, false, false,
                $"坐标 ({screenPt.X},{screenPt.Y}) 未命中目标窗口可见同进程客户区。");
        }

        if (targetChild.IsPasswordStyle)
        {
            return Build(OperationStatus.Rejected, ErrorCode.ERR_SENSITIVE_TARGET, false, false,
                "目标区域命中密码控件（ES_PASSWORD），已无条件阻断。");
        }

        if (!targetChild.IsEnabled)
        {
            return Build(OperationStatus.Rejected, ErrorCode.ERR_ELEMENT_DISABLED, false, false,
                $"目标控件 '{targetChild.ClassName}' 或其父链当前处于禁用状态。");
        }

        var dispatcher = new ExtendedBackgroundInputDispatcher();
        Win32MessageDispatchResult dispatch = dispatcher.DispatchAtFramePoint(
            action: payload.Action,
            declaredFramework: payload.DeclaredFramework,
            targetHwnd: targetChild.Hwnd,
            geometry: payload.FrameGeometry,
            expectedFrameId: expectedFrameId,
            expectedGeometryVersion: expectedGeoVer,
            framePoint: payload.FramePoint.Value,
            expectedWindowIdentity: payload.Target,
            endFramePoint: payload.EndFramePoint,
            wheelDeltaY: payload.WheelDeltaY,
            wheelDeltaX: payload.WheelDeltaX,
            dragSteps: payload.DragSteps,
            dragDurationMs: payload.DragDurationMs);

        if (dispatch.Dispatched)
        {
            uiaEngine.InvalidateWindow(payload.Target);
        }

        if (dispatch.Success && dispatch.Confirmed)
        {
            if (!string.IsNullOrWhiteSpace(payload.ExpectCondition))
            {
                bool matchedExpect = false;
                for (int attempt = 0; attempt < 3; attempt++)
                {
                    if (WindowIdentityResolver.ContainsVisibleWindowText(payload.Target.Hwnd, payload.ExpectCondition))
                    {
                        matchedExpect = true;
                        break;
                    }

                    if (attempt < 2)
                    {
                        await Task.Delay(50, ct).ConfigureAwait(false);
                    }
                }

                if (!matchedExpect)
                {
                    return Build(OperationStatus.UnknownOutcome, ErrorCode.ERR_POSTCONDITION_FAILED, true, false,
                        $"{dispatch.Detail}; 未匹配期望后置条件 (expectLen={payload.ExpectCondition.Length})。");
                }
            }

            return Build(OperationStatus.Ok, ErrorCode.None, true, true, dispatch.Detail);
        }

        OperationStatus failStatus = dispatch.Dispatched ? OperationStatus.UnknownOutcome : OperationStatus.Rejected;
        ErrorCode failError = dispatch.Error != ErrorCode.None
            ? dispatch.Error
            : (dispatch.Dispatched ? ErrorCode.ERR_POSTCONDITION_FAILED : ErrorCode.ERR_UNSUPPORTED_BACKGROUND);
        return Build(failStatus, failError, dispatch.Dispatched, false, dispatch.Detail);
    }

    private static async Task<OperationResult> ExecuteWin32MsgActionAsync(
        string operationId,
        int workerEpoch,
        ExecuteActionPayload payload,
        UiaEngine uiaEngine,
        CancellationToken ct)
    {
        const string tierName = ExecutionTiers.Tier2Win32Msg;

        OperationResult BuildWin32Result(
            OperationStatus status,
            ErrorCode error,
            bool dispatched,
            bool confirmed,
            string? detail,
            IReadOnlyList<ObservedElement>? candidates = null)
        {
            var env = new OperationEnvelope(status, error, operationId, null, payload.Target.Generation, workerEpoch);
            return new OperationResult(env, dispatched, confirmed, tierName, GuardVerdict.Unobserved, detail, candidates);
        }

        if (payload.DeclaredFramework != WindowFramework.Win32Raw)
        {
            if (!payload.AllowBackgroundClick || payload.Action != ActionKind.Click)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    dispatched: false,
                    confirmed: false,
                    detail: $"Win32Msg 仅支持 Win32Raw 窗口，已拒绝框架 {payload.DeclaredFramework}（未开启 allowBackgroundClick 或动作非 Click）。");
            }

            if (!WindowIdentityResolver.TryValidateLiveWindowIdentity(payload.Target, out ErrorCode extLiveErr, out string? extLiveReason))
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    extLiveErr != ErrorCode.None ? extLiveErr : ErrorCode.ERR_STALE_WINDOW,
                    dispatched: false,
                    confirmed: false,
                    detail: extLiveReason ?? "目标窗口已关闭或进程已更换。");
            }

            if (payload.FrameGeometry is null || !payload.FramePoint.HasValue)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_FRAME_STALE,
                    dispatched: false,
                    confirmed: false,
                    detail: "扩展后台坐标点击必须携带有效 FrameGeometry 与 FramePoint。");
            }

            string extExpectedFrameId = payload.FrameId ?? payload.FrameGeometry.FrameId;
            long extExpectedGeoVer = payload.GeometryVersion ?? payload.FrameGeometry.GeometryVersion;
            if (!CoordinateClickDispatcher.TryValidateFrameFreshness(
                    payload.Target.Hwnd,
                    payload.FrameGeometry,
                    extExpectedFrameId,
                    extExpectedGeoVer,
                    out ErrorCode extFreshErr,
                    out string extFreshDetail))
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    extFreshErr,
                    dispatched: false,
                    confirmed: false,
                    detail: extFreshDetail);
            }

            if (payload.FramePoint.Value.X < 0 ||
                payload.FramePoint.Value.Y < 0 ||
                (payload.FrameGeometry.ContentSize.Width > 0 && payload.FramePoint.Value.X >= payload.FrameGeometry.ContentSize.Width) ||
                (payload.FrameGeometry.ContentSize.Height > 0 && payload.FramePoint.Value.Y >= payload.FrameGeometry.ContentSize.Height))
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_INVALID_ARGUMENT,
                    dispatched: false,
                    confirmed: false,
                    detail: $"帧坐标 ({payload.FramePoint.Value.X},{payload.FramePoint.Value.Y}) 超出捕获帧内容尺寸。");
            }

            ScreenPx extScreenPt = CoordinateConverter.FrameToScreen(payload.FramePoint.Value, payload.FrameGeometry);
            WindowIdentityResolver.Win32ChildControlInfo? extTarget =
                WindowIdentityResolver.FindDeepestVisibleSameProcessChildAtScreenPoint(payload.Target.Hwnd, extScreenPt);
            if (extTarget is null)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    dispatched: false,
                    confirmed: false,
                    detail: $"坐标 ({extScreenPt.X},{extScreenPt.Y}) 未命中目标窗口可见同进程客户区。");
            }

            if (extTarget.IsPasswordStyle)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_SENSITIVE_TARGET,
                    dispatched: false,
                    confirmed: false,
                    detail: "目标区域命中密码控件（ES_PASSWORD），已无条件阻断。");
            }

            if (!extTarget.IsEnabled)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_ELEMENT_DISABLED,
                    dispatched: false,
                    confirmed: false,
                    detail: $"目标控件 '{extTarget.ClassName}' 或其父链当前处于禁用状态。");
            }

            Win32MessageDispatchResult extDispatch = new CoordinateClickDispatcher().ClickAtFramePointExtended(
                payload.DeclaredFramework,
                extTarget.Hwnd,
                payload.FrameGeometry,
                extExpectedFrameId,
                extExpectedGeoVer,
                payload.FramePoint.Value,
                payload.Target);

            if (extDispatch.Dispatched)
            {
                uiaEngine.InvalidateWindow(payload.Target);
            }

            if (extDispatch.Success && extDispatch.Confirmed)
            {
                if (!string.IsNullOrWhiteSpace(payload.ExpectCondition))
                {
                    bool matchedExpect = false;
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        if (WindowIdentityResolver.ContainsVisibleWindowText(payload.Target.Hwnd, payload.ExpectCondition))
                        {
                            matchedExpect = true;
                            break;
                        }

                        if (attempt < 2)
                        {
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                    }

                    if (!matchedExpect)
                    {
                        return BuildWin32Result(
                            OperationStatus.UnknownOutcome,
                            ErrorCode.ERR_POSTCONDITION_FAILED,
                            dispatched: true,
                            confirmed: false,
                            detail: $"{extDispatch.Detail}; 未匹配期望后置条件 (expectLen={payload.ExpectCondition.Length})。");
                    }
                }

                return BuildWin32Result(
                    OperationStatus.Ok,
                    ErrorCode.None,
                    dispatched: true,
                    confirmed: true,
                    detail: extDispatch.Detail);
            }

            OperationStatus extFailStatus = extDispatch.Dispatched
                ? OperationStatus.UnknownOutcome
                : OperationStatus.Rejected;
            ErrorCode extFailError = extDispatch.Error != ErrorCode.None
                ? extDispatch.Error
                : (extDispatch.Dispatched ? ErrorCode.ERR_POSTCONDITION_FAILED : ErrorCode.ERR_UNSUPPORTED_BACKGROUND);

            return BuildWin32Result(
                extFailStatus,
                extFailError,
                dispatched: extDispatch.Dispatched,
                confirmed: false,
                detail: extDispatch.Detail);
        }

        if (!WindowIdentityResolver.TryValidateLiveWindowIdentity(payload.Target, out ErrorCode liveErr, out string? liveReason))
        {
            return BuildWin32Result(
                OperationStatus.Rejected,
                liveErr != ErrorCode.None ? liveErr : ErrorCode.ERR_STALE_WINDOW,
                dispatched: false,
                confirmed: false,
                detail: liveReason ?? "目标窗口已关闭或进程已更换。");
        }

        long controlHwnd = 0;
        if (payload.ElementRef != default)
        {
            UiaEngine.NativeControlResolveOutcome resolved = await uiaEngine.ResolveNativeControlTargetAsync(
                payload.Target,
                payload.ElementRef,
                requireEnabled: true,
                ct).ConfigureAwait(false);

            if (!resolved.Success || resolved.NativeHwnd == 0)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    resolved.Error != ErrorCode.None ? resolved.Error : ErrorCode.ERR_STALE_TARGET,
                    dispatched: false,
                    confirmed: false,
                    detail: resolved.Detail,
                    candidates: resolved.Candidates);
            }

            if (resolved.IsPassword)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_SENSITIVE_TARGET,
                    dispatched: false,
                    confirmed: false,
                    detail: "目标控件为密码框（IsPassword=true），已无条件阻断。");
            }

            controlHwnd = resolved.NativeHwnd;

            if (payload.Action == ActionKind.Click)
            {
                if (payload.FrameGeometry is null || !payload.FramePoint.HasValue)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_FRAME_STALE,
                        dispatched: false,
                        confirmed: false,
                        detail: "Win32Msg Click 必须携带有效 FrameGeometry 与 FramePoint。");
                }

                string expectedFrameId = payload.FrameId ?? payload.FrameGeometry.FrameId;
                long expectedGeoVer = payload.GeometryVersion ?? payload.FrameGeometry.GeometryVersion;
                if (!CoordinateClickDispatcher.TryValidateFrameFreshness(
                        payload.Target.Hwnd,
                        payload.FrameGeometry,
                        expectedFrameId,
                        expectedGeoVer,
                        out ErrorCode freshErr,
                        out string freshDetail))
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        freshErr,
                        dispatched: false,
                        confirmed: false,
                        detail: freshDetail);
                }

                if (payload.FramePoint.Value.X < 0 ||
                    payload.FramePoint.Value.Y < 0 ||
                    (payload.FrameGeometry.ContentSize.Width > 0 && payload.FramePoint.Value.X >= payload.FrameGeometry.ContentSize.Width) ||
                    (payload.FrameGeometry.ContentSize.Height > 0 && payload.FramePoint.Value.Y >= payload.FrameGeometry.ContentSize.Height))
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_INVALID_ARGUMENT,
                        dispatched: false,
                        confirmed: false,
                        detail: $"帧坐标 ({payload.FramePoint.Value.X},{payload.FramePoint.Value.Y}) 超出捕获帧内容尺寸。");
                }

                ScreenPx targetScreenPt = CoordinateConverter.FrameToScreen(payload.FramePoint.Value, payload.FrameGeometry);
                WindowIdentityResolver.Win32ChildControlInfo? child =
                    WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(payload.Target.Hwnd, targetScreenPt);
                if (child is null || child.Hwnd != controlHwnd)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                        dispatched: false,
                        confirmed: false,
                        detail: "elementRef + Click 命中的最顶层 Z-order 控件与 elementRef 目标不一致或已被同窗遮挡。");
                }

                if (child.IsPasswordStyle)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_SENSITIVE_TARGET,
                        dispatched: false,
                        confirmed: false,
                        detail: "坐标命中 ES_PASSWORD 密码输入框，已无条件阻断。");
                }

                if (!child.IsEnabled)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_ELEMENT_DISABLED,
                        dispatched: false,
                        confirmed: false,
                        detail: $"目标 Win32 控件 '{child.ClassName}' 或其父容器当前处于禁用状态。");
                }

                if (payload.ExpectedControlHwnd != 0 && child.Hwnd != payload.ExpectedControlHwnd)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_STALE_TARGET,
                        dispatched: false,
                        confirmed: false,
                        detail: "elementRef + Click 命中的 Z-order 控件与 Host 预检目标不一致。");
                }
            }
        }
        else if (payload.Action == ActionKind.Click)
        {
            if (payload.FrameGeometry is null || !payload.FramePoint.HasValue)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_FRAME_STALE,
                    dispatched: false,
                    confirmed: false,
                    detail: "无 elementRef 的 Win32 坐标点击必须携带有效 FrameGeometry 与 FramePoint。");
            }

            string expectedFrameId = payload.FrameId ?? payload.FrameGeometry.FrameId;
            long expectedGeoVer = payload.GeometryVersion ?? payload.FrameGeometry.GeometryVersion;
            if (!CoordinateClickDispatcher.TryValidateFrameFreshness(
                    payload.Target.Hwnd,
                    payload.FrameGeometry,
                    expectedFrameId,
                    expectedGeoVer,
                    out ErrorCode freshErr,
                    out string freshDetail))
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    freshErr,
                    dispatched: false,
                    confirmed: false,
                    detail: freshDetail);
            }

            if (payload.FramePoint.Value.X < 0 ||
                payload.FramePoint.Value.Y < 0 ||
                (payload.FrameGeometry.ContentSize.Width > 0 && payload.FramePoint.Value.X >= payload.FrameGeometry.ContentSize.Width) ||
                (payload.FrameGeometry.ContentSize.Height > 0 && payload.FramePoint.Value.Y >= payload.FrameGeometry.ContentSize.Height))
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_INVALID_ARGUMENT,
                    dispatched: false,
                    confirmed: false,
                    detail: $"帧坐标 ({payload.FramePoint.Value.X},{payload.FramePoint.Value.Y}) 超出捕获帧内容尺寸。");
            }

            ScreenPx targetScreenPt = CoordinateConverter.FrameToScreen(payload.FramePoint.Value, payload.FrameGeometry);
            WindowIdentityResolver.Win32ChildControlInfo? child =
                WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(payload.Target.Hwnd, targetScreenPt);
            if (child is null)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    dispatched: false,
                    confirmed: false,
                    detail: $"坐标 ({targetScreenPt.X},{targetScreenPt.Y}) 未命中标准 Win32 EDIT/BUTTON 子控件。");
            }

            if (payload.ExpectedControlHwnd != 0)
            {
                bool hwndMismatch = child.Hwnd != payload.ExpectedControlHwnd;
                bool classMismatch = !string.IsNullOrWhiteSpace(payload.ExpectedControlClass) &&
                                     !string.Equals(child.ClassName, payload.ExpectedControlClass, StringComparison.OrdinalIgnoreCase);
                bool labelMismatch = payload.ExpectedControlLabel is not null &&
                                     !string.Equals(child.Text, payload.ExpectedControlLabel, StringComparison.Ordinal);
                if (hwndMismatch || classMismatch || labelMismatch)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_STALE_TARGET,
                        dispatched: false,
                        confirmed: false,
                        detail: "坐标命中的 Win32 控件身份与 Host 预检确认的目标不一致，请重新 observe。");
                }
            }

            if (child.IsPasswordStyle)
            {
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_SENSITIVE_TARGET,
                    dispatched: false,
                    confirmed: false,
                    detail: "坐标命中 ES_PASSWORD 密码输入框，已无条件阻断。");
            }

            controlHwnd = child.Hwnd;
        }
        else
        {
            return BuildWin32Result(
                OperationStatus.Rejected,
                ErrorCode.ERR_INVALID_ARGUMENT,
                dispatched: false,
                confirmed: false,
                detail: $"Win32Msg 动作 '{payload.Action}' 必须指定有效的 elementRef。");
        }

        // 所有 EDIT 控件在投递前再次核验是否为密码样式（Click 也拒绝触摸密码框）。
        if (WindowIdentityResolver.TryGetWin32ChildInfo(controlHwnd, out WindowIdentityResolver.Win32ChildControlInfo? ctrlInfo) &&
            ctrlInfo is not null &&
            ctrlInfo.IsPasswordStyle)
        {
            return BuildWin32Result(
                OperationStatus.Rejected,
                ErrorCode.ERR_SENSITIVE_TARGET,
                dispatched: false,
                confirmed: false,
                detail: "目标控件带有 ES_PASSWORD 样式，拒绝任何 Win32Msg 操作。");
        }

        Win32MessageDispatchResult dispatch;
        switch (payload.Action)
        {
            case ActionKind.Click:
            {
                if (payload.FrameGeometry is null || !payload.FramePoint.HasValue)
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_FRAME_STALE,
                        dispatched: false,
                        confirmed: false,
                        detail: "Click 动作缺少 FrameGeometry 或 FramePoint。");
                }

                string expectedFrameId = payload.FrameId ?? payload.FrameGeometry.FrameId;
                long expectedGeoVer = payload.GeometryVersion ?? payload.FrameGeometry.GeometryVersion;
                var dispatcher = new CoordinateClickDispatcher();
                dispatch = dispatcher.ClickAtFramePoint(
                    WindowFramework.Win32Raw,
                    controlHwnd,
                    payload.FrameGeometry,
                    expectedFrameId,
                    expectedGeoVer,
                    payload.FramePoint.Value,
                    sendSetCursor: true,
                    expectedWindowIdentity: payload.Target);
                break;
            }

            case ActionKind.SetText:
            {
                if (!TryParseTextDeliveryMode(payload.TextMode, out TextDeliveryMode textMode))
                {
                    return BuildWin32Result(
                        OperationStatus.Rejected,
                        ErrorCode.ERR_INVALID_ARGUMENT,
                        dispatched: false,
                        confirmed: false,
                        detail: $"无效的 Win32Msg textMode '{payload.TextMode}'，支持 em_replacesel 或 wm_char。");
                }

                var sender = new TextMessageSender();
                dispatch = sender.SendText(
                    WindowFramework.Win32Raw,
                    controlHwnd,
                    payload.TextValue ?? string.Empty,
                    mode: textMode,
                    replaceAll: true,
                    expectedWindowIdentity: payload.Target);
                break;
            }

            case ActionKind.Invoke:
            {
                var btnSender = new ButtonAndCommandSender();
                dispatch = btnSender.ClickOrNotify(
                    WindowFramework.Win32Raw,
                    controlHwnd,
                    ButtonDeliveryMode.WmCommand,
                    expectedWindowIdentity: payload.Target);
                break;
            }

            default:
                return BuildWin32Result(
                    OperationStatus.Rejected,
                    ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                    dispatched: false,
                    confirmed: false,
                    detail: $"Win32Msg 适配器不支持动作 '{payload.Action}'。");
        }

        if (dispatch.Dispatched)
        {
            uiaEngine.InvalidateWindow(payload.Target);
        }

        if (dispatch.Success && dispatch.Confirmed)
        {
            if (!string.IsNullOrWhiteSpace(payload.ExpectCondition))
            {
                bool matchedExpect = false;
                if (payload.Action == ActionKind.SetText)
                {
                    var textReader = new TextMessageSender();
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        if (textReader.TryReadEditText(controlHwnd, out string currentText, out _, out _) &&
                            currentText.Contains(payload.ExpectCondition, StringComparison.Ordinal))
                        {
                            matchedExpect = true;
                            break;
                        }

                        if (attempt < 2)
                        {
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                    }
                }
                else
                {
                    for (int attempt = 0; attempt < 3; attempt++)
                    {
                        if (WindowIdentityResolver.ContainsVisibleWindowText(payload.Target.Hwnd, payload.ExpectCondition))
                        {
                            matchedExpect = true;
                            break;
                        }

                        if (attempt < 2)
                        {
                            await Task.Delay(50, ct).ConfigureAwait(false);
                        }
                    }
                }

                if (!matchedExpect)
                {
                    return BuildWin32Result(
                        OperationStatus.UnknownOutcome,
                        ErrorCode.ERR_POSTCONDITION_FAILED,
                        dispatched: true,
                        confirmed: false,
                        detail: $"{dispatch.Detail}; 未匹配期望后置条件 (expectLen={payload.ExpectCondition.Length})。");
                }
            }

            return BuildWin32Result(
                OperationStatus.Ok,
                ErrorCode.None,
                dispatched: true,
                confirmed: true,
                detail: dispatch.Detail);
        }

        OperationStatus failStatus = dispatch.Dispatched
            ? OperationStatus.UnknownOutcome
            : OperationStatus.Rejected;
        ErrorCode failError = dispatch.Error != ErrorCode.None
            ? dispatch.Error
            : (dispatch.Dispatched ? ErrorCode.ERR_POSTCONDITION_FAILED : ErrorCode.ERR_UNSUPPORTED_BACKGROUND);

        return BuildWin32Result(
            failStatus,
            failError,
            dispatched: dispatch.Dispatched,
            confirmed: false,
            detail: dispatch.Detail);
    }

    private static bool TryParseTextDeliveryMode(string? raw, out TextDeliveryMode mode)
    {
        if (string.IsNullOrWhiteSpace(raw))
        {
            mode = TextDeliveryMode.EmReplaceSel;
            return true;
        }

        switch (raw.Trim().ToLowerInvariant())
        {
            case "emreplacesel":
            case "em_replacesel":
            case "replacesel":
                mode = TextDeliveryMode.EmReplaceSel;
                return true;

            case "wmchar":
            case "wm_char":
            case "char":
                mode = TextDeliveryMode.WmChar;
                return true;

            default:
                mode = default;
                return false;
        }
    }
}
