using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Uia;

/// <summary>
/// 统一目标窗口的 UIA 线程原子调度与逃生路由抽象（由 <see cref="UiaEngine"/> 持有并发状态并保证单窗不分裂）。
/// </summary>
internal interface IUiaTargetExecutor
{
    Task<T> InvokeTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct = default);
}

/// <summary>
/// M1-04 UIA 自动化引擎门面：整合专用 MTA 线程、快照缓存、受控树遍历、
/// 实时指纹核验、纯 Pattern 执行、回读确认与等待条件轮询。
/// </summary>
public sealed class UiaEngine : IUiaEngine, IUiaTargetExecutor, IDisposable
{
    public const string TierName = ExecutionTiers.Tier1Short;
    internal const int BackgroundRefreshBudgetMs = 500;

    private readonly int _workerEpoch;
    private readonly UiaThread _uiaThread;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _routeLock = new();
    private readonly Dictionary<(long Hwnd, long Generation), int> _primaryWindowOps = new();
    private readonly Dictionary<(long Hwnd, long Generation), int> _escapeWindowOps = new();
    private readonly SnapshotStore _snapshotStore;
    private readonly FingerprintVerifier _verifier;
    private readonly TreeReader _treeReader;
    private readonly PatternExecutor _patternExecutor;
    private readonly ReadbackConfirmer _readbackConfirmer;
    private readonly Waiter _waiter;
    private UiaThread? _escapeThread;
    private Thread? _escapeThreadWorkerForTest;
    private long _nextRouteTokenId;
    private long _escapeRouteCount;
    private (long Hwnd, long Generation, long TokenId)? _pendingPrimaryBg;
    private (long Hwnd, long Generation, long TokenId)? _executingPrimaryBg;
    private (long Hwnd, long Generation, long TokenId, long StartTicks)? _executingPrimaryFg;
    private volatile bool _disposed;

    public UiaEngine(int workerEpoch = 1, int initialSequenceBase = 0)
    {
        _workerEpoch = workerEpoch > 0 ? workerEpoch : 1;
        _uiaThread = new UiaThread();
        _snapshotStore = new SnapshotStore(_workerEpoch, initialSequenceBase);
        _verifier = new FingerprintVerifier(_snapshotStore);
        _treeReader = new TreeReader(_snapshotStore, _verifier);
        _patternExecutor = new PatternExecutor();
        _readbackConfirmer = new ReadbackConfirmer();
        _waiter = new Waiter((IUiaTargetExecutor)this, _treeReader, _snapshotStore);
        _uiaThread.RegisterShutdownCallback(uia => _treeReader.ClearEventCacheOnUiaThread(uia));
    }

    public SnapshotStore Snapshots => _snapshotStore;

    internal long EventCacheFastPathHitCount => _treeReader.EventCacheFastPathHitCount;

    internal long FullWalkCount => _treeReader.FullWalkCount;

    internal long EscapeRouteCount => Interlocked.Read(ref _escapeRouteCount);

    internal int ActivePrimaryOpsForTest
    {
        get
        {
            lock (_routeLock)
            {
                int total = 0;
                foreach (int count in _primaryWindowOps.Values)
                {
                    total += count;
                }

                return total + (_pendingPrimaryBg is not null ? 1 : 0) + (_executingPrimaryBg is not null ? 1 : 0);
            }
        }
    }

    internal int ActiveEscapeOpsForTest
    {
        get
        {
            lock (_routeLock)
            {
                int total = 0;
                foreach (int count in _escapeWindowOps.Values)
                {
                    total += count;
                }

                return total;
            }
        }
    }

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

    internal bool HasEscapeThreadForTest
    {
        get
        {
            lock (_routeLock)
            {
                return _escapeThread is not null;
            }
        }
    }

    internal bool EscapeThreadIsAliveForTest => Volatile.Read(ref _escapeThreadWorkerForTest)?.IsAlive ?? false;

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
        _uiaThread.InvokeAsync(uia => (uia.ConnectionTimeout, uia.TransactionTimeout));

