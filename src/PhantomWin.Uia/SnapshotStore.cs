using System.Text.Json;
using PhantomWin.Contracts.Elements;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Uia;

public sealed record AncestorStep(
    string ControlType,
    string AutomationId,
    string Name,
    int SiblingIndex);

public sealed record SnapshotNodeRecord(
    ElementRef Ref,
    ElementFingerprint Fingerprint,
    int[] RuntimeId,
    bool IsPassword,
    bool IsEnabled,
    bool IsOffscreen,
    IReadOnlyList<AncestorStep> AncestorChain,
    IReadOnlyList<ActionKind> SupportedActions,
    string? SafeValuePreview,
    string? ClassName,
    string? FrameworkId,
    long NativeWindowHandle = 0,
    bool HasDuplicateRuntimeIdInSnapshot = false);

public sealed class StoredSnapshot
{
    internal StoredSnapshot(
        long hwnd,
        long generation,
        int snapshotSeq,
        string snapshotId,
        DateTimeOffset capturedAtUtc,
        IReadOnlyList<ObservedElement> elements,
        IReadOnlyDictionary<int, SnapshotNodeRecord> nodesByIndex)
    {
        Hwnd = hwnd;
        Generation = generation;
        SnapshotSeq = snapshotSeq;
        SnapshotId = snapshotId;
        CapturedAtUtc = capturedAtUtc;
        Elements = elements;
        NodesByIndex = nodesByIndex;
    }

    public long Hwnd { get; }
    public long Generation { get; }
    public int SnapshotSeq { get; }
    public string SnapshotId { get; }
    public DateTimeOffset CapturedAtUtc { get; }
    public IReadOnlyList<ObservedElement> Elements { get; }
    public IReadOnlyDictionary<int, SnapshotNodeRecord> NodesByIndex { get; }
}

/// <summary>
/// 轻量 UIA 元素快照缓存：按窗口 (Hwnd, Generation) 维护单调递增 SnapshotSeq（s1、s2...），
/// 单窗口最多保留最近 12 个快照、全局最多 48 个快照，支持实时淘汰与窗口失效清理。
/// </summary>
public sealed class SnapshotStore
{
    public const int MaxSnapshotsPerWindow = 12;
    public const int MaxTotalSnapshots = 48;
    public const int EpochSequenceStride = 1_000;

    private readonly int _workerEpoch;
    private readonly Lock _gate = new();
    private readonly Dictionary<WindowCacheKey, WindowBucket> _windows = new();
    private readonly LinkedList<GlobalSnapshotEntry> _globalOrder = new();
    private long _globalSeq;

    public SnapshotStore(int workerEpoch = 1, int initialSequenceBase = 0)
    {
        _workerEpoch = workerEpoch > 0 ? workerEpoch : 1;
        if (initialSequenceBase < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(initialSequenceBase), "初始快照序号基数不得为负数。");
        }

        long requestedBase = initialSequenceBase > 0
            ? initialSequenceBase
            : (long)(_workerEpoch - 1) * EpochSequenceStride;
        if (requestedBase >= int.MaxValue)
        {
            throw new ArgumentOutOfRangeException(
                nameof(initialSequenceBase),
                $"初始快照序号基数 {requestedBase} 已耗尽 Int32 序号空间，拒绝启动可能发生序号复用的 SnapshotStore。");
        }

