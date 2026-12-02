using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

/// <summary>
/// 基于 UIA 原生事件监听与无锁单调版本号的子树缓存：
/// - 彻底移除 ValueValue 事件订阅（零 COM VARIANT 明文封送进托管回调）；
/// - 采用两步预热消除冷启动订阅盲窗：首次全树遍历仅挂载事件监听（不发布未覆盖快照），第二次起持有有效遍历前版本号方发布；
/// - 无 SetText 特殊保留特判：全部已派发写动作均在 UiaThread 内同步失效整窗缓存，再由 Worker 写后空闲路径按完整 16 属性全树预刷（不分配序号）；
/// - 命中路径先验根窗口句柄与结构/几何版本，再实时刷新最多 8 个非密码值控件（先查 IsPassword 与三项指纹）并统一复核提交；
/// - 全部 COM 解绑与引用释放仅在 UiaThread 上以 ReleaseComReference 执行，杜绝共享 RCW 误毁与跨线程释放。
/// </summary>
internal sealed unsafe class SubtreeEventCache
{
    internal const int MaxCachedWindows = 16;
    internal const double HardTtlMs = 4000.0;
    internal const double IdleEvictMs = 30_000.0;
    internal const int MaxCachedNodes = 250;
    internal const int MaxFastRefreshValueNodes = 8;

    private static readonly UIA_PROPERTY_ID[] WatchedPropertyIds =
    [
        UIA_PROPERTY_ID.UIA_NamePropertyId,
        UIA_PROPERTY_ID.UIA_AutomationIdPropertyId,
        UIA_PROPERTY_ID.UIA_ControlTypePropertyId,
        UIA_PROPERTY_ID.UIA_IsEnabledPropertyId,
        UIA_PROPERTY_ID.UIA_IsOffscreenPropertyId,
        UIA_PROPERTY_ID.UIA_IsPasswordPropertyId,
        UIA_PROPERTY_ID.UIA_BoundingRectanglePropertyId,
        UIA_PROPERTY_ID.UIA_ValueIsReadOnlyPropertyId,
        UIA_PROPERTY_ID.UIA_ToggleToggleStatePropertyId,
        UIA_PROPERTY_ID.UIA_SelectionItemIsSelectedPropertyId,
        UIA_PROPERTY_ID.UIA_ExpandCollapseExpandCollapseStatePropertyId
    ];

    private readonly ConcurrentDictionary<(long Hwnd, long Generation), WindowCacheEntry> _entries = new();
    private long _fastPathHitCount;

    internal long FastPathHitCount => Interlocked.Read(ref _fastPathHitCount);

    internal bool TryGetCacheTimestampsForTest((long Hwnd, long Generation) key, out long cachedAtTicks, out long lastAccessTicks)
    {
        if (_entries.TryGetValue(key, out WindowCacheEntry? entry))
        {
            cachedAtTicks = entry.CachedAtTicks;
            lastAccessTicks = entry.LastAccessTicks;
            return true;
        }

        cachedAtTicks = 0;
        lastAccessTicks = 0;
        return false;
    }

    internal bool TryGetCacheStateForTest(
        (long Hwnd, long Generation) key,
        out bool hasEntry,
        out bool hasBaseline,
        out long capturedVersion,
        out long liveVersion)
    {
        if (_entries.TryGetValue(key, out WindowCacheEntry? entry))
        {
            hasEntry = true;
            hasBaseline = entry.HasBaselineSnapshot;
            capturedVersion = entry.CapturedStructureVersion;
            liveVersion = Interlocked.Read(ref entry.Flags.StructureEventVersion);
            return true;
        }

        hasEntry = false;
        hasBaseline = false;
        capturedVersion = 0;
        liveVersion = 0;
        return false;
    }

    internal void BackdateLastAccessForTest((long Hwnd, long Generation) key, double secondsAgo)
    {
        if (_entries.TryGetValue(key, out WindowCacheEntry? entry))
        {
            long deltaTicks = (long)(secondsAgo * Stopwatch.Frequency);
            entry.LastAccessTicks = Stopwatch.GetTimestamp() - deltaTicks;
        }
    }

