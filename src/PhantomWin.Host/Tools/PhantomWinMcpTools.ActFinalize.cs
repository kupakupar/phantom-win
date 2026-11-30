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
    private async Task<(CallToolResult ToolResult, ActToolResponse Dto)> FinalizeDispatchedActAsync(
        WorkerCallResult callResult,
        string opId,
        WindowRef wref,
        WindowIdentity identity,
        ActionKind parsedAction,
        string? elementRef,
        string? value,
        AdmissionKey admissionKey,
        string routeTier,
        int dispatchEpoch,
        string requestDigest,
        string? reservedIdempotencyKey,
        IDisposable guardScope,
        Stopwatch sw,
        IReadOnlySet<long> preExistingProcessHwnds,
        bool invalidateFramesOnEpochTimeout,
        Action<bool> setCommittedOrReleasedKey,
        Action<bool> setScopeTransferred,
        int? overrideFrameEpoch = null)
    {
        bool committedOrReleasedKey = false;
        if (!callResult.Response.Dispatched)
        {
            sw.Stop();
            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
            setCommittedOrReleasedKey(committedOrReleasedKey);

            ErrorCode preErr = callResult.Response.Error != ErrorCode.None
                ? callResult.Response.Error
                : ErrorCode.ERR_STALE_TARGET;
            string preDetail = callResult.Response.ErrorMessage ?? "动作在派发至目标执行器前被中止。";
            if (preErr == ErrorCode.ERR_STALE_TARGET)
            {
                _snapshotCache.InvalidateOlderEpochs(_supervisor.CurrentEpoch);
            }
            else if (preErr == ErrorCode.ERR_FRAME_STALE || callResult.Response.LatestGeometryVersion > 0)
            {
                int failEpoch = ResolveVisualWorkerEpoch(
                    cachedFrameEpoch: overrideFrameEpoch,
                    routeTier: routeTier,
                    callWorkerEpoch: callResult.WorkerEpoch,
                    fallbackEpoch: dispatchEpoch);
                _frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(
                    wref,
                    identity.Generation,
                    failEpoch,
                    callResult.Response.LatestGeometryVersion);
            }
            else if (preErr == ErrorCode.ERR_STALE_WINDOW)
            {
                _snapshotCache.Invalidate(wref);
                _frameCache.Invalidate(wref);
            }

            string sanitizedPreDetail = SanitizeMcpDiagnosticText(preDetail);
            OperationEnvelope preEnv = new(OperationStatus.Rejected, preErr, opId, wref, identity.Generation, callResult.WorkerEpoch);
            var preDto = new ActToolResponse(
                Envelope: preEnv,
                Dispatched: false,
                Confirmed: false,
                Tier: routeTier,
                Guard: _guardMonitor.IsHealthy ? GuardVerdict.Clean : GuardVerdict.Unobserved,
                Postcondition: sanitizedPreDetail,
                ConfirmToken: null,
                GuardEvents: null,
                Candidates: null);

            _ledger.Complete(opId, LedgerState.Failed, preEnv, dispatched: false, confirmed: false, guardEvents: null, _circuitBreaker.IsGlobalFrozen);
            _auditLogger.Log("act", opId, wref.Value, parsedAction.ToString(), elementRef,
                SanitizeNonPasswordAuditParam(value), preErr == ErrorCode.ERR_SENSITIVE_TARGET,
                nameof(OperationStatus.Rejected), preErr.ToString(), sw.Elapsed.TotalMilliseconds, SanitizeAuditDetail(sanitizedPreDetail));
            return (CompactFormatter.ToToolResult(preDto), preDto);
        }

        setCommittedOrReleasedKey(true);
        committedOrReleasedKey = true;

        // 派发后严禁响应取消漏账：使用 CancellationToken.None 完成即时 Guard 判决、熔断、账本与审计收尾。
        // V4.1: permissive 且关闭熔断时使用 15ms 快速观测尾部，严格模式保持 100ms 完整窗口。
        int effectiveGuardTailMs = (_policy.IsPermissiveMode && _policy.IsGuardFreezeDisabled)
            ? PermissiveGuardTailMs
            : ImmediateGuardTailMs;
        IReadOnlyList<GuardEventRecord> immediateEvents =
            await _guardMonitor.SnapshotAfterDelayAsync(opId, effectiveGuardTailMs, CancellationToken.None).ConfigureAwait(false);

        var immediateSeenSequences = new HashSet<long>(immediateEvents.Count);
        foreach (GuardEventRecord immediateEv in immediateEvents)
        {
            immediateSeenSequences.Add(immediateEv.Sequence);
        }

        GuardClassification immediateClass = GuardEventClassifier.ClassifyGuardEvents(immediateEvents, identity, preExistingProcessHwnds);
        IReadOnlyList<GuardEventRecord> immediateViolations = immediateClass.RealViolations;
        List<GuardEventRecord> immediateAppSpawnedTagged = GuardEventClassifier.TagAppSpawnedEvents(immediateClass.AppSpawnedEvents);
        var immediateSuspectCombined = new List<GuardEventRecord>(immediateClass.Suspects.Count + immediateAppSpawnedTagged.Count);
        immediateSuspectCombined.AddRange(immediateClass.Suspects);
        immediateSuspectCombined.AddRange(immediateAppSpawnedTagged);
        GuardEventRecord[] immediateReportedEvents = GuardEventClassifier.CombineSortedEvents(immediateViolations, immediateSuspectCombined);

        bool guardFreezeDisabled = _policy.IsGuardFreezeDisabled;
        bool hasImmediateViolation = !guardFreezeDisabled && immediateViolations.Count > 0;
        bool hasImmediateAppSpawned = immediateClass.AppSpawnedEvents.Count > 0;
        bool hasImmediateSuspect = immediateSuspectCombined.Count > 0 || (guardFreezeDisabled && immediateViolations.Count > 0);
        bool guardHealthy = _guardMonitor.IsHealthy;

        GuardVerdict verdict = !guardHealthy
            ? GuardVerdict.Unobserved
            : hasImmediateViolation
                ? GuardVerdict.Violated
                : hasImmediateSuspect
                    ? GuardVerdict.Suspect
                    : GuardVerdict.Clean;

        if (hasImmediateViolation)
        {
            string detail = $"Guard intrusion detected during act: {GuardEventClassifier.FormatGuardSummary(immediateViolations)}";
            _circuitBreaker.RecordIntrusion(wref, admissionKey, detail);
        }

        sw.Stop();

        IReadOnlyList<WindowSummary>? discoveredSpawnedWindows = null;
        if (hasImmediateAppSpawned || GuardEventClassifier.HasNewProcessTopLevelHwnd(identity.Pid, identity.ContentPid, preExistingProcessHwnds))
        {
            IReadOnlyList<WindowSummary> discovered = _registry.DiscoverNewAuthorizedWindowsForProcess(
                identity.Pid,
                identity.ContentPid,
                identity.ProcessStartTimeUtcTicks,
                preExistingProcessHwnds,
                _policy);
            if (discovered.Count > 0)
            {
                discoveredSpawnedWindows = discovered;
            }
        }

        OperationResult? workerResult = !string.IsNullOrWhiteSpace(callResult.Response.PayloadJson)
            ? FrameCodec.DeserializePayload(callResult.Response.PayloadJson, PhantomWinJsonContext.Default.OperationResult)
            : null;

        bool forceUnknownOutcome = (callResult.TimedOut && callResult.Response.Dispatched) || workerResult is null;
        if (forceUnknownOutcome)
        {
            int effectiveEpoch = callResult.WorkerEpoch > 0 ? callResult.WorkerEpoch : dispatchEpoch;
            if (callResult.TimedOut && !string.Equals(routeTier, ExecutionTiers.Tier3ChromiumCdp, StringComparison.Ordinal))
            {
                _snapshotCache.InvalidateOlderEpochs(effectiveEpoch + 1);
                if (invalidateFramesOnEpochTimeout)
                {
                    _frameCache.InvalidateOlderEpochs(effectiveEpoch + 1);
                }
            }

            if (!hasImmediateViolation && !guardFreezeDisabled)
            {
                _circuitBreaker.RecordWriteFailure(wref, callResult.Response.ErrorMessage);
            }

            ErrorCode hungReason = callResult.Response.Error != ErrorCode.None
                ? callResult.Response.Error
                : ErrorCode.ERR_TARGET_HUNG;
            string hungMsg = SanitizeMcpDiagnosticText(callResult.Response.ErrorMessage ?? "目标窗口超时未响应或 Worker 异常中断；状态未知，禁止自动重试。");

            OperationEnvelope hungEnvelope = new(
                OperationStatus.UnknownOutcome,
                hungReason,
                opId,
                wref,
                identity.Generation,
                effectiveEpoch);

            var hungResponse = new ActToolResponse(
                Envelope: hungEnvelope,
                Dispatched: true,
                Confirmed: false,
                Tier: routeTier,
                Guard: verdict,
                Postcondition: hungMsg,
                ConfirmToken: null,
                GuardEvents: SanitizeGuardEventsForMcp(immediateReportedEvents),
                Candidates: null,
                SpawnedWindows: discoveredSpawnedWindows);

            _ledger.Complete(opId, LedgerState.Unknown, hungEnvelope, dispatched: true, confirmed: false,
                immediateReportedEvents, _circuitBreaker.IsGlobalFrozen);
            StoreIdempotentResponse(reservedIdempotencyKey, opId, hungResponse, requestDigest);
            _auditLogger.Log("act", opId, wref.Value, parsedAction.ToString(), elementRef,
                SanitizeNonPasswordAuditParam(value), isSensitivePassword: hungReason == ErrorCode.ERR_SENSITIVE_TARGET,
                nameof(OperationStatus.UnknownOutcome), hungReason.ToString(), sw.Elapsed.TotalMilliseconds, SanitizeAuditDetail(hungMsg));

            setScopeTransferred(true);
            StartBackgroundTailObservation(opId, guardScope, wref, identity, preExistingProcessHwnds, admissionKey, immediateSeenSequences, immediateAlreadyRecordedIntrusion: hasImmediateViolation);
            return (CompactFormatter.ToToolResult(hungResponse), hungResponse);
        }

        OperationStatus finalStatus = workerResult!.Envelope.Status;
        ErrorCode finalReason = workerResult.Envelope.Reason;
        bool finalDispatched = workerResult.Dispatched;
        bool finalConfirmed = workerResult.Confirmed;
        string? postcondition = workerResult.Postcondition;
        IReadOnlyList<ObservedElement>? candidates = workerResult.Candidates;
        string finalTier = workerResult.Tier ?? routeTier;

        // 硬不变量：只要已真实派发给 Target 且未能确认成功，绝不允许标为 Failed，必须升级为 UnknownOutcome。
        if (finalDispatched && !finalConfirmed && finalStatus == OperationStatus.Failed)
        {
            finalStatus = OperationStatus.UnknownOutcome;
        }

        if (finalReason == ErrorCode.ERR_STALE_WINDOW)
        {
            _snapshotCache.Invalidate(wref);
            _frameCache.Invalidate(wref);
        }
        else if (finalReason == ErrorCode.ERR_FRAME_STALE || callResult.Response.LatestGeometryVersion > 0)
        {
            int failEpoch = ResolveVisualWorkerEpoch(
                cachedFrameEpoch: overrideFrameEpoch,
                routeTier: routeTier,
                callWorkerEpoch: callResult.WorkerEpoch,
                fallbackEpoch: dispatchEpoch);
            _frameCache.InvalidateStaleOrUpdateMaxGeometryVersion(
                wref,
                identity.Generation,
                failEpoch,
                callResult.Response.LatestGeometryVersion);
        }

        if (!hasImmediateViolation && !guardFreezeDisabled)
        {
            if (finalStatus == OperationStatus.Ok)
            {
                _circuitBreaker.RecordWriteSuccess(wref);
            }
            else if (finalDispatched)
            {
                _circuitBreaker.RecordWriteFailure(wref, postcondition);
            }
        }

        OperationEnvelope finalEnvelope = new(
            finalStatus,
            finalReason,
            opId,
            wref,
            identity.Generation,
            callResult.WorkerEpoch);

        LedgerState finalLedgerState = finalStatus switch
        {
            OperationStatus.Ok => LedgerState.Confirmed,
            OperationStatus.UnknownOutcome => LedgerState.Unknown,
            _ => LedgerState.Failed
        };

        string? safePostcondition = postcondition is null ? null : SanitizeMcpDiagnosticText(postcondition);
        var responseDto = new ActToolResponse(
            Envelope: finalEnvelope,
            Dispatched: finalDispatched,
            Confirmed: finalConfirmed,
            Tier: finalTier,
            Guard: verdict,
            Postcondition: safePostcondition,
            ConfirmToken: null,
            GuardEvents: SanitizeGuardEventsForMcp(immediateReportedEvents),
            Candidates: candidates,
            SpawnedWindows: finalDispatched ? discoveredSpawnedWindows : null);

        _ledger.Complete(opId, finalLedgerState, finalEnvelope, finalDispatched, finalConfirmed,
            immediateReportedEvents, _circuitBreaker.IsGlobalFrozen);

        if (finalDispatched)
        {
            StoreIdempotentResponse(reservedIdempotencyKey, opId, responseDto, requestDigest);
        }
        else
        {
            ReleaseReservedKeyIfNeeded(reservedIdempotencyKey, opId, ref committedOrReleasedKey);
            setCommittedOrReleasedKey(committedOrReleasedKey);
        }

        bool isSensitiveOutcome = finalReason == ErrorCode.ERR_SENSITIVE_TARGET;
        _auditLogger.Log("act", opId, wref.Value, parsedAction.ToString(), elementRef,
            isSensitiveOutcome ? (value ?? "[SENSITIVE]") : SanitizeNonPasswordAuditParam(value),
            isSensitiveOutcome,
            finalStatus.ToString(),
            finalReason.ToString(),
            sw.Elapsed.TotalMilliseconds,
            isSensitiveOutcome ? "sensitive_target_blocked" : SanitizeAuditDetail(postcondition));

        setScopeTransferred(true);
        StartBackgroundTailObservation(opId, guardScope, wref, identity, preExistingProcessHwnds, admissionKey, immediateSeenSequences, immediateAlreadyRecordedIntrusion: hasImmediateViolation);
        return (CompactFormatter.ToToolResult(responseDto), responseDto);
    }

    private bool TryValidateCachedFrameForAct(
        WindowRef wref,
        WindowIdentity identity,
        string? normalizedFrameId,
        FramePx framePoint,
        out CachedObservedFrame? cachedFrame,
        out ScreenPx resolvedScreenPoint,
        out ErrorCode error,
        out string detail,
        bool allowOccludedForDirect = false)
    {
        cachedFrame = null;
        resolvedScreenPoint = default;

        if (string.IsNullOrWhiteSpace(normalizedFrameId))
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = "坐标操作必须携带最近一次 observe(image/ocr) 返回的 frameId。";
            return false;
        }

        int currentWorkerEpoch = _supervisor.CurrentEpoch;
        if (currentWorkerEpoch <= 0)
        {
            _frameCache.Invalidate(wref);
            error = ErrorCode.ERR_FRAME_STALE;
            detail = "Worker 会话尚未建立或已重建，旧捕获帧已失效，请重新 observe(image/ocr)。";
            return false;
        }

        if (!_frameCache.TryGet(wref, normalizedFrameId, identity.Generation, currentWorkerEpoch, out cachedFrame, out FrameCacheMissReason missReason) ||
            cachedFrame is null)
        {
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"捕获帧 '{normalizedFrameId}' 不存在、已过期或因窗口/Worker/几何变化失效 ({missReason})，请重新 observe(image/ocr)。";
            return false;
        }

        if (cachedFrame.Trust != FrameTrust.Trusted && !(allowOccludedForDirect && cachedFrame.Trust == FrameTrust.UntrustedOccluded))
        {
            error = ErrorCode.ERR_UNSUPPORTED_BACKGROUND;
            detail = $"捕获帧 '{normalizedFrameId}' 可信度为 {cachedFrame.Trust}（非 Trusted），严禁用于后台坐标操作。";
            return false;
        }

        if (framePoint.X < 0 ||
            framePoint.Y < 0 ||
            cachedFrame.Geometry.ContentSize.Width <= 0 ||
            cachedFrame.Geometry.ContentSize.Height <= 0 ||
            framePoint.X >= cachedFrame.Geometry.ContentSize.Width ||
            framePoint.Y >= cachedFrame.Geometry.ContentSize.Height)
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            detail = $"帧坐标 ({framePoint.X},{framePoint.Y}) 超出捕获帧内容尺寸 {cachedFrame.Geometry.ContentSize}。";
            return false;
        }

        ScreenRect liveExtBounds = WindowIdentityResolver.GetExtendedFrameBounds(identity.Hwnd);
        ScreenPx liveClientOrigin = WindowIdentityResolver.GetClientOrigin(identity.Hwnd);
        DpiInfo liveDpi = WindowIdentityResolver.GetDpiInfo(identity.Hwnd);
        if (liveExtBounds != cachedFrame.Geometry.ExtFrameBounds ||
            liveClientOrigin != cachedFrame.Geometry.ClientOrigin ||
            liveDpi.MonitorDpi != cachedFrame.Geometry.MonitorDpi ||
            liveDpi.SystemDpi != cachedFrame.Geometry.SystemDpi ||
            liveDpi.Awareness != cachedFrame.Geometry.TargetAwareness)
        {
            _frameCache.Invalidate(wref);
            error = ErrorCode.ERR_FRAME_STALE;
            detail = $"目标窗口实时几何边界或 DPI 已变化 (cachedExt={cachedFrame.Geometry.ExtFrameBounds}, liveExt={liveExtBounds})，旧 frameId 已失效。";
            return false;
        }

        resolvedScreenPoint = CoordinateConverter.FrameToScreen(framePoint, cachedFrame.Geometry);
        error = ErrorCode.None;
        detail = string.Empty;
        return true;
    }

    private AdmissionState CheckEffectiveAdmissionState(
        AdmissionKey baseKey,
        string tierName,
        ActionKind parsedAction,
        bool isManagedBrowser,
        bool allowBackgroundClick = false)
    {
        if (!isManagedBrowser && _policy.IsPermissiveMode)
        {
            return AdmissionState.Admitted;
        }

        if (string.Equals(tierName, ExecutionTiers.Tier4DirectFallback, StringComparison.Ordinal) && !isManagedBrowser)
        {
            return _policy.IsFocusFallbackAllowed ? AdmissionState.Admitted : AdmissionState.Rejected;
        }

        if (string.Equals(tierName, ExecutionTiers.Tier3ChromiumCdp, StringComparison.Ordinal) && isManagedBrowser)
        {
            return _admissions.LearnedStore.IsLearnedUnsafe(baseKey)
                ? AdmissionState.Rejected
                : AdmissionState.Admitted;
        }

        if (string.Equals(tierName, ExecutionTiers.Tier2Win32Msg, StringComparison.Ordinal))
        {
            if (_admissions.LearnedStore.IsLearnedUnsafe(baseKey))
            {
                return AdmissionState.Rejected;
            }

            if (ActInputNormalizerAndRouter.IsExtendedMouseAction(parsedAction) && allowBackgroundClick && !isManagedBrowser)
            {
                AdmissionState matrixState = _admissions.Check(baseKey);
                return matrixState == AdmissionState.Rejected
                    ? AdmissionState.Rejected
                    : AdmissionState.Admitted;
            }

            AdmissionKey win32Key = parsedAction == ActionKind.Invoke
                ? baseKey with { Action = ActionKind.Click }
                : baseKey;
            return _admissions.Check(win32Key);
        }

        return _admissions.Check(baseKey);
    }

    private string ResolveLandingCoordinateLabel(
        WindowRef wref,
        WindowIdentity identity,
        int currentWorkerEpoch,
        CachedObservedFrame? cachedFrame,
        FramePx framePoint,
        ScreenPx screenPoint,
        string? explicitLabel,
        string? fallbackChildText = null)
    {
        // A-5：按最终落点综合反查快照元素标签、同帧 OCR/SoM 落点文本与 Win32 子控件文本，
        // 并与非偏移显式标签合并，防止纯坐标点击或偏移点击绕过高危关键词确认。
        var parts = new List<string>(4);
        void AddDistinct(string? candidate)
        {
            if (string.IsNullOrWhiteSpace(candidate))
            {
                return;
            }

            string trimmed = candidate.Trim();
            for (int i = 0; i < parts.Count; i++)
            {
                if (string.Equals(parts[i], trimmed, StringComparison.OrdinalIgnoreCase))
                {
                    return;
                }
            }

            parts.Add(trimmed);
        }

        AddDistinct(explicitLabel);
        AddDistinct(_snapshotCache.TryResolveLabelAtScreenPoint(wref, identity.Generation, currentWorkerEpoch, screenPoint));
        AddDistinct(ObservedFrameCache.TryResolveLabelAtFramePoint(cachedFrame, framePoint));
        if (!string.IsNullOrWhiteSpace(fallbackChildText))
        {
            AddDistinct(fallbackChildText);
        }
        else
        {
            WindowIdentityResolver.Win32ChildControlInfo? child =
                WindowIdentityResolver.FindDeepestVisibleSameProcessChildAtScreenPoint(identity.Hwnd, screenPoint);
            AddDistinct(child?.Text);
        }

        return parts.Count == 0 ? string.Empty : string.Join(" | ", parts);
    }
}
