using System.Drawing;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Uia;

public sealed partial class UiaEngine
{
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

    internal Func<ScreenPx, string?>? SimulatePointProbeFailureForTest { get; set; }

    internal Func<IUIAutomationElement, bool, IUIAutomationElement>? WrapPointElementForTest { get; set; }

    internal void SetWrapPointElementObjectForTest(Func<object, bool, object>? wrapper) =>
        WrapPointElementForTest = wrapper is null
            ? null
            : (el, isAncestor) => (IUIAutomationElement)wrapper(el, isAncestor);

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

    internal async Task<UiaPointProbeDetail> ProbePointDetailedRawForTestAsync(
        WindowIdentity target,
        ScreenPx screenPoint,
        IReadOnlyList<ObservedElement>? snapshotElements,
        Func<ScreenPx, string?>? injectedFailure = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(target);

        return await _router.InvokeForegroundForTargetAsync(
            target,
            (uia, res, _) => ProbeElementFromPointDetailed(
                uia,
                res,
                target,
                screenPoint,
                snapshotElements,
                snapshotIndex: null,
                skipTargetAliveCheck: false,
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
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(target);

        return await _router.InvokeForegroundForTargetAsync(
            target,
            (uia, res, _) => ProbeElementFromPointDetailed(
                uia,
                res,
                target,
                screenPoint,
                snapshotElements,
                snapshotIndex: null,
                skipTargetAliveCheck: false,
                SimulatePointProbeFailureForTest,
                WrapPointElementForTest),
            ct).ConfigureAwait(false);
    }

    /// <summary>
    /// 批量在单次 UIA MTA 线程投递内完成多点位只读探测：
    /// 仅校验一次窗口存活、预建 O(1) RuntimeId 快照索引、复用常驻 <c>PointProbeCache</c> 并自动对重复坐标去重，
    /// 彻底消除 OCR 交叉绑定中的 N+1 线程切换与 COM CacheRequest 反复创建开销。
    /// </summary>
    public async Task<IReadOnlyList<UiaPointProbeDetail>> ProbePointsBatchAsync(
        WindowIdentity target,
        IReadOnlyList<ScreenPx> screenPoints,
        IReadOnlyList<ObservedElement>? snapshotElements = null,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_router.IsDisposed, this);
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(screenPoints);

        if (screenPoints.Count == 0)
        {
            return Array.Empty<UiaPointProbeDetail>();
        }

        SnapshotLookupIndex? snapshotIndex = snapshotElements is not null
            ? SnapshotLookupIndex.Build(snapshotElements)
            : null;
        Func<ScreenPx, string?>? simFail = SimulatePointProbeFailureForTest;
        Func<IUIAutomationElement, bool, IUIAutomationElement>? wrapEl = WrapPointElementForTest;

        return await _router.InvokeForegroundForTargetAsync(
            target,
            (uia, res, _) =>
            {
                var results = new UiaPointProbeDetail[screenPoints.Count];
                if (!UiaInteropHelpers.IsTargetWindowAlive(target))
                {
                    var dead = new UiaPointProbeDetail(UiaPointHitKind.ProbeFailed, null, "目标窗口已失活或句柄归属变更。");
                    Array.Fill(results, dead);
                    return (IReadOnlyList<UiaPointProbeDetail>)results;
                }

                Dictionary<ScreenPx, UiaPointProbeDetail>? dedupCache = screenPoints.Count > 1
                    ? new Dictionary<ScreenPx, UiaPointProbeDetail>(screenPoints.Count)
                    : null;
                Dictionary<RuntimeIdKey, bool>? verifiedAncestors = screenPoints.Count > 1
                    ? new Dictionary<RuntimeIdKey, bool>(32)
                    : null;

                for (int i = 0; i < screenPoints.Count; i++)
                {
                    ct.ThrowIfCancellationRequested();
                    ScreenPx pt = screenPoints[i];
                    if (dedupCache is not null && dedupCache.TryGetValue(pt, out UiaPointProbeDetail cached))
                    {
                        results[i] = cached;
                        continue;
                    }

                    UiaPointProbeDetail detail = ProbeElementFromPointDetailed(
                        uia,
                        res,
                        target,
                        pt,
                        snapshotElements,
                        snapshotIndex,
                        skipTargetAliveCheck: true,
                        simFail,
                        wrapEl,
                        verifiedAncestors);
                    results[i] = detail;
                    dedupCache?[pt] = detail;
                }

                return (IReadOnlyList<UiaPointProbeDetail>)results;
            },
            ct).ConfigureAwait(false);
    }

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
            return MatchEmptyRuntimeIdStructuralUnique(normalizedProbed, snapshotElements);
        }

