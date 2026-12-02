using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

public sealed record TreeReadOutcome(
    ElementSnapshotSummary Summary,
    string? DiffSummaryJson,
    int TotalDiscoveredNodes,
    int ReturnedNodes,
    IReadOnlyList<SnapshotNodeRecord> CapturedRecords);

/// <summary>
/// 基于 <see cref="IUIAutomation2"/> 与 <see cref="IUIAutomationCacheRequest"/> 的受控 UIA 树遍历读取器。
/// 强制限制最大深度与节点上限，并对密码控件绝不读取明文 ValuePattern。
/// </summary>
public sealed class TreeReader
{
    public const int DefaultMaxNodes = 150;
    public const int DefaultMaxDepth = 12;
    private const int SubtreeMinDepth = 4;
    private const int SubtreeMinNodes = 40;
    private const int LargeTreeNodeThreshold = 250;
    private const int MaxTrackedIncrementalWindows = 256;
    private const double SlowSubtreeThresholdMs = 300.0;
    private const int ConsecutiveSlowSubtreeLimit = 3;

    private readonly SnapshotStore _snapshotStore;
    private readonly FingerprintVerifier _verifier;
    private readonly SubtreeEventCache _eventCache = new();
    private readonly ConcurrentDictionary<(long Hwnd, long Generation), byte> _incrementalOnlyWindows = new();
    private readonly ConcurrentDictionary<(long Hwnd, long Generation), int> _consecutiveSlowSubtreeCounts = new();
    private long _fullWalkCount;

    public TreeReader(SnapshotStore snapshotStore, FingerprintVerifier verifier)
    {
        _snapshotStore = snapshotStore ?? throw new ArgumentNullException(nameof(snapshotStore));
        _verifier = verifier ?? throw new ArgumentNullException(nameof(verifier));
    }

    internal long EventCacheFastPathHitCount => _eventCache.FastPathHitCount;

    internal long FullWalkCount => Interlocked.Read(ref _fullWalkCount);

    internal bool IsWindowIncrementalOnly(WindowIdentity target) =>
        _incrementalOnlyWindows.ContainsKey((target.Hwnd, target.Generation));

    internal Action<WindowIdentity, CancellationToken>? BeforeNodeDequeueForTest { get; set; }

    internal Action<WindowIdentity, CancellationToken>? BeforeEventCacheCommitForTest { get; set; }

    internal bool TryGetEventCacheStateForTest(
        WindowIdentity target,
        out bool hasEntry,
        out bool hasBaseline,
        out long capturedVersion,
        out long liveVersion) =>
        _eventCache.TryGetCacheStateForTest((target.Hwnd, target.Generation), out hasEntry, out hasBaseline, out capturedVersion, out liveVersion);

    internal bool TryGetCacheTimestampsForTest(WindowIdentity target, out long cachedAtTicks, out long lastAccessTicks) =>
        _eventCache.TryGetCacheTimestampsForTest((target.Hwnd, target.Generation), out cachedAtTicks, out lastAccessTicks);

    internal void BackdateEventCacheLastAccessForTest(WindowIdentity target, double secondsAgo) =>
        _eventCache.BackdateLastAccessForTest((target.Hwnd, target.Generation), secondsAgo);

    internal void InvalidateWindowCache(WindowIdentity target) =>
        _eventCache.InvalidateWindow(target);

    internal IUIAutomationElement? TryGetCleanLiveElement(WindowIdentity target, int[] runtimeId) =>
        _eventCache.TryGetCleanLiveElement(target, runtimeId);

    internal void ClearEventCacheOnUiaThread(IUIAutomation2 uia) =>
        _eventCache.ClearAllOnUiaThread(uia);

    internal bool TryPrepareBackgroundRefresh(
        WindowIdentity target,
        out int maxNodes,
        out int maxDepth)
    {
        long rootHwnd = UiaInteropHelpers.ResolveEffectiveHwnd(target);
        if (rootHwnd == 0 ||
            _incrementalOnlyWindows.ContainsKey((target.Hwnd, target.Generation)) ||
            !UiaInteropHelpers.IsTargetWindowAlive(target))
        {
            maxNodes = 0;
            maxDepth = 0;
            return false;
        }

        if (!_eventCache.TryPrepareBackgroundRefresh(
                (target.Hwnd, target.Generation),
                rootHwnd,
                out maxNodes,
                out maxDepth,
                out _))
        {
            return false;
        }

        if (maxNodes < SubtreeMinNodes || maxDepth < SubtreeMinDepth)
        {
            maxNodes = 0;
            maxDepth = 0;
            return false;
        }

        return true;
    }