    /// <summary>
    /// 在全树 BuildCache 开始前读取当前窗口健康条目的线性化结构版本号，避免吞掉遍历并发窗口期事件。
    /// </summary>
    internal bool TryCapturePreWalkStructureVersion(
        (long Hwnd, long Generation) key,
        long rootHwnd,
        out long structureVersion)
    {
        if (rootHwnd != 0 &&
            _entries.TryGetValue(key, out WindowCacheEntry? entry) &&
            entry.RootHwnd == rootHwnd &&
            Volatile.Read(ref entry.Flags.WindowClosed) == 0 &&
            Volatile.Read(ref entry.Flags.HandlerFaulted) == 0)
        {
            structureVersion = Interlocked.Read(ref entry.Flags.StructureEventVersion);
            return true;
        }

        structureVersion = 0;
        return false;
    }

    /// <summary>
    /// 仅在 UiaThread 上调用：判断已订阅窗口缓存是否需后台预刷，并返回原有观察尺寸与遍历前结构版本号。
    /// </summary>
    internal bool TryPrepareBackgroundRefresh(
        (long Hwnd, long Generation) key,
        long rootHwnd,
        out int requestedMaxNodes,
        out int requestedMaxDepth,
        out long preWalkStructureVersion)
    {
        if (rootHwnd != 0 &&
            _entries.TryGetValue(key, out WindowCacheEntry? entry) &&
            entry.RootHwnd == rootHwnd &&
            Volatile.Read(ref entry.Flags.WindowClosed) == 0 &&
            Volatile.Read(ref entry.Flags.HandlerFaulted) == 0 &&
            entry.RequestedMaxNodes > 0 &&
            entry.RequestedMaxDepth > 0 &&
            Stopwatch.GetElapsedTime(entry.LastAccessTicks).TotalMilliseconds <= IdleEvictMs)
        {
            long currentVersion = Interlocked.Read(ref entry.Flags.StructureEventVersion);
            if (!entry.HasBaselineSnapshot ||
                currentVersion != entry.CapturedStructureVersion ||
                Stopwatch.GetElapsedTime(entry.CachedAtTicks).TotalMilliseconds > HardTtlMs)
            {
                requestedMaxNodes = entry.RequestedMaxNodes;
                requestedMaxDepth = entry.RequestedMaxDepth;
                preWalkStructureVersion = currentVersion;
                return true;
            }
        }

        requestedMaxNodes = 0;
        requestedMaxDepth = 0;
        preWalkStructureVersion = 0;
        return false;
    }

    internal bool TryGetStaleRefreshParameters(
        (long Hwnd, long Generation) key,
        long rootHwnd,
        out int requestedMaxNodes,
        out int requestedMaxDepth)
    {
        return TryPrepareBackgroundRefresh(key, rootHwnd, out requestedMaxNodes, out requestedMaxDepth, out _);
    }

    /// <summary>
    /// 仅在 UiaThread 上调用：尝试复用事件缓存并对非密码值控件做严格密码/指纹校验下的局部实时刷新。
    /// </summary>
    internal bool TryReuseOrRefresh(
        IUIAutomation2 uia,
        WindowIdentity target,
        long rootHwnd,
        int requestedMaxNodes,
        int requestedMaxDepth,
        IUIAutomationCacheRequest elementOnlyCache,
        out List<(ObservedElement Observed, SnapshotNodeRecord Record)>? nodes,
        out int totalVisited)
    {
        nodes = null;
        totalVisited = 0;

        var key = (target.Hwnd, target.Generation);
        if (!_entries.TryGetValue(key, out WindowCacheEntry? entry))
        {
            return false;
        }

        if (Volatile.Read(ref entry.Flags.WindowClosed) != 0 ||
            Volatile.Read(ref entry.Flags.HandlerFaulted) != 0 ||
            rootHwnd == 0 ||
            entry.RootHwnd != rootHwnd)
        {
            EvictWindowOnUiaThread(uia, key);
            return false;
        }

        if (!entry.HasBaselineSnapshot ||
            (entry.RequestedMaxNodes != requestedMaxNodes && requestedMaxNodes < entry.Nodes.Count) ||
            requestedMaxDepth > entry.RequestedMaxDepth ||
            entry.ValueNodeIndices.Length > MaxFastRefreshValueNodes)
        {
            return false;
        }

        if (Stopwatch.GetElapsedTime(entry.CachedAtTicks).TotalMilliseconds > HardTtlMs)
        {
            return false;
        }

        if (Interlocked.Read(ref entry.Flags.StructureEventVersion) != entry.CapturedStructureVersion)
        {
            return false;
        }

        ScreenRect liveBounds = WindowIdentityResolver.GetExtendedFrameBounds(target.Hwnd);
        WindowVisualState liveVisualState = WindowIdentityResolver.GetVisualState(target.Hwnd);
        if (liveBounds != entry.WindowBounds || liveVisualState != entry.VisualState)
        {
            Interlocked.Increment(ref entry.Flags.StructureEventVersion);
            return false;
        }

        var workingNodes = new List<(ObservedElement Observed, SnapshotNodeRecord Record)>(entry.Nodes);
        for (int i = 0; i < entry.ValueNodeIndices.Length; i++)
        {
            if (!TryRefreshSingleNode(uia, target, entry, workingNodes, entry.ValueNodeIndices[i], elementOnlyCache))
            {
                Interlocked.Increment(ref entry.Flags.StructureEventVersion);
                return false;
            }
        }

        // 统一最终提交校验：核验全部实时刷新后结构版本、关闭位与异常位均未变动，再提交副本。
        if (Interlocked.Read(ref entry.Flags.StructureEventVersion) != entry.CapturedStructureVersion ||
            Volatile.Read(ref entry.Flags.WindowClosed) != 0 ||
            Volatile.Read(ref entry.Flags.HandlerFaulted) != 0)
        {
            return false;
        }

        entry.Nodes = workingNodes;
        entry.LastAccessTicks = Stopwatch.GetTimestamp();
        Interlocked.Increment(ref _fastPathHitCount);
        nodes = new List<(ObservedElement Observed, SnapshotNodeRecord Record)>(workingNodes);
        totalVisited = entry.TotalVisited;
        return true;
    }

