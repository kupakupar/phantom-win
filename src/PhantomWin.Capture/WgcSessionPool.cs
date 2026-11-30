using PhantomWin.Contracts.Identity;

namespace PhantomWin.Capture;

/// <summary>
/// 按 HWND 管理的 WGC 抓屏会话池：
/// - 上限 4 个活跃会话（可配置），超出按 LRU 淘汰最久未使用的空闲会话；
/// - 空闲超过 30 秒（可配置）自动回收并释放底层 WinRT/D3D11/FramePool 资源；
/// - 目标 HWND 失效、进程重启或所有会话清空时，主动释放关联设备以保证零泄漏。
/// </summary>
internal sealed class WgcSessionPool : IDisposable
{
    private readonly CaptureOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CaptureDiagnosticsTracker _tracker;
    private readonly StalenessDetector _stalenessDetector;
    private readonly IWgcCaptureBackend _backend;
    private readonly bool _ownsBackend;
    private readonly Action<long>? _onWindowRemoved;
    private readonly object _poolLock = new();
    private readonly Dictionary<long, PoolEntry> _entries = [];
    private readonly ITimer _sweepTimer;

    private long _lruSequence;
    private int _activeLeases;
    private int _disposed;

    public WgcSessionPool(
        CaptureOptions options,
        TimeProvider timeProvider,
        CaptureDiagnosticsTracker tracker,
        StalenessDetector stalenessDetector,
        IWgcCaptureBackend? backend = null,
        Action<long>? onWindowRemoved = null)
    {
        _options = options;
        _timeProvider = timeProvider;
        _tracker = tracker;
        _stalenessDetector = stalenessDetector;
        _backend = backend ?? new ProductionWgcCaptureBackend(tracker);
        _ownsBackend = backend is null;
        _onWindowRemoved = onWindowRemoved;

        _sweepTimer = _timeProvider.CreateTimer(
            static state => ((WgcSessionPool)state!).SweepIdleSessions(),
            this,
            _options.SweepInterval,
            _options.SweepInterval);
    }

    public int PoolCount
    {
        get
        {
            lock (_poolLock)
            {
                return _entries.Count;
            }
        }
    }

    public bool ContainsSession(long hwnd)
    {
        lock (_poolLock)
        {
            return _entries.ContainsKey(hwnd);
        }
    }

    public async Task<TResult> ExecuteWithSessionAsync<TResult>(
        WindowIdentity target,
        Func<IWgcCaptureSession, Task<TResult>> action,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(action);

        PoolEntry entry = AcquireOrCreateEntry(target);
        try
        {
            await entry.InitGate.WaitAsync(ct).ConfigureAwait(false);
            try
            {
                if (entry.Session is null)
                {
                    ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

                    IWgcCaptureSession session;
                    try
                    {
                        session = _backend.CreateSession(
                            target,
                            _options,
                            _tracker,
                            _timeProvider,
                            _stalenessDetector);
                    }
                    catch
                    {
                        InvalidateEntryIfStillSame(target.Hwnd, entry);
                        throw;
                    }

                    entry.Session = session;
                }
            }
            finally
            {
                entry.InitGate.Release();
            }

            return await action(entry.Session!).ConfigureAwait(false);
        }
        catch
        {
            if (entry.Session is { IsClosedOrDisposed: true })
            {
                InvalidateEntryIfStillSame(target.Hwnd, entry);
            }

            throw;
        }
        finally
        {
            ReleaseEntryLease(entry);
        }
    }