    internal TreeReadOutcome ReadTree(
        IUIAutomation2 uia,
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        string? query,
        ElementRef? scopeElement,
        string? sinceSnapshotId,
        int maxNodes = DefaultMaxNodes,
        int maxDepth = DefaultMaxDepth,
        bool persistSnapshot = true,
        UiaCachedResources? sharedResources = null,
        bool updateEventCacheWhenUnpersisted = false,
        CancellationToken ct = default,
        bool bypassEventCache = false,
        bool allowChildrenFallback = true,
        bool updateEventCacheLastAccess = true)
    {
        ArgumentNullException.ThrowIfNull(uia);
        ArgumentNullException.ThrowIfNull(target);

        var windowTrackKey = (target.Hwnd, target.Generation);
        if (!UiaInteropHelpers.IsTargetWindowAlive(target))
        {
            if (!bypassEventCache)
            {
                _eventCache.EvictWindowOnUiaThread(uia, windowTrackKey);
            }

            throw new UiaOperationException(
                ErrorCode.ERR_STALE_WINDOW,
                $"目标窗口已关闭或进程句柄已失效 (Pid={target.Pid})。",
                dispatched: false);
        }

        int effectiveMaxNodes = maxNodes > 0 ? maxNodes : DefaultMaxNodes;
        int effectiveMaxDepth = maxDepth > 0 ? maxDepth : DefaultMaxDepth;
        string? trimmedQuery = string.IsNullOrWhiteSpace(query) ? null : query.Trim();
        bool hasQuery = trimmedQuery is not null;
        int visitBudget = hasQuery ? Math.Max(effectiveMaxNodes * 6, 800) : effectiveMaxNodes + 1;

        var tempComObjects = new List<object>(128);
        try
        {
            IUIAutomationCondition? localCond = null;
            IUIAutomationTreeWalker? localWalker = null;
            IUIAutomationCacheRequest elementOnlyCache;
            IUIAutomationCacheRequest childrenCache;
            IUIAutomationCacheRequest subtreeCache;
            if (sharedResources is not null)
            {
                elementOnlyCache = sharedResources.ElementOnlyCache;
                childrenCache = sharedResources.ElementChildrenCache;
                subtreeCache = sharedResources.SubtreeCache;
            }
            else
            {
                localCond = uia.ControlViewCondition;
                elementOnlyCache = CreateStandardCacheRequest(uia);
                childrenCache = CreateStandardCacheRequest(
                    uia,
                    TreeScope.TreeScope_Element | TreeScope.TreeScope_Children,
                    localCond);
                subtreeCache = CreateStandardCacheRequest(
                    uia,
                    TreeScope.TreeScope_Subtree,
                    localCond);
                tempComObjects.Add(elementOnlyCache);
                tempComObjects.Add(childrenCache);
                tempComObjects.Add(subtreeCache);
            }

            IUIAutomationTreeWalker walker = sharedResources?.ControlViewWalker ?? (localWalker = uia.ControlViewWalker);

            long resolvedRootHwnd = scopeElement.HasValue ? 0 : UiaInteropHelpers.ResolveEffectiveHwnd(target);
            bool canReadEventCache =
                !bypassEventCache &&
                !scopeElement.HasValue &&
                resolvedRootHwnd != 0 &&
                !_incrementalOnlyWindows.ContainsKey(windowTrackKey);
            bool canWriteEventCache =
                canReadEventCache &&
                (persistSnapshot || updateEventCacheWhenUnpersisted);

            try
            {
                if (canReadEventCache &&
                    _eventCache.TryReuseOrRefresh(
                        uia,
                        target,
                        resolvedRootHwnd,
                        hasQuery ? int.MaxValue : effectiveMaxNodes,
                        effectiveMaxDepth,
                        elementOnlyCache,
                        out List<(ObservedElement Observed, SnapshotNodeRecord Record)>? cachedNodes,
                        out int cachedTotalVisited) &&
                    cachedNodes is not null)
                {
                    if (!hasQuery)
                    {
                        return CreateReadOutcome(
                            target,
                            windowRef,
                            workerEpoch,
                            sinceSnapshotId,
                            persistSnapshot,
                            cachedNodes,
                            cachedTotalVisited,
                            truncated: false);
                    }

                    var filteredNodes = new List<(ObservedElement Observed, SnapshotNodeRecord Record)>(Math.Min(effectiveMaxNodes, cachedNodes.Count));
                    bool queryTruncated = false;
                    for (int i = 0; i < cachedNodes.Count; i++)
                    {
                        if (MatchesQuery(cachedNodes[i].Observed, trimmedQuery!))
                        {
                            if (filteredNodes.Count < effectiveMaxNodes)
                            {
                                filteredNodes.Add(cachedNodes[i]);
                            }
                            else
                            {
                                queryTruncated = true;
                                break;
                            }
                        }
                    }

                    return CreateReadOutcome(
                        target,
                        windowRef,
                        workerEpoch,
                        sinceSnapshotId,
                        persistSnapshot,
                        filteredNodes,
                        cachedTotalVisited,
                        truncated: queryTruncated);
                }

                Interlocked.Increment(ref _fullWalkCount);
                ct.ThrowIfCancellationRequested();

                bool useSubtreePrefetch =
                    (effectiveMaxDepth >= SubtreeMinDepth) &&
                    (hasQuery || effectiveMaxNodes >= SubtreeMinNodes) &&
                    !_incrementalOnlyWindows.ContainsKey(windowTrackKey);

                if (!allowChildrenFallback && !useSubtreePrefetch)
                {
                    return CreateReadOutcome(
                        target,
                        windowRef,
                        workerEpoch,
                        sinceSnapshotId,
                        persistSnapshot,
                        [],
                        0,
                        truncated: false);
                }

                long preWalkStructVer = 0;
                bool hasPreWalkVersion =
                    canReadEventCache &&
                    useSubtreePrefetch &&
                    _eventCache.TryCapturePreWalkStructureVersion(
                        windowTrackKey,
                        resolvedRootHwnd,
                        out preWalkStructVer);

                IUIAutomationElement startElement;
                IReadOnlyList<AncestorStep> initialParentChain;
                int initialSiblingIndex;
                double subtreeFetchMs = 0;
                long rootHwnd = resolvedRootHwnd;
                int startComIndex = -1;

                if (scopeElement.HasValue)
                {
                    (IUIAutomationElement? boundScope, SnapshotNodeRecord? scopeRecord, ErrorCode scopeErr) =
                        _verifier.ResolveForObservation(uia, target, scopeElement.Value, sharedResources);

                    if (scopeErr != ErrorCode.None || boundScope is null || scopeRecord is null)
                    {
                        UiaInteropHelpers.ReleaseComReference(boundScope);
                        throw new UiaOperationException(
                            scopeErr == ErrorCode.None ? ErrorCode.ERR_STALE_TARGET : scopeErr,
                            $"作用域元素 {scopeElement.Value} 无法绑定 ({scopeErr})。",
                            dispatched: false);
                    }

                    tempComObjects.Add(boundScope);
                    if (useSubtreePrefetch)
                    {
                        long fetchStart = Stopwatch.GetTimestamp();
                        try
                        {
                            startElement = boundScope.BuildUpdatedCache(subtreeCache);
                            subtreeFetchMs = (Stopwatch.GetTimestamp() - fetchStart) * 1000.0 / Stopwatch.Frequency;
                        }
                        catch (COMException ex) when (allowChildrenFallback && UiaInteropHelpers.IsTimeout(ex))
                        {
                            TrackIncrementalOnlyWindow(windowTrackKey);
                            useSubtreePrefetch = false;
                            startElement = boundScope.BuildUpdatedCache(childrenCache);
                        }
                    }
                    else
                    {
                        startElement = boundScope.BuildUpdatedCache(childrenCache);
                    }

                    startComIndex = tempComObjects.Count;
                    tempComObjects.Add(startElement);
                    initialParentChain = scopeRecord.AncestorChain.Count > 1
                        ? scopeRecord.AncestorChain.Take(scopeRecord.AncestorChain.Count - 1).ToArray()
                        : Array.Empty<AncestorStep>();
                    initialSiblingIndex = scopeRecord.AncestorChain.Count > 0
                        ? scopeRecord.AncestorChain[^1].SiblingIndex
                        : 0;
                }
                else
                {
                    rootHwnd = UiaInteropHelpers.ResolveEffectiveHwnd(target);
                    var rootHwndNative = new HWND((nint)rootHwnd);
                    if (useSubtreePrefetch)
                    {
                        long fetchStart = Stopwatch.GetTimestamp();
                        try
                        {
                            startElement = uia.ElementFromHandleBuildCache(rootHwndNative, subtreeCache);
                            subtreeFetchMs = (Stopwatch.GetTimestamp() - fetchStart) * 1000.0 / Stopwatch.Frequency;
                        }
                        catch (COMException ex) when (allowChildrenFallback && UiaInteropHelpers.IsTimeout(ex))
                        {
                            TrackIncrementalOnlyWindow(windowTrackKey);
                            useSubtreePrefetch = false;
                            startElement = uia.ElementFromHandleBuildCache(rootHwndNative, childrenCache);
                        }
                    }
                    else
                    {
                        startElement = uia.ElementFromHandleBuildCache(rootHwndNative, childrenCache);
                    }

                    if (startElement is null)
                    {
                        ErrorCode err = UiaInteropHelpers.IsTargetWindowAlive(target)
                            ? ErrorCode.ERR_STALE_TARGET
                            : ErrorCode.ERR_STALE_WINDOW;
                        throw new UiaOperationException(err, "无法获取目标窗口 UIA 根元素。", dispatched: false);
                    }

                    startComIndex = tempComObjects.Count;
                    tempComObjects.Add(startElement);
                    initialParentChain = Array.Empty<AncestorStep>();
                    initialSiblingIndex = 0;
                }

                bool allDescendantsPrefetched = useSubtreePrefetch;
                var queue = new Queue<TraversalQueueItem>();
                queue.Enqueue(new TraversalQueueItem(startElement, 0, initialParentChain, initialSiblingIndex, HasPrefetchedChildren: true, ComObjectIndex: startComIndex));

                var captured = new List<(ObservedElement Observed, SnapshotNodeRecord Record)>();
                bool collectFullCacheDuringQuery = hasQuery && canReadEventCache && allDescendantsPrefetched && hasPreWalkVersion;
                bool collectRetainedForCache = allDescendantsPrefetched && ((canWriteEventCache && !hasQuery) || collectFullCacheDuringQuery);
                var unfilteredForCache = collectFullCacheDuringQuery
                    ? new List<(ObservedElement Observed, SnapshotNodeRecord Record)>(64)
                    : null;
                var retainedElements = collectRetainedForCache ? new List<IUIAutomationElement?>(64) : null;
                var retainedTempIndices = collectRetainedForCache ? new List<int>(64) : null;
                var valueNodeIndices = collectRetainedForCache ? new List<int>(8) : null;
                bool unfilteredOverflowed = false;
                int totalVisited = 0;
                bool truncated = false;

                while (queue.Count > 0)
                {
                    BeforeNodeDequeueForTest?.Invoke(target, ct);
                    ct.ThrowIfCancellationRequested();
                    if (totalVisited >= visitBudget)
                    {
                        truncated = true;
                        break;
                    }

                    TraversalQueueItem item = queue.Dequeue();
                    CapturedNode? extracted;
                    try
                    {
                        extracted = ExtractCachedNode(item.Element, target.Generation, item.ParentChain, item.SiblingIndex);
                    }
                    catch (COMException ex) when (UiaInteropHelpers.IsElementNotAvailable(ex))
                    {
                        continue;
                    }

                    totalVisited++;
                    if (extracted is null)
                    {
                        continue;
                    }

                    if (!hasQuery && captured.Count >= effectiveMaxNodes)
                    {
                        truncated = true;
                        break;
                    }

                    if (unfilteredForCache is not null && !unfilteredOverflowed)
                    {
                        if (unfilteredForCache.Count < SubtreeEventCache.MaxCachedNodes)
                        {
                            if (valueNodeIndices is not null && !extracted.Record.IsPassword && extracted.HasValuePattern)
                            {
                                valueNodeIndices.Add(unfilteredForCache.Count);
                            }

                            unfilteredForCache.Add((extracted.Observed, extracted.Record));
                            retainedElements?.Add(item.Element);
                            retainedTempIndices?.Add(item.ComObjectIndex);
                        }
                        else
                        {
                            unfilteredOverflowed = true;
                        }
                    }

                    if (!hasQuery || MatchesQuery(extracted.Observed, trimmedQuery!))
                    {
                        if (captured.Count < effectiveMaxNodes)
                        {
                            if (!hasQuery && valueNodeIndices is not null && !extracted.Record.IsPassword && extracted.HasValuePattern)
                            {
                                valueNodeIndices.Add(captured.Count);
                            }

                            captured.Add((extracted.Observed, extracted.Record));
                            if (!hasQuery && retainedElements is not null && retainedTempIndices is not null)
                            {
                                retainedElements.Add(item.Element);
                                retainedTempIndices.Add(item.ComObjectIndex);
                            }
                        }
                        else
                        {
                            truncated = true;
                            break;
                        }
                    }

                    if (item.Depth < effectiveMaxDepth && !IsStrictlyLeafControlType(extracted.Observed.Fingerprint.ControlType))
                    {
                        if (hasQuery || captured.Count < effectiveMaxNodes)
                        {
                            EnqueueChildrenFast(
                                item.Element,
                                item.HasPrefetchedChildren,
                                allDescendantsPrefetched,
                                walker,
                                elementOnlyCache,
                                item.Depth + 1,
                                extracted.Record.AncestorChain,
                                queue,
                                visitBudget,
                                tempComObjects,
                                ref truncated);
                        }
                        else if (queue.Count == 0 && HasMoreChildren(item.Element, allDescendantsPrefetched, walker, tempComObjects))
                        {
                            truncated = true;
                        }
                    }
                    else if (item.Depth >= effectiveMaxDepth &&
                             !IsStrictlyLeafControlType(extracted.Observed.Fingerprint.ControlType) &&
                             HasMoreChildren(item.Element, allDescendantsPrefetched, walker, tempComObjects))
                    {
                        truncated = true;
                    }
                }

                if (allowChildrenFallback && useSubtreePrefetch && scopeElement is null)
                {
                    if ((truncated && totalVisited >= effectiveMaxNodes) || totalVisited > LargeTreeNodeThreshold)
                    {
                        TrackIncrementalOnlyWindow(windowTrackKey);
                    }
                    else if (subtreeFetchMs > SlowSubtreeThresholdMs)
                    {
                        if (_consecutiveSlowSubtreeCounts.Count >= MaxTrackedIncrementalWindows &&
                            !_consecutiveSlowSubtreeCounts.ContainsKey(windowTrackKey))
                        {
                            _consecutiveSlowSubtreeCounts.Clear();
                        }

                        int consecutiveSlow = _consecutiveSlowSubtreeCounts.AddOrUpdate(
                            windowTrackKey,
                            1,
                            static (_, count) => count + 1);
                        if (consecutiveSlow >= ConsecutiveSlowSubtreeLimit)
                        {
                            TrackIncrementalOnlyWindow(windowTrackKey);
                        }
                    }
                    else
                    {
                        _consecutiveSlowSubtreeCounts.TryRemove(windowTrackKey, out _);
                    }
                }

                BeforeEventCacheCommitForTest?.Invoke(target, ct);
                ct.ThrowIfCancellationRequested();

                if (canWriteEventCache && !hasQuery)
                {
                    if (allDescendantsPrefetched &&
                        !truncated &&
                        subtreeFetchMs <= SlowSubtreeThresholdMs &&
                        captured.Count <= SubtreeEventCache.MaxCachedNodes &&
                        !_incrementalOnlyWindows.ContainsKey(windowTrackKey))
                    {
                        IUIAutomationElement?[]? transferElements = retainedElements is not null && retainedElements.Count == captured.Count
                            ? retainedElements.ToArray()
                            : null;
                        bool tookOwnership = _eventCache.StoreOrUpdateAfterFullWalk(
                            uia,
                            target,
                            rootHwnd,
                            effectiveMaxNodes,
                            effectiveMaxDepth,
                            captured,
                            valueNodeIndices is not null ? valueNodeIndices.ToArray() : [],
                            totalVisited,
                            hasPreWalkVersion ? preWalkStructVer : null,
                            updateLastAccess: updateEventCacheLastAccess,
                            liveElements: transferElements);
                        if (tookOwnership && retainedTempIndices is not null)
                        {
                            for (int i = 0; i < retainedTempIndices.Count; i++)
                            {
                                int slot = retainedTempIndices[i];
                                if ((uint)slot < (uint)tempComObjects.Count)
                                {
                                    tempComObjects[slot] = string.Empty;
                                }
                            }
                        }
                    }
                    else if (allowChildrenFallback &&
                             (truncated ||
                              _incrementalOnlyWindows.ContainsKey(windowTrackKey) ||
                              captured.Count > SubtreeEventCache.MaxCachedNodes))
                    {
                        _eventCache.EvictWindowOnUiaThread(uia, windowTrackKey);
                    }
                }
                else if (collectFullCacheDuringQuery &&
                         unfilteredForCache is not null &&
                         !truncated &&
                         !unfilteredOverflowed &&
                         subtreeFetchMs <= SlowSubtreeThresholdMs &&
                         unfilteredForCache.Count > 0 &&
                         unfilteredForCache.Count <= SubtreeEventCache.MaxCachedNodes &&
                         !_incrementalOnlyWindows.ContainsKey(windowTrackKey))
                {
                    IUIAutomationElement?[]? transferElements = retainedElements is not null && retainedElements.Count == unfilteredForCache.Count
                        ? retainedElements.ToArray()
                        : null;
                    bool tookOwnership = _eventCache.StoreOrUpdateAfterFullWalk(
                        uia,
                        target,
                        rootHwnd,
                        Math.Max(DefaultMaxNodes, unfilteredForCache.Count),
                        effectiveMaxDepth,
                        unfilteredForCache,
                        valueNodeIndices is not null ? valueNodeIndices.ToArray() : [],
                        totalVisited,
                        preWalkStructVer,
                        updateLastAccess: true,
                        liveElements: transferElements);
                    if (tookOwnership && retainedTempIndices is not null)
                    {
                        for (int i = 0; i < retainedTempIndices.Count; i++)
                        {
                            int slot = retainedTempIndices[i];
                            if ((uint)slot < (uint)tempComObjects.Count)
                            {
                                tempComObjects[slot] = string.Empty;
                            }
                        }
                    }
                }

                return CreateReadOutcome(
                    target,
                    windowRef,
                    workerEpoch,
                    sinceSnapshotId,
                    persistSnapshot,
                    captured,
                    totalVisited,
                    truncated);
            }
            finally
            {
                UiaInteropHelpers.ReleaseComReference(localWalker);
                UiaInteropHelpers.ReleaseComReference(localCond);
            }
        }
        catch (UiaOperationException)
        {
            throw;
        }
        catch (COMException ex)
        {
            ErrorCode err = !UiaInteropHelpers.IsTargetWindowAlive(target)
                ? ErrorCode.ERR_STALE_WINDOW
                : UiaInteropHelpers.MapComException(ex, ErrorCode.ERR_STALE_TARGET);
            throw new UiaOperationException(err, $"遍历 UIA 树时发生 COM 异常 (0x{ex.HResult:X8}): {ex.Message}", dispatched: true, ex);
        }
        finally
        {
            UiaInteropHelpers.ReleaseAllComReferences(tempComObjects);
        }
    }