        // probed.RuntimeId 为空时：严格要求快照候选也无 RuntimeId 且结构字段（含 IsPassword）完全一致，
        // 严禁把无 RuntimeId 或 RuntimeId 不可读的实时命中错绑到带非空 RuntimeId 的快照项。
        return MatchEmptyRuntimeIdStructuralUnique(normalizedProbed, snapshotElements);
    }

    private static UiaSnapshotMatchOutcome MatchEmptyRuntimeIdStructuralUnique(
        ObservedElement normalizedProbed,
        IReadOnlyList<ObservedElement> snapshotElements)
    {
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

    private static unsafe UiaPointProbeDetail ProbeElementFromPointDetailed(
        IUIAutomation2 uia,
        UiaCachedResources res,
        WindowIdentity target,
        ScreenPx screenPoint,
        IReadOnlyList<ObservedElement>? snapshotElements,
        SnapshotLookupIndex? snapshotIndex = null,
        bool skipTargetAliveCheck = false,
        Func<ScreenPx, string?>? simulatePointProbeFailure = null,
        Func<IUIAutomationElement, bool, IUIAutomationElement>? wrapPointElementForTest = null,
        Dictionary<RuntimeIdKey, bool>? verifiedAncestors = null)
    {
        if (!skipTargetAliveCheck && !UiaInteropHelpers.IsTargetWindowAlive(target))
        {
            return new UiaPointProbeDetail(UiaPointHitKind.ProbeFailed, null, "目标窗口已失活或句柄归属变更。");
        }

        IUIAutomationCacheRequest pointCache = res.PointProbeCache;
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

            var pt = new Point(screenPoint.X, screenPoint.Y);
            bool preWinMatchesTarget = wrapPointElementForTest is null && IsPointTopmostOnTargetWindow(pt, target);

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

            // 极速路径：若命中元素本身带 NativeWindowHandle 直接 0-RPC 核验；
            // 否则在无测试包装器且抓点前后本地 Win32 WindowFromPoint 顶层根句柄均为 target.Hwnd 时，
            // 直接跳过 4~6 跳跨进程 GetParentElementBuildCache（回退路径使用极简 3-prop ParentHwndWalkCache + 祖先 RuntimeId 记忆化）。
            long firstHwnd = TryGetCachedNativeWindowHandle(hit);
            bool verifiedBelongs;
            if (firstHwnd != 0)
            {
                verifiedBelongs = IsMatchingWindowHwnd(firstHwnd, target);
            }
            else if (preWinMatchesTarget && IsPointTopmostOnTargetWindow(pt, target))
            {
                verifiedBelongs = true;
            }
            else
            {
                verifiedBelongs = BelongsToTargetWindow(hit, res.ControlViewWalker, res.ParentHwndWalkCache, target, comRefs, verifiedAncestors);
            }

            if (!verifiedBelongs)
            {
                return new UiaPointProbeDetail(
                    UiaPointHitKind.CrossWindowOrProcess,
                    null,
                    $"点位 {screenPoint} 命中同进程其它窗口（非目标窗口）。");
            }

            // 当存在 snapshotElements 时，快照匹配只核验结构字段与 RuntimeId 并直接返回快照节点，无需为每个探针发额外未缓存 ValuePreview COM RPC。
            bool needLiveValuePreview = snapshotElements is null;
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
                    includeValuePreview: needLiveValuePreview,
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
                    res.ParentHwndWalkCache,
                    target,
                    screenPoint,
                    comRefs,
                    needLiveValuePreview,
                    skipAncestorHwndWalk: preWinMatchesTarget && IsPointTopmostOnTargetWindow(pt, target),
                    verifiedAncestors,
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

            UiaSnapshotMatchOutcome outcome = snapshotIndex is not null
                ? snapshotIndex.MatchStrict(candidate)
                : MatchSnapshotElementStrict(candidate, snapshotElements);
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
        }
    }

    private static unsafe bool IsPointTopmostOnTargetWindow(Point pt, WindowIdentity target)
    {
        HWND winAtPt = PInvoke.WindowFromPoint(pt);
        return !winAtPt.IsNull && IsMatchingWindowHwnd((long)winAtPt.Value, target);
    }

    private static bool BelongsToTargetWindow(
        IUIAutomationElement hit,
        IUIAutomationTreeWalker walker,
        IUIAutomationCacheRequest parentWalkCache,
        WindowIdentity target,
        List<object> comRefs,
        Dictionary<RuntimeIdKey, bool>? verifiedAncestors)
    {
        long firstHwnd = TryGetCachedNativeWindowHandle(hit);
        if (firstHwnd != 0)
        {
            return IsMatchingWindowHwnd(firstHwnd, target);
        }

        List<RuntimeIdKey>? visitedKeys = verifiedAncestors is not null ? new List<RuntimeIdKey>(8) : null;
        if (visitedKeys is not null && TryGetCachedRuntimeIdKey(hit, out RuntimeIdKey hitKey))
        {
            if (verifiedAncestors!.TryGetValue(hitKey, out bool cachedBelongs))
            {
                return cachedBelongs;
            }

            visitedKeys.Add(hitKey);
        }

        IUIAutomationElement current = hit;
        bool result = false;
        for (int depth = 0; depth < 24; depth++)
        {
            IUIAutomationElement? parent;
            try
            {
                parent = walker.GetParentElementBuildCache(current, parentWalkCache);
            }
            catch (COMException)
            {
                result = false;
                break;
            }

            if (parent is null)
            {
                result = false;
                break;
            }

            comRefs.Add(parent);

            if (visitedKeys is not null && TryGetCachedRuntimeIdKey(parent, out RuntimeIdKey parentKey))
            {
                if (verifiedAncestors!.TryGetValue(parentKey, out bool parentCached))
                {
                    result = parentCached;
                    break;
                }

                visitedKeys.Add(parentKey);
            }

            int parentPid = TryGetCachedProcessId(parent);
            if (parentPid > 0 &&
                parentPid != target.Pid &&
                (target.ContentPid <= 0 || parentPid != target.ContentPid))
            {
                result = false;
                break;
            }

            long parentHwnd = TryGetCachedNativeWindowHandle(parent);
            if (parentHwnd != 0)
            {
                result = IsMatchingWindowHwnd(parentHwnd, target);
                break;
            }

            current = parent;
        }

        if (visitedKeys is not null && verifiedAncestors is not null)
        {
            for (int i = 0; i < visitedKeys.Count; i++)
            {
                verifiedAncestors[visitedKeys[i]] = result;
            }
        }

        return result;
    }

    private static bool TryGetCachedRuntimeIdKey(IUIAutomationElement element, out RuntimeIdKey key)
    {
        int[] rid = UiaInteropHelpers.TryGetCachedRuntimeId(element);
        if (rid.Length > 0)
        {
            key = new RuntimeIdKey(rid);
            return true;
        }

        key = default;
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
        IUIAutomationCacheRequest parentWalkCache,
        WindowIdentity target,
        ScreenPx screenPoint,
        List<object> comRefs,
        bool includeValuePreview,
        bool skipAncestorHwndWalk,
        Dictionary<RuntimeIdKey, bool>? verifiedAncestors,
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
            if (!skipAncestorHwndWalk &&
                !BelongsToTargetWindow(parent, walker, parentWalkCache, target, comRefs, verifiedAncestors))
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
                includeValuePreview: includeValuePreview,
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

    private static bool IsStructuralMatch(ObservedElement a, ObservedElement b) =>
        a.IsPassword == b.IsPassword &&
        IsFourFieldMatch(a, b);

    private static bool IsFourFieldMatch(ObservedElement a, ObservedElement b) =>
        a.Fingerprint.WindowGeneration == b.Fingerprint.WindowGeneration &&
        string.Equals(a.Fingerprint.ControlType, b.Fingerprint.ControlType, StringComparison.Ordinal) &&
        string.Equals(a.Fingerprint.AutomationId, b.Fingerprint.AutomationId, StringComparison.Ordinal) &&
        string.Equals(a.Fingerprint.Name, b.Fingerprint.Name, StringComparison.Ordinal) &&
        a.Fingerprint.Bounds == b.Fingerprint.Bounds;

    private sealed class SnapshotLookupIndex
    {
        private readonly bool _isEmpty;
        private readonly Dictionary<RuntimeIdKey, (ObservedElement? Single, int Count)> _byRuntimeId;
        private readonly List<ObservedElement> _emptyRuntimeIdElements;

        private SnapshotLookupIndex(
            bool isEmpty,
            Dictionary<RuntimeIdKey, (ObservedElement? Single, int Count)> byRuntimeId,
            List<ObservedElement> emptyRuntimeIdElements)
        {
            _isEmpty = isEmpty;
            _byRuntimeId = byRuntimeId;
            _emptyRuntimeIdElements = emptyRuntimeIdElements;
        }

        public static SnapshotLookupIndex Build(IReadOnlyList<ObservedElement> snapshotElements)
        {
            if (snapshotElements.Count == 0)
            {
                return new SnapshotLookupIndex(true, new(), []);
            }

            var byRid = new Dictionary<RuntimeIdKey, (ObservedElement? Single, int Count)>(snapshotElements.Count);
            var emptyRid = new List<ObservedElement>();

            for (int i = 0; i < snapshotElements.Count; i++)
            {
                ObservedElement el = snapshotElements[i];
                int[] rid = el.Fingerprint.RuntimeId;
                if (rid.Length == 0)
                {
                    emptyRid.Add(el);
                    continue;
                }

                var key = new RuntimeIdKey(rid);
                if (byRid.TryGetValue(key, out (ObservedElement? Single, int Count) existing))
                {
                    byRid[key] = (null, existing.Count + 1);
                }
                else
                {
                    byRid[key] = (el, 1);
                }
            }

            return new SnapshotLookupIndex(false, byRid, emptyRid);
        }

        public UiaSnapshotMatchOutcome MatchStrict(ObservedElement probed)
        {
            ObservedElement normalizedProbed = probed with { Ref = default };
            if (_isEmpty)
            {
                return new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot);
            }

            if (normalizedProbed.Fingerprint.RuntimeId.Length > 0 &&
                _byRuntimeId.TryGetValue(new RuntimeIdKey(normalizedProbed.Fingerprint.RuntimeId), out (ObservedElement? Single, int Count) entry))
            {
                if (entry.Count > 1)
                {
                    return new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.Ambiguous);
                }

                if (entry.Count == 1 && entry.Single is not null)
                {
                    return IsStructuralMatch(normalizedProbed, entry.Single)
                        ? new UiaSnapshotMatchOutcome(entry.Single, UiaSnapshotMatchKind.UniqueMatch)
                        : new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot);
                }
            }

            return _emptyRuntimeIdElements.Count == 0
                ? new UiaSnapshotMatchOutcome(null, UiaSnapshotMatchKind.NotInSnapshot)
                : MatchEmptyRuntimeIdStructuralUnique(normalizedProbed, _emptyRuntimeIdElements);
        }
    }
}
