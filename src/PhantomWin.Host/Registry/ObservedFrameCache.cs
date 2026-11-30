using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Host.Registry;

public enum FrameCacheMissReason
{
    None = 0,
    NotFound = 1,
    Expired = 2,
    GenerationMismatch = 3,
    EpochMismatch = 4,
    GeometryVersionStale = 5
}

public sealed record CachedOcrLineBounds(
    string Text,
    FramePx TopLeft,
    FramePx BottomRight);

public sealed record CachedObservedFrame(
    WindowRef WindowRef,
    long WindowGeneration,
    int WorkerEpoch,
    FrameGeometry Geometry,
    FrameTrust Trust,
    string FrameHash,
    DateTimeOffset CapturedAtUtc,
    double ImageScale = 1.0,
    int ImageWidth = 0,
    int ImageHeight = 0,
    IReadOnlyDictionary<int, SomMarkEntry>? SomMarks = null,
    IReadOnlyList<CachedOcrLineBounds>? OcrLines = null);

/// <summary>
/// Host 侧视觉抓屏帧元数据缓存：按 <see cref="WindowRef"/> 保留最近 64 帧，默认 TTL 30s，
/// 严格绑定 <c>WindowGeneration</c>、<c>WorkerEpoch</c>、<see cref="FrameGeometry"/> 与 <see cref="FrameTrust"/>，
/// 在窗口失活、Worker 换代或代际观察重入时正确淘汰。
/// </summary>
public sealed class ObservedFrameCache
{
    public const int MaxFramesPerWindow = 64;
    public const int MaxTrackedWindows = 512;
    public const int MaxEvictedWatermarkTombstones = 4096;
    public static readonly TimeSpan DefaultTtl = TimeSpan.FromSeconds(30);

    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _ttl;
    private readonly Lock _sync = new();
    private readonly Dictionary<string, WindowFrameHistory> _byWindow = new(StringComparer.Ordinal);
    private readonly Dictionary<string, (WatermarkTombstone Tombstone, LinkedListNode<string> Node)> _evictedWatermarks = new(StringComparer.Ordinal);
    private readonly LinkedList<string> _evictedWatermarkOrder = new();

    private sealed record WatermarkTombstone(int MaxEpochSeen, Dictionary<long, long>? MaxGeometryVersionByGen);

    public ObservedFrameCache(TimeProvider? timeProvider = null, TimeSpan? ttl = null)
    {
        _timeProvider = timeProvider ?? TimeProvider.System;
        TimeSpan effectiveTtl = ttl ?? DefaultTtl;
        if (effectiveTtl <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(ttl), "帧缓存 TTL 必须大于零。");
        }

