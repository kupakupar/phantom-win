using System.Diagnostics;
using PhantomWin.Contracts.Identity;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

/// <summary>
/// UIA 主/逃生双 MTA 线程调度路由器：
/// 统一持有路由锁、单窗防分裂槽位计数、后台缓存预热互斥门闩与逃生线程惰性生命周期，
/// 确保慢窗口绝不阻塞快窗口，且同一目标窗口的操作永不在主/逃生线程间分裂。
/// </summary>
internal sealed class UiaOperationRouter : IDisposable
{
    private readonly UiaThread _primaryThread;
    private readonly CancellationTokenSource _disposeCts = new();
    private readonly Lock _routeLock = new();
    private readonly Dictionary<(long Hwnd, long Generation), int> _primaryWindowOps = new();
    private readonly Dictionary<(long Hwnd, long Generation), int> _escapeWindowOps = new();
    private readonly EscapeThreadInitializer _escapeInitializer = new();
    private long _nextRouteTokenId;
    private long _escapeRouteCount;
    private long _bgRefreshGcCounter;
    private (long Hwnd, long Generation, long TokenId)? _pendingPrimaryBg;
    private (long Hwnd, long Generation, long TokenId)? _executingPrimaryBg;
    private (long Hwnd, long Generation, long TokenId, long StartTicks)? _executingPrimaryFg;
    private volatile bool _disposed;

    public UiaOperationRouter()
    {
        _primaryThread = new UiaThread();
    }

    public bool IsDisposed => _disposed;

    public long EscapeRouteCount => Interlocked.Read(ref _escapeRouteCount);

    public int ActivePrimaryOps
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

    public int ActiveEscapeOps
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

    public bool HasEscapeThread => _escapeInitializer.HasInstance;

    public bool EscapeThreadIsAlive => _escapeInitializer.WorkerThreadForTest?.IsAlive ?? false;

    public Func<UiaThread>? EscapeThreadFactoryForTest
    {
        get => _escapeInitializer.FactoryForTest;
        set => _escapeInitializer.FactoryForTest = value;
    }

    public void RegisterShutdownCallback(Action<IUIAutomation2> callback) =>
        _primaryThread.RegisterShutdownCallback(callback);

    public Task<T> InvokePrimaryDirectAsync<T>(Func<IUIAutomation2, T> work) =>
        _primaryThread.InvokeAsync(work);

    /// <summary>
    /// 供安全关键的实时焦点密码探针使用：当主线程空闲时走主线程，若主线程正被慢窗口占用且逃生线程已就绪则改走逃生线程，
    /// 降低主线程阻塞导致 A-4 焦点检测超时的概率。
    /// </summary>
    public Task<T> InvokePasswordProbeAsync<T>(Func<IUIAutomation2, T> work)
    {
        UiaThread selected = _primaryThread;
        lock (_routeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, typeof(UiaEngine));
            bool primaryBusy = _primaryWindowOps.Count > 0 || _pendingPrimaryBg is not null || _executingPrimaryBg is not null;
            if (primaryBusy && _escapeInitializer.TryGetReady(out UiaThread? escape) && escape is not null)
            {
                selected = escape;
            }
        }

        return selected.InvokeAsync(work);
    }

    public Task<T> InvokeForegroundForTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct)
    {
        var key = (target.Hwnd, target.Generation);

        lock (_routeLock)
        {
            ObjectDisposedException.ThrowIf(_disposed, typeof(UiaEngine));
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

            UiaThread? selectedThread;
            long fgTokenId = 0;

            if (useEscape)
            {
                _escapeInitializer.TryGetReady(out selectedThread);
                IncrementWindowOpsLocked(_escapeWindowOps, key);
                Interlocked.Increment(ref _escapeRouteCount);
            }
            else
            {
                selectedThread = _primaryThread;
                IncrementWindowOpsLocked(_primaryWindowOps, key);
                fgTokenId = ++_nextRouteTokenId;
            }

            int slotReleased = 0;
            void ReleaseSlot()
            {
                if (Interlocked.Exchange(ref slotReleased, 1) != 0)
                {
                    return;
                }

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

            if (selectedThread is null)
            {
                return _escapeInitializer.InvokeAfterInitAsync(work, ReleaseSlot, () => _disposed, ct);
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

    public async Task RefreshSubscribedCacheAsync(
        WindowIdentity target,
        bool allowRetry,
        TreeReader treeReader,
        int workerEpoch,
        int budgetMs,
        CancellationToken ct = default)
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
                refreshTask = _primaryThread.InvokeAsync((uia, res) =>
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
                            runBudgetCts.CancelAfter(budgetMs);
                            CancellationToken budgetCt = runBudgetCts.Token;
                            long startedTicks = Stopwatch.GetTimestamp();
                            int maxAttempts = allowRetry ? 2 : 1;

                            for (int attempt = 0; attempt < maxAttempts; attempt++)
                            {
                                if (_disposed || ct.IsCancellationRequested || budgetCt.IsCancellationRequested)
                                {
                                    break;
                                }

                                if (!treeReader.TryPrepareBackgroundRefresh(target, out int maxNodes, out int maxDepth))
                                {
                                    break;
                                }

                                _ = treeReader.ReadTree(
                                    uia,
                                    target,
                                    new WindowRef($"w_gen_{target.Generation}"),
                                    workerEpoch,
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
                                    !treeReader.TryPrepareBackgroundRefresh(target, out _, out _) ||
                                    _primaryThread.PendingWorkCount > 0 ||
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

    public void Dispose()
    {
        lock (_routeLock)
        {
            if (_disposed)
            {
                return;
            }

            _disposed = true;
        }

        UiaThread? escapeToDispose = _escapeInitializer.DetachForDispose();

        try
        {
            _disposeCts.Cancel();
        }
        catch (ObjectDisposedException)
        {
        }

        escapeToDispose?.Dispose();
        _primaryThread.Dispose();
        _disposeCts.Dispose();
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
}
