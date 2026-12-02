using System.Collections.Concurrent;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

internal sealed class UiaCachedResources
{
    public required IUIAutomationCacheRequest ElementOnlyCache { get; init; }
    public required IUIAutomationCacheRequest VerifyElementCache { get; init; }
    public required IUIAutomationCacheRequest PointProbeCache { get; init; }
    public required IUIAutomationCacheRequest ParentHwndWalkCache { get; init; }
    public required IUIAutomationCacheRequest ElementChildrenCache { get; init; }
    public required IUIAutomationCacheRequest SubtreeCache { get; init; }
    public required IUIAutomationCondition ControlViewCondition { get; init; }
    public required IUIAutomationTreeWalker ControlViewWalker { get; init; }

    public void Dispose()
    {
        UiaInteropHelpers.ReleaseCom(SubtreeCache);
        UiaInteropHelpers.ReleaseCom(ElementChildrenCache);
        UiaInteropHelpers.ReleaseCom(ParentHwndWalkCache);
        UiaInteropHelpers.ReleaseCom(PointProbeCache);
        UiaInteropHelpers.ReleaseCom(VerifyElementCache);
        UiaInteropHelpers.ReleaseCom(ElementOnlyCache);
        UiaInteropHelpers.ReleaseCom(ControlViewCondition);
        UiaInteropHelpers.ReleaseCom(ControlViewWalker);
    }
}

/// <summary>
/// 维护唯一专用 COM MTA 后台线程并托管 <see cref="IUIAutomation2"/> 单例与可复用缓存对象，
/// 严格禁用自动抢焦点并强制超时边界。
/// </summary>
public sealed unsafe class UiaThread : IUiaTargetExecutor, IDisposable
{
    public const uint DefaultConnectionTimeoutMs = 1000;
    public const uint DefaultTransactionTimeoutMs = 3000;

    private readonly BlockingCollection<Action> _queue = new();
    private readonly Thread _thread;
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly uint _connectionTimeoutMs;
    private readonly uint _transactionTimeoutMs;
    private readonly string _threadName;
    private IUIAutomation2? _uia;
    private UiaCachedResources? _resources;
    private Action<IUIAutomation2>? _onThreadShutdown;
    private Exception? _initError;
    private int _operationCounter;
    private int _queueDisposed;
    private volatile bool _disposed;

    public UiaThread()
        : this(DefaultConnectionTimeoutMs, DefaultTransactionTimeoutMs, "PhantomWin.Uia.Mta")
    {
    }

    internal UiaThread(uint connectionTimeoutMs, uint transactionTimeoutMs, string threadName)
    {
        _connectionTimeoutMs = connectionTimeoutMs > 0 ? connectionTimeoutMs : DefaultConnectionTimeoutMs;
        _transactionTimeoutMs = transactionTimeoutMs > 0 ? transactionTimeoutMs : DefaultTransactionTimeoutMs;
        _threadName = string.IsNullOrWhiteSpace(threadName) ? "PhantomWin.Uia.Mta" : threadName;

        _thread = new Thread(ThreadProc)
        {
            IsBackground = true,
            Name = _threadName
        };
        _thread.SetApartmentState(ApartmentState.MTA);
        _thread.Start();
        _ready.Wait();

        if (_initError is not null)
        {
            DisposeQueueOnce();
            _ready.Dispose();
            throw new InvalidOperationException("初始化 UIA COM MTA 线程失败。", _initError);
        }
    }

    public int ManagedThreadId => _thread.ManagedThreadId;

    internal Thread WorkerThreadForTest => _thread;

    internal int PendingWorkCount => _queue.Count;

    internal void RegisterShutdownCallback(Action<IUIAutomation2> callback)
    {
        ArgumentNullException.ThrowIfNull(callback);
        _onThreadShutdown = callback;
    }

    internal Task<T> InvokeAsync<T>(Func<IUIAutomation2, T> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync((uia, _) => work(uia), ct);
    }

    internal Task<T> InvokeAsync<T>(Func<IUIAutomation2, UiaCachedResources, T> work, CancellationToken ct = default)
        => InvokeAsync(work, ct, onSkippedBeforeRun: null);