    public void InvalidateWindow(long hwnd)
    {
        PoolEntry? removed = null;
        bool shouldCheckReset = false;

        lock (_poolLock)
        {
            if (_entries.Remove(hwnd, out PoolEntry? entry))
            {
                if (entry.ActiveRefCount == 0)
                {
                    removed = entry;
                }
                else
                {
                    entry.MarkedForDisposal = true;
                }

                Interlocked.Exchange(ref _tracker.ActiveSessions, _entries.Count);
                Interlocked.Increment(ref _tracker.InvalidatedSessions);
            }

            shouldCheckReset = IsPoolEmptyLocked();
        }

        DisposeEntry(removed);
        NotifyRemovedIfNoActiveEntry(hwnd);
        if (shouldCheckReset)
        {
            _backend.ResetDeviceIfUnused(IsPoolEmpty);
        }
    }

    public void SweepIdleSessions()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        long nowTimestamp = _timeProvider.GetTimestamp();
        List<PoolEntry>? toDispose = null;
        bool shouldCheckReset = false;

        lock (_poolLock)
        {
            if (_disposed != 0)
            {
                return;
            }

            List<long>? keysToRemove = null;
            foreach (KeyValuePair<long, PoolEntry> kvp in _entries)
            {
                PoolEntry entry = kvp.Value;
                if (entry.ActiveRefCount > 0)
                {
                    continue;
                }

                TimeSpan idleDuration = _timeProvider.GetElapsedTime(entry.LastUsedTimestamp, nowTimestamp);
                bool expired = idleDuration >= _options.IdleTimeout;
                bool closedOrStale = entry.Session is { IsClosedOrDisposed: true } ||
                                     !StalenessDetector.TryValidateLiveWindowIdentity(entry.Identity, out _, out _);

                if (expired || closedOrStale)
                {
                    keysToRemove ??= [];
                    keysToRemove.Add(kvp.Key);

                    if (expired)
                    {
                        Interlocked.Increment(ref _tracker.IdleReclaimedSessions);
                    }
                    else
                    {
                        Interlocked.Increment(ref _tracker.InvalidatedSessions);
                    }
                }
            }

            if (keysToRemove is not null)
            {
                toDispose = new List<PoolEntry>(keysToRemove.Count);
                foreach (long key in keysToRemove)
                {
                    if (_entries.Remove(key, out PoolEntry? entry))
                    {
                        toDispose.Add(entry);
                    }
                }

                Interlocked.Exchange(ref _tracker.ActiveSessions, _entries.Count);
            }

            shouldCheckReset = IsPoolEmptyLocked();
        }

        if (toDispose is not null)
        {
            foreach (PoolEntry entry in toDispose)
            {
                DisposeEntry(entry);
                NotifyRemovedIfNoActiveEntry(entry.Identity.Hwnd);
            }
        }

