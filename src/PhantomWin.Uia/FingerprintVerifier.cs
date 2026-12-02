using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Uia;

public sealed class VerifiedTargetResult
{
    private VerifiedTargetResult(
        ErrorCode error,
        string? detail,
        IUIAutomationElement? element,
        IUIAutomationElement? rootElement,
        SnapshotNodeRecord? nodeRecord,
        IReadOnlyList<ObservedElement>? candidates)
    {
        Error = error;
        Detail = detail;
        Element = element;
        RootElement = rootElement;
        NodeRecord = nodeRecord;
        Candidates = candidates;
    }

    public ErrorCode Error { get; }
    public string? Detail { get; }
    internal IUIAutomationElement? Element { get; }
    internal IUIAutomationElement? RootElement { get; }
    public SnapshotNodeRecord? NodeRecord { get; }
    public IReadOnlyList<ObservedElement>? Candidates { get; }
    public bool IsSuccess => Error == ErrorCode.None && Element is not null;

    internal static VerifiedTargetResult Fail(
        ErrorCode error,
        string detail,
        IReadOnlyList<ObservedElement>? candidates = null) =>
        new(error, detail, null, null, null, candidates);

    internal static VerifiedTargetResult Ok(
        IUIAutomationElement element,
        IUIAutomationElement rootElement,
        SnapshotNodeRecord nodeRecord) =>
        new(ErrorCode.None, null, element, rootElement, nodeRecord, null);
}

/// <summary>
/// 动作执行前与观察作用域的实时指纹核验器：验证窗口与代数一致性、重绑定活元素、
/// 阻止密码控件与禁用控件，并检出目标漂移（ERR_STALE_TARGET）或歧义（ERR_AMBIGUOUS_TARGET）。
/// </summary>
public sealed class FingerprintVerifier
{
    private const int FallbackWalkMaxNodes = 1500;
    private const int FallbackWalkMaxDepth = 16;

    private readonly SnapshotStore _snapshotStore;

    internal bool DuplicateRuntimeIdMatchForTest { get; set; }

    internal Action<int>? BeforeCandidateEnrichForTest { get; set; }

    internal Func<int, bool>? SimulateEmptyRuntimeIdForTest { get; set; }

    internal bool HasTestOverrides =>
        DuplicateRuntimeIdMatchForTest ||
        BeforeCandidateEnrichForTest is not null ||
        SimulateEmptyRuntimeIdForTest is not null;

    public FingerprintVerifier(SnapshotStore snapshotStore)
    {
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
    }

    internal VerifiedTargetResult VerifyAndBind(
        IUIAutomation2 uia,
        WindowIdentity target,
        ElementRef elementRef,
        bool requireEnabled = true,
        UiaCachedResources? sharedResources = null,
        bool allowEmptySnapshotNameGrowth = false,
        Func<WindowIdentity, int[], IUIAutomationElement?>? tryGetCleanLiveElement = null)
    {
        ArgumentNullException.ThrowIfNull(uia);
        ArgumentNullException.ThrowIfNull(target);

        if (!UiaInteropHelpers.IsTargetWindowAlive(target))
        {
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_STALE_WINDOW,
                $"目标窗口已关闭或进程句柄不匹配 (Pid={target.Pid})。");
        }

        if (!_snapshotStore.TryGetNode(target, elementRef, out SnapshotNodeRecord? record, out ErrorCode lookupError) ||
            record is null)
        {
            return VerifiedTargetResult.Fail(
                lookupError == ErrorCode.None ? ErrorCode.ERR_STALE_TARGET : lookupError,
                $"未在当前窗口 (Gen={target.Generation}) 快照缓存中找到引用 {elementRef}。");
        }

