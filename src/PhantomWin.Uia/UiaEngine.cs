using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

/// <summary>
/// 统一目标窗口的 UIA 线程原子调度与逃生路由抽象（由 <see cref="UiaEngine"/> 委托 <see cref="UiaOperationRouter"/> 保证单窗不分裂）。
/// </summary>
internal interface IUiaTargetExecutor
{
    Task<T> InvokeTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct = default);
}

/// <summary>
/// M1-04 UIA 自动化引擎门面：整合主/逃生线程路由、快照缓存、受控树遍历、
/// 实时指纹核验、纯 Pattern 执行、回读确认与等待条件轮询。
/// </summary>
public sealed partial class UiaEngine : IUiaEngine, IUiaTargetExecutor, IDisposable
{
    public const string TierName = ExecutionTiers.Tier1Short;
    internal const int BackgroundRefreshBudgetMs = 500;

    private readonly int _workerEpoch;
    private readonly UiaOperationRouter _router;
    private readonly SnapshotStore _snapshotStore;
    private readonly FingerprintVerifier _verifier;
    private readonly TreeReader _treeReader;
    private readonly PatternExecutor _patternExecutor;
    private readonly ReadbackConfirmer _readbackConfirmer;
    private readonly Waiter _waiter;

    public UiaEngine(int workerEpoch = 1, int initialSequenceBase = 0)
    {
        _workerEpoch = workerEpoch > 0 ? workerEpoch : 1;
        _router = new UiaOperationRouter();
        _snapshotStore = new SnapshotStore(_workerEpoch, initialSequenceBase);
        _verifier = new FingerprintVerifier(_snapshotStore);
        _treeReader = new TreeReader(_snapshotStore, _verifier);
        _patternExecutor = new PatternExecutor();
        _readbackConfirmer = new ReadbackConfirmer();
        _waiter = new Waiter((IUiaTargetExecutor)this, _treeReader, _snapshotStore);
        _router.RegisterShutdownCallback(uia => _treeReader.ClearEventCacheOnUiaThread(uia));
    }

    public SnapshotStore Snapshots => _snapshotStore;

    internal long EventCacheFastPathHitCount => _treeReader.EventCacheFastPathHitCount;

    internal long FullWalkCount => _treeReader.FullWalkCount;

    internal long EscapeRouteCount => _router.EscapeRouteCount;

    internal int ActivePrimaryOpsForTest => _router.ActivePrimaryOps;

    internal int ActiveEscapeOpsForTest => _router.ActiveEscapeOps;

    internal Action<WindowIdentity, CancellationToken>? BeforeTreeNodeDequeueForTest
    {
        get => _treeReader.BeforeNodeDequeueForTest;
        set => _treeReader.BeforeNodeDequeueForTest = value;
    }

    internal Action<WindowIdentity, CancellationToken>? BeforeEventCacheCommitForTest
    {
        get => _treeReader.BeforeEventCacheCommitForTest;
        set => _treeReader.BeforeEventCacheCommitForTest = value;
    }

    internal Action<string, int>? BeforeWaiterElementEvaluateForTest
    {
        get => _waiter.BeforeElementEvaluateForTest;
        set => _waiter.BeforeElementEvaluateForTest = value;
    }

    internal bool HasEscapeThreadForTest => _router.HasEscapeThread;

    internal bool EscapeThreadIsAliveForTest => _router.EscapeThreadIsAlive;

    internal Func<UiaThread>? EscapeThreadFactoryForTest
    {
        get => _router.EscapeThreadFactoryForTest;
        set => _router.EscapeThreadFactoryForTest = value;
    }

    internal bool TryGetEventCacheStateForTest(
        WindowIdentity target,
        out bool hasEntry,
        out bool hasBaseline,
        out long capturedVersion,
        out long liveVersion) =>
        _treeReader.TryGetEventCacheStateForTest(target, out hasEntry, out hasBaseline, out capturedVersion, out liveVersion);

    internal bool IsWindowIncrementalOnlyForTest(WindowIdentity target) =>
        _treeReader.IsWindowIncrementalOnly(target);

    internal bool TryGetCacheTimestampsForTest(WindowIdentity target, out long cachedAtTicks, out long lastAccessTicks) =>
        _treeReader.TryGetCacheTimestampsForTest(target, out cachedAtTicks, out lastAccessTicks);