    internal Task<T> InvokeAsync<T>(
        Func<IUIAutomation2, UiaCachedResources, T> work,
        CancellationToken ct,
        Action? onSkippedBeforeRun)
    {
        ArgumentNullException.ThrowIfNull(work);
        ObjectDisposedException.ThrowIf(_disposed, this);
        ct.ThrowIfCancellationRequested();

        if (Environment.CurrentManagedThreadId == _thread.ManagedThreadId)
        {
            throw new InvalidOperationException("禁止在 UIA MTA 线程内部重入调用 InvokeAsync。");
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        int state = 0;
        int enqueued = 0;
        int skippedHandled = 0;

        void NotifySkippedOnce()
        {
            if (onSkippedBeforeRun is not null && Interlocked.Exchange(ref skippedHandled, 1) == 0)
            {
                onSkippedBeforeRun();
            }
        }

        CancellationTokenRegistration ctr = default;
        if (ct.CanBeCanceled)
        {
            ctr = ct.Register(() =>
            {
                if (Interlocked.CompareExchange(ref state, 2, 0) == 0 &&
                    Volatile.Read(ref enqueued) != 0)
                {
                    NotifySkippedOnce();
                }

                tcs.TrySetCanceled(ct);
            });
        }

        void ExecuteWork()
        {
            if (Interlocked.CompareExchange(ref state, 1, 0) != 0)
            {
                ctr.Dispose();
                NotifySkippedOnce();
                return;
            }

            if (_disposed || _uia is null || _resources is null)
            {
                ctr.Dispose();
                NotifySkippedOnce();
                tcs.TrySetException(new ObjectDisposedException(nameof(UiaThread)));
                return;
            }

            try
            {
                T result = work(_uia, _resources);
                tcs.TrySetResult(result);
            }
            catch (OperationCanceledException oce)
            {
                tcs.TrySetCanceled(oce.CancellationToken);
            }
            catch (Exception ex)
            {
                tcs.TrySetException(ex);
            }
            finally
            {
                ctr.Dispose();
                if (++_operationCounter % 2000 == 0)
                {
                    GC.Collect(2, GCCollectionMode.Forced, blocking: false);
                }
            }
        }

        try
        {
            _queue.Add(ExecuteWork);
            Volatile.Write(ref enqueued, 1);
            if (Volatile.Read(ref state) == 2)
            {
                NotifySkippedOnce();
            }
        }
        catch (Exception ex) when (ex is ObjectDisposedException or InvalidOperationException)
        {
            if (Interlocked.CompareExchange(ref state, 2, 0) == 0)
            {
                ctr.Dispose();
            }

            throw new ObjectDisposedException(nameof(UiaThread), ex);
        }

        return tcs.Task;
    }

    internal Task InvokeAsync(Action<IUIAutomation2> work, CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync<object?>(uia =>
        {
            work(uia);
            return null;
        }, ct);
    }

    private void ThreadProc()
    {
        bool comInitialized = false;
        try
        {
            HRESULT hrInit = PInvoke.CoInitializeEx(null, COINIT.COINIT_MULTITHREADED);
            comInitialized = hrInit.Succeeded;
            if (!comInitialized)
            {
                throw Marshal.GetExceptionForHR(hrInit.Value)
                      ?? new COMException("CoInitializeEx(COINIT_MULTITHREADED) 失败。", hrInit.Value);
            }

            Guid clsid = typeof(CUIAutomation8).GUID;
            HRESULT hrCreate = PInvoke.CoCreateInstance(in clsid, null, CLSCTX.CLSCTX_INPROC_SERVER, out _uia);
            if (hrCreate.Failed || _uia is null)
            {
                throw Marshal.GetExceptionForHR(hrCreate.Value)
                      ?? new COMException("CoCreateInstance(CUIAutomation8) 失败。", hrCreate.Value);
            }

            // 核心零侵入与超时约束：严禁 UIA 自动抢焦点，防止在阻塞窗口上无限挂死。
            _uia.AutoSetFocus = false;
            _uia.ConnectionTimeout = _connectionTimeoutMs;
            _uia.TransactionTimeout = _transactionTimeoutMs;

            IUIAutomationCondition controlViewCond = _uia.ControlViewCondition;
            IUIAutomationTreeWalker controlViewWalker = _uia.ControlViewWalker;
            IUIAutomationCacheRequest elementOnlyCache = TreeReader.CreateStandardCacheRequest(_uia);
            IUIAutomationCacheRequest verifyElementCache = TreeReader.CreateVerifyCacheRequest(_uia);
            IUIAutomationCacheRequest pointProbeCache = TreeReader.CreateStandardCacheRequest(_uia);
            pointProbeCache.AddProperty(UIA_PROPERTY_ID.UIA_ProcessIdPropertyId);
            IUIAutomationCacheRequest parentHwndWalkCache = _uia.CreateCacheRequest();
            parentHwndWalkCache.TreeScope = TreeScope.TreeScope_Element;
            parentHwndWalkCache.AddProperty(UIA_PROPERTY_ID.UIA_ProcessIdPropertyId);
            parentHwndWalkCache.AddProperty(UIA_PROPERTY_ID.UIA_NativeWindowHandlePropertyId);
            parentHwndWalkCache.AddProperty(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
            IUIAutomationCacheRequest elementChildrenCache = TreeReader.CreateStandardCacheRequest(
                _uia,
                TreeScope.TreeScope_Element | TreeScope.TreeScope_Children,
                controlViewCond);
            IUIAutomationCacheRequest subtreeCache = TreeReader.CreateStandardCacheRequest(
                _uia,
                TreeScope.TreeScope_Subtree,
                controlViewCond);

            _resources = new UiaCachedResources
            {
                ElementOnlyCache = elementOnlyCache,
                VerifyElementCache = verifyElementCache,
                PointProbeCache = pointProbeCache,
                ParentHwndWalkCache = parentHwndWalkCache,
                ElementChildrenCache = elementChildrenCache,
                SubtreeCache = subtreeCache,
                ControlViewCondition = controlViewCond,
                ControlViewWalker = controlViewWalker
            };
        }
        catch (Exception ex)
        {
            _initError = ex;
        }
        finally
        {
            _ready.Set();
        }

        if (_initError is not null)
        {
            if (_uia is not null)
            {
                try
                {
                    _uia.RemoveAllEventHandlers();
                }
                catch
                {
                }

                try
                {
                    _ = Marshal.FinalReleaseComObject(_uia);
                }
                catch
                {
                }

                _uia = null;
            }

            if (comInitialized)
            {
                PInvoke.CoUninitialize();
            }

            return;
        }

        try
        {
            foreach (Action work in _queue.GetConsumingEnumerable())
            {
                work();
            }
        }
        finally
        {
            if (_uia is not null)
            {
                Action<IUIAutomation2>? shutdownHook = Interlocked.Exchange(ref _onThreadShutdown, null);
                if (shutdownHook is not null)
                {
                    try
                    {
                        shutdownHook(_uia);
                    }
                    catch
                    {
                    }
                }
            }

            _resources?.Dispose();
            _resources = null;

            if (_uia is not null)
            {
                try
                {
                    _uia.RemoveAllEventHandlers();
                }
                catch
                {
                }

                try
                {
                    _ = Marshal.FinalReleaseComObject(_uia);
                }
                catch
                {
                }

                _uia = null;
            }

            if (comInitialized)
            {
                PInvoke.CoUninitialize();
            }

            if (_disposed)
            {
                DisposeQueueOnce();
            }
        }
    }

    private void DisposeQueueOnce()
    {
        if (Interlocked.Exchange(ref _queueDisposed, 1) == 0)
        {
            _queue.Dispose();
        }
    }

    Task<T> IUiaTargetExecutor.InvokeTargetAsync<T>(
        WindowIdentity target,
        Func<IUIAutomation2, UiaCachedResources, bool, T> work,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(work);
        return InvokeAsync((uia, res) => work(uia, res, false), ct);
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        _queue.CompleteAdding();

        bool sameThread = Environment.CurrentManagedThreadId == _thread.ManagedThreadId;
        bool threadExited = !_thread.IsAlive || (!sameThread && _thread.Join(TimeSpan.FromSeconds(2)));
        if (threadExited)
        {
            DisposeQueueOnce();
        }

        _ready.Dispose();
    }
}
