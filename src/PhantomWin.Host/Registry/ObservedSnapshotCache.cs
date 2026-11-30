using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Identity;

namespace PhantomWin.Host.Registry;

/// <summary>
/// Host 侧轻量化观察快照缓存：记录每个活跃窗口最近 16 次 observe 返回的元素元信息，
/// 用于在派发 Worker 前于 Host 内零跨模块引用完成过期、密码敏感性、能力准入与高危确认预检。
/// </summary>
public sealed class ObservedSnapshotCache
{
    public const int MaxSnapshotsPerWindow = 16;

    private readonly Lock _sync = new();
    private readonly Dictionary<string, WindowSnapshotHistory> _byWindow = new(StringComparer.Ordinal);

    public void Store(WindowRef windowRef, ElementSnapshotSummary summary)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowRef.Value);
        ArgumentNullException.ThrowIfNull(summary);

        var index = new Dictionary<ElementRef, ObservedElement>(summary.Elements.Count);
        foreach (ObservedElement elem in summary.Elements)
        {
            index[elem.Ref] = elem;
        }

        var entry = new CachedSnapshot(
            summary.WindowGeneration,
            summary.WorkerEpoch,
            summary.SnapshotSeq,
            index);

        lock (_sync)
        {
            if (!_byWindow.TryGetValue(windowRef.Value, out WindowSnapshotHistory? history))
            {
                history = new WindowSnapshotHistory();
                _byWindow[windowRef.Value] = history;
            }
            else if (summary.WorkerEpoch > 0)
            {
                if (summary.WorkerEpoch < history.MaxEpochSeen)
                {
                    return;
                }

                if (summary.WorkerEpoch > history.MaxEpochSeen)
                {
                    history.ClearIfDifferentEpoch(summary.WorkerEpoch);
                }
            }

            history.Add(entry, MaxSnapshotsPerWindow);
        }
    }

    public bool TryGet(
        WindowRef windowRef,
        long currentGeneration,
        ElementRef elementRef,
        out ObservedElement? element,
        out bool staleDueToGeneration) =>
        TryGet(
            windowRef,
            currentGeneration,
            elementRef,
            out element,
            out staleDueToGeneration,
            expectedWorkerEpoch: null,
            out _);

    public bool TryGet(
        WindowRef windowRef,
        long currentGeneration,
        ElementRef elementRef,
        out ObservedElement? element,
        out bool staleDueToGeneration,
        int? expectedWorkerEpoch,
        out int snapshotWorkerEpoch)
    {
        element = null;
        staleDueToGeneration = false;
        snapshotWorkerEpoch = 0;

        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_byWindow.TryGetValue(windowRef.Value, out WindowSnapshotHistory? history))
            {
                return false;
            }

            if (history.TryGetByRef(elementRef, out CachedSnapshot? snapshot, out ObservedElement? found))
            {
                snapshotWorkerEpoch = snapshot!.WorkerEpoch;
                if (snapshot.WindowGeneration != currentGeneration ||
                    (expectedWorkerEpoch.HasValue &&
                     expectedWorkerEpoch.Value > 0 &&
                     snapshot.WorkerEpoch > 0 &&
                     snapshot.WorkerEpoch != expectedWorkerEpoch.Value))
                {
                    staleDueToGeneration = true;
                    return false;
                }

                element = found;
                return true;
            }

            return false;
        }
    }

    public bool IsPointInsideCachedPasswordElement(
        WindowRef windowRef,
        long currentGeneration,
        int? expectedWorkerEpoch,
        PhantomWin.Contracts.Geometry.ScreenPx screenPoint)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return false;
        }

        lock (_sync)
        {
            if (!_byWindow.TryGetValue(windowRef.Value, out WindowSnapshotHistory? history))
            {
                return false;
            }

            return history.IsPointInsidePasswordElement(currentGeneration, expectedWorkerEpoch, screenPoint);
        }
    }

    /// <summary>
    /// A-5：按最终物理屏幕落点在当前有效 UIA 快照中反查最内层非空元素标签，供坐标直达与偏移点击的高危确认检查使用。
    /// </summary>
    public string? TryResolveLabelAtScreenPoint(
        WindowRef windowRef,
        long currentGeneration,
        int? expectedWorkerEpoch,
        PhantomWin.Contracts.Geometry.ScreenPx screenPoint)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return null;
        }

        lock (_sync)
        {
            if (!_byWindow.TryGetValue(windowRef.Value, out WindowSnapshotHistory? history))
            {
                return null;
            }

            return history.TryResolveLabelAtScreenPoint(currentGeneration, expectedWorkerEpoch, screenPoint);
        }
    }

    public void InvalidateOlderEpochs(int currentEpoch)
    {
        if (currentEpoch <= 0)
        {
            return;
        }

        lock (_sync)
        {
            List<string>? emptyWindows = null;
            foreach (KeyValuePair<string, WindowSnapshotHistory> kvp in _byWindow)
            {
                kvp.Value.RemoveOlderThanEpoch(currentEpoch);
                if (kvp.Value.Count == 0)
                {
                    emptyWindows ??= [];
                    emptyWindows.Add(kvp.Key);
                }
            }

            if (emptyWindows is not null)
            {
                foreach (string key in emptyWindows)
                {
                    _byWindow.Remove(key);
                }
            }
        }
    }

    public void Invalidate(WindowRef windowRef)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return;
        }

        lock (_sync)
        {
            _byWindow.Remove(windowRef.Value);
        }
    }

    private sealed class WindowSnapshotHistory
    {
        private readonly Queue<CachedSnapshot> _fifo = new();
        private readonly Dictionary<int, CachedSnapshot> _bySeq = new();
        private int _maxEpochSeen;

        public int Count => _bySeq.Count;

        public int MaxEpochSeen => _maxEpochSeen;

        public void Add(CachedSnapshot snapshot, int maxCount)
        {
            if (snapshot.WorkerEpoch > _maxEpochSeen)
            {
                _maxEpochSeen = snapshot.WorkerEpoch;
            }

            if (_bySeq.ContainsKey(snapshot.SnapshotSeq))
            {
                _bySeq[snapshot.SnapshotSeq] = snapshot;
                return;
            }

            _fifo.Enqueue(snapshot);
            _bySeq[snapshot.SnapshotSeq] = snapshot;

            while (_fifo.Count > maxCount)
            {
                CachedSnapshot evicted = _fifo.Dequeue();
                _bySeq.Remove(evicted.SnapshotSeq);
            }
        }

        public void ClearIfDifferentEpoch(int newEpoch)
        {
            if (newEpoch > _maxEpochSeen)
            {
                _maxEpochSeen = newEpoch;
            }

            bool hasDifferentEpoch = false;
            foreach (CachedSnapshot existing in _bySeq.Values)
            {
                if (existing.WorkerEpoch > 0 && existing.WorkerEpoch != newEpoch)
                {
                    hasDifferentEpoch = true;
                    break;
                }
            }

            if (hasDifferentEpoch)
            {
                _fifo.Clear();
                _bySeq.Clear();
            }
        }

        public void RemoveOlderThanEpoch(int currentEpoch)
        {
            if (_bySeq.Count == 0)
            {
                return;
            }

            var retained = new List<CachedSnapshot>(_fifo.Count);
            bool removedAny = false;
            while (_fifo.Count > 0)
            {
                CachedSnapshot item = _fifo.Dequeue();
                if (item.WorkerEpoch > 0 && item.WorkerEpoch < currentEpoch)
                {
                    _bySeq.Remove(item.SnapshotSeq);
                    removedAny = true;
                }
                else
                {
                    retained.Add(item);
                }
            }

            foreach (CachedSnapshot item in retained)
            {
                _fifo.Enqueue(item);
            }

            if (removedAny && _fifo.Count == 0)
            {
                _bySeq.Clear();
            }
        }

        public bool TryGetByRef(
            ElementRef elementRef,
            out CachedSnapshot? snapshot,
            out ObservedElement? element)
        {
            element = null;
            if (!_bySeq.TryGetValue(elementRef.SnapshotSeq, out snapshot))
            {
                return false;
            }

            return snapshot.Elements.TryGetValue(elementRef, out element);
        }

        public bool IsPointInsidePasswordElement(
            long currentGeneration,
            int? expectedWorkerEpoch,
            PhantomWin.Contracts.Geometry.ScreenPx screenPoint)
        {
            CachedSnapshot? latestValid = null;
            foreach (CachedSnapshot snap in _bySeq.Values)
            {
                if (snap.WindowGeneration != currentGeneration)
                {
                    continue;
                }

                if (expectedWorkerEpoch.HasValue &&
                    expectedWorkerEpoch.Value > 0 &&
                    snap.WorkerEpoch > 0 &&
                    snap.WorkerEpoch != expectedWorkerEpoch.Value)
                {
                    continue;
                }

                if (latestValid is null || snap.SnapshotSeq > latestValid.SnapshotSeq)
                {
                    latestValid = snap;
                }
            }

            if (latestValid is null)
            {
                return false;
            }

            foreach (ObservedElement elem in latestValid.Elements.Values)
            {
                if (!elem.IsPassword)
                {
                    continue;
                }

                PhantomWin.Contracts.Geometry.ScreenRect bounds = elem.Fingerprint.Bounds;
                if (!bounds.IsEmpty &&
                    screenPoint.X >= bounds.Left &&
                    screenPoint.X < bounds.Right &&
                    screenPoint.Y >= bounds.Top &&
                    screenPoint.Y < bounds.Bottom)
                {
                    return true;
                }
            }

            return false;
        }

        public string? TryResolveLabelAtScreenPoint(
            long currentGeneration,
            int? expectedWorkerEpoch,
            PhantomWin.Contracts.Geometry.ScreenPx screenPoint)
        {
            CachedSnapshot? latestValid = null;
            foreach (CachedSnapshot snap in _bySeq.Values)
            {
                if (snap.WindowGeneration != currentGeneration)
                {
                    continue;
                }

                if (expectedWorkerEpoch.HasValue &&
                    expectedWorkerEpoch.Value > 0 &&
                    snap.WorkerEpoch > 0 &&
                    snap.WorkerEpoch != expectedWorkerEpoch.Value)
                {
                    continue;
                }

                if (latestValid is null || snap.SnapshotSeq > latestValid.SnapshotSeq)
                {
                    latestValid = snap;
                }
            }

            if (latestValid is null)
            {
                return null;
            }

            string? bestLabel = null;
            long bestArea = long.MaxValue;
            foreach (ObservedElement elem in latestValid.Elements.Values)
            {
                if (elem.IsOffscreen)
                {
                    continue;
                }

                PhantomWin.Contracts.Geometry.ScreenRect bounds = elem.Fingerprint.Bounds;
                if (bounds.IsEmpty ||
                    screenPoint.X < bounds.Left ||
                    screenPoint.X >= bounds.Right ||
                    screenPoint.Y < bounds.Top ||
                    screenPoint.Y >= bounds.Bottom)
                {
                    continue;
                }

                string candidate = !string.IsNullOrWhiteSpace(elem.Fingerprint.Name)
                    ? elem.Fingerprint.Name.Trim()
                    : (elem.Fingerprint.AutomationId?.Trim() ?? string.Empty);
                if (string.IsNullOrEmpty(candidate))
                {
                    continue;
                }

                long area = (long)bounds.Width * bounds.Height;
                if (area < bestArea)
                {
                    bestArea = area;
                    bestLabel = candidate;
                }
            }

            return bestLabel;
        }
    }

    private sealed record CachedSnapshot(
        long WindowGeneration,
        int WorkerEpoch,
        int SnapshotSeq,
        Dictionary<ElementRef, ObservedElement> Elements);
}