    internal void BackdateEventCacheLastAccessForTest(WindowIdentity target, double secondsAgo) =>
        _treeReader.BackdateEventCacheLastAccessForTest(target, secondsAgo);

    internal Task<(uint ConnectionTimeout, uint TransactionTimeout)> GetForegroundUiaTimeoutsForTestAsync() =>
        _router.InvokePrimaryDirectAsync(uia => (uia.ConnectionTimeout, uia.TransactionTimeout));

    /// <summary>
    /// 检测当前桌面 UIA 焦点控件是否为密码框（IsPassword=true），用于直达键盘注入前无条件阻断。
    /// 遵循 A-4 fail-closed 原则：引擎已释放、探针超时或 UIA 读取异常无法确认安全时一律返回 <c>true</c>（阻断注入）。
    /// </summary>
    public bool IsFocusedElementPassword(int timeoutMs = 150)
    {
        if (_router.IsDisposed)
        {
            return true;
        }

        try
        {
            Task<bool> task = _router.InvokePasswordProbeAsync(uia =>
            {
                IUIAutomationElement? focused = uia.GetFocusedElement();
                if (focused is null)
                {
                    return false;
                }

                try
                {
                    return focused.CurrentIsPassword != 0;
                }
                finally
                {
                    UiaInteropHelpers.ReleaseComReference(focused);
                }
            });
            return !task.Wait(Math.Clamp(timeoutMs, 20, 1000)) || task.Result;
        }
        catch
        {
            return true;
        }
    }

    public Task<ElementSnapshotSummary> ObserveTreeAsync(
        WindowIdentity target,
        string? query,
        ElementRef? scopeElement,
        int maxNodes,
        int maxDepth,
        CancellationToken ct)
    {
        return ObserveTreeAsync(
            target,
            query,
            scopeElement,
            sinceSnapshotId: null,
            maxNodes,
            maxDepth,
            windowRef: null,
            ct);
    }

    public async Task<ElementSnapshotSummary> ObserveTreeAsync(
        WindowIdentity target,
        string? query,
        ElementRef? scopeElement,
        string? sinceSnapshotId,
        int maxNodes,
        int maxDepth,
        WindowRef? windowRef = null,
        CancellationToken ct = default)
    {
        TreeReadOutcome outcome = await ObserveTreeDetailedAsync(
            target,
            query,
            scopeElement,
            sinceSnapshotId,
            maxNodes,
            maxDepth,
            windowRef,
            ct).ConfigureAwait(false);
        return outcome.Summary;
    }

    public async Task<TreeReadOutcome> ObserveTreeDetailedAsync(
        WindowIdentity target,
        string? query,
        ElementRef? scopeElement,
        string? sinceSnapshotId,
        int maxNodes,
        int maxDepth,
        WindowRef? windowRef = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(target);

        WindowRef effectiveRef = windowRef ?? new WindowRef($"w_gen_{target.Generation}");
        return await _router.InvokeForegroundForTargetAsync(
            target,
            (uia, res, bypassEventCache) => _treeReader.ReadTree(
                uia,
                target,
                effectiveRef,
                _workerEpoch,
                query,
                scopeElement,
                sinceSnapshotId,
                maxNodes,
                maxDepth,
                persistSnapshot: true,
                sharedResources: res,
                ct: ct,
                bypassEventCache: bypassEventCache),
            ct).ConfigureAwait(false);
    }

    public Task<OperationResult> ExecuteAsync(
        string operationId,
        WindowRef windowRef,
        WindowIdentity target,
        int workerEpoch,
        ElementRef elementRef,
        ActionKind action,
        string? textValue,
        bool? desiredToggle,
        double? scrollH,
        double? scrollV,
        CancellationToken ct)
    {
        return ExecuteAsync(
            operationId,
            windowRef,
            target,
            workerEpoch,
            elementRef,
            action,
            textValue,
            desiredToggle,
            scrollH,
            scrollV,
            expectCondition: null,
            ct);
    }