        _globalSeq = requestedBase;
    }

    public int TotalSnapshotCount
    {
        get
        {
            lock (_gate)
            {
                return _globalOrder.Count;
            }
        }
    }

    public int GetWindowSnapshotCount(WindowIdentity target)
    {
        lock (_gate)
        {
            var key = new WindowCacheKey(target.Hwnd, target.Generation);
            return _windows.TryGetValue(key, out WindowBucket? bucket) ? bucket.Snapshots.Count : 0;
        }
    }

    public StoredSnapshot SaveSnapshot(
        WindowIdentity target,
        IReadOnlyList<(ObservedElement Observed, SnapshotNodeRecord Record)> capturedNodes,
        DateTimeOffset capturedAtUtc)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(capturedNodes);

        lock (_gate)
        {
            var key = new WindowCacheKey(target.Hwnd, target.Generation);
            if (!_windows.TryGetValue(key, out WindowBucket? bucket))
            {
                bucket = new WindowBucket();
                _windows[key] = bucket;
            }

            if (_globalSeq >= int.MaxValue)
            {
                throw new UiaOperationException(
                    ErrorCode.ERR_INTERNAL,
                    "快照序号空间已耗尽（Int32 上限），拒绝分配可能冲突的序号，请重启 Host 会话。",
                    dispatched: false);
            }

            int seq = checked((int)(++_globalSeq));
            string snapshotId = $"s{seq}";

            var elements = new List<ObservedElement>(capturedNodes.Count);
            var nodesByIndex = new Dictionary<int, SnapshotNodeRecord>(capturedNodes.Count);

            Dictionary<RuntimeIdKey, int>? ridCounts = null;
            if (capturedNodes.Count > 1)
            {
                ridCounts = new Dictionary<RuntimeIdKey, int>(capturedNodes.Count);
                for (int i = 0; i < capturedNodes.Count; i++)
                {
                    int[] rid = capturedNodes[i].Record.RuntimeId;
                    if (rid.Length > 0)
                    {
                        var rKey = new RuntimeIdKey(rid);
                        ridCounts.TryGetValue(rKey, out int cnt);
                        ridCounts[rKey] = cnt + 1;
                    }
                }
            }

            for (int i = 0; i < capturedNodes.Count; i++)
            {
                int index = i + 1;
                var elementRef = new ElementRef(seq, index);
                (ObservedElement obs, SnapshotNodeRecord rec) = capturedNodes[i];
                bool hasDupRid = ridCounts is not null &&
                                 rec.RuntimeId.Length > 0 &&
                                 ridCounts.TryGetValue(new RuntimeIdKey(rec.RuntimeId), out int c) &&
                                 c > 1;

                ObservedElement boundObs = obs with { Ref = elementRef };
                SnapshotNodeRecord boundRec = rec with
                {
                    Ref = elementRef,
                    HasDuplicateRuntimeIdInSnapshot = hasDupRid
                };

                elements.Add(boundObs);
                nodesByIndex[index] = boundRec;
            }

            var snapshot = new StoredSnapshot(
                target.Hwnd,
                target.Generation,
                seq,
                snapshotId,
                capturedAtUtc,
                elements,
                nodesByIndex);

            LinkedListNode<GlobalSnapshotEntry> globalNode = _globalOrder.AddLast(new GlobalSnapshotEntry(key, seq));
            var entry = new WindowSnapshotEntry(snapshot, globalNode);
            entry.WindowNode = bucket.Snapshots.AddLast(entry);
            bucket.BySeq[seq] = entry;

            while (bucket.Snapshots.Count > MaxSnapshotsPerWindow)
            {
                EvictWindowOldestLocked(key, bucket);
            }

            while (_globalOrder.Count > MaxTotalSnapshots)
            {
                EvictGlobalOldestLocked();
            }

            return snapshot;
        }
    }

    public bool TryGetSnapshot(WindowIdentity target, string? snapshotId, out StoredSnapshot? snapshot)
    {
        ArgumentNullException.ThrowIfNull(target);
        snapshot = null;

        if (!TryParseSnapshotSeq(snapshotId, out int seq))
        {
            return false;
        }

        lock (_gate)
        {
            var key = new WindowCacheKey(target.Hwnd, target.Generation);
            if (_windows.TryGetValue(key, out WindowBucket? bucket) &&
                bucket.BySeq.TryGetValue(seq, out WindowSnapshotEntry? entry))
            {
                snapshot = entry.Snapshot;
                return true;
            }

            return false;
        }
    }

    public bool TryGetNode(
        WindowIdentity target,
        ElementRef elementRef,
        out SnapshotNodeRecord? node,
        out ErrorCode error)
    {
        ArgumentNullException.ThrowIfNull(target);
        node = null;

        if (elementRef.SnapshotSeq <= 0 || elementRef.Index <= 0)
        {
            error = ErrorCode.ERR_STALE_TARGET;
            return false;
        }

        lock (_gate)
        {
            var key = new WindowCacheKey(target.Hwnd, target.Generation);
            if (!_windows.TryGetValue(key, out WindowBucket? bucket) ||
                !bucket.BySeq.TryGetValue(elementRef.SnapshotSeq, out WindowSnapshotEntry? entry) ||
                !entry.Snapshot.NodesByIndex.TryGetValue(elementRef.Index, out SnapshotNodeRecord? found))
            {
                error = ErrorCode.ERR_STALE_TARGET;
                return false;
            }

            if (found.Fingerprint.WindowGeneration != target.Generation)
            {
                error = ErrorCode.ERR_STALE_TARGET;
                return false;
            }

            node = found;
            error = ErrorCode.None;
            return true;
        }
    }

    public void InvalidateWindow(WindowIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);

        lock (_gate)
        {
            var keysToRemove = new List<WindowCacheKey>();
            foreach (KeyValuePair<WindowCacheKey, WindowBucket> kvp in _windows)
            {
                if (kvp.Key.Hwnd == target.Hwnd &&
                    (target.Generation <= 0 || kvp.Key.Generation <= target.Generation))
                {
                    keysToRemove.Add(kvp.Key);
                }
            }

            foreach (WindowCacheKey key in keysToRemove)
            {
                if (_windows.TryGetValue(key, out WindowBucket? bucket))
                {
                    foreach (WindowSnapshotEntry entry in bucket.Snapshots)
                    {
                        if (entry.GlobalNode.List == _globalOrder)
                        {
                            _globalOrder.Remove(entry.GlobalNode);
                        }
                    }

                    bucket.Snapshots.Clear();
                    bucket.BySeq.Clear();
                    _windows.Remove(key);
                }
            }
        }
    }

    public static string? BuildSnapshotDiffJson(StoredSnapshot? previous, StoredSnapshot current)
    {
        ArgumentNullException.ThrowIfNull(current);
        if (previous is null)
        {
            return null;
        }

        var prevByKey = new Dictionary<string, ObservedElement>(previous.Elements.Count, StringComparer.Ordinal);
        foreach (ObservedElement el in previous.Elements)
        {
            prevByKey.TryAdd(BuildElementDiffKey(el), el);
        }

        var currByKey = new Dictionary<string, ObservedElement>(current.Elements.Count, StringComparer.Ordinal);
        foreach (ObservedElement el in current.Elements)
        {
            currByKey.TryAdd(BuildElementDiffKey(el), el);
        }

        var added = new List<string>();
        var changed = new List<string>();
        var removed = new List<string>();
        int unchangedCount = 0;

        foreach ((string key, ObservedElement currEl) in currByKey)
        {
            if (!prevByKey.TryGetValue(key, out ObservedElement? prevEl))
            {
                added.Add($"{currEl.Ref}({currEl.Fingerprint.ControlType}:{currEl.Fingerprint.Name})");
                continue;
            }

            bool sameState =
                prevEl.IsEnabled == currEl.IsEnabled &&
                prevEl.IsOffscreen == currEl.IsOffscreen &&
                string.Equals(prevEl.Fingerprint.Name, currEl.Fingerprint.Name, StringComparison.Ordinal) &&
                string.Equals(prevEl.SafeValuePreview, currEl.SafeValuePreview, StringComparison.Ordinal);

            if (sameState)
            {
                unchangedCount++;
            }
            else
            {
                changed.Add($"{currEl.Ref}({currEl.Fingerprint.ControlType}:{currEl.Fingerprint.Name})");
            }
        }

        foreach ((string key, ObservedElement prevEl) in prevByKey)
        {
            if (!currByKey.ContainsKey(key))
            {
                removed.Add($"{prevEl.Ref}({prevEl.Fingerprint.ControlType}:{prevEl.Fingerprint.Name})");
            }
        }

        using var stream = new MemoryStream();
        using (var writer = new Utf8JsonWriter(stream))
        {
            writer.WriteStartObject();
            writer.WriteString("since", previous.SnapshotId);
            writer.WriteString("current", current.SnapshotId);
            writer.WriteNumber("unchanged", unchangedCount);
            WriteStringArray(writer, "added", added, 16);
            WriteStringArray(writer, "changed", changed, 16);
            WriteStringArray(writer, "removed", removed, 16);
            writer.WriteEndObject();
        }

        return System.Text.Encoding.UTF8.GetString(stream.ToArray());
    }

    private static void WriteStringArray(Utf8JsonWriter writer, string propertyName, List<string> items, int cap)
    {
        writer.WriteStartArray(propertyName);
        int limit = Math.Min(items.Count, cap);
        for (int i = 0; i < limit; i++)
        {
            writer.WriteStringValue(items[i]);
        }

        if (items.Count > cap)
        {
            writer.WriteStringValue($"...(+{items.Count - cap})");
        }

        writer.WriteEndArray();
    }

    private static string BuildElementDiffKey(ObservedElement element)
    {
        if (element.Fingerprint.RuntimeId.Length > 0)
        {
            return $"rid:{string.Join('.', element.Fingerprint.RuntimeId)}";
        }

        return $"path:{element.Fingerprint.ControlType}|{element.Fingerprint.AutomationId}|{element.Fingerprint.AncestorPathHash}";
    }

    private static bool TryParseSnapshotSeq(string? snapshotId, out int seq)
    {
        seq = 0;
        if (string.IsNullOrWhiteSpace(snapshotId) || snapshotId.Length < 2 || snapshotId[0] != 's')
        {
            return false;
        }

        return int.TryParse(snapshotId.AsSpan(1), out seq) && seq > 0;
    }

    private void EvictWindowOldestLocked(WindowCacheKey key, WindowBucket bucket)
    {
        LinkedListNode<WindowSnapshotEntry>? first = bucket.Snapshots.First;
        if (first is null)
        {
            return;
        }

        WindowSnapshotEntry entry = first.Value;
        bucket.Snapshots.RemoveFirst();
        bucket.BySeq.Remove(entry.Snapshot.SnapshotSeq);

        if (entry.GlobalNode.List == _globalOrder)
        {
            _globalOrder.Remove(entry.GlobalNode);
        }

        if (bucket.Snapshots.Count == 0)
        {
            _windows.Remove(key);
        }
    }

    private void EvictGlobalOldestLocked()
    {
        LinkedListNode<GlobalSnapshotEntry>? first = _globalOrder.First;
        if (first is null)
        {
            return;
        }

        GlobalSnapshotEntry globalEntry = first.Value;
        _globalOrder.RemoveFirst();

        if (_windows.TryGetValue(globalEntry.WindowKey, out WindowBucket? bucket) &&
            bucket.BySeq.TryGetValue(globalEntry.SnapshotSeq, out WindowSnapshotEntry? winEntry))
        {
            bucket.BySeq.Remove(globalEntry.SnapshotSeq);
            if (winEntry.WindowNode is not null && winEntry.WindowNode.List == bucket.Snapshots)
            {
                bucket.Snapshots.Remove(winEntry.WindowNode);
            }
            else
            {
                bucket.Snapshots.Remove(winEntry);
            }

            if (bucket.Snapshots.Count == 0)
            {
                _windows.Remove(globalEntry.WindowKey);
            }
        }
    }

    private readonly record struct WindowCacheKey(long Hwnd, long Generation);

    private readonly record struct GlobalSnapshotEntry(WindowCacheKey WindowKey, int SnapshotSeq);

    private sealed class WindowBucket
    {
        public LinkedList<WindowSnapshotEntry> Snapshots { get; } = new();
        public Dictionary<int, WindowSnapshotEntry> BySeq { get; } = new();
    }

    private sealed class WindowSnapshotEntry
    {
        public WindowSnapshotEntry(StoredSnapshot snapshot, LinkedListNode<GlobalSnapshotEntry> globalNode)
        {
            Snapshot = snapshot;
            GlobalNode = globalNode;
        }

        public StoredSnapshot Snapshot { get; }
        public LinkedListNode<GlobalSnapshotEntry> GlobalNode { get; }
        public LinkedListNode<WindowSnapshotEntry>? WindowNode { get; set; }
    }
}

/// <summary>
/// 基于值语义的 UIA RuntimeId 哈希键，避免热路径反复 <c>string.Join</c> 分配字符串。
/// </summary>
internal readonly struct RuntimeIdKey(int[] runtimeId) : IEquatable<RuntimeIdKey>
{
    private readonly int[] _runtimeId = runtimeId ?? [];
    private readonly int _hash = ComputeHash(runtimeId);

    public bool Equals(RuntimeIdKey other) => _runtimeId.AsSpan().SequenceEqual(other._runtimeId);

    public override bool Equals(object? obj) => obj is RuntimeIdKey other && Equals(other);

    public override int GetHashCode() => _hash;

    private static int ComputeHash(int[]? rid)
    {
        if (rid is null || rid.Length == 0)
        {
            return 0;
        }

        var hc = new HashCode();
        for (int i = 0; i < rid.Length; i++)
        {
            hc.Add(rid[i]);
        }

        return hc.ToHashCode();
    }
}