    /// <summary>
    /// 检测当前桌面 UIA 焦点控件是否为密码框（IsPassword=true），用于直达键盘注入前无条件阻断。
    /// </summary>
    public bool IsFocusedElementPassword(int timeoutMs = 150)
    {
        if (_disposed)
        {
            return false;
        }

        try
        {
            Task<bool> task = _uiaThread.InvokeAsync(uia =>
            {
                try
                {
                    IUIAutomationElement? focused = uia.GetFocusedElement();
                    if (focused is null)
                    {
                        return false;
                    }

                    return focused.CurrentIsPassword != 0;
                }
                catch
                {
                    return false;
                }
            });
            return task.Wait(Math.Clamp(timeoutMs, 20, 1000)) && task.Result;
        }
        catch
        {
            return false;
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);

        WindowRef effectiveRef = windowRef ?? new WindowRef($"w_gen_{target.Generation}");
        return await InvokeForegroundForTargetAsync(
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
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);

        int effectiveEpoch = workerEpoch > 0 ? workerEpoch : _workerEpoch;
        WindowRef? envelopeWindowRef = string.IsNullOrWhiteSpace(windowRef.Value) ? null : windowRef;

        // 1. 原子选择主线程/逃生线程并执行指纹重绑定与纯 Pattern 调用
        ActionDispatchStageResult stage1;
        try
        {
            stage1 = await InvokeForegroundForTargetAsync(target, (uia, res, _) =>
            {
                VerifiedTargetResult verified = _verifier.VerifyAndBind(
                    uia,
                    target,
                    elementRef,
                    requireEnabled: true,
                    sharedResources: res);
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

                    return new ActionDispatchStageResult(
                        Verified: true,
                        Execution: exec,
                        Candidates: null,
                        TargetRuntimeId: verified.NodeRecord?.RuntimeId);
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

        // 2. 经由同一原子调度器执行只读微轮询回读校验（完整 RuntimeId 歧义检测 + 不误放行歧义 Invoke）
        ReadbackOutcome readback;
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
        ObjectDisposedException.ThrowIf(_disposed, this);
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

    /// <summary>
    /// 专用 UIA MTA 线程上的点位探测详细结果类型。
    /// </summary>
    public enum UiaPointHitKind
    {
        Empty = 0,
        SnapshotElement = 1,
        OutOfSnapshot = 2,
        CrossWindowOrProcess = 3,
        Ambiguous = 4,
        UnboundElement = 5,
        ProbeFailed = 6
    }

    public readonly record struct UiaPointProbeDetail(
        UiaPointHitKind Kind,
        ObservedElement? Element,
        string? Diagnostic = null);

    /// <summary>
    /// 在专用 UIA MTA 线程上根据物理屏幕坐标执行只读 ElementFromPoint 探测，
    /// 严格校验进程与窗口归属，并仅在唯一命中当前快照节点时返回绑定的控件引用（绝不泄出占位 s1:e1）。
    /// </summary>
    public async Task<ObservedElement?> ElementFromPointAsync(
        WindowIdentity target,
        ScreenPx screenPoint,
        IReadOnlyList<ObservedElement>? snapshotElements = null,
        CancellationToken ct = default)
    {
        UiaPointProbeDetail detail = await ProbePointDetailedAsync(
            target,
            screenPoint,
            snapshotElements,
            ct).ConfigureAwait(false);

        return detail.Kind is UiaPointHitKind.SnapshotElement or UiaPointHitKind.UnboundElement
            ? detail.Element
            : null;
    }

    internal Func<ScreenPx, string?>? SimulatePointProbeFailureForTest { get; set; }

    internal Func<IUIAutomationElement, bool, IUIAutomationElement>? WrapPointElementForTest { get; set; }

    internal void SetWrapPointElementObjectForTest(Func<object, bool, object>? wrapper) =>
        WrapPointElementForTest = wrapper is null
            ? null
            : (el, isAncestor) => (IUIAutomationElement)wrapper(el, isAncestor);

    internal async Task<UiaPointProbeDetail> ProbePointDetailedRawForTestAsync(
        WindowIdentity target,
        ScreenPx screenPoint,
        IReadOnlyList<ObservedElement>? snapshotElements,
        Func<ScreenPx, string?>? injectedFailure = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);

        return await InvokeForegroundForTargetAsync(
            target,
            (uia, res, _) => ProbeElementFromPointDetailed(
                uia,
                res,
                target,
                screenPoint,
                snapshotElements,
                injectedFailure ?? SimulatePointProbeFailureForTest,
                WrapPointElementForTest),
            ct).ConfigureAwait(false);
    }

    public async Task<UiaPointProbeDetail> ProbePointDetailedAsync(
        WindowIdentity target,
        ScreenPx screenPoint,
        IReadOnlyList<ObservedElement>? snapshotElements = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);

        return await InvokeForegroundForTargetAsync(
            target,
            (uia, res, _) => ProbeElementFromPointDetailed(
                uia,
                res,
                target,
                screenPoint,
                snapshotElements,
                SimulatePointProbeFailureForTest,
                WrapPointElementForTest),
            ct).ConfigureAwait(false);
    }

    private static unsafe UiaPointProbeDetail ProbeElementFromPointDetailed(
        IUIAutomation2 uia,
        UiaCachedResources res,
        WindowIdentity target,
        ScreenPx screenPoint,
        IReadOnlyList<ObservedElement>? snapshotElements,
        Func<ScreenPx, string?>? simulatePointProbeFailure = null,
        Func<IUIAutomationElement, bool, IUIAutomationElement>? wrapPointElementForTest = null)
    {
        if (!UiaInteropHelpers.IsTargetWindowAlive(target))
        {
            return new UiaPointProbeDetail(UiaPointHitKind.ProbeFailed, null, "目标窗口已失活或句柄归属变更。");
        }

        IUIAutomationCacheRequest? pointCache = null;
        var comRefs = new List<object>(8);

        try
        {
            if (simulatePointProbeFailure is not null)
            {
                string? injectedFailureMode = simulatePointProbeFailure(screenPoint);
                if (string.Equals(injectedFailureMode, "ComException", StringComparison.Ordinal))
                {
                    throw new COMException("Simulated ElementFromPointBuildCache COM failure.", unchecked((int)0x80070005));
                }
            }

            pointCache = TreeReader.CreateStandardCacheRequest(uia);
            pointCache.AddProperty(UIA_PROPERTY_ID.UIA_ProcessIdPropertyId);
            pointCache.AddProperty(UIA_PROPERTY_ID.UIA_NativeWindowHandlePropertyId);

            var pt = new Point(screenPoint.X, screenPoint.Y);
            IUIAutomationElement? hit;
            try
            {
                hit = uia.ElementFromPointBuildCache(pt, pointCache);
            }
            catch (COMException ex)
            {
                return new UiaPointProbeDetail(
                    UiaPointHitKind.ProbeFailed,
                    null,
                    $"ElementFromPointBuildCache 异常 (0x{ex.HResult:X8}): {ex.Message}");
            }

            if (hit is null)
            {
                return new UiaPointProbeDetail(UiaPointHitKind.Empty, null);
            }

            comRefs.Add(hit);

            int hitPid = TryGetCachedProcessId(hit);
            if (hitPid <= 0 ||
                (hitPid != target.Pid && (target.ContentPid <= 0 || hitPid != target.ContentPid)))
            {
                return new UiaPointProbeDetail(
                    UiaPointHitKind.CrossWindowOrProcess,
                    null,
                    $"点位 {screenPoint} 命中外部进程 PID={hitPid}。");
            }

            if (!BelongsToTargetWindow(hit, res.ControlViewWalker, pointCache, target, comRefs))
            {
                return new UiaPointProbeDetail(
                    UiaPointHitKind.CrossWindowOrProcess,
                    null,
                    $"点位 {screenPoint} 命中同进程其它窗口（非目标窗口）。");
            }

            IUIAutomationElement extractTarget = wrapPointElementForTest is not null
                ? wrapPointElementForTest(hit, false)
                : hit;
            TreeReader.CapturedNode? extracted = simulatePointProbeFailure is not null &&
                string.Equals(simulatePointProbeFailure(screenPoint), "ExtractNull", StringComparison.Ordinal)
                ? null
                : TreeReader.ExtractCachedNode(
                    extractTarget,
                    target.Generation,
                    [],
                    siblingIndex: 0,
                    includeValuePreview: true,
                    requireRuntimeIdReadSuccess: true);
            if (extracted is null)
            {
                return new UiaPointProbeDetail(
                    UiaPointHitKind.ProbeFailed,
                    null,
                    $"点位 {screenPoint} 命中目标窗口控件但提取缓存属性或 RuntimeId 失败。");
            }

            // 严禁把 ExtractCachedNode 的内部占位 Ref(1,1) 当作真实快照引用流出。
            ObservedElement candidate = extracted.Observed with { Ref = default };
            if (!candidate.IsPassword &&
                candidate.SupportedActions.Count == 0 &&
                candidate.Fingerprint.ControlType is "Text" or "Image")
            {
                ObservedElement? host = TryResolveAtomicInteractiveAncestor(
                    hit,
                    res.ControlViewWalker,
                    pointCache,
                    target,
                    screenPoint,
                    comRefs,
                    out bool ancestorProbeFailed,
                    wrapPointElementForTest);
                if (ancestorProbeFailed)
                {
                    return new UiaPointProbeDetail(
                        UiaPointHitKind.ProbeFailed,
                        null,
                        $"点位 {screenPoint} 命中装饰子节点，但读取宿主交互控件属性或 RuntimeId 失败。");
                }

                if (host is not null)
                {
                    candidate = host with { Ref = default };
                }
            }

            UiaSnapshotMatchOutcome outcome = MatchSnapshotElementStrict(candidate, snapshotElements);
            return outcome.Kind switch
            {
                UiaSnapshotMatchKind.UniqueMatch => new UiaPointProbeDetail(UiaPointHitKind.SnapshotElement, outcome.Element),
                UiaSnapshotMatchKind.Ambiguous => new UiaPointProbeDetail(UiaPointHitKind.Ambiguous, candidate, "快照存在多个同身份/同结构歧义节点。"),
                UiaSnapshotMatchKind.NotInSnapshot => new UiaPointProbeDetail(UiaPointHitKind.OutOfSnapshot, candidate, "点位命中的实时控件未被当前快照收录或结构字段不匹配。"),
                _ => new UiaPointProbeDetail(UiaPointHitKind.UnboundElement, outcome.Element)
            };
        }
        catch (COMException ex)
        {
            return new UiaPointProbeDetail(
                UiaPointHitKind.ProbeFailed,
                null,
                $"点位 UIA 读取异常 (0x{ex.HResult:X8}): {ex.Message}");
        }
        finally
        {
            UiaInteropHelpers.ReleaseAllComReferences(comRefs);
            UiaInteropHelpers.ReleaseComReference(pointCache);
        }
    }

    private static bool BelongsToTargetWindow(
        IUIAutomationElement hit,
        IUIAutomationTreeWalker walker,
        IUIAutomationCacheRequest pointCache,
        WindowIdentity target,
        List<object> comRefs)
    {
        long firstHwnd = TryGetCachedNativeWindowHandle(hit);
        if (firstHwnd != 0)
        {
            return IsMatchingWindowHwnd(firstHwnd, target);
        }

        IUIAutomationElement current = hit;
        for (int depth = 0; depth < 24; depth++)
        {
            IUIAutomationElement? parent;
            try
            {
                parent = walker.GetParentElementBuildCache(current, pointCache);
            }
            catch (COMException)
            {
                return false;
            }

            if (parent is null)
            {
                return false;
            }

            comRefs.Add(parent);

            int parentPid = TryGetCachedProcessId(parent);
            if (parentPid > 0 &&
                parentPid != target.Pid &&
                (target.ContentPid <= 0 || parentPid != target.ContentPid))
            {
                return false;
            }

            long parentHwnd = TryGetCachedNativeWindowHandle(parent);
            if (parentHwnd != 0)
            {
                return IsMatchingWindowHwnd(parentHwnd, target);
            }

            current = parent;
        }

        return false;
    }

    private static unsafe bool IsMatchingWindowHwnd(long hwnd, WindowIdentity target)
    {
        if (hwnd == 0)
        {
            return false;
        }

        if (hwnd == target.Hwnd || (target.ContentHwnd > 0 && hwnd == target.ContentHwnd))
        {
            return true;
        }

        long root = (long)PInvoke.GetAncestor(new HWND((nint)hwnd), GET_ANCESTOR_FLAGS.GA_ROOT).Value;
        return root != 0 &&
               (root == target.Hwnd || (target.ContentHwnd > 0 && root == target.ContentHwnd));
    }

    private static ObservedElement? TryResolveAtomicInteractiveAncestor(
        IUIAutomationElement hit,
        IUIAutomationTreeWalker walker,
        IUIAutomationCacheRequest pointCache,
        WindowIdentity target,
        ScreenPx screenPoint,
        List<object> comRefs,
        out bool probeFailed,
        Func<IUIAutomationElement, bool, IUIAutomationElement>? wrapPointElementForTest = null)
    {
        probeFailed = false;
        IUIAutomationElement current = hit;
        for (int depth = 0; depth < 2; depth++)
        {
            IUIAutomationElement? parent;
            try
            {
                parent = walker.GetParentElementBuildCache(current, pointCache);
            }
            catch (COMException)
            {
                probeFailed = true;
                return null;
            }

            if (parent is null)
            {
                return null;
            }

            comRefs.Add(parent);

            int parentPid = TryGetCachedProcessId(parent);
            if (parentPid <= 0 ||
                (parentPid != target.Pid && (target.ContentPid <= 0 || parentPid != target.ContentPid)))
            {
                return null;
            }

            // 严禁仅凭 PID 跨顶层/弹出窗口提升父宿主，必须复核目标 HWND 归属。
            if (!BelongsToTargetWindow(parent, walker, pointCache, target, comRefs))
            {
                return null;
            }

            IUIAutomationElement parentExtractTarget = wrapPointElementForTest is not null
                ? wrapPointElementForTest(parent, true)
                : parent;
            TreeReader.CapturedNode? parentNode = TreeReader.ExtractCachedNode(
                parentExtractTarget,
                target.Generation,
                [],
                siblingIndex: 0,
                includeValuePreview: true,
                requireRuntimeIdReadSuccess: true);
            if (parentNode is null)
            {
                probeFailed = true;
                return null;
            }

            ObservedElement obs = parentNode.Observed with { Ref = default };
            if (obs.IsPassword)
            {
                return obs;
            }

            if (IsAtomicInteractiveHostControlType(obs.Fingerprint.ControlType) &&
                obs.SupportedActions.Count > 0 &&
                ContainsPoint(obs.Fingerprint.Bounds, screenPoint, tolerancePx: 1))
            {
                return obs;
            }

            current = parent;
        }

        return null;
    }

    private static bool IsAtomicInteractiveHostControlType(string controlType) =>
        controlType is "Button"
            or "SplitButton"
            or "CheckBox"
            or "RadioButton"
            or "MenuItem"
            or "TabItem"
            or "Hyperlink"
            or "ListItem"
            or "TreeItem"
            or "DataItem"
            or "ComboBox";

    private static bool ContainsPoint(ScreenRect rect, ScreenPx pt, int tolerancePx) =>
        !rect.IsEmpty &&
        pt.X >= rect.Left - tolerancePx &&
        pt.X <= rect.Right + tolerancePx &&
        pt.Y >= rect.Top - tolerancePx &&
        pt.Y <= rect.Bottom + tolerancePx;

    private static int TryGetCachedProcessId(IUIAutomationElement element)
    {
        try
        {
            return element.CachedProcessId;
        }
        catch
        {
            try
            {
                object? raw = element.GetCachedPropertyValue(UIA_PROPERTY_ID.UIA_ProcessIdPropertyId);
                return raw is int pid ? pid : 0;
            }
            catch
            {
                return 0;
            }
        }
    }

    private static unsafe long TryGetCachedNativeWindowHandle(IUIAutomationElement element)
    {
        try
        {
            return (long)element.CachedNativeWindowHandle.Value;
        }
        catch
        {
            try
            {
                object? raw = element.GetCachedPropertyValue(UIA_PROPERTY_ID.UIA_NativeWindowHandlePropertyId);
                return raw switch
                {
                    int i => i,
                    long l => l,
                    nint p => p,
                    _ => 0
                };
            }
            catch
            {
                return 0;
            }
        }
    }

    internal enum UiaSnapshotMatchKind
    {
        NotApplicable = 0,
        UniqueMatch = 1,
        NotInSnapshot = 2,
        Ambiguous = 3
    }

    internal readonly record struct UiaSnapshotMatchOutcome(
        ObservedElement? Element,
        UiaSnapshotMatchKind Kind);

    internal static UiaSnapshotMatchOutcome MatchSnapshotElementStrict(
        ObservedElement probed,
        IReadOnlyList<ObservedElement>? snapshotElements)
    {
        ArgumentNullException.ThrowIfNull(probed);
        ObservedElement normalizedProbed = probed with { Ref = default };

        if (snapshotElements is null)
        {
            return new UiaSnapshotMatchOutcome(normalizedProbed, UiaSnapshotMatchKind.NotApplicable);
        }

        if (snapshotElements.Count == 0)
        {
            return new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot);
        }

        if (normalizedProbed.Fingerprint.RuntimeId.Length > 0)
        {
            ObservedElement? runtimeMatch = null;
            int runtimeMatchCount = 0;

            foreach (ObservedElement candidate in snapshotElements)
            {
                if (candidate.Fingerprint.RuntimeId.Length > 0 &&
                    candidate.Fingerprint.RuntimeId.AsSpan().SequenceEqual(normalizedProbed.Fingerprint.RuntimeId))
                {
                    runtimeMatch = candidate;
                    runtimeMatchCount++;
                    if (runtimeMatchCount > 1)
                    {
                        return new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.Ambiguous);
                    }
                }
            }

            if (runtimeMatchCount == 1 && runtimeMatch is not null)
            {
                // 同 RuntimeId 唯一匹配时，仍必须核对全部结构字段（ControlType/AutomationId/Name/Bounds/Generation/IsPassword），
                // 防止截断快照仅保留控件 A 时把点位命中的同 RuntimeId 快照外控件 B 错绑到 A。
                return IsStructuralMatch(normalizedProbed, runtimeMatch)
                    ? new UiaSnapshotMatchOutcome(runtimeMatch, UiaSnapshotMatchKind.UniqueMatch)
                    : new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot);
            }

            // probed 已携带非空 RuntimeId 但快照中无对应 RuntimeId 时，仅允许对空 RuntimeId 快照项执行全结构严格唯一匹配。
            ObservedElement? fallbackMatch = null;
            int fallbackCount = 0;
            foreach (ObservedElement candidate in snapshotElements)
            {
                if (candidate.Fingerprint.RuntimeId.Length == 0 &&
                    IsStructuralMatch(normalizedProbed, candidate))
                {
                    fallbackMatch = candidate;
                    fallbackCount++;
                    if (fallbackCount > 1)
                    {
                        return new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.Ambiguous);
                    }
                }
            }