    /// <summary>
    /// 仅在 UiaThread 上调用：当窗口事件缓存处于完全干净态（零结构事件、未过期、非截断）且目标 RuntimeId 唯一时，
    /// 返回已持有的活 <see cref="IUIAutomationElement"/> 借用引用，供重绑定热路径跳过整棵子树扫描。
    /// 调用方严禁释放返回值（由 <see cref="SubtreeEventCache"/> 统一管理生命周期）。
    /// </summary>
    internal IUIAutomationElement? TryGetCleanLiveElement(WindowIdentity target, int[] runtimeId)
    {
        if (runtimeId is null || runtimeId.Length == 0)
        {
            return null;
        }

        var key = (target.Hwnd, target.Generation);
        if (!_entries.TryGetValue(key, out WindowCacheEntry? entry))
        {
            return null;
        }

        if (!entry.HasBaselineSnapshot ||
            Volatile.Read(ref entry.Flags.WindowClosed) != 0 ||
            Volatile.Read(ref entry.Flags.HandlerFaulted) != 0 ||
            Stopwatch.GetElapsedTime(entry.CachedAtTicks).TotalMilliseconds > HardTtlMs ||
            Interlocked.Read(ref entry.Flags.StructureEventVersion) != entry.CapturedStructureVersion)
        {
            return null;
        }

        return entry.UniqueElementByRuntimeId.TryGetValue(new RuntimeIdKey(runtimeId), out IUIAutomationElement? element)
            ? element
            : null;
    }