    private TreeReadOutcome CreateReadOutcome(
        WindowIdentity target,
        WindowRef windowRef,
        int workerEpoch,
        string? sinceSnapshotId,
        bool persistSnapshot,
        List<(ObservedElement Observed, SnapshotNodeRecord Record)> captured,
        int totalVisited,
        bool truncated)
    {
        DateTimeOffset now = DateTimeOffset.UtcNow;
        WindowRef effectiveWindowRef = string.IsNullOrWhiteSpace(windowRef.Value)
            ? new WindowRef($"w_gen_{target.Generation}")
            : windowRef;

        if (persistSnapshot)
        {
            StoredSnapshot? previous = null;
            if (!string.IsNullOrWhiteSpace(sinceSnapshotId))
            {
                _ = _snapshotStore.TryGetSnapshot(target, sinceSnapshotId, out previous);
            }

            StoredSnapshot saved = _snapshotStore.SaveSnapshot(target, captured, now);
            string? diffJson = SnapshotStore.BuildSnapshotDiffJson(previous, saved);
            var records = new List<SnapshotNodeRecord>(saved.Elements.Count);
            for (int i = 0; i < saved.Elements.Count; i++)
            {
                if (saved.NodesByIndex.TryGetValue(i + 1, out SnapshotNodeRecord? rec))
                {
                    records.Add(rec);
                }
            }

            var summary = new ElementSnapshotSummary(
                SnapshotId: saved.SnapshotId,
                SnapshotSeq: saved.SnapshotSeq,
                WindowRef: effectiveWindowRef,
                WindowGeneration: target.Generation,
                WorkerEpoch: workerEpoch,
                CapturedAtUtc: saved.CapturedAtUtc,
                Elements: saved.Elements,
                Truncated: truncated,
                TotalVisited: totalVisited);

            return new TreeReadOutcome(summary, diffJson, totalVisited, saved.Elements.Count, records);
        }

        var elements = new List<ObservedElement>(captured.Count);
        var unpersistedRecords = new List<SnapshotNodeRecord>(captured.Count);
        for (int i = 0; i < captured.Count; i++)
        {
            var tmpRef = new ElementRef(1, i + 1);
            elements.Add(captured[i].Observed with { Ref = tmpRef });
            unpersistedRecords.Add(captured[i].Record with { Ref = tmpRef });
        }

        var unpersistedSummary = new ElementSnapshotSummary(
            SnapshotId: "s0",
            SnapshotSeq: 0,
            WindowRef: effectiveWindowRef,
            WindowGeneration: target.Generation,
            WorkerEpoch: workerEpoch,
            CapturedAtUtc: now,
            Elements: elements,
            Truncated: truncated,
            TotalVisited: totalVisited);

        return new TreeReadOutcome(unpersistedSummary, null, totalVisited, elements.Count, unpersistedRecords);
    }