            return fallbackCount == 1 && fallbackMatch is not null
                ? new UiaSnapshotMatchOutcome(fallbackMatch, UiaSnapshotMatchKind.UniqueMatch)
                : new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot);
        }

        // probed.RuntimeId 为空时：严格要求快照候选也无 RuntimeId 且结构字段（含 IsPassword）完全一致，
        // 严禁把无 RuntimeId 或 RuntimeId 不可读的实时命中错绑到带非空 RuntimeId 的快照项。
        ObservedElement? structuralMatch = null;
        int structuralCount = 0;
        foreach (ObservedElement candidate in snapshotElements)
        {
            if (candidate.Fingerprint.RuntimeId.Length == 0 &&
                IsStructuralMatch(normalizedProbed, candidate))
            {
                structuralMatch = candidate;
                structuralCount++;
                if (structuralCount > 1)
                {
                    return new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.Ambiguous);
                }
            }
        }

        return structuralCount == 1 && structuralMatch is not null
            ? new UiaSnapshotMatchOutcome(structuralMatch, UiaSnapshotMatchKind.UniqueMatch)
            : new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot);
    }

    private static bool IsStructuralMatch(ObservedElement a, ObservedElement b) =>
        a.IsPassword == b.IsPassword &&
        IsFourFieldMatch(a, b);

    private static bool IsFourFieldMatch(ObservedElement a, ObservedElement b) =>
        a.Fingerprint.WindowGeneration == b.Fingerprint.WindowGeneration &&
        string.Equals(a.Fingerprint.ControlType, b.Fingerprint.ControlType, StringComparison.Ordinal) &&
        string.Equals(a.Fingerprint.AutomationId, b.Fingerprint.AutomationId, StringComparison.Ordinal) &&
        string.Equals(a.Fingerprint.Name, b.Fingerprint.Name, StringComparison.Ordinal) &&
        a.Fingerprint.Bounds == b.Fingerprint.Bounds;

    public void InvalidateWindow(WindowIdentity target)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        _snapshotStore.InvalidateWindow(target);
        _treeReader.InvalidateWindowCache(target);
    }

    private long _bgRefreshGcCounter;

    public Task RefreshSubscribedCacheAsync(WindowIdentity target, CancellationToken ct = default) =>
        RefreshSubscribedCacheAsync(target, allowRetry: true, ct);

    public async Task RefreshSubscribedCacheAsync(WindowIdentity target, bool allowRetry, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (_disposed || ct.IsCancellationRequested)
        {
            return;
        }

        var key = (target.Hwnd, target.Generation);
        long tokenId = 0;
        Task? refreshTask = null;

        void ClearBgSlots()
        {
            lock (_routeLock)
            {
                if (_pendingPrimaryBg is { } pb && pb.TokenId == tokenId)
                {
                    _pendingPrimaryBg = null;
                }

                if (_executingPrimaryBg is { } eb && eb.TokenId == tokenId)
                {
                    _executingPrimaryBg = null;
                }
            }
        }

        lock (_routeLock)
        {
            if (_disposed ||
                ct.IsCancellationRequested ||
                _pendingPrimaryBg is not null ||
                _executingPrimaryBg is not null ||
                (_executingPrimaryFg is { } fg && !IsSameWindow(fg.Hwnd, fg.Generation, target)) ||
                HasOtherWindowOpsLocked(_primaryWindowOps, key) ||
                (_escapeWindowOps.TryGetValue(key, out int escCount) && escCount > 0))
            {
                return;
            }

            tokenId = ++_nextRouteTokenId;
            _pendingPrimaryBg = (target.Hwnd, target.Generation, tokenId);

            try
            {
                refreshTask = _uiaThread.InvokeAsync((uia, res) =>
                {
                    try
                    {
                        lock (_routeLock)
                        {
                            if (_pendingPrimaryBg is { } pb && pb.TokenId == tokenId)
                            {
                                _pendingPrimaryBg = null;
                            }

                            if (_disposed)
                            {
                                return true;
                            }

                            _executingPrimaryBg = (target.Hwnd, target.Generation, tokenId);
                        }

                        CancellationTokenSource? runBudgetCts;
                        try
                        {
                            runBudgetCts = CancellationTokenSource.CreateLinkedTokenSource(_disposeCts.Token);
                        }
                        catch (ObjectDisposedException)
                        {
                            return true;
                        }

                        using (runBudgetCts)
                        {
                            runBudgetCts.CancelAfter(BackgroundRefreshBudgetMs);
                            CancellationToken budgetCt = runBudgetCts.Token;
                            long startedTicks = Stopwatch.GetTimestamp();
                            int maxAttempts = allowRetry ? 2 : 1;

                            for (int attempt = 0; attempt < maxAttempts; attempt++)
                            {
                                if (_disposed || ct.IsCancellationRequested || budgetCt.IsCancellationRequested)
                                {
                                    break;
                                }

                                if (!_treeReader.TryPrepareBackgroundRefresh(target, out int maxNodes, out int maxDepth))
                                {
                                    break;
                                }

                                _ = _treeReader.ReadTree(
                                    uia,
                                    target,
                                    new WindowRef($"w_gen_{target.Generation}"),
                                    _workerEpoch,
                                    query: null,
                                    scopeElement: null,
                                    sinceSnapshotId: null,
                                    maxNodes: maxNodes,
                                    maxDepth: maxDepth,
                                    persistSnapshot: false,
                                    sharedResources: res,
                                    updateEventCacheWhenUnpersisted: true,
                                    ct: budgetCt,
                                    bypassEventCache: false,
                                    allowChildrenFallback: false,
                                    updateEventCacheLastAccess: false);

                                if (_disposed ||
                                    ct.IsCancellationRequested ||
                                    budgetCt.IsCancellationRequested ||
                                    !_treeReader.TryPrepareBackgroundRefresh(target, out _, out _) ||
                                    _uiaThread.PendingWorkCount > 0 ||
                                    Stopwatch.GetElapsedTime(startedTicks).TotalMilliseconds >= 120.0)
                                {
                                    break;
                                }
                            }
                        }
                    }
                    catch (OperationCanceledException)
                    {
                    }
                    catch (ObjectDisposedException)
                    {
                    }
                    catch (UiaOperationException)
                    {
                    }
                    finally
                    {
                        ClearBgSlots();
                    }

                    return true;
                }, ct, onSkippedBeforeRun: ClearBgSlots);
            }
            catch (Exception ex) when (ex is OperationCanceledException or ObjectDisposedException)
            {
                ClearBgSlots();
                return;
            }
            catch
            {
                ClearBgSlots();
                throw;
            }
        }

        if (refreshTask is null)
        {
            return;
        }

        try
        {
            await refreshTask.ConfigureAwait(false);
            if (!_disposed && Interlocked.Increment(ref _bgRefreshGcCounter) % 80 == 0)
            {
                GC.Collect(2, GCCollectionMode.Forced, blocking: false);
            }
        }
        catch (OperationCanceledException)
        {
        }
        catch (ObjectDisposedException)
        {
        }
    }

    Task<T> IUiaTargetExecutor.InvokeTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(work);
        return InvokeForegroundForTargetAsync(target, work, ct);
    }

    private Task<T> InvokeForegroundForTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct)
    {
        var key = (target.Hwnd, target.Generation);

        lock (_routeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, this);
            ct.ThrowIfCancellationRequested();

            bool useEscape;
            if (_escapeWindowOps.TryGetValue(key, out int escCount) && escCount > 0)
            {
                useEscape = true;
            }
            else if (_primaryWindowOps.TryGetValue(key, out int priCount) && priCount > 0)
            {
                useEscape = false;
            }
            else
            {
                useEscape =
                    (_pendingPrimaryBg is { } pb && !IsSameWindow(pb.Hwnd, pb.Generation, target)) ||
                    (_executingPrimaryBg is { } eb && !IsSameWindow(eb.Hwnd, eb.Generation, target)) ||
                    (_executingPrimaryFg is { } ef &&
                     !IsSameWindow(ef.Hwnd, ef.Generation, target) &&
                     Stopwatch.GetElapsedTime(ef.StartTicks).TotalMilliseconds >= 100.0);
            }

            UiaThread selectedThread;
            long fgTokenId = 0;

            if (useEscape)
            {
                selectedThread = GetOrCreateEscapeThreadLocked();
                IncrementWindowOpsLocked(_escapeWindowOps, key);
                Interlocked.Increment(ref _escapeRouteCount);
            }
            else
            {
                selectedThread = _uiaThread;
                IncrementWindowOpsLocked(_primaryWindowOps, key);
                fgTokenId = ++_nextRouteTokenId;
            }

            void ReleaseSlot()
            {
                lock (_routeLock)
                {
                    if (useEscape)
                    {
                        DecrementWindowOpsLocked(_escapeWindowOps, key);
                    }
                    else
                    {
                        DecrementWindowOpsLocked(_primaryWindowOps, key);
                        if (_executingPrimaryFg is { } ef && ef.TokenId == fgTokenId)
                        {
                            _executingPrimaryFg = null;
                        }
                    }
                }
            }

            try
            {
                bool bypassEventCache = useEscape;
                return selectedThread.InvokeAsync(
                    (uia, res) =>
                    {
                        if (!useEscape)
                        {
                            lock (_routeLock)
                            {
                                _executingPrimaryFg = (target.Hwnd, target.Generation, fgTokenId, Stopwatch.GetTimestamp());
                            }
                        }

                        try
                        {
                            return work(uia, res, bypassEventCache);
                        }
                        finally
                        {
                            ReleaseSlot();
                        }
                    },
                    ct,
                    onSkippedBeforeRun: ReleaseSlot);
            }
            catch
            {
                ReleaseSlot();
                throw;
            }
        }
    }

    private UiaThread GetOrCreateEscapeThreadLocked()
    {
        if (_escapeThread is not null)
        {
            return _escapeThread;
        }

        // UIAutomationCore.dll 在进程内全局共享 CUIAutomation8.ConnectionTimeout/TransactionTimeout；
        // 仅当主 UIA 线程正在执行另一窗口预刷或卡顿时才惰性启用逃生线程，且保持默认超时阈值。
        _escapeThread = new UiaThread(
            UiaThread.DefaultConnectionTimeoutMs,
            UiaThread.DefaultTransactionTimeoutMs,
            "PhantomWin.Uia.Escape");
        Volatile.Write(ref _escapeThreadWorkerForTest, _escapeThread.WorkerThreadForTest);
        return _escapeThread;
    }

    private static void IncrementWindowOpsLocked(Dictionary<(long Hwnd, long Generation), int> map, (long Hwnd, long Generation) key)
    {
        map.TryGetValue(key, out int count);
        map[key] = count + 1;
    }

    private static void DecrementWindowOpsLocked(Dictionary<(long Hwnd, long Generation), int> map, (long Hwnd, long Generation) key)
    {
        if (!map.TryGetValue(key, out int count))
        {
            return;
        }

        if (count <= 1)
        {
            map.Remove(key);
        }
        else
        {
            map[key] = count - 1;
        }
    }

    private static bool HasOtherWindowOpsLocked(Dictionary<(long Hwnd, long Generation), int> map, (long Hwnd, long Generation) targetKey)
    {
        foreach (KeyValuePair<(long Hwnd, long Generation), int> pair in map)
        {
            if (pair.Value > 0 && pair.Key != targetKey)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsSameWindow(long hwnd, long generation, WindowIdentity target) =>
        hwnd == target.Hwnd && generation == target.Generation;

    public void Dispose()
    {
        UiaThread? escapeToDispose;
        lock (_routeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
            escapeToDispose = _escapeThread;
            _escapeThread = null;
        }

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        escapeToDispose?.Dispose();
        _uiaThread.Dispose();
        _disposeCts.Dispose();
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

    /// <summary>
    /// 按已观测的 <see cref="ElementRef"/> 在 UIA 线程核验元素指纹与状态并读取其原生 Win32 控件 HWND（供 Tier2-Win32Msg 使用）。
    /// </summary>
    public async Task<NativeControlResolveOutcome> ResolveNativeControlTargetAsync(
        WindowIdentity target,
        ElementRef elementRef,
        bool requireEnabled,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        ArgumentNullException.ThrowIfNull(target);

        return await InvokeForegroundForTargetAsync(target, (uia, res, _) =>
        {
            VerifiedTargetResult verified = _verifier.VerifyAndBind(
                uia,
                target,
                elementRef,
                requireEnabled: requireEnabled,
                sharedResources: res);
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

                long nativeHwnd = 0;
                try
                {
                    nativeHwnd = verified.Element.CurrentNativeWindowHandle;
                }
                catch
                {
                    nativeHwnd = 0;
                }

                PhantomWin.Contracts.Geometry.ScreenRect bounds =
                    verified.NodeRecord?.Fingerprint.Bounds ?? default;
                if (nativeHwnd == 0 && !bounds.IsEmpty)
                {
                    var center = new PhantomWin.Contracts.Geometry.ScreenPx(
                        (bounds.Left + bounds.Right) / 2,
                        (bounds.Top + bounds.Bottom) / 2);
                    var child = PhantomWin.Core.Identity.WindowIdentityResolver.FindDeepestAllowedWin32ChildAtScreenPoint(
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

    public sealed record NativeControlResolveOutcome(
        bool Success,
        ErrorCode Error,
        string Detail,
        long NativeHwnd,
        string ControlType,
        string Name,
        bool IsPassword,
        PhantomWin.Contracts.Geometry.ScreenRect Bounds,
        IReadOnlyList<ObservedElement>? Candidates = null);

    private sealed record ActionDispatchStageResult(
        bool Verified,
        PatternExecutionOutcome Execution,
        IReadOnlyList<ObservedElement>? Candidates,
        int[]? TargetRuntimeId = null);
}