    /// <summary>
    /// 仅在 UiaThread 上调用：全树实时遍历完成后挂载监听或提交已具遍历前版本号的线性化快照。
    /// 返回 <c>true</c> 表示已接管 <paramref name="liveElements"/> 内 COM 引用所有权（调用方不得重复释放）。
    /// </summary>
    internal bool StoreOrUpdateAfterFullWalk(
        IUIAutomation2 uia,
        WindowIdentity target,
        long rootHwnd,
        int requestedMaxNodes,
        int requestedMaxDepth,
        List<(ObservedElement Observed, SnapshotNodeRecord Record)> captured,
        int[] valueNodeIndices,
        int totalVisited,
        long? preWalkStructureVersion,
        bool updateLastAccess = true,
        IUIAutomationElement?[]? liveElements = null)
    {
        EvictIdleWindowsOnUiaThread(uia);

        var key = (target.Hwnd, target.Generation);
        if (captured.Count == 0 ||
            captured.Count > MaxCachedNodes ||
            rootHwnd == 0 ||
            valueNodeIndices.Length > MaxFastRefreshValueNodes)
        {
            EvictWindowOnUiaThread(uia, key);
            return false;
        }

        if (!WindowIdentityResolver.IsWindowValid(target.Hwnd))
        {
            EvictWindowOnUiaThread(uia, key);
            return false;
        }

        ScreenRect windowBounds = WindowIdentityResolver.GetExtendedFrameBounds(target.Hwnd);
        WindowVisualState visualState = WindowIdentityResolver.GetVisualState(target.Hwnd);
        long nowTicks = Stopwatch.GetTimestamp();

        if (_entries.TryGetValue(key, out WindowCacheEntry? existing))
        {
            bool eligibleExisting =
                Volatile.Read(ref existing.Flags.WindowClosed) == 0 &&
                Volatile.Read(ref existing.Flags.HandlerFaulted) == 0 &&
                existing.RootHwnd == rootHwnd &&
                Stopwatch.GetElapsedTime(existing.LastAccessTicks).TotalMilliseconds <= IdleEvictMs;

            if (eligibleExisting)
            {
                if (preWalkStructureVersion.HasValue)
                {
                    ReleaseEntryLiveElements(existing);
                    existing.Nodes = new List<(ObservedElement Observed, SnapshotNodeRecord Record)>(captured);
                    existing.ValueNodeIndices = valueNodeIndices;
                    existing.WindowBounds = windowBounds;
                    existing.VisualState = visualState;
                    existing.RequestedMaxNodes = requestedMaxNodes;
                    existing.RequestedMaxDepth = requestedMaxDepth;
                    existing.TotalVisited = totalVisited;
                    existing.CapturedStructureVersion = preWalkStructVerValue(preWalkStructureVersion.Value);
                    existing.HasBaselineSnapshot = true;
                    existing.CachedAtTicks = nowTicks;
                    if (updateLastAccess)
                    {
                        existing.LastAccessTicks = nowTicks;
                    }

                    bool tookOwnership = false;
                    if (liveElements is not null && liveElements.Length == captured.Count)
                    {
                        existing.LiveElements = liveElements;
                        existing.UniqueElementByRuntimeId = BuildUniqueElementMap(captured, liveElements);
                        tookOwnership = true;
                    }

                    return tookOwnership;
                }
                else
                {
                    ReleaseEntryLiveElements(existing);
                    existing.RequestedMaxNodes = requestedMaxNodes;
                    existing.RequestedMaxDepth = requestedMaxDepth;
                    existing.HasBaselineSnapshot = false;
                    if (updateLastAccess)
                    {
                        existing.LastAccessTicks = nowTicks;
                    }
                }

                return false;
            }

            EvictWindowOnUiaThread(uia, key);
        }

        // 后台刷新绝不能在条目缺失或已超过空闲驱逐阈值后新建或复活缓存窗口
        if (!updateLastAccess)
        {
            return false;
        }

        static long preWalkStructVerValue(long v) => v;

        while (_entries.Count >= MaxCachedWindows)
        {
            if (!TryFindLeastRecentlyUsedKey(out (long Hwnd, long Generation) oldestKey))
            {
                break;
            }

            EvictWindowOnUiaThread(uia, oldestKey);
        }

        IUIAutomationElement? liveRoot = null;
        try
        {
            liveRoot = uia.ElementFromHandle(new HWND((nint)rootHwnd));
        }
        catch (COMException)
        {
            liveRoot = null;
        }

        if (liveRoot is null)
        {
            return false;
        }

        var flags = new WindowDirtyFlags();
        var sink = new WindowEventSink(flags);
        var created = new WindowCacheEntry(rootHwnd, flags, sink, liveRoot)
        {
            RequestedMaxNodes = requestedMaxNodes,
            RequestedMaxDepth = requestedMaxDepth,
            HasBaselineSnapshot = false,
            CachedAtTicks = nowTicks,
            LastAccessTicks = nowTicks
        };

        try
        {
            uia.AddStructureChangedEventHandler(liveRoot, TreeScope.TreeScope_Subtree, null!, sink);
            created.StructHooked = true;

            fixed (UIA_PROPERTY_ID* pProps = WatchedPropertyIds)
            {
                uia.AddPropertyChangedEventHandlerNativeArray(
                    liveRoot,
                    TreeScope.TreeScope_Subtree,
                    null!,
                    sink,
                    pProps,
                    WatchedPropertyIds.Length);
            }

            created.PropHooked = true;

            uia.AddAutomationEventHandler(
                UIA_EVENT_ID.UIA_Window_WindowClosedEventId,
                liveRoot,
                TreeScope.TreeScope_Element,
                null!,
                sink);
            created.CloseHooked = true;
        }
        catch
        {
            UnhookAndReleaseEntry(uia, created);
            return false;
        }

        if (Volatile.Read(ref flags.WindowClosed) != 0 ||
            Volatile.Read(ref flags.HandlerFaulted) != 0)
        {
            UnhookAndReleaseEntry(uia, created);
            return false;
        }

        // 冷启动/重装仅先完成事件监听挂载（HasBaselineSnapshot=false）；下次 full walk 再凭遍历前版本线性化入库，杜绝订阅盲窗。
        _entries[key] = created;
        return false;
    }