        _ttl = effectiveTtl;
    }

    /// <summary>
    /// 记录窗口观察期间已到达的最新几何版本号，单调淘汰同代际内的旧版本帧，防止旧几何版本回退复用。
    /// </summary>
    public void RecordObservedGeometryVersion(
        WindowRef windowRef,
        long windowGeneration,
        int workerEpoch,
        long geometryVersion)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value) || windowGeneration <= 0 || geometryVersion <= 0)
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_sync)
        {
            WindowFrameHistory history = GetOrCreateHistoryLocked(windowRef.Value, now);
            if (workerEpoch > 0)
            {
                if (workerEpoch < history.MaxEpochSeen)
                {
                    return;
                }

                if (workerEpoch > history.MaxEpochSeen)
                {
                    history.ClearIfDifferentEpoch(workerEpoch);
                }

                history.UpdateMaxEpochSeen(workerEpoch);
            }

            history.PruneExpired(now, _ttl);
            history.RemoveOlderGeneration(windowGeneration);
            history.TryRecordGeometryVersion(windowGeneration, geometryVersion);
        }
    }

    public void Store(
        WindowRef windowRef,
        long windowGeneration,
        int workerEpoch,
        FrameGeometry geometry,
        FrameTrust trust,
        string frameHash,
        double imageScale = 1.0,
        int imageWidth = 0,
        int imageHeight = 0,
        IReadOnlyList<SomMarkEntry>? somMarks = null,
        IReadOnlyList<CachedOcrLineBounds>? ocrLines = null)
    {
        ArgumentException.ThrowIfNullOrWhiteSpace(windowRef.Value);
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentException.ThrowIfNullOrWhiteSpace(geometry.FrameId);
        if (workerEpoch <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(workerEpoch), "缓存帧的 WorkerEpoch 必须大于 0。");
        }

        IReadOnlyDictionary<int, SomMarkEntry>? markMap = null;
        if (somMarks is { Count: > 0 })
        {
            var dict = new Dictionary<int, SomMarkEntry>(somMarks.Count);
            foreach (SomMarkEntry mark in somMarks)
            {
                dict[mark.MarkId] = mark;
            }

            markMap = dict;
        }

        double effectiveScale = imageScale > 0 && double.IsFinite(imageScale) ? imageScale : 1.0;
        DateTimeOffset now = _timeProvider.GetUtcNow();
        var entry = new CachedObservedFrame(
            windowRef,
            windowGeneration,
            workerEpoch,
            geometry,
            trust,
            frameHash ?? string.Empty,
            now,
            effectiveScale,
            imageWidth > 0 ? imageWidth : geometry.ContentSize.Width,
            imageHeight > 0 ? imageHeight : geometry.ContentSize.Height,
            markMap,
            ocrLines);

        lock (_sync)
        {
            WindowFrameHistory history = GetOrCreateHistoryLocked(windowRef.Value, now);
            if (workerEpoch < history.MaxEpochSeen)
            {
                return;
            }

            if (workerEpoch > history.MaxEpochSeen)
            {
                history.ClearIfDifferentEpoch(workerEpoch);
            }

            history.PruneExpired(now, _ttl);
            history.RemoveOlderGeneration(windowGeneration);
            if (!history.TryRecordGeometryVersion(windowGeneration, geometry.GeometryVersion))
            {
                return;
            }

            history.Add(entry, MaxFramesPerWindow);
        }
    }

    /// <summary>
    /// A-5：按最终帧坐标反查同帧 SoM 标注或 OCR 文本行标签（含 4px 命中容差），避免裸坐标或偏移点击绕过高危确认。
    /// </summary>
    public static string? TryResolveLabelAtFramePoint(CachedObservedFrame? frame, FramePx point)
    {
        if (frame is null)
        {
            return null;
        }

        const int pad = 4;
        string? best = null;
        long bestArea = long.MaxValue;

        if (frame.SomMarks is { Count: > 0 })
        {
            foreach (SomMarkEntry mark in frame.SomMarks.Values)
            {
                if (string.IsNullOrWhiteSpace(mark.Label))
                {
                    continue;
                }

                if (point.X >= mark.FrameTopLeft.X - pad &&
                    point.X <= mark.FrameBottomRight.X + pad &&
                    point.Y >= mark.FrameTopLeft.Y - pad &&
                    point.Y <= mark.FrameBottomRight.Y + pad)
                {
                    long area = (long)Math.Max(1, mark.FrameBottomRight.X - mark.FrameTopLeft.X) *
                                Math.Max(1, mark.FrameBottomRight.Y - mark.FrameTopLeft.Y);
                    if (area < bestArea)
                    {
                        bestArea = area;
                        best = mark.Label.Trim();
                    }
                }
            }
        }

        if (frame.OcrLines is { Count: > 0 })
        {
            foreach (CachedOcrLineBounds line in frame.OcrLines)
            {
                if (string.IsNullOrWhiteSpace(line.Text))
                {
                    continue;
                }

                if (point.X >= line.TopLeft.X - pad &&
                    point.X <= line.BottomRight.X + pad &&
                    point.Y >= line.TopLeft.Y - pad &&
                    point.Y <= line.BottomRight.Y + pad)
                {
                    long area = (long)Math.Max(1, line.BottomRight.X - line.TopLeft.X) *
                                Math.Max(1, line.BottomRight.Y - line.TopLeft.Y);
                    if (area < bestArea)
                    {
                        bestArea = area;
                        best = line.Text.Trim();
                    }
                }
            }
        }

        return best;
    }

    public bool TryGet(
        WindowRef windowRef,
        string? frameId,
        long currentGeneration,
        int? expectedWorkerEpoch,
        out CachedObservedFrame? frame,
        out FrameCacheMissReason missReason)
    {
        frame = null;
        if (string.IsNullOrWhiteSpace(windowRef.Value) || string.IsNullOrWhiteSpace(frameId))
        {
            missReason = FrameCacheMissReason.NotFound;
            return false;
        }

        string normalizedFrameId = frameId.Trim();
        DateTimeOffset now = _timeProvider.GetUtcNow();

        lock (_sync)
        {
            if (!_byWindow.TryGetValue(windowRef.Value, out WindowFrameHistory? history))
            {
                missReason = FrameCacheMissReason.NotFound;
                return false;
            }

            history.Touch(now);
            if (!history.TryGetByFrameId(normalizedFrameId, out CachedObservedFrame? found) || found is null)
            {
                missReason = FrameCacheMissReason.NotFound;
                return false;
            }

            if (now - found.CapturedAtUtc > _ttl)
            {
                history.RemoveFrame(normalizedFrameId);
                missReason = FrameCacheMissReason.Expired;
                return false;
            }

            if (found.WindowGeneration != currentGeneration)
            {
                history.RemoveFrame(normalizedFrameId);
                missReason = FrameCacheMissReason.GenerationMismatch;
                return false;
            }

            if (found.WorkerEpoch <= 0 ||
                (expectedWorkerEpoch.HasValue &&
                 (expectedWorkerEpoch.Value <= 0 || found.WorkerEpoch != expectedWorkerEpoch.Value)))
            {
                history.RemoveFrame(normalizedFrameId);
                missReason = FrameCacheMissReason.EpochMismatch;
                return false;
            }

            if (history.TryGetMaxGeometryVersion(currentGeneration, out long maxGeoVer) &&
                found.Geometry.GeometryVersion < maxGeoVer)
            {
                history.RemoveFrame(normalizedFrameId);
                missReason = FrameCacheMissReason.GeometryVersionStale;
                return false;
            }

            frame = found;
            missReason = FrameCacheMissReason.None;
            return true;
        }
    }

    /// <summary>
    /// 在单把缓存锁内按 Epoch 与 Generation 单调登记最新几何版本，仅定向淘汰低于该版本的旧帧，
    /// 绝不整窗清空同一轮并发/乱序到达的更高版本有效帧或回退 MaxGeometryVersion。
    /// </summary>
    public void InvalidateStaleOrUpdateMaxGeometryVersion(
        WindowRef windowRef,
        long windowGeneration,
        int workerEpoch,
        long latestGeometryVersion)
    {
        if (string.IsNullOrWhiteSpace(windowRef.Value))
        {
            return;
        }

        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_sync)
        {
            if (!_byWindow.TryGetValue(windowRef.Value, out WindowFrameHistory? history))
            {
                if (windowGeneration <= 0 || latestGeometryVersion <= 0)
                {
                    return;
                }

                history = GetOrCreateHistoryLocked(windowRef.Value, now);
            }
            else
            {
                history.Touch(now);
                if (workerEpoch > 0)
                {
                    if (workerEpoch < history.MaxEpochSeen)
                    {
                        return;
                    }

                    if (workerEpoch > history.MaxEpochSeen)
                    {
                        history.ClearIfDifferentEpoch(workerEpoch);
                    }
                }
            }

            if (workerEpoch > 0)
            {
                history.UpdateMaxEpochSeen(workerEpoch);
            }

            history.PruneExpired(now, _ttl);
            if (windowGeneration > 0)
            {
                history.RemoveOlderGeneration(windowGeneration);
                if (latestGeometryVersion > 0)
                {
                    history.TryRecordGeometryVersion(windowGeneration, latestGeometryVersion);
                }
                else
                {
                    history.RemoveFramesForGeneration(windowGeneration);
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
            if (_byWindow.TryGetValue(windowRef.Value, out WindowFrameHistory? history))
            {
                // 仅清空缓存帧，保留 MaxEpochSeen 与 MaxGeometryVersion 单调基线，防止迟到/旧帧回滚复活。
                history.ClearFramesRetainingMonotonicWatermarks();
            }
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
            foreach (KeyValuePair<string, WindowFrameHistory> kvp in _byWindow)
            {
                // 仅清除旧 Epoch 帧对象，保留 WindowFrameHistory 中的 MaxEpochSeen 与 MaxGeometryVersion 单调水位。
                kvp.Value.RemoveOlderThanEpoch(currentEpoch);
            }

            if (_evictedWatermarks.Count > 0)
            {
                foreach (string key in _evictedWatermarks.Keys.ToArray())
                {
                    (WatermarkTombstone tomb, LinkedListNode<string> node) = _evictedWatermarks[key];
                    if (currentEpoch > tomb.MaxEpochSeen)
                    {
                        _evictedWatermarks[key] = (new WatermarkTombstone(currentEpoch, null), node);
                    }
                }
            }
        }
    }

    private WindowFrameHistory GetOrCreateHistoryLocked(string windowKey, DateTimeOffset now)
    {
        if (_byWindow.TryGetValue(windowKey, out WindowFrameHistory? history))
        {
            history.Touch(now);
            return history;
        }

        if (_byWindow.Count >= MaxTrackedWindows)
        {
            EvictInactiveWindowsLocked(now);
        }

        history = new WindowFrameHistory();
        if (_evictedWatermarks.Remove(windowKey, out (WatermarkTombstone Tombstone, LinkedListNode<string> Node) tombEntry))
        {
            _evictedWatermarkOrder.Remove(tombEntry.Node);
            history.RestoreWatermarks(tombEntry.Tombstone.MaxEpochSeen, tombEntry.Tombstone.MaxGeometryVersionByGen);
        }

        history.Touch(now);
        _byWindow[windowKey] = history;
        return history;
    }

    private void EvictInactiveWindowsLocked(DateTimeOffset now)
    {
        var emptyCandidates = new List<(string Key, DateTimeOffset LastTouchedUtc)>();
        foreach (KeyValuePair<string, WindowFrameHistory> kvp in _byWindow)
        {
            kvp.Value.PruneExpired(now, _ttl);
            if (kvp.Value.Count == 0)
            {
                emptyCandidates.Add((kvp.Key, kvp.Value.LastTouchedUtc));
            }
        }

        emptyCandidates.Sort(static (a, b) => a.LastTouchedUtc.CompareTo(b.LastTouchedUtc));
        int toRemove = Math.Max(1, _byWindow.Count - MaxTrackedWindows + 1);
        int removed = 0;
        for (int i = 0; i < emptyCandidates.Count && removed < toRemove; i++)
        {
            EvictSingleWindowToTombstoneLocked(emptyCandidates[i].Key);
            removed++;
        }

        // 若所有 512 个窗口均含未过期活跃帧，则按最近访问时间强制淘汰最久未活跃条目保证硬上限，并把单调水位写入墓碑。
        if (_byWindow.Count >= MaxTrackedWindows)
        {
            var activeCandidates = new List<(string Key, DateTimeOffset LastTouchedUtc)>(_byWindow.Count);
            foreach (KeyValuePair<string, WindowFrameHistory> kvp in _byWindow)
            {
                activeCandidates.Add((kvp.Key, kvp.Value.LastTouchedUtc));
            }

            activeCandidates.Sort(static (a, b) => a.LastTouchedUtc.CompareTo(b.LastTouchedUtc));
            int remaining = Math.Max(1, _byWindow.Count - MaxTrackedWindows + 1);
            for (int i = 0; i < activeCandidates.Count && i < remaining; i++)
            {
                EvictSingleWindowToTombstoneLocked(activeCandidates[i].Key);
            }
        }
    }

    private void EvictSingleWindowToTombstoneLocked(string windowKey)
    {
        if (!_byWindow.Remove(windowKey, out WindowFrameHistory? history))
        {
            return;
        }

        if (history.MaxEpochSeen <= 0 && !history.HasGeometryWatermarks)
        {
            return;
        }

        Dictionary<long, long>? geoCopy = history.SnapshotGeometryWatermarks();
        if (_evictedWatermarks.TryGetValue(windowKey, out (WatermarkTombstone Tombstone, LinkedListNode<string> Node) existingEntry))
        {
            _evictedWatermarkOrder.Remove(existingEntry.Node);
            _evictedWatermarkOrder.AddLast(existingEntry.Node);
            _evictedWatermarks[windowKey] = (new WatermarkTombstone(history.MaxEpochSeen, geoCopy), existingEntry.Node);
            return;
        }

        while (_evictedWatermarks.Count >= MaxEvictedWatermarkTombstones && _evictedWatermarkOrder.First is { } oldestNode)
        {
            _evictedWatermarkOrder.RemoveFirst();
            _evictedWatermarks.Remove(oldestNode.Value);
        }

        LinkedListNode<string> newNode = _evictedWatermarkOrder.AddLast(windowKey);
        _evictedWatermarks[windowKey] = (new WatermarkTombstone(history.MaxEpochSeen, geoCopy), newNode);
    }

    private sealed class WindowFrameHistory
    {
        private readonly LinkedList<string> _fifoIds = new();
        private readonly Dictionary<string, (CachedObservedFrame Frame, LinkedListNode<string> Node)> _byFrameId = new(StringComparer.Ordinal);
        private readonly Dictionary<long, long> _maxGeometryVersionByGen = new();
        private int _maxEpochSeen;

        public int Count => _byFrameId.Count;
        public int MaxEpochSeen => _maxEpochSeen;
        public bool HasGeometryWatermarks => _maxGeometryVersionByGen.Count > 0;
        public DateTimeOffset LastTouchedUtc { get; private set; }

        public Dictionary<long, long>? SnapshotGeometryWatermarks() =>
            _maxGeometryVersionByGen.Count > 0 ? new Dictionary<long, long>(_maxGeometryVersionByGen) : null;

        public void RestoreWatermarks(int maxEpochSeen, Dictionary<long, long>? geometryWatermarks)
        {
            if (maxEpochSeen > _maxEpochSeen)
            {
                _maxEpochSeen = maxEpochSeen;
            }

            if (geometryWatermarks is not null)
            {
                foreach (KeyValuePair<long, long> kvp in geometryWatermarks)
                {
                    if (!_maxGeometryVersionByGen.TryGetValue(kvp.Key, out long existing) || kvp.Value > existing)
                    {
                        _maxGeometryVersionByGen[kvp.Key] = kvp.Value;
                    }
                }
            }
        }

        public void Touch(DateTimeOffset now)
        {
            if (now > LastTouchedUtc)
            {
                LastTouchedUtc = now;
            }
        }

        public void ClearFramesRetainingMonotonicWatermarks()
        {
            _fifoIds.Clear();
            _byFrameId.Clear();
        }

        public void RemoveFramesForGeneration(long windowGeneration)
        {
            if (windowGeneration <= 0 || _byFrameId.Count == 0)
            {
                return;
            }

            List<string>? toRemove = null;
            foreach (KeyValuePair<string, (CachedObservedFrame Frame, LinkedListNode<string> Node)> kvp in _byFrameId)
            {
                if (kvp.Value.Frame.WindowGeneration <= windowGeneration)
                {
                    toRemove ??= [];
                    toRemove.Add(kvp.Key);
                }
            }

            if (toRemove is not null)
            {
                foreach (string key in toRemove)
                {
                    RemoveFrame(key);
                }
            }
        }

        public void UpdateMaxEpochSeen(int workerEpoch)
        {
            if (workerEpoch > _maxEpochSeen)
            {
                _maxEpochSeen = workerEpoch;
            }
        }

        public bool TryGetMaxGeometryVersion(long windowGeneration, out long maxGeometryVersion) =>
            _maxGeometryVersionByGen.TryGetValue(windowGeneration, out maxGeometryVersion);

        public bool TryRecordGeometryVersion(long windowGeneration, long geometryVersion)
        {
            if (windowGeneration <= 0 || geometryVersion <= 0)
            {
                return true;
            }

            if (_maxGeometryVersionByGen.TryGetValue(windowGeneration, out long currentMax))
            {
                if (geometryVersion < currentMax)
                {
                    return false;
                }

                if (geometryVersion == currentMax)
                {
                    return true;
                }
            }

            _maxGeometryVersionByGen[windowGeneration] = geometryVersion;
            List<string>? stale = null;
            foreach (KeyValuePair<string, (CachedObservedFrame Frame, LinkedListNode<string> Node)> kvp in _byFrameId)
            {
                CachedObservedFrame frame = kvp.Value.Frame;
                if (frame.WindowGeneration == windowGeneration &&
                    frame.Geometry.GeometryVersion < geometryVersion)
                {
                    stale ??= [];
                    stale.Add(kvp.Key);
                }
            }

            if (stale is not null)
            {
                foreach (string key in stale)
                {
                    RemoveFrame(key);
                }
            }

            return true;
        }

        public void Add(CachedObservedFrame entry, int maxCount)
        {
            if (entry.WorkerEpoch > _maxEpochSeen)
            {
                _maxEpochSeen = entry.WorkerEpoch;
            }

            string key = entry.Geometry.FrameId;
            if (_byFrameId.TryGetValue(key, out (CachedObservedFrame Frame, LinkedListNode<string> Node) existing))
            {
                _fifoIds.Remove(existing.Node);
                LinkedListNode<string> refreshed = _fifoIds.AddLast(key);
                _byFrameId[key] = (entry, refreshed);
                return;
            }

            LinkedListNode<string> node = _fifoIds.AddLast(key);
            _byFrameId[key] = (entry, node);

            while (_byFrameId.Count > maxCount && _fifoIds.First is { } oldest)
            {
                _fifoIds.RemoveFirst();
                _byFrameId.Remove(oldest.Value);
            }
        }

        public bool TryGetByFrameId(string frameId, out CachedObservedFrame? frame)
        {
            if (_byFrameId.TryGetValue(frameId, out (CachedObservedFrame Frame, LinkedListNode<string> Node) entry))
            {
                frame = entry.Frame;
                return true;
            }

            frame = null;
            return false;
        }

        public void RemoveFrame(string frameId)
        {
            if (_byFrameId.Remove(frameId, out (CachedObservedFrame Frame, LinkedListNode<string> Node) removed))
            {
                _fifoIds.Remove(removed.Node);
            }
        }

        public void PruneExpired(DateTimeOffset now, TimeSpan ttl)
        {
            List<string>? expired = null;
            foreach (KeyValuePair<string, (CachedObservedFrame Frame, LinkedListNode<string> Node)> kvp in _byFrameId)
            {
                if (now - kvp.Value.Frame.CapturedAtUtc > ttl)
                {
                    expired ??= [];
                    expired.Add(kvp.Key);
                }
            }

            if (expired is not null)
            {
                foreach (string key in expired)
                {
                    RemoveFrame(key);
                }
            }
        }

        public void RemoveOlderGeneration(long currentGeneration)
        {
            if (currentGeneration <= 0)
            {
                return;
            }

            List<string>? stale = null;
            foreach (KeyValuePair<string, (CachedObservedFrame Frame, LinkedListNode<string> Node)> kvp in _byFrameId)
            {
                if (kvp.Value.Frame.WindowGeneration < currentGeneration)
                {
                    stale ??= [];
                    stale.Add(kvp.Key);
                }
            }

            if (stale is not null)
            {
                foreach (string key in stale)
                {
                    RemoveFrame(key);
                }
            }

            List<long>? staleGens = null;
            foreach (long gen in _maxGeometryVersionByGen.Keys)
            {
                if (gen < currentGeneration)
                {
                    staleGens ??= [];
                    staleGens.Add(gen);
                }
            }

            if (staleGens is not null)
            {
                foreach (long gen in staleGens)
                {
                    _maxGeometryVersionByGen.Remove(gen);
                }
            }
        }

        public void ClearIfDifferentEpoch(int newEpoch)
        {
            if (newEpoch > _maxEpochSeen)
            {
                _maxEpochSeen = newEpoch;
            }

            _fifoIds.Clear();
            _byFrameId.Clear();
            _maxGeometryVersionByGen.Clear();
        }

        public void RemoveOlderThanEpoch(int currentEpoch)
        {
            if (currentEpoch > _maxEpochSeen)
            {
                // Worker 换代后新进程 WGC 几何版本号会从 1 重新起算，必须在推进 _maxEpochSeen
                // 永久拒收旧 Epoch 的同时清空跨代遗传的几何高水位，避免新 Epoch 首帧被误判为过期。
                ClearIfDifferentEpoch(currentEpoch);
                return;
            }

            List<string>? stale = null;
            foreach (KeyValuePair<string, (CachedObservedFrame Frame, LinkedListNode<string> Node)> kvp in _byFrameId)
            {
                if (kvp.Value.Frame.WorkerEpoch > 0 && kvp.Value.Frame.WorkerEpoch < currentEpoch)
                {
                    stale ??= [];
                    stale.Add(kvp.Key);
                }
            }

            if (stale is not null)
            {
                foreach (string key in stale)
                {
                    RemoveFrame(key);
                }
            }
        }
    }
}