    internal static IUIAutomationCacheRequest CreateStandardCacheRequest(
        IUIAutomation2 uia,
        TreeScope treeScope = TreeScope.TreeScope_Element,
        IUIAutomationCondition? treeFilter = null)
    {
        IUIAutomationCacheRequest cache = uia.CreateCacheRequest();
        cache.TreeScope = treeScope;
        if (treeFilter is not null)
        {
            cache.TreeFilter = treeFilter;
        }
        cache.AddProperty(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_ControlTypePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_AutomationIdPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_NamePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsEnabledPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsPasswordPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsInvokePatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsValuePatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_ValueIsReadOnlyPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsTogglePatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsSelectionItemPatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsExpandCollapsePatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsScrollPatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsScrollItemPatternAvailablePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_NativeWindowHandlePropertyId);
        return cache;
    }

    internal static IUIAutomationCacheRequest CreateVerifyCacheRequest(IUIAutomation2 uia)
    {
        IUIAutomationCacheRequest cache = uia.CreateCacheRequest();
        cache.TreeScope = TreeScope.TreeScope_Element;
        cache.AddProperty(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_ControlTypePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_AutomationIdPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_NamePropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsEnabledPropertyId);
        cache.AddProperty(UIA_PROPERTY_ID.UIA_IsPasswordPropertyId);
        return cache;
    }