    internal void InvalidateWindow(WindowIdentity target)
    {
        if (_entries.TryGetValue((target.Hwnd, target.Generation), out WindowCacheEntry? entry))
        {
            Interlocked.Increment(ref entry.Flags.StructureEventVersion);
        }
    }

    internal void EvictWindowOnUiaThread(IUIAutomation2 uia, (long Hwnd, long Generation) key)
    {
        if (_entries.TryRemove(key, out WindowCacheEntry? entry))
        {
            UnhookAndReleaseEntry(uia, entry);
        }
    }

    internal void ClearAllOnUiaThread(IUIAutomation2 uia)
    {
        foreach ((long Hwnd, long Generation) key in _entries.Keys)
        {
            if (_entries.TryRemove(key, out WindowCacheEntry? entry))
            {
                UnhookAndReleaseEntry(uia, entry);
            }
        }

        try
        {
            uia.RemoveAllEventHandlers();
        }
        catch
        {
        }
    }

    private void EvictIdleWindowsOnUiaThread(IUIAutomation2 uia)
    {
        foreach (KeyValuePair<(long Hwnd, long Generation), WindowCacheEntry> pair in _entries)
        {
            if (Stopwatch.GetElapsedTime(pair.Value.LastAccessTicks).TotalMilliseconds > IdleEvictMs)
            {
                EvictWindowOnUiaThread(uia, pair.Key);
            }
        }
    }

    private static bool TryRefreshSingleNode(
        IUIAutomation2 uia,
        WindowIdentity target,
        WindowCacheEntry entry,
        List<(ObservedElement Observed, SnapshotNodeRecord Record)> workingNodes,
        int nodeIndex,
        IUIAutomationCacheRequest elementOnlyCache)
    {
        if ((uint)nodeIndex >= (uint)workingNodes.Count)
        {
            return false;
        }

        SnapshotNodeRecord rec = workingNodes[nodeIndex].Record;
        if (rec.RuntimeId.Length == 0 || rec.IsPassword)
        {
            return false;
        }

        IUIAutomationCondition? ridCond = null;
        IUIAutomationElement? liveEl = null;
        try
        {
            // 快路径：直接对缓存中已持有的活节点引用执行单节点 BuildUpdatedCache，彻底消除 N+1 跨进程子树扫描。
            if ((uint)nodeIndex < (uint)entry.LiveElements.Length &&
                entry.LiveElements[nodeIndex] is { } cachedLiveEl)
            {
                try
                {
                    liveEl = cachedLiveEl.BuildUpdatedCache(elementOnlyCache);
                }
                catch (COMException)
                {
                    liveEl = null;
                }
            }

            if (liveEl is null)
            {
                ridCond = uia.CreatePropertyCondition(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId, rec.RuntimeId);
                liveEl = entry.LiveRoot.FindFirstBuildCache(TreeScope.TreeScope_Children, ridCond, elementOnlyCache);
                if (liveEl is null)
                {
                    liveEl = entry.LiveRoot.FindFirstBuildCache(TreeScope.TreeScope_Subtree, ridCond, elementOnlyCache);
                }
            }

            // 密码与三项指纹前置校验：必须在任何 ExtractCachedNode / 读取 Value 前完成。
            if (liveEl is null || liveEl.CachedIsPassword || liveEl.CurrentIsPassword)
            {
                return false;
            }

            if (!UiaInteropHelpers.TryReadCachedRuntimeId(liveEl, out int[] liveRid) ||
                !liveRid.AsSpan().SequenceEqual(rec.RuntimeId))
            {
                return false;
            }

            string liveControlType = UiaInteropHelpers.MapControlTypeName(liveEl.CachedControlType);
            string liveAutomationId = UiaInteropHelpers.ReadAndFreeBstr(liveEl.CachedAutomationId);
            string liveName = UiaInteropHelpers.ReadAndFreeBstr(liveEl.CachedName);
            if (!string.Equals(liveControlType, rec.Fingerprint.ControlType, StringComparison.Ordinal) ||
                !string.Equals(liveAutomationId, rec.Fingerprint.AutomationId, StringComparison.Ordinal) ||
                !string.Equals(liveName, rec.Fingerprint.Name, StringComparison.Ordinal))
            {
                return false;
            }

            IReadOnlyList<AncestorStep> parentChain = rec.AncestorChain.Count > 1
                ? rec.AncestorChain.Take(rec.AncestorChain.Count - 1).ToArray()
                : Array.Empty<AncestorStep>();
            int siblingIndex = rec.AncestorChain.Count > 0
                ? rec.AncestorChain[^1].SiblingIndex
                : 0;

            TreeReader.CapturedNode? extracted = TreeReader.ExtractCachedNode(
                liveEl,
                target.Generation,
                parentChain,
                siblingIndex);

            if (extracted is null ||
                extracted.Record.IsPassword ||
                !string.Equals(extracted.Observed.Fingerprint.ControlType, rec.Fingerprint.ControlType, StringComparison.Ordinal) ||
                !string.Equals(extracted.Observed.Fingerprint.AutomationId, rec.Fingerprint.AutomationId, StringComparison.Ordinal) ||
                !string.Equals(extracted.Observed.Fingerprint.Name, rec.Fingerprint.Name, StringComparison.Ordinal) ||
                HasLiveValueDiverged(workingNodes[nodeIndex].Observed, extracted.Observed))
            {
                return false;
            }

            workingNodes[nodeIndex] = (extracted.Observed, extracted.Record);
            return true;
        }
        catch (Exception ex) when (ex is COMException or InvalidComObjectException)
        {
            return false;
        }
        finally
        {
            UiaInteropHelpers.ReleaseComReference(liveEl);
            UiaInteropHelpers.ReleaseCom(ridCond);
        }
    }