    public async Task<OperationResult> ExecuteAsync(
        string operationId,
        WindowRef windowRef,
        WindowIdentity target,
        int workerEpoch,
        ElementRef elementRef,
        ActionKind action,
        string? textValue,
        bool? desiredToggle,
        double? scrollH,
        double? scrollV,
        string? expectCondition,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(target);

        int effectiveEpoch = workerEpoch > 0 ? workerEpoch : _workerEpoch;
        WindowRef? envelopeWindowRef = string.IsNullOrWhiteSpace(windowRef.Value) ? null : windowRef;

        // 1. 原子选择主线程/逃生线程并执行指纹重绑定与纯 Pattern 调用
        ActionDispatchStageResult stage1;
        try
        {
            stage1 = await _router.InvokeForegroundForTargetAsync(target, (uia, res, _) =>
            {
                VerifiedTargetResult verified = _verifier.VerifyAndBind(
                    uia,
                    target,
                    elementRef,
                    requireEnabled: true,
                    sharedResources: res,
                    tryGetCleanLiveElement: _treeReader.TryGetCleanLiveElement);
                try
                {
                    if (!verified.IsSuccess || verified.Element is null)
                    {
                        return new ActionDispatchStageResult(
                            Verified: false,
                            Execution: new PatternExecutionOutcome(false, false, verified.Error, verified.Detail ?? "元素指纹核验失败。"),
                            Candidates: verified.Candidates);
                    }

                    PatternExecutionOutcome exec;
                    try
                    {
                        exec = _patternExecutor.Execute(
                            verified.Element,
                            action,
                            textValue,
                            desiredToggle,
                            scrollH,
                            scrollV);
                    }
                    catch
                    {
                        _treeReader.InvalidateWindowCache(target);
                        throw;
                    }

                    // 无论 SetText 还是 Invoke/Toggle，全部已派发写动作均同步失效目标窗口缓存，杜绝新旧节点混杂快照。
                    if (exec.Dispatched)
                    {
                        _treeReader.InvalidateWindowCache(target);
                    }

                    // 同跳即时回读优化：动作成功派发后，在当前 MTA 线程直接刷新已绑定的活控件做一次零扫描回读确认；
                    // 仅当目标异步延迟尚未收敛、漂移或被卸载时，才进入阶段 2 的微轮询重绑定兜底。
                    ReadbackOutcome? immediateReadback = null;
                    if (exec.Success && !_verifier.HasTestOverrides && verified.NodeRecord is { } nodeRec)
                    {
                        IUIAutomationElement? refreshed = null;
                        try
                        {
                            refreshed = verified.Element.BuildUpdatedCache(res.VerifyElementCache);
                            if (refreshed is not null)
                            {
                                if (FingerprintVerifier.TryVerifyRefreshedElementForReadback(
                                        nodeRec,
                                        refreshed,
                                        allowEmptySnapshotNameGrowth: true,
                                        out ErrorCode rbErr,
                                        out string rbReason))
                                {
                                    immediateReadback = ReadbackConfirmer.VerifyLiveElementOnSta(
                                        uia,
                                        refreshed,
                                        verified.RootElement,
                                        action,
                                        exec,
                                        textValue,
                                        desiredToggle,
                                        expectCondition);
                                }
                                else if (ReadbackConfirmer.IsTerminalReadbackError(rbErr))
                                {
                                    immediateReadback = new ReadbackOutcome(false, rbErr, rbReason);
                                }
                            }
                        }
                        catch (COMException)
                        {
                            immediateReadback = null;
                        }
                        finally
                        {
                            UiaInteropHelpers.ReleaseComReference(refreshed);
                        }
                    }

                    return new ActionDispatchStageResult(
                        Verified: true,
                        Execution: exec,
                        Candidates: null,
                        TargetRuntimeId: verified.NodeRecord?.RuntimeId,
                        ImmediateReadback: immediateReadback);
                }
                finally
                {
                    UiaInteropHelpers.ReleaseComReference(verified.Element);
                    UiaInteropHelpers.ReleaseComReference(verified.RootElement);
                }
            }, ct).ConfigureAwait(false);
        }
        catch
        {
            _treeReader.InvalidateWindowCache(target);
            throw;
        }

        if (!stage1.Verified)
        {
            return BuildResult(
                OperationStatus.Rejected,
                stage1.Execution.Error,
                operationId,
                envelopeWindowRef,
                target.Generation,
                effectiveEpoch,
                dispatched: false,
                confirmed: false,
                postcondition: stage1.Execution.Detail,
                candidates: stage1.Candidates);
        }

        if (!stage1.Execution.Success)
        {
            OperationStatus status = stage1.Execution.Dispatched
                ? OperationStatus.UnknownOutcome
                : OperationStatus.Rejected;

            return BuildResult(
                status,
                stage1.Execution.Error,
                operationId,
                envelopeWindowRef,
                target.Generation,
                effectiveEpoch,
                dispatched: stage1.Execution.Dispatched,
                confirmed: false,
                postcondition: stage1.Execution.Detail);
        }

        // 2. 优先采用阶段 1 同跳即时回读确认结果；仅未立即收敛时再进入阶段 2 微轮询重绑定校验
        ReadbackOutcome readback;
        if (stage1.ImmediateReadback is { } imm &&
            (imm.Confirmed || ReadbackConfirmer.IsTerminalReadbackError(imm.Error)))
        {
            readback = imm;
        }
        else
        {
            try
            {
                readback = await _readbackConfirmer.ConfirmAsync(
                    this,
                    target,
                    (uia, res) =>
                    {
                        VerifiedTargetResult rebind = _verifier.VerifyAndBind(
                            uia,
                            target,
                            elementRef,
                            requireEnabled: false,
                            sharedResources: res,
                            allowEmptySnapshotNameGrowth: true);
                        UiaInteropHelpers.ReleaseComReference(rebind.RootElement);
                        return (rebind.Element, rebind.IsSuccess ? ErrorCode.None : rebind.Error);
                    },
                    uia => UiaInteropHelpers.TryGetAliveRootElement(uia, target),
                    action,
                    stage1.Execution,
                    textValue,
                    desiredToggle,
                    expectCondition,
                    ct).ConfigureAwait(false);
            }
            catch
            {
                _treeReader.InvalidateWindowCache(target);
                throw;
            }
        }

        if (!readback.Confirmed)
        {
            _treeReader.InvalidateWindowCache(target);
            return BuildResult(
                OperationStatus.UnknownOutcome,
                readback.Error == ErrorCode.None ? ErrorCode.ERR_POSTCONDITION_FAILED : readback.Error,
                operationId,
                envelopeWindowRef,
                target.Generation,
                effectiveEpoch,
                dispatched: true,
                confirmed: false,
                postcondition: readback.Detail);
        }

        return BuildResult(
            OperationStatus.Ok,
            ErrorCode.None,
            operationId,
            envelopeWindowRef,
            target.Generation,
            effectiveEpoch,
            dispatched: true,
            confirmed: true,
            postcondition: readback.Detail);
    }

