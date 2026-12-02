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
                SimulatePointProbeFailureForTest,
                WrapPointElementForTest),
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

    private static bool IsStructuralMatch(ObservedElement a, ObservedElement b) =>
        a.IsPassword == b.IsPassword &&
        IsFourFieldMatch(a, b);

    private static bool IsFourFieldMatch(ObservedElement a, ObservedElement b) =>
        a.Fingerprint.WindowGeneration == b.Fingerprint.WindowGeneration &&
        string.Equals(a.Fingerprint.ControlType, b.Fingerprint.ControlType, StringComparison.Ordinal) &&
        string.Equals(a.Fingerprint.AutomationId, b.Fingerprint.AutomationId, StringComparison.Ordinal) &&
        string.Equals(a.Fingerprint.Name, b.Fingerprint.Name, StringComparison.Ordinal) &&
        a.Fingerprint.Bounds == b.Fingerprint.Bounds;
}