        if (shouldCheckReset)
        {
            _backend.ResetDeviceIfUnused(IsPoolEmpty);
        }
    }

    private PoolEntry AcquireOrCreateEntry(WindowIdentity target)
    {
        List<PoolEntry>? evicted = null;
        bool deviceUnhealthy = !_backend.IsDeviceHealthy();

        if (deviceUnhealthy)
        {
            lock (_poolLock)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);
                foreach (PoolEntry entry in _entries.Values)
                {
                    evicted ??= [];
                    if (entry.ActiveRefCount == 0)
                    {
                        evicted.Add(entry);
                    }
                    else
                    {
                        entry.MarkedForDisposal = true;
                    }
                }

                _entries.Clear();
                Interlocked.Exchange(ref _tracker.ActiveSessions, 0);
            }

            DisposePostLock(evicted);
            _backend.ForceResetDevice();
            evicted = null;
        }

        lock (_poolLock)
        {
            ObjectDisposedException.ThrowIf(_disposed != 0, this);

            long now = _timeProvider.GetTimestamp();

            if (_entries.TryGetValue(target.Hwnd, out PoolEntry? existing))
            {
                bool sameIdentity =
                    existing.Identity.Pid == target.Pid &&
                    existing.Identity.ProcessStartTimeUtcTicks == target.ProcessStartTimeUtcTicks &&
                    existing.Identity.Generation == target.Generation &&
                    existing.Session is not { IsClosedOrDisposed: true };

                if (sameIdentity)
                {
                    existing.ActiveRefCount++;
                    _activeLeases++;
                    existing.LastUsedTimestamp = now;
                    existing.LruOrder = ++_lruSequence;
                    DisposePostLock(evicted);
                    return existing;
                }

                _entries.Remove(target.Hwnd);
                evicted ??= [];
                if (existing.ActiveRefCount == 0)
                {
                    evicted.Add(existing);
                }
                else
                {
                    existing.MarkedForDisposal = true;
                }

                Interlocked.Increment(ref _tracker.InvalidatedSessions);
            }

            if (_entries.Count >= _options.MaxPoolSize)
            {
                EvictExpiredOrLruLocked(now, ref evicted);
            }

            var created = new PoolEntry(target, now, ++_lruSequence)
            {
                ActiveRefCount = 1
            };
            _activeLeases++;
            _entries[target.Hwnd] = created;
            Interlocked.Increment(ref _tracker.TotalCreatedSessions);
            Interlocked.Exchange(ref _tracker.ActiveSessions, _entries.Count);

            DisposePostLock(evicted);
            return created;
        }
    }

    private void EvictExpiredOrLruLocked(long nowTimestamp, ref List<PoolEntry>? evicted)
    {
        List<long>? expiredKeys = null;
        foreach (KeyValuePair<long, PoolEntry> kvp in _entries)
        {
            PoolEntry candidate = kvp.Value;
            if (candidate.ActiveRefCount > 0)
            {
                continue;
            }

            TimeSpan idleDuration = _timeProvider.GetElapsedTime(candidate.LastUsedTimestamp, nowTimestamp);
            if (idleDuration >= _options.IdleTimeout ||
                candidate.Session is { IsClosedOrDisposed: true } ||
                !StalenessDetector.TryValidateLiveWindowIdentity(candidate.Identity, out _, out _))
            {
                expiredKeys ??= [];
                expiredKeys.Add(kvp.Key);
                Interlocked.Increment(ref _tracker.IdleReclaimedSessions);
            }
        }

        if (expiredKeys is not null)
        {
            evicted ??= [];
            foreach (long key in expiredKeys)
            {
                if (_entries.Remove(key, out PoolEntry? removed))
                {
                    evicted.Add(removed);
                }
            }
        }

        while (_entries.Count >= _options.MaxPoolSize)
        {
            PoolEntry? lruCandidate = null;
            long lruKey = 0;

            foreach (KeyValuePair<long, PoolEntry> kvp in _entries)
            {
                if (kvp.Value.ActiveRefCount > 0)
                {
                    continue;
                }

                if (lruCandidate is null || kvp.Value.LruOrder < lruCandidate.LruOrder)
                {
                    lruCandidate = kvp.Value;
                    lruKey = kvp.Key;
                }
            }

            if (lruCandidate is null)
            {
                foreach (KeyValuePair<long, PoolEntry> kvp in _entries)
                {
                    if (lruCandidate is null || kvp.Value.LruOrder < lruCandidate.LruOrder)
                    {
                        lruCandidate = kvp.Value;
                        lruKey = kvp.Key;
                    }
                }
            }

            if (lruCandidate is null)
            {
                break;
            }

            _entries.Remove(lruKey);
            Interlocked.Increment(ref _tracker.LruEvictedSessions);

            if (lruCandidate.ActiveRefCount == 0)
            {
                evicted ??= [];
                evicted.Add(lruCandidate);
            }
            else
            {
                lruCandidate.MarkedForDisposal = true;
            }
        }

        Interlocked.Exchange(ref _tracker.ActiveSessions, _entries.Count);
    }

    private void ReleaseEntryLease(PoolEntry entry)
    {
        bool shouldDisposeEntry = false;
        bool shouldCheckReset = false;

        lock (_poolLock)
        {
            entry.ActiveRefCount = Math.Max(0, entry.ActiveRefCount - 1);
            _activeLeases = Math.Max(0, _activeLeases - 1);
            entry.LastUsedTimestamp = _timeProvider.GetTimestamp();
            entry.LruOrder = ++_lruSequence;

            if (entry.ActiveRefCount == 0 && (entry.MarkedForDisposal || _disposed != 0))
            {
                shouldDisposeEntry = true;
            }

            shouldCheckReset = IsPoolEmptyLocked();
        }

        if (shouldDisposeEntry)
        {
            DisposeEntry(entry);
        }

        if (shouldCheckReset)
        {
            _backend.ResetDeviceIfUnused(IsPoolEmpty);
        }
    }

    private void InvalidateEntryIfStillSame(long hwnd, PoolEntry targetEntry)
    {
        lock (_poolLock)
        {
            if (_entries.TryGetValue(hwnd, out PoolEntry? current) && ReferenceEquals(current, targetEntry))
            {
                _entries.Remove(hwnd);
                targetEntry.MarkedForDisposal = true;
                Interlocked.Exchange(ref _tracker.ActiveSessions, _entries.Count);
                Interlocked.Increment(ref _tracker.InvalidatedSessions);
            }
        }
    }

    private bool IsPoolEmpty()
    {
        lock (_poolLock)
        {
            return IsPoolEmptyLocked();
        }
    }

    private bool IsPoolEmptyLocked() =>
        _entries.Count == 0 && _activeLeases == 0;

    private void DisposePostLock(List<PoolEntry>? evicted)
    {
        if (evicted is not null)
        {
            foreach (PoolEntry entry in evicted)
            {
                DisposeEntry(entry);
                NotifyRemovedIfNoActiveEntry(entry.Identity.Hwnd);
            }
        }
    }

    private void NotifyRemovedIfNoActiveEntry(long hwnd)
    {
        if (_onWindowRemoved is null || hwnd == 0)
        {
            return;
        }

        bool stillPresent;
        lock (_poolLock)
        {
            stillPresent = _entries.ContainsKey(hwnd);
        }

        if (!stillPresent)
        {
            try
            {
                _onWindowRemoved(hwnd);
            }
            catch
            {
            }
        }
    }

    private static void DisposeEntry(PoolEntry? entry)
    {
        if (entry is null)
        {
            return;
        }

        try
        {
            entry.Session?.Dispose();
        }
        catch
        {
        }
        finally
        {
            entry.Session = null;
            try
            {
                entry.InitGate.Dispose();
            }
            catch
            {
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            _sweepTimer.Dispose();
        }
        catch
        {
        }

        List<PoolEntry> toDispose = [];

        lock (_poolLock)
        {
            foreach (PoolEntry entry in _entries.Values)
            {
                if (entry.ActiveRefCount == 0)
                {
                    toDispose.Add(entry);
                }
                else
                {
                    entry.MarkedForDisposal = true;
                }
            }

            _entries.Clear();
            Interlocked.Exchange(ref _tracker.ActiveSessions, 0);
        }

        foreach (PoolEntry entry in toDispose)
        {
            DisposeEntry(entry);
        }

        if (_ownsBackend)
        {
            _backend.Dispose();
        }
        else
        {
            _backend.ForceResetDevice();
        }
    }

    private sealed class PoolEntry
    {
        public PoolEntry(WindowIdentity identity, long lastUsedTimestamp, long lruOrder)
        {
            Identity = identity;
            LastUsedTimestamp = lastUsedTimestamp;
            LruOrder = lruOrder;
        }

        public WindowIdentity Identity { get; }

        public SemaphoreSlim InitGate { get; } = new(1, 1);

        public IWgcCaptureSession? Session { get; set; }

        public int ActiveRefCount { get; set; }

        public long LastUsedTimestamp { get; set; }

        public long LruOrder { get; set; }

        public bool MarkedForDisposal { get; set; }
    }
}