        if (record.IsPassword)
        {
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_SENSITIVE_TARGET,
                $"元素 {elementRef} 为受保护密码控件，无条件拒绝交互。");
        }

        long rootHwnd = UiaInteropHelpers.ResolveEffectiveHwnd(target);
        IUIAutomationElement? root;
        try
        {
            root = uia.ElementFromHandle(new HWND((nint)rootHwnd));
        }
        catch (COMException ex)
        {
            ErrorCode err = !UiaInteropHelpers.IsTargetWindowAlive(target)
                ? ErrorCode.ERR_STALE_WINDOW
                : UiaInteropHelpers.MapComException(ex, ErrorCode.ERR_STALE_TARGET);
            return VerifiedTargetResult.Fail(err, $"获取窗口根元素失败: {ex.Message}");
        }

        if (root is null)
        {
            ErrorCode err = !UiaInteropHelpers.IsTargetWindowAlive(target)
                ? ErrorCode.ERR_STALE_WINDOW
                : ErrorCode.ERR_STALE_TARGET;
            return VerifiedTargetResult.Fail(err, "目标窗口返回空 UIA 根元素。");
        }

        // 快路径：无测试覆盖且快照内 RuntimeId 唯一时，优先通过洁净事件缓存活引用或独立原生子控件 HWND 单点核验，
        // 避免每次动作都执行整棵子树的跨进程 FindAllBuildCache(Descendants)。
        if (!HasTestOverrides && !record.HasDuplicateRuntimeIdInSnapshot)
        {
            VerifiedTargetResult? fastBound = TryFastDirectBind(
                uia,
                target,
                rootHwnd,
                root,
                elementRef,
                record,
                requireEnabled,
                allowEmptySnapshotNameGrowth,
                sharedResources,
                tryGetCleanLiveElement);
            if (fastBound is not null)
            {
                return fastBound;
            }
        }

        CandidateSearchResult searchResult = FindMatchingCandidates(
            uia,
            root,
            record,
            target.Generation,
            sharedResources);
        List<BoundCandidate> candidates = searchResult.Candidates;
        if (!searchResult.AmbiguousDetected && candidates.Count == 0)
        {
            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_STALE_TARGET,
                $"元素 {elementRef} ({record.Fingerprint.ControlType}:{record.Fingerprint.Name}) 已从界面消失或指纹漂移。");
        }

        if (searchResult.AmbiguousDetected || candidates.Count > 1)
        {
            int ambiguousCount = Math.Max(candidates.Count, searchResult.AmbiguousCount);
            var observedCandidates = new List<ObservedElement>(candidates.Count);
            for (int i = 0; i < candidates.Count; i++)
            {
                if (candidates[i].Observed is { } obs)
                {
                    observedCandidates.Add(obs with { Ref = elementRef });
                }

                UiaInteropHelpers.ReleaseComReference(candidates[i].Element);
            }

            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_AMBIGUOUS_TARGET,
                $"元素 {elementRef} 重绑定匹配到 {ambiguousCount} 个歧义候选。",
                observedCandidates);
        }

        BoundCandidate matched = candidates[0];
        if (!IsLiveElementConsistent(record, matched, allowEmptySnapshotNameGrowth, out ErrorCode driftError, out string driftReason))
        {
            UiaInteropHelpers.ReleaseComReference(matched.Element);
            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(driftError, driftReason);
        }

        if (matched.IsPassword)
        {
            UiaInteropHelpers.ReleaseComReference(matched.Element);
            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_SENSITIVE_TARGET,
                $"实时核验发现元素 {elementRef} 为密码控件，无条件拒绝交互。");
        }

        if (requireEnabled && !matched.IsEnabled)
        {
            UiaInteropHelpers.ReleaseComReference(matched.Element);
            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_ELEMENT_DISABLED,
                $"元素 {elementRef} ({matched.ControlType}:{matched.Name}) 当前处于禁用状态。");
        }

        return VerifiedTargetResult.Ok(matched.Element, root, record);
    }

    internal (IUIAutomationElement? Element, SnapshotNodeRecord? Record, ErrorCode Error) ResolveForObservation(
        IUIAutomation2 uia,
        WindowIdentity target,
        ElementRef scopeElementRef,
        UiaCachedResources? sharedResources = null)
    {
        VerifiedTargetResult result = VerifyAndBind(uia, target, scopeElementRef, requireEnabled: false, sharedResources);
        UiaInteropHelpers.ReleaseComReference(result.RootElement);
        return (result.Element, result.NodeRecord, result.Error);
    }

    private static unsafe VerifiedTargetResult? TryFastDirectBind(
        IUIAutomation2 uia,
        WindowIdentity target,
        long rootHwnd,
        IUIAutomationElement root,
        ElementRef elementRef,
        SnapshotNodeRecord record,
        bool requireEnabled,
        bool allowEmptySnapshotNameGrowth,
        UiaCachedResources? sharedResources,
        Func<WindowIdentity, int[], IUIAutomationElement?>? tryGetCleanLiveElement)
    {
        bool ownsVerifyCache = sharedResources is null;
        IUIAutomationCacheRequest verifyCache = sharedResources?.VerifyElementCache ?? TreeReader.CreateVerifyCacheRequest(uia);
        try
        {
            // 路径 A：事件缓存处于完全干净态（零结构事件）且 RuntimeId 唯一 -> 对已持有活节点执行单点 BuildUpdatedCache。
            if (tryGetCleanLiveElement is not null &&
                record.RuntimeId.Length > 0 &&
                tryGetCleanLiveElement(target, record.RuntimeId) is { } cachedLive)
            {
                IUIAutomationElement? refreshed = null;
                try
                {
                    refreshed = cachedLive.BuildUpdatedCache(verifyCache);
                }
                catch (COMException)
                {
                    refreshed = null;
                }

                if (refreshed is not null)
                {
                    VerifiedTargetResult? evaluated = EvaluateFastCandidate(
                        refreshed,
                        root,
                        elementRef,
                        record,
                        requireEnabled,
                        allowEmptySnapshotNameGrowth);
                    if (evaluated is not null)
                    {
                        return evaluated;
                    }

                    UiaInteropHelpers.ReleaseComReference(refreshed);
                }
            }

            // 路径 B：具备独立原生 Win32 子控件 HWND（如 Win32Raw / WinForms 控件）-> 校验归属根窗后直连 ElementFromHandleBuildCache。
            if (record.NativeWindowHandle != 0 &&
                record.NativeWindowHandle != rootHwnd &&
                record.RuntimeId.Length > 0 &&
                WindowIdentityResolver.IsWindowValid(record.NativeWindowHandle))
            {
                var childHwnd = new HWND((nint)record.NativeWindowHandle);
                long ancestorRoot = (long)PInvoke.GetAncestor(childHwnd, GET_ANCESTOR_FLAGS.GA_ROOT).Value;
                if (ancestorRoot == rootHwnd || (target.Hwnd != 0 && ancestorRoot == target.Hwnd))
                {
                    IUIAutomationElement? nativeEl = null;
                    try
                    {
                        nativeEl = uia.ElementFromHandleBuildCache(childHwnd, verifyCache);
                    }
                    catch (COMException)
                    {
                        nativeEl = null;
                    }

                    if (nativeEl is not null)
                    {
                        VerifiedTargetResult? evaluated = EvaluateFastCandidate(
                            nativeEl,
                            root,
                            elementRef,
                            record,
                            requireEnabled,
                            allowEmptySnapshotNameGrowth);
                        if (evaluated is not null)
                        {
                            return evaluated;
                        }

                        UiaInteropHelpers.ReleaseComReference(nativeEl);
                    }
                }
            }

            return null;
        }
        finally
        {
            if (ownsVerifyCache)
            {
                UiaInteropHelpers.ReleaseCom(verifyCache);
            }
        }
    }

    private static VerifiedTargetResult? EvaluateFastCandidate(
        IUIAutomationElement candidateEl,
        IUIAutomationElement root,
        ElementRef elementRef,
        SnapshotNodeRecord record,
        bool requireEnabled,
        bool allowEmptySnapshotNameGrowth)
    {
        BoundCandidate? live;
        try
        {
            live = TryReadVerifyCandidate(candidateEl, record.RuntimeId);
        }
        catch (COMException)
        {
            return null;
        }

        if (live is null)
        {
            return null;
        }

        if (!IsLiveElementConsistent(record, live, allowEmptySnapshotNameGrowth, out _, out _))
        {
            return null;
        }

        if (live.IsPassword)
        {
            UiaInteropHelpers.ReleaseComReference(candidateEl);
            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_SENSITIVE_TARGET,
                $"实时核验发现元素 {elementRef} 为密码控件，无条件拒绝交互。");
        }

        if (requireEnabled && !live.IsEnabled)
        {
            UiaInteropHelpers.ReleaseComReference(candidateEl);
            UiaInteropHelpers.ReleaseComReference(root);
            return VerifiedTargetResult.Fail(
                ErrorCode.ERR_ELEMENT_DISABLED,
                $"元素 {elementRef} ({live.ControlType}:{live.Name}) 当前处于禁用状态。");
        }

        return VerifiedTargetResult.Ok(candidateEl, root, record);
    }

    internal static bool TryVerifyRefreshedElementForReadback(
        SnapshotNodeRecord expected,
        IUIAutomationElement refreshed,
        bool allowEmptySnapshotNameGrowth,
        out ErrorCode error,
        out string reason)
    {
        try
        {
            string controlType = UiaInteropHelpers.MapControlTypeName(refreshed.CachedControlType);
            string automationId = UiaInteropHelpers.ReadAndFreeBstr(refreshed.CachedAutomationId);
            string name = UiaInteropHelpers.ReadAndFreeBstr(refreshed.CachedName);
            bool isEnabled = refreshed.CachedIsEnabled;
            bool isPassword = refreshed.CachedIsPassword;
            int[] runtimeId = UiaInteropHelpers.TryGetCachedRuntimeId(refreshed);

            if (isPassword)
            {
                error = ErrorCode.ERR_SENSITIVE_TARGET;
                reason = "动作后实时核验发现目标元素已变为密码控件，拒绝回读。";
                return false;
            }

            var live = new BoundCandidate(refreshed, controlType, automationId, name, runtimeId, isPassword, isEnabled, Observed: null);
            return IsLiveElementConsistent(expected, live, allowEmptySnapshotNameGrowth, out error, out reason);
        }
        catch (COMException ex)
        {
            error = UiaInteropHelpers.MapComException(ex, ErrorCode.ERR_STALE_TARGET);
            reason = $"动作后刷新控件属性失败: {ex.Message}";
            return false;
        }
    }

    private CandidateSearchResult FindMatchingCandidates(
        IUIAutomation2 uia,
        IUIAutomationElement root,
        SnapshotNodeRecord expected,
        long windowGeneration,
        UiaCachedResources? sharedResources)
    {
        bool ownsCache = sharedResources is null;
        bool ownsWalker = sharedResources is null;
        IUIAutomationCacheRequest cache = sharedResources?.ElementOnlyCache ?? TreeReader.CreateStandardCacheRequest(uia);
        IUIAutomationCacheRequest verifyCache = sharedResources?.VerifyElementCache ?? cache;
        IUIAutomationTreeWalker walker = sharedResources?.ControlViewWalker ?? uia.ControlViewWalker;
        try
        {
            // 1. 若目标就是根节点（祖先链路长度 <= 1），优先核验根节点本身。
            if (expected.AncestorChain.Count <= 1)
            {
                IUIAutomationElement? cachedRoot = null;
                try
                {
                    cachedRoot = root.BuildUpdatedCache(cache);
                    TreeReader.CapturedNode? rootInfo = TreeReader.ExtractCachedNode(
                        cachedRoot,
                        windowGeneration,
                        Array.Empty<AncestorStep>(),
                        0,
                        includeValuePreview: false);
                    if (rootInfo is not null && MatchesRebindCriteria(expected, rootInfo.Record, strictPathMatch: false))
                    {
                        IUIAutomationElement winner = cachedRoot;
                        cachedRoot = null;
                        return new CandidateSearchResult([FromCaptured(winner, rootInfo)], AmbiguousDetected: false, 1);
                    }
                }
                catch (COMException)
                {
                }
                finally
                {
                    UiaInteropHelpers.ReleaseComReference(cachedRoot);
                }
            }

            // 2. 优先使用 RuntimeId 条件全量枚举定位，阶段 1 与阶段 2 均严格检出重复 RuntimeId 歧义。
            if (expected.RuntimeId.Length > 0)
            {
                CandidateSearchResult? runtimeMatches = TryFindByRuntimeId(uia, root, verifyCache, cache, walker, expected, windowGeneration);
                if (runtimeMatches is not null && (runtimeMatches.AmbiguousDetected || runtimeMatches.Candidates.Count > 0))
                {
                    return runtimeMatches;
                }
            }

            // 3. 回退到受控 ControlViewWalker 遍历，结合 ControlType + AutomationId + AncestorPathHash (+ Name) 严格匹配。
            List<BoundCandidate> walked = WalkAndMatchCandidates(root, cache, walker, expected, windowGeneration);
            return new CandidateSearchResult(walked, walked.Count > 1, walked.Count);
        }
        finally
        {
            if (ownsWalker)
            {
                UiaInteropHelpers.ReleaseComReference(walker);
            }

            if (ownsCache)
            {
                UiaInteropHelpers.ReleaseCom(cache);
            }
        }
    }

    private CandidateSearchResult? TryFindByRuntimeId(
        IUIAutomation2 uia,
        IUIAutomationElement root,
        IUIAutomationCacheRequest verifyCache,
        IUIAutomationCacheRequest fullCache,
        IUIAutomationTreeWalker walker,
        SnapshotNodeRecord expected,
        long windowGeneration)
    {
        IUIAutomationCondition? cond = null;
        IUIAutomationElementArray? arr = null;
        List<BoundCandidate>? matches = null;
        IUIAutomationElement? currentEl = null;
        try
        {
            cond = uia.CreatePropertyCondition(
                UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId,
                expected.RuntimeId);
            arr = root.FindAllBuildCache(TreeScope.TreeScope_Descendants, cond, verifyCache);
            if (arr is null || arr.Length == 0)
            {
                return null;
            }

            int rawCount = arr.Length;
            matches = new List<BoundCandidate>(rawCount);
            if (rawCount == 1 && !DuplicateRuntimeIdMatchForTest)
            {
                currentEl = arr.GetElement(0);
                if (currentEl is not null)
                {
                    BoundCandidate? single = TryReadVerifyCandidate(currentEl, expected.RuntimeId);
                    if (single is not null)
                    {
                        matches.Add(single);
                        currentEl = null;
                    }
                    else
                    {
                        UiaInteropHelpers.ReleaseComReference(currentEl);
                        currentEl = null;
                    }
                }

                return new CandidateSearchResult(matches, AmbiguousDetected: false, matches.Count);
            }

            int targetCount = DuplicateRuntimeIdMatchForTest && rawCount == 1 ? 2 : rawCount;
            for (int i = 0; i < targetCount; i++)
            {
                currentEl = null;
                try
                {
                    int sourceIndex = DuplicateRuntimeIdMatchForTest && rawCount == 1 ? 0 : i;
                    currentEl = arr.GetElement(sourceIndex);
                }
                catch (Exception)
                {
                    UiaInteropHelpers.ReleaseComReference(currentEl);
                    currentEl = null;
                    continue;
                }

                if (currentEl is null)
                {
                    continue;
                }

                bool emptyRid = SimulateEmptyRuntimeIdForTest?.Invoke(i) ?? false;
                BoundCandidate? basicCandidate = null;
                try
                {
                    basicCandidate = TryReadVerifyCandidate(currentEl, expected.RuntimeId, forceEmptyRuntimeId: emptyRid);
                }
                catch (Exception)
                {
                }

                bool enrichedOk = false;
                try
                {
                    BeforeCandidateEnrichForTest?.Invoke(i);
                    bool enrichReady = true;
                    if (!ReferenceEquals(verifyCache, fullCache))
                    {
                        IUIAutomationElement? enriched = currentEl.BuildUpdatedCache(fullCache);
                        if (enriched is null)
                        {
                            enrichReady = false;
                        }
                        else
                        {
                            UiaInteropHelpers.ReleaseComReference(currentEl);
                            currentEl = enriched;
                        }
                    }

                    if (enrichReady)
                    {
                        IReadOnlyList<AncestorStep> parentChain = BuildParentChain(walker, currentEl, root);
                        TreeReader.CapturedNode? node = TreeReader.ExtractCachedNode(
                            currentEl,
                            windowGeneration,
                            parentChain,
                            0,
                            includeValuePreview: true);
                        int[] enrichedRid = emptyRid ? [] : (node?.Record.RuntimeId ?? []);
                        if (node is not null &&
                            enrichedRid.AsSpan().SequenceEqual(expected.RuntimeId))
                        {
                            matches.Add(FromCaptured(currentEl, node));
                            currentEl = null;
                            enrichedOk = true;
                        }
                    }
                }
                catch (Exception)
                {
                }

                if (!enrichedOk)
                {
                    if (basicCandidate is not null && currentEl is not null)
                    {
                        ObservedElement fallbackObserved = CreateFallbackObserved(basicCandidate, expected, windowGeneration);
                        matches.Add(basicCandidate with { Element = currentEl, Observed = fallbackObserved });
                        currentEl = null;
                    }
                    else
                    {
                        UiaInteropHelpers.ReleaseComReference(currentEl);
                        currentEl = null;
                    }
                }
            }

            // UIA FindAllBuildCache 已按 RuntimeId == expected.RuntimeId 筛出多项时，任何静默读空或富化失败均严禁退化为单候选或未找到。
            bool ambiguous = targetCount > 1 || matches.Count > 1;
            int ambiguousCount = ambiguous ? Math.Max(matches.Count, targetCount) : matches.Count;
            return new CandidateSearchResult(matches, ambiguous, ambiguousCount);
        }
        catch (Exception)
        {
            UiaInteropHelpers.ReleaseComReference(currentEl);
            if (matches is not null)
            {
                foreach (BoundCandidate candidate in matches)
                {
                    UiaInteropHelpers.ReleaseComReference(candidate.Element);
                }
            }

            return null;
        }
        finally
        {
            UiaInteropHelpers.ReleaseCom(arr);
            UiaInteropHelpers.ReleaseCom(cond);
        }
    }

    private static BoundCandidate? TryReadVerifyCandidate(
        IUIAutomationElement el,
        int[] expectedRuntimeId,
        bool forceEmptyRuntimeId = false)
    {
        string controlType = UiaInteropHelpers.MapControlTypeName(el.CachedControlType);
        string automationId = UiaInteropHelpers.ReadAndFreeBstr(el.CachedAutomationId);
        string name = UiaInteropHelpers.ReadAndFreeBstr(el.CachedName);
        bool isEnabled = el.CachedIsEnabled;
        bool isPassword = el.CachedIsPassword;
        int[] runtimeId = forceEmptyRuntimeId ? [] : UiaInteropHelpers.TryGetCachedRuntimeId(el);
        if (!runtimeId.AsSpan().SequenceEqual(expectedRuntimeId))
        {
            return null;
        }

        return new BoundCandidate(el, controlType, automationId, name, runtimeId, isPassword, isEnabled, Observed: null);
    }

    private static ObservedElement CreateFallbackObserved(
        BoundCandidate basic,
        SnapshotNodeRecord expected,
        long windowGeneration)
    {
        var fp = new ElementFingerprint(
            RuntimeId: basic.RuntimeId,
            ControlType: basic.ControlType,
            AutomationId: basic.AutomationId,
            Name: basic.Name,
            AncestorPathHash: string.Empty,
            WindowGeneration: windowGeneration,
            Bounds: default);
        return new ObservedElement(
            Ref: expected.Ref,
            Fingerprint: fp,
            IsEnabled: basic.IsEnabled,
            IsOffscreen: false,
            IsPassword: basic.IsPassword,
            SupportedActions: [],
            SafeValuePreview: null);
    }

    private sealed record CandidateSearchResult(
        List<BoundCandidate> Candidates,
        bool AmbiguousDetected,
        int AmbiguousCount);

    private static List<BoundCandidate> WalkAndMatchCandidates(
        IUIAutomationElement root,
        IUIAutomationCacheRequest cache,
        IUIAutomationTreeWalker walker,
        SnapshotNodeRecord expected,
        long windowGeneration)
    {
        var matches = new List<BoundCandidate>();
        var trackedCom = new List<object>();
        try
        {
            IUIAutomationElement cachedRoot = root.BuildUpdatedCache(cache);
            trackedCom.Add(cachedRoot);
            var queue = new Queue<(IUIAutomationElement El, int Depth, IReadOnlyList<AncestorStep> ParentChain, int SiblingIdx)>();
            queue.Enqueue((cachedRoot, 0, Array.Empty<AncestorStep>(), 0));

            int visited = 0;
            while (queue.Count > 0 && visited < FallbackWalkMaxNodes)
            {
                (IUIAutomationElement el, int depth, IReadOnlyList<AncestorStep> parentChain, int siblingIdx) = queue.Dequeue();
                TreeReader.CapturedNode? captured;
                try
                {
                    captured = TreeReader.ExtractCachedNode(el, windowGeneration, parentChain, siblingIdx);
                }
                catch (COMException ex) when (UiaInteropHelpers.IsElementNotAvailable(ex))
                {
                    continue;
                }

                visited++;
                if (captured is null)
                {
                    continue;
                }

                if (depth > 0 && MatchesRebindCriteria(expected, captured.Record, strictPathMatch: true))
                {
                    matches.Add(FromCaptured(el, captured));
                }

                if (depth < FallbackWalkMaxDepth)
                {
                    IUIAutomationElement? child;
                    try
                    {
                        child = walker.GetFirstChildElementBuildCache(el, cache);
                    }
                    catch (COMException ex) when (UiaInteropHelpers.IsElementNotAvailable(ex))
                    {
                        continue;
                    }

                    int idx = 0;
                    while (child is not null)
                    {
                        trackedCom.Add(child);
                        queue.Enqueue((child, depth + 1, captured.Record.AncestorChain, idx));
                        idx++;
                        try
                        {
                            child = walker.GetNextSiblingElementBuildCache(child, cache);
                        }
                        catch (COMException ex) when (UiaInteropHelpers.IsElementNotAvailable(ex))
                        {
                            break;
                        }
                    }
                }
            }
        }
        catch (COMException)
        {
        }
        finally
        {
            // 按返回候选一对一认领所有权，其余重复 RCW 包装别名必须逐次 ReleaseComReference。
            bool[] transferred = matches.Count > 0 ? new bool[matches.Count] : [];
            for (int i = trackedCom.Count - 1; i >= 0; i--)
            {
                object comObj = trackedCom[i];
                bool isReturnedMatch = false;
                for (int m = 0; m < matches.Count; m++)
                {
                    if (!transferred[m] && ReferenceEquals(matches[m].Element, comObj))
                    {
                        transferred[m] = true;
                        isReturnedMatch = true;
                        break;
                    }
                }

                if (!isReturnedMatch)
                {
                    UiaInteropHelpers.ReleaseComReference(comObj);
                }
            }
        }

        return matches;
    }

    private static bool MatchesRebindCriteria(
        SnapshotNodeRecord expected,
        SnapshotNodeRecord candidate,
        bool strictPathMatch)
    {
        if (expected.RuntimeId.Length > 0 &&
            candidate.RuntimeId.Length > 0 &&
            expected.RuntimeId.AsSpan().SequenceEqual(candidate.RuntimeId))
        {
            return true;
        }

        if (!string.Equals(expected.Fingerprint.ControlType, candidate.Fingerprint.ControlType, StringComparison.Ordinal))
        {
            return false;
        }

        if (!string.IsNullOrEmpty(expected.Fingerprint.AutomationId))
        {
            if (!string.Equals(expected.Fingerprint.AutomationId, candidate.Fingerprint.AutomationId, StringComparison.Ordinal))
            {
                return false;
            }

            if (strictPathMatch &&
                !string.Equals(expected.Fingerprint.AncestorPathHash, candidate.Fingerprint.AncestorPathHash, StringComparison.Ordinal))
            {
                return false;
            }

            return true;
        }

        if (!string.Equals(expected.Fingerprint.Name, candidate.Fingerprint.Name, StringComparison.Ordinal))
        {
            return false;
        }

        return !strictPathMatch ||
               string.Equals(expected.Fingerprint.AncestorPathHash, candidate.Fingerprint.AncestorPathHash, StringComparison.Ordinal);
    }

    private static bool IsLiveElementConsistent(
        SnapshotNodeRecord expected,
        BoundCandidate live,
        bool allowEmptySnapshotNameGrowth,
        out ErrorCode error,
        out string reason)
    {
        ElementFingerprint expFp = expected.Fingerprint;

        if (!string.Equals(expFp.ControlType, live.ControlType, StringComparison.Ordinal))
        {
            error = ErrorCode.ERR_STALE_TARGET;
            reason = $"元素 ControlType 已漂移：期望 '{expFp.ControlType}'，实际 '{live.ControlType}'。";
            return false;
        }

        if (expected.RuntimeId.Length > 0 &&
            live.RuntimeId.Length > 0 &&
            !expected.RuntimeId.AsSpan().SequenceEqual(live.RuntimeId))
        {
            error = ErrorCode.ERR_STALE_TARGET;
            reason = "元素 RuntimeId 与快照记录不一致。";
            return false;
        }

        if (!string.IsNullOrEmpty(expFp.AutomationId) &&
            !string.Equals(expFp.AutomationId, live.AutomationId, StringComparison.Ordinal))
        {
            error = ErrorCode.ERR_STALE_TARGET;
            reason = $"元素 AutomationId 已漂移：期望 '{expFp.AutomationId}'，实际 '{live.AutomationId}'。";
            return false;
        }

        if ((!string.IsNullOrEmpty(expFp.Name) || !allowEmptySnapshotNameGrowth) &&
            !string.Equals(expFp.Name, live.Name, StringComparison.Ordinal))
        {
            error = ErrorCode.ERR_STALE_TARGET;
            reason = $"元素 Name 已漂移：期望 '{expFp.Name}'，实际 '{live.Name}'。";
            return false;
        }

        error = ErrorCode.None;
        reason = string.Empty;
        return true;
    }

    private static IReadOnlyList<AncestorStep> BuildParentChain(
        IUIAutomationTreeWalker walker,
        IUIAutomationElement element,
        IUIAutomationElement root)
    {
        var steps = new Stack<AncestorStep>();
        var trackedParents = new List<object>();
        IUIAutomationElement? current = element;
        int guard = 0;

        int[] rootRid;
        try
        {
            rootRid = UiaInteropHelpers.ReadAndDestroyRuntimeId(root);
        }
        catch
        {
            rootRid = [];
        }

        try
        {
            while (current is not null && guard++ < FallbackWalkMaxDepth)
            {
                try
                {
                    IUIAutomationElement? parent = walker.GetParentElement(current);
                    if (parent is null)
                    {
                        break;
                    }

                    // 每次 GetParentElement 均增加 COM/RCW 引用计数，必须在 finally 中逐次释放。
                    trackedParents.Add(parent);

                    string ct = UiaInteropHelpers.MapControlTypeName(parent.CurrentControlType);
                    string autoId = UiaInteropHelpers.ReadAndFreeBstr(parent.CurrentAutomationId);
                    string name = UiaInteropHelpers.ReadAndFreeBstr(parent.CurrentName);
                    steps.Push(new AncestorStep(ct, autoId, name, 0));

                    int[] parentRid = UiaInteropHelpers.ReadAndDestroyRuntimeId(parent);
                    if (parentRid.Length > 0 && rootRid.Length > 0 && parentRid.AsSpan().SequenceEqual(rootRid))
                    {
                        break;
                    }

                    current = parent;
                }
                catch
                {
                    break;
                }
            }

            return steps.ToArray();
        }
        finally
        {
            UiaInteropHelpers.ReleaseAllComReferences(trackedParents);
        }
    }

    private static BoundCandidate FromCaptured(IUIAutomationElement element, TreeReader.CapturedNode node) =>
        new(
            element,
            node.Observed.Fingerprint.ControlType,
            node.Observed.Fingerprint.AutomationId,
            node.Observed.Fingerprint.Name,
            node.Record.RuntimeId,
            node.Observed.IsPassword,
            node.Observed.IsEnabled,
            node.Observed);

    private sealed record BoundCandidate(
        IUIAutomationElement Element,
        string ControlType,
        string AutomationId,
        string Name,
        int[] RuntimeId,
        bool IsPassword,
        bool IsEnabled,
        ObservedElement? Observed);
}