    /// <summary>
    /// 检测实时值/切换态是否偏离缓存基线：若外部编辑早于 UIA 事件回调发生，
    /// 必须拒收快路径并退回整树重读，避免将新输入框值与旧兄弟标签拼成混合快照。
    /// </summary>
    internal static bool HasLiveValueDiverged(ObservedElement baseline, ObservedElement live) =>
        !string.Equals(baseline.SafeValuePreview, live.SafeValuePreview, StringComparison.Ordinal) ||
        baseline.IsEnabled != live.IsEnabled ||
        baseline.IsOffscreen != live.IsOffscreen;

    private bool TryFindLeastRecentlyUsedKey(out (long Hwnd, long Generation) oldestKey)
    {
        oldestKey = default;
        long minTicks = long.MaxValue;
        bool found = false;

        foreach (KeyValuePair<(long Hwnd, long Generation), WindowCacheEntry> pair in _entries)
        {
            long ticks = pair.Value.LastAccessTicks;
            if (!found || ticks < minTicks)
            {
                minTicks = ticks;
                oldestKey = pair.Key;
                found = true;
            }
        }

        return found;
    }

    private static void UnhookAndReleaseEntry(IUIAutomation2 uia, WindowCacheEntry entry)
    {
        if (entry.CloseHooked)
        {
            try
            {
                uia.RemoveAutomationEventHandler(UIA_EVENT_ID.UIA_Window_WindowClosedEventId, entry.LiveRoot, entry.Sink);
            }
            catch
            {
            }

            entry.CloseHooked = false;
        }

        if (entry.PropHooked)
        {
            try
            {
                uia.RemovePropertyChangedEventHandler(entry.LiveRoot, entry.Sink);
            }
            catch
            {
            }

            entry.PropHooked = false;
        }

        if (entry.StructHooked)
        {
            try
            {
                uia.RemoveStructureChangedEventHandler(entry.LiveRoot, entry.Sink);
            }
            catch
            {
            }

            entry.StructHooked = false;
        }

        ReleaseEntryLiveElements(entry);
        UiaInteropHelpers.ReleaseComReference(entry.LiveRoot);
    }

    private static void ReleaseEntryLiveElements(WindowCacheEntry entry)
    {
        entry.UniqueElementByRuntimeId.Clear();
        IUIAutomationElement?[] elements = entry.LiveElements;
        entry.LiveElements = [];
        for (int i = elements.Length - 1; i >= 0; i--)
        {
            if (elements[i] is { } el)
            {
                UiaInteropHelpers.ReleaseComReference(el);
                elements[i] = null;
            }
        }
    }