    internal static CapturedNode? ExtractCachedNodeForTest(
        object cachedElement,
        long windowGeneration,
        bool requireRuntimeIdReadSuccess) =>
        ExtractCachedNode(
            (IUIAutomationElement)cachedElement,
            windowGeneration,
            [],
            siblingIndex: 0,
            includeValuePreview: true,
            requireRuntimeIdReadSuccess: requireRuntimeIdReadSuccess);

    internal static CapturedNode? ExtractCachedNode(
        IUIAutomationElement cachedElement,
        long windowGeneration,
        IReadOnlyList<AncestorStep> parentChain,
        int siblingIndex,
        bool includeValuePreview = true,
        bool requireRuntimeIdReadSuccess = false)
    {
        UIA_CONTROLTYPE_ID controlTypeId = cachedElement.CachedControlType;
        string controlType = UiaInteropHelpers.MapControlTypeName(controlTypeId);
        string automationId = UiaInteropHelpers.ReadAndFreeBstr(cachedElement.CachedAutomationId);
        string name = UiaInteropHelpers.ReadAndFreeBstr(cachedElement.CachedName);
        bool isEnabled = cachedElement.CachedIsEnabled;
        bool isOffscreen = cachedElement.CachedIsOffscreen;
        bool isPassword = cachedElement.CachedIsPassword;
        ScreenRect bounds = UiaInteropHelpers.ToScreenRect(cachedElement.CachedBoundingRectangle);
        bool runtimeIdReadOk = UiaInteropHelpers.TryReadCachedRuntimeId(cachedElement, out int[] runtimeId);
        if (requireRuntimeIdReadSuccess && !runtimeIdReadOk)
        {
            return null;
        }

        var chain = new AncestorStep[parentChain.Count + 1];
        for (int i = 0; i < parentChain.Count; i++)
        {
            chain[i] = parentChain[i];
        }

        chain[^1] = new AncestorStep(controlType, automationId, name, siblingIndex);
        string ancestorPathHash = UiaInteropHelpers.ComputeAncestorPathHash(chain);

        bool canInvoke = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsInvokePatternAvailablePropertyId);
        bool hasValue = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsValuePatternAvailablePropertyId);
        bool valueReadOnly = hasValue && UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_ValueIsReadOnlyPropertyId);
        bool canToggle = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsTogglePatternAvailablePropertyId);
        bool canSelect = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsSelectionItemPatternAvailablePropertyId);
        bool canExpandCollapse = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsExpandCollapsePatternAvailablePropertyId);
        bool canScroll = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsScrollPatternAvailablePropertyId);
        bool canScrollItem = UiaInteropHelpers.TryGetCachedBool(cachedElement, UIA_PROPERTY_ID.UIA_IsScrollItemPatternAvailablePropertyId);

        var supportedActions = new List<ActionKind>(8);
        if (canInvoke) supportedActions.Add(ActionKind.Invoke);
        if (hasValue && !valueReadOnly) supportedActions.Add(ActionKind.SetText);
        if (canToggle) supportedActions.Add(ActionKind.Toggle);
        if (canSelect) supportedActions.Add(ActionKind.Select);
        if (canExpandCollapse)
        {
            supportedActions.Add(ActionKind.Expand);
            supportedActions.Add(ActionKind.Collapse);
        }

        if (canScroll) supportedActions.Add(ActionKind.Scroll);
        if (canScrollItem) supportedActions.Add(ActionKind.ScrollIntoView);

        // 密码控件安全约束：一旦 IsPassword 为 true，严禁读取 ValuePattern.CurrentValue，SafeValuePreview 必须为 null。
        string? safeValuePreview = null;
        if (includeValuePreview && !isPassword && hasValue)
        {
            safeValuePreview = TryReadNonPasswordValuePreview(cachedElement, skipPasswordCheck: false);
        }

        var fingerprint = new ElementFingerprint(
            RuntimeId: runtimeId,
            ControlType: controlType,
            AutomationId: automationId,
            Name: name,
            AncestorPathHash: ancestorPathHash,
            WindowGeneration: windowGeneration,
            Bounds: bounds);

        var placeholderRef = new ElementRef(1, 1);
        var observed = new ObservedElement(
            Ref: placeholderRef,
            Fingerprint: fingerprint,
            IsEnabled: isEnabled,
            IsOffscreen: isOffscreen,
            IsPassword: isPassword,
            SupportedActions: supportedActions,
            SafeValuePreview: safeValuePreview);

        long nativeHwnd = TryReadCachedNativeWindowHandle(cachedElement);
        var record = new SnapshotNodeRecord(
            Ref: placeholderRef,
            Fingerprint: fingerprint,
            RuntimeId: runtimeId,
            IsPassword: isPassword,
            IsEnabled: isEnabled,
            IsOffscreen: isOffscreen,
            AncestorChain: chain,
            SupportedActions: supportedActions,
            SafeValuePreview: safeValuePreview,
            ClassName: null,
            FrameworkId: null,
            NativeWindowHandle: nativeHwnd);

        return new CapturedNode(observed, record, HasValuePattern: hasValue);
    }

    private static unsafe long TryReadCachedNativeWindowHandle(IUIAutomationElement element)
    {
        try
        {
            return (long)element.CachedNativeWindowHandle.Value;
        }
        catch
        {
            return 0;
        }
    }

    private static string? TryReadNonPasswordValuePreview(IUIAutomationElement element, bool skipPasswordCheck = false)
    {
        IUIAutomationValuePattern? valuePattern = null;
        try
        {
            if (!skipPasswordCheck && element.CurrentIsPassword)
            {
                return null;
            }

            object? rawObj = element.GetCurrentPropertyValue(UIA_PROPERTY_ID.UIA_ValueValuePropertyId);
            if (rawObj is string rawValue)
            {
                return UiaInteropHelpers.TruncateSafeValuePreview(rawValue);
            }

            UiaInteropHelpers.ReleaseComReference(rawObj);

            if (element.GetCurrentPattern(UIA_PATTERN_ID.UIA_ValuePatternId) is IUIAutomationValuePattern vp)
            {
                valuePattern = vp;
                if (!skipPasswordCheck && element.CurrentIsPassword)
                {
                    return null;
                }

                string raw = UiaInteropHelpers.ReadAndFreeBstr(vp.CurrentValue);
                return UiaInteropHelpers.TruncateSafeValuePreview(raw);
            }
        }
        catch
        {
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(valuePattern);
        }

        return null;
    }

    private static bool MatchesQuery(ObservedElement element, string query)
    {
        return element.Fingerprint.Name.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               element.Fingerprint.AutomationId.Contains(query, StringComparison.OrdinalIgnoreCase) ||
               element.Fingerprint.ControlType.Contains(query, StringComparison.OrdinalIgnoreCase);
    }

    internal static bool IsStrictlyLeafControlType(string controlType) =>
        controlType is "Text" or "Image" or "Separator" or "ProgressBar" or "Thumb";

    private void TrackIncrementalOnlyWindow((long Hwnd, long Generation) key)
    {
        if (_incrementalOnlyWindows.Count >= MaxTrackedIncrementalWindows)
        {
            _incrementalOnlyWindows.Clear();
        }

        _incrementalOnlyWindows.TryAdd(key, 0);
        _consecutiveSlowSubtreeCounts.TryRemove(key, out _);
    }

    private static void EnqueueChildrenFast(
        IUIAutomationElement parent,
        bool hasPrefetchedChildren,
        bool allDescendantsPrefetched,
        IUIAutomationTreeWalker walker,
        IUIAutomationCacheRequest elementCache,
        int childDepth,
        IReadOnlyList<AncestorStep> parentChain,
        Queue<TraversalQueueItem> queue,
        int visitBudget,
        List<object> tempComObjects,
        ref bool truncated)
    {
        int queueHardLimit = Math.Max(visitBudget * 2, 1600);
        if (hasPrefetchedChildren)
        {
            IUIAutomationElementArray? children = null;
            try
            {
                children = parent.GetCachedChildren();
                if (children is not null)
                {
                    tempComObjects.Add(children);
                    int count = children.Length;
                    for (int i = 0; i < count; i++)
                    {
                        if (queue.Count >= queueHardLimit)
                        {
                            truncated = true;
                            break;
                        }

                        IUIAutomationElement? child;
                        try
                        {
                            child = children.GetElement(i);
                        }
                        catch (COMException)
                        {
                            truncated = true;
                            continue;
                        }

                        if (child is null)
                        {
                            continue;
                        }

                        int childComIndex = tempComObjects.Count;
                        tempComObjects.Add(child);
                        queue.Enqueue(new TraversalQueueItem(child, childDepth, parentChain, i, HasPrefetchedChildren: allDescendantsPrefetched, ComObjectIndex: childComIndex));
                    }

                    return;
                }
            }
            catch (COMException)
            {
                truncated = true;
            }

            if (allDescendantsPrefetched)
            {
                return;
            }
        }

        IUIAutomationElement? walkedChild;
        try
        {
            walkedChild = walker.GetFirstChildElementBuildCache(parent, elementCache);
        }
        catch (COMException ex) when (UiaInteropHelpers.IsElementNotAvailable(ex))
        {
            return;
        }

        int siblingIndex = 0;
        while (walkedChild is not null)
        {
            int walkedComIndex = tempComObjects.Count;
            tempComObjects.Add(walkedChild);
            if (queue.Count >= queueHardLimit)
            {
                truncated = true;
                break;
            }

            queue.Enqueue(new TraversalQueueItem(walkedChild, childDepth, parentChain, siblingIndex, HasPrefetchedChildren: false, ComObjectIndex: walkedComIndex));
            siblingIndex++;

            try
            {
                walkedChild = walker.GetNextSiblingElementBuildCache(walkedChild, elementCache);
            }
            catch (COMException ex) when (UiaInteropHelpers.IsElementNotAvailable(ex))
            {
                break;
            }
        }
    }

    private static bool HasMoreChildren(
        IUIAutomationElement element,
        bool allDescendantsPrefetched,
        IUIAutomationTreeWalker walker,
        List<object> tempComObjects)
    {
        if (allDescendantsPrefetched)
        {
            try
            {
                IUIAutomationElementArray? cachedChildren = element.GetCachedChildren();
                if (cachedChildren is not null)
                {
                    tempComObjects.Add(cachedChildren);
                    return cachedChildren.Length > 0;
                }
            }
            catch
            {
            }

            return false;
        }

        return HasFirstChild(walker, element);
    }

    private static bool HasFirstChild(IUIAutomationTreeWalker walker, IUIAutomationElement element)
    {
        IUIAutomationElement? first = null;
        try
        {
            first = walker.GetFirstChildElement(element);
            return first is not null;
        }
        catch
        {
            return false;
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(first);
        }
    }

    internal sealed record CapturedNode(
        ObservedElement Observed,
        SnapshotNodeRecord Record,
        bool HasValuePattern = false);

    private readonly record struct TraversalQueueItem(
        IUIAutomationElement Element,
        int Depth,
        IReadOnlyList<AncestorStep> ParentChain,
        int SiblingIndex,
        bool HasPrefetchedChildren,
        int ComObjectIndex = -1);
}
