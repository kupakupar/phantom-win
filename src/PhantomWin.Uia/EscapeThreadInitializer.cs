using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

/// <summary>
/// 惰性单次初始化 UIA 逃生 MTA 线程，彻底隔离于 UiaEngine._routeLock 之外，
/// 杜绝冷启动阻塞主路由锁，并在取消、初始化失败与并发 Dispose 场景下确保零泄漏。
/// </summary>
internal sealed class EscapeThreadInitializer
{
    private readonly Lock _sync = new();
    private UiaThread? _instance;
    private Task<UiaThread>? _initTask;
    private Thread? _workerThreadForTest;
    private bool _disposed;

    internal Func<UiaThread>? FactoryForTest { get; set; }

    internal bool HasInstance
    {
        get
        {
            lock (_sync)
            {
                return _instance is not null;
            }
        }
    }

    internal Thread? WorkerThreadForTest => Volatile.Read(ref _workerThreadForTest);

    internal bool TryGetReady(out UiaThread? thread)
    {
        lock (_sync)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(UiaEngine));
            }

            thread = _instance;
            return thread is not null;
        }
    }

    internal Task<UiaThread> GetOrCreateAsync(CancellationToken ct)
    {
        Task<UiaThread> task;
        lock (_sync)
        {
            if (_disposed)
            {
                throw new ObjectDisposedException(nameof(UiaEngine));
            }

            if (_instance is not null)
            {
                return Task.FromResult(_instance);
            }

            task = _initTask ??= Task.Run(CreateCore);
        }

        return ct.CanBeCanceled ? task.WaitAsync(ct) : task;
    }

    private UiaThread CreateCore()
    {
        UiaThread created;
        try
        {
            Func<UiaThread>? factory = FactoryForTest;
            created = factory is not null
                ? factory()
                : new UiaThread(
                    UiaThread.DefaultConnectionTimeoutMs,
                    UiaThread.DefaultTransactionTimeoutMs,
                    "PhantomWin.Uia.Escape");
        }
        catch
        {
            lock (_sync)
            {
                _initTask = null;
            }

            throw;
        }

        lock (_sync)
        {
            if (_disposed)
            {
                _initTask = null;
            }
            else
            {
                _instance = created;
                Volatile.Write(ref _workerThreadForTest, created.WorkerThreadForTest);
                return created;
            }
        }

        created.Dispose();
        throw new ObjectDisposedException(nameof(UiaEngine));
    }

    internal async Task<T> InvokeAfterInitAsync<T>(
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        Action releaseSlot,
        Func<bool> isDisposed,
        CancellationToken ct)
    {
        UiaThread escapeThread;
        try
        {
            escapeThread = await GetOrCreateAsync(ct).ConfigureAwait(false);
            ObjectDisposedException.ThrowIf(isDisposed(), nameof(UiaEngine));
            ct.ThrowIfCancellationRequested();
        }
        catch
        {
            releaseSlot();
            throw;
        }

        try
        {
            return await escapeThread.InvokeAsync(
                (uia, res) =>
                {
                    try
                    {
                        return work(uia, res, true);
                    }
                    finally
                    {
                        releaseSlot();
                    }
                },
                ct,
                onSkippedBeforeRun: releaseSlot).ConfigureAwait(false);
        }
        catch
        {
            releaseSlot();
            throw;
        }
    }

    internal UiaThread? DetachForDispose()
    {
        lock (_sync)
        {
            _disposed = true;
            UiaThread? existing = _instance;
            _instance = null;
            return existing;
        }
    }
}