    private static Dictionary<RuntimeIdKey, IUIAutomationElement> BuildUniqueElementMap(
        List<(ObservedElement Observed, SnapshotNodeRecord Record)> captured,
        IUIAutomationElement?[] liveElements)
    {
        var map = new Dictionary<RuntimeIdKey, IUIAutomationElement>(captured.Count);
        HashSet<RuntimeIdKey>? duplicates = null;

        for (int i = 0; i < captured.Count; i++)
        {
            IUIAutomationElement? el = liveElements[i];
            int[] rid = captured[i].Record.RuntimeId;
            if (el is null || rid.Length == 0)
            {
                continue;
            }

            var key = new RuntimeIdKey(rid);
            if (duplicates is not null && duplicates.Contains(key))
            {
                continue;
            }

            if (!map.TryAdd(key, el))
            {
                map.Remove(key);
                duplicates ??= new HashSet<RuntimeIdKey>();
                duplicates.Add(key);
            }
        }

        return map;
    }

    /// <summary>
    /// 与缓存大对象隔离的轻量标志位载体，防止原生 COM 延迟释放 CCW 时滞留节点列表或 RCW。
    /// </summary>
    private sealed class WindowDirtyFlags
    {
        public long StructureEventVersion;
        public int WindowClosed;
        public int HandlerFaulted;
    }

    private sealed class WindowEventSink(WindowDirtyFlags flags) :
        IUIAutomationStructureChangedEventHandler,
        IUIAutomationPropertyChangedEventHandler,
        IUIAutomationEventHandler
    {
        private readonly WindowDirtyFlags _flags = flags;

        public void HandleStructureChangedEvent(
            IUIAutomationElement sender,
            StructureChangeType changeType,
            SAFEARRAY* runtimeId)
        {
            try
            {
                Interlocked.Increment(ref _flags.StructureEventVersion);
            }
            catch
            {
                Volatile.Write(ref _flags.HandlerFaulted, 1);
            }
        }

        public void HandlePropertyChangedEvent(
            IUIAutomationElement sender,
            UIA_PROPERTY_ID propertyId,
            object newValue)
        {
            try
            {
                Interlocked.Increment(ref _flags.StructureEventVersion);
            }
            catch
            {
                Volatile.Write(ref _flags.HandlerFaulted, 1);
            }
        }

        public void HandleAutomationEvent(
            IUIAutomationElement sender,
            UIA_EVENT_ID eventId)
        {
            try
            {
                if (eventId == UIA_EVENT_ID.UIA_Window_WindowClosedEventId)
                {
                    Volatile.Write(ref _flags.WindowClosed, 1);
                }

                Interlocked.Increment(ref _flags.StructureEventVersion);
            }
            catch
            {
                Volatile.Write(ref _flags.HandlerFaulted, 1);
            }
        }
    }

    private sealed class WindowCacheEntry(long rootHwnd, WindowDirtyFlags flags, WindowEventSink sink, IUIAutomationElement liveRoot)
    {
        public long RootHwnd { get; } = rootHwnd;
        public WindowDirtyFlags Flags { get; } = flags;
        public WindowEventSink Sink { get; } = sink;
        public IUIAutomationElement LiveRoot { get; } = liveRoot;
        public bool StructHooked { get; set; }
        public bool PropHooked { get; set; }
        public bool CloseHooked { get; set; }
        public bool HasBaselineSnapshot { get; set; }
        public List<(ObservedElement Observed, SnapshotNodeRecord Record)> Nodes { get; set; } = [];
        public IUIAutomationElement?[] LiveElements { get; set; } = [];
        public Dictionary<RuntimeIdKey, IUIAutomationElement> UniqueElementByRuntimeId { get; set; } = new();
        public int[] ValueNodeIndices { get; set; } = [];
        public ScreenRect WindowBounds { get; set; }
        public WindowVisualState VisualState { get; set; }
        public int RequestedMaxNodes { get; set; }
        public int RequestedMaxDepth { get; set; }
        public int TotalVisited { get; set; }
        public long CapturedStructureVersion { get; set; }
        public long CachedAtTicks { get; set; }
        public long LastAccessTicks { get; set; }
    }
}