    public Task<WaitForResult> WaitForAsync(
        WindowIdentity target,
        WaitConditionKind condition,
        string? queryOrProperty,
        string? expectedValue,
        int timeoutMs,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        return _waiter.WaitForAsync(
            target,
            new WindowRef($"w_gen_{target.Generation}"),
            _workerEpoch,
            condition,
            queryOrProperty,
            expectedValue,
            timeoutMs,
            ct);
    }

    public void InvalidateWindow(WindowIdentity target)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        _snapshotStore.InvalidateWindow(target);
        _treeReader.InvalidateWindowCache(target);
    }

    public Task RefreshSubscribedCacheAsync(WindowIdentity target, CancellationToken ct = default) =>
        RefreshSubscribedCacheAsync(target, allowRetry: true, ct);

    public Task RefreshSubscribedCacheAsync(WindowIdentity target, bool allowRetry, CancellationToken ct = default) =>
        _router.RefreshSubscribedCacheAsync(
            target,
            allowRetry,
            _treeReader,
            _workerEpoch,
            BackgroundRefreshBudgetMs,
            ct);

    Task<T> IUiaTargetExecutor.InvokeTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(work);
        return _router.InvokeForegroundForTargetAsync(target, work, ct);
    }

    public void Dispose() => _router.Dispose();

    /// <summary>
    /// 按已观测的 <see cref="ElementRef"/> 在 UIA 线程核验元素指纹与状态并读取其原生 Win32 控件 HWND（供 Tier2-Win32Msg 使用）。
    /// </summary>
    public async Task<NativeControlResolveOutcome> ResolveNativeControlTargetAsync(
        WindowIdentity target,
        ElementRef elementRef,
        bool requireEnabled,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(target);

        return await _router.InvokeForegroundForTargetAsync(target, (uia, res, _) =>
        {
            VerifiedTargetResult verified = _verifier.VerifyAndBind(
                uia,
                target,
                elementRef,
                requireEnabled: requireEnabled,
                sharedResources: res,
                tryGetCleanLiveElement: _treeReader.TryGetCleanLiveElement);
            try
            {
                if (!verified.IsSuccess || verified.Element is null)
                {
                    return new NativeControlResolveOutcome(
                        Success: false,
                        Error: verified.Error,
                        Detail: verified.Detail ?? "元素指纹核验失败。",
                        NativeHwnd: 0,
                        ControlType: verified.NodeRecord?.Fingerprint.ControlType ?? "Unknown",
                        Name: verified.NodeRecord?.Fingerprint.Name ?? string.Empty,
                        IsPassword: verified.NodeRecord?.IsPassword ?? false,
                        Bounds: verified.NodeRecord?.Fingerprint.Bounds ?? default,
                        Candidates: verified.Candidates);
                }

                long nativeHwnd = verified.NodeRecord?.NativeWindowHandle is > 0 and long cachedNative &&
                                  cachedNative != target.Hwnd &&
                                  WindowIdentityResolver.IsWindowValid(cachedNative)
                    ? cachedNative
                    : 0;
                if (nativeHwnd == 0)
                {
                    try
                    {
                        nativeHwnd = verified.Element.CurrentNativeWindowHandle;
                    }
                    catch
                    {
                        nativeHwnd = 0;
                    }
                }

                ScreenRect bounds = verified.NodeRecord?.Fingerprint.Bounds ?? default;
                if (nativeHwnd == 0 && !bounds.IsEmpty)
                {
                    var center = new ScreenPx(
                        (bounds.Left + bounds.Right) / 2,
                        (bounds.Top + bounds.Bottom) / 2);
                    var child = WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(
                        target.Hwnd,
                        center);
                    if (child is not null)
                    {
                        nativeHwnd = child.Hwnd;
                    }
                }

                if (nativeHwnd == 0)
                {
                    return new NativeControlResolveOutcome(
                        Success: false,
                        Error: ErrorCode.ERR_UNSUPPORTED_BACKGROUND,
                        Detail: $"元素 {elementRef} 没有关联的原生 Win32 子控件句柄（NativeWindowHandle=0）。",
                        NativeHwnd: 0,
                        ControlType: verified.NodeRecord?.Fingerprint.ControlType ?? "Unknown",
                        Name: verified.NodeRecord?.Fingerprint.Name ?? string.Empty,
                        IsPassword: verified.NodeRecord?.IsPassword ?? false,
                        Bounds: bounds);
                }

                return new NativeControlResolveOutcome(
                    Success: true,
                    Error: ErrorCode.None,
                    Detail: "已解析原生 Win32 控件句柄。",
                    NativeHwnd: nativeHwnd,
                    ControlType: verified.NodeRecord?.Fingerprint.ControlType ?? "Unknown",
                    Name: verified.NodeRecord?.Fingerprint.Name ?? string.Empty,
                    IsPassword: verified.NodeRecord?.IsPassword ?? false,
                    Bounds: bounds);
            }
            finally
            {
                UiaInteropHelpers.ReleaseComReference(verified.Element);
                UiaInteropHelpers.ReleaseComReference(verified.RootElement);
            }
        }, ct).ConfigureAwait(false);
    }

    private static OperationResult BuildResult(
        OperationStatus status,
        ErrorCode reason,
        string operationId,
        WindowRef? windowRef,
        long generation,
        int workerEpoch,
        bool dispatched,
        bool confirmed,
        string? postcondition,
        IReadOnlyList<ObservedElement>? candidates = null)
    {
        var envelope = new OperationEnvelope(
            Status: status,
            Reason: reason,
            OperationId: operationId,
            WindowRef: windowRef,
            Generation: generation,
            WorkerEpoch: workerEpoch);

        // Worker 内部基础结果默认设为 Unobserved，由 Host 结合 GuardMonitor 合并填充最终裁决。
        return new OperationResult(
            Envelope: envelope,
            Dispatched: dispatched,
            Confirmed: confirmed,
            Tier: TierName,
            Guard: GuardVerdict.Unobserved,
            Postcondition: postcondition,
            Candidates: candidates);
    }

    public sealed record NativeControlResolveOutcome(
        bool Success,
        ErrorCode Error,
        string Detail,
        long NativeHwnd,
        string ControlType,
        string Name,
        bool IsPassword,
        ScreenRect Bounds,
        IReadOnlyList<ObservedElement>? Candidates = null);

    private sealed record ActionDispatchStageResult(
        bool Verified,
        PatternExecutionOutcome Execution,
        IReadOnlyList<ObservedElement>? Candidates,
        int[]? TargetRuntimeId = null,
        ReadbackOutcome? ImmediateReadback = null);
}
