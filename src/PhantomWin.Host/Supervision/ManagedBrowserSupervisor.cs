using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Ipc;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;

namespace PhantomWin.Host.Supervision;

/// <summary>
/// 托管浏览器长生命期守护器：
/// 拉起独立的 <c>PhantomWin.Worker --mode browser-host</c> 子进程并绑定独立 <c>KILL_ON_JOB_CLOSE</c> Job Object。
/// 彻底与 UIA/WGC Worker 生命期隔离：UIA Worker 强杀/重启/5 分钟回收绝不中断托管浏览器；
/// 只要存在活跃托管会话，绝不执行空闲回收；仅当 Host 关闭或显式关闭全部会话后回收进程树。
/// </summary>
public sealed class ManagedBrowserSupervisor : IAsyncDisposable, IDisposable
{
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);
    public const int DefaultRequestTimeoutMs = 15000;

    private readonly string _workerExecutablePath;
    private readonly ManagedBrowserRegistry _registry;
    private readonly TimeSpan _idleTimeout;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly SemaphoreSlim _commandGate = new(1, 1);
    private readonly object _jobLock = new();
    private readonly Timer _idleTimer;

    private HANDLE _jobHandle;
    private BrowserHostSession? _session;
    private int _currentEpoch;
    private long _requestCounter;
    private int _inFlightCount;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private bool _disposed;

    public ManagedBrowserSupervisor(
        ManagedBrowserRegistry registry,
        string? workerExecutablePath = null,
        TimeSpan? idleTimeout = null)
    {
        _registry = registry ?? throw new ArgumentNullException(nameof(registry));
        _workerExecutablePath = WorkerSupervisor.ResolveWorkerExecutablePath(workerExecutablePath);
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _jobHandle = CreateKillOnCloseJob();
        TimeSpan pollInterval = _idleTimeout < TimeSpan.FromSeconds(10)
            ? TimeSpan.FromMilliseconds(Math.Max(200, _idleTimeout.TotalMilliseconds / 2))
            : TimeSpan.FromSeconds(15);
        _idleTimer = new Timer(OnIdleTimerTick, null, pollInterval, pollInterval);
    }

    public int? ActiveBrowserHostPid => _session is { HasExited: false } s ? s.Pid : null;

    public int CurrentEpoch => Volatile.Read(ref _currentEpoch);

    public async Task<WorkerCallResult> SendRequestAsync(
        IpcMethod method,
        string operationId,
        string payloadJson,
        int timeoutMs = DefaultRequestTimeoutMs,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int effectiveTimeoutMs = timeoutMs > 0 ? timeoutMs : DefaultRequestTimeoutMs;
        string requestId = $"mb-req-{Interlocked.Increment(ref _requestCounter)}";

        using CancellationTokenSource deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(effectiveTimeoutMs);

        bool acquiredGate = false;
        Interlocked.Increment(ref _inFlightCount);
        _lastActivityUtc = DateTimeOffset.UtcNow;

        try
        {
            try
            {
                await _commandGate.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
                acquiredGate = true;
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new WorkerCallResult(
                    new IpcResponse(requestId, false, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                        $"等待托管浏览器通道串行门超时 ({effectiveTimeoutMs}ms)。", Dispatched: false, PayloadJson: null),
                    CurrentEpoch,
                    TimedOut: true,
                    WorkerRestarted: false);
            }

            BrowserHostSession session;
            try
            {
                session = await GetOrStartSessionAsync(deadlineCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return new WorkerCallResult(
                    new IpcResponse(requestId, false, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                        $"启动 browser-host 超时 ({effectiveTimeoutMs}ms)。", Dispatched: false, PayloadJson: null),
                    CurrentEpoch,
                    TimedOut: true,
                    WorkerRestarted: false);
            }

            var request = new IpcRequest(requestId, operationId, method, effectiveTimeoutMs, payloadJson);
            (IpcResponse response, bool timedOut, bool crashed) =
                await session.SendAsync(request, deadlineCts.Token, ct).ConfigureAwait(false);

            if (crashed)
            {
                await InvalidateAndKillSessionAsync(session).ConfigureAwait(false);
            }

            _lastActivityUtc = DateTimeOffset.UtcNow;
            return new WorkerCallResult(response, session.Epoch, timedOut, crashed);
        }
        finally
        {
            if (acquiredGate)
            {
                _commandGate.Release();
            }

            Interlocked.Decrement(ref _inFlightCount);
            _lastActivityUtc = DateTimeOffset.UtcNow;
        }
    }

    public Task ShutdownAsync(CancellationToken ct = default) => ShutdownAsync(ct, onlyIfIdle: false);

    private async Task ShutdownAsync(CancellationToken ct, bool onlyIfIdle)
    {
        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (onlyIfIdle &&
                (_registry.ActiveCount > 0 ||
                 Volatile.Read(ref _inFlightCount) > 0 ||
                 DateTimeOffset.UtcNow - _lastActivityUtc < _idleTimeout))
            {
                return;
            }

            BrowserHostSession? session = _session;
            _session = null;
            if (session is not null)
            {
                await session.GracefulShutdownAsync(ct).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
            }

            if (!onlyIfIdle)
            {
                _registry.Clear();
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        await _idleTimer.DisposeAsync().ConfigureAwait(false);

        BrowserHostSession? session = Interlocked.Exchange(ref _session, null);
        if (session is not null)
        {
            using var shutdownCts = new CancellationTokenSource(TimeSpan.FromSeconds(5));
            try
            {
                await session.GracefulShutdownAsync(shutdownCts.Token).ConfigureAwait(false);
            }
            catch
            {
            }

            session.ForceKill();
            await session.DisposeAsync().ConfigureAwait(false);
        }

        _registry.Clear();
        CloseJobHandle();
        _commandGate.Dispose();
        _lifecycleLock.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task<BrowserHostSession> GetOrStartSessionAsync(CancellationToken ct)
    {
        BrowserHostSession? existing = _session;
        if (existing is not null && !existing.HasExited)
        {
            return existing;
        }

        await _lifecycleLock.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            if (_session is not null && !_session.HasExited)
            {
                return _session;
            }

            if (_session is not null)
            {
                BrowserHostSession stale = _session;
                _session = null;
                _registry.Clear();
                stale.ForceKill();
                await stale.WaitForProcessExitBestEffortAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                await stale.DisposeAsync().ConfigureAwait(false);
            }

            int nextEpoch = Interlocked.Increment(ref _currentEpoch);
            BrowserHostSession created = StartSession(nextEpoch);
            _session = created;
            _lastActivityUtc = DateTimeOffset.UtcNow;
            return created;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private BrowserHostSession StartSession(int epoch)
    {
        if (!File.Exists(_workerExecutablePath))
        {
            throw new FileNotFoundException(
                $"PhantomWin.Worker executable was not found at '{_workerExecutablePath}'.",
                _workerExecutablePath);
        }

        var psi = new ProcessStartInfo
        {
            FileName = _workerExecutablePath,
            Arguments = $"--mode browser-host --parent-pid {Environment.ProcessId} --epoch {epoch}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_workerExecutablePath) ?? AppContext.BaseDirectory
        };

        var process = new Process
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start PhantomWin.Worker --mode browser-host.");
        }

        try
        {
            AssignProcessToJob(process);
        }
        catch
        {
            try
            {
                process.Kill(entireProcessTree: true);
            }
            catch
            {
            }

            process.Dispose();
            throw;
        }

        return new BrowserHostSession(process, epoch, () =>
        {
            Interlocked.Increment(ref _ipcFramesWritten);
            BeforeWriteFrameForTest?.Invoke();
        });
    }

    private long _ipcFramesWritten;

    internal long IpcFramesWrittenForTest => Volatile.Read(ref _ipcFramesWritten);

    internal Action? BeforeWriteFrameForTest { get; set; }

    private async Task InvalidateAndKillSessionAsync(BrowserHostSession faulted)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, faulted))
            {
                _session = null;
                _registry.Clear();
            }
        }
        finally
        {
            _lifecycleLock.Release();
        }

        faulted.ForceKill();
        await faulted.WaitForProcessExitBestEffortAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        await faulted.DisposeAsync().ConfigureAwait(false);
    }

    private void OnIdleTimerTick(object? state)
    {
        if (_disposed || _registry.ActiveCount > 0 || Volatile.Read(ref _inFlightCount) > 0)
        {
            return;
        }

        BrowserHostSession? current = _session;
        if (current is null || current.HasExited)
        {
            return;
        }

        if (DateTimeOffset.UtcNow - _lastActivityUtc < _idleTimeout)
        {
            return;
        }

        _ = Task.Run(async () =>
        {
            if (!_disposed &&
                _registry.ActiveCount == 0 &&
                Volatile.Read(ref _inFlightCount) == 0 &&
                DateTimeOffset.UtcNow - _lastActivityUtc >= _idleTimeout)
            {
                try
                {
                    await ShutdownAsync(CancellationToken.None, onlyIfIdle: true).ConfigureAwait(false);
                }
                catch
                {
                }
            }
        });
    }

    private unsafe HANDLE CreateKillOnCloseJob()
    {
        HANDLE job = PInvoke.CreateJobObject(null, (PCWSTR)null);
        if (job.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateJobObjectW failed.");
        }

        JOBOBJECT_EXTENDED_LIMIT_INFORMATION info = default;
        info.BasicLimitInformation.LimitFlags = JOB_OBJECT_LIMIT.JOB_OBJECT_LIMIT_KILL_ON_JOB_CLOSE;

        BOOL ok = PInvoke.SetInformationJobObject(
            job,
            JOBOBJECTINFOCLASS.JobObjectExtendedLimitInformation,
            &info,
            (uint)Marshal.SizeOf<JOBOBJECT_EXTENDED_LIMIT_INFORMATION>());
        if (!ok)
        {
            int err = Marshal.GetLastWin32Error();
            PInvoke.CloseHandle(job);
            throw new Win32Exception(err, "SetInformationJobObject(KILL_ON_JOB_CLOSE) failed.");
        }

        return job;
    }

    private void AssignProcessToJob(Process process)
    {
        lock (_jobLock)
        {
            if (_jobHandle.IsNull)
            {
                throw new ObjectDisposedException(nameof(ManagedBrowserSupervisor));
            }

            BOOL ok = PInvoke.AssignProcessToJobObject(_jobHandle, new HANDLE(process.Handle));
            if (!ok)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "AssignProcessToJobObject failed.");
            }
        }
    }

    private void CloseJobHandle()
    {
        lock (_jobLock)
        {
            if (!_jobHandle.IsNull)
            {
                PInvoke.CloseHandle(_jobHandle);
                _jobHandle = default;
            }
        }
    }

    private sealed class BrowserHostSession : IAsyncDisposable
    {
        private readonly Process _process;
        private readonly Stream _stdin;
        private readonly Stream _stdout;
        private readonly SemaphoreSlim _writeLock = new(1, 1);
        private readonly ConcurrentDictionary<string, TaskCompletionSource<IpcResponse>> _pending = new();
        private readonly CancellationTokenSource _readerCts = new();
        private readonly Task _readLoopTask;
        private readonly Task _stderrDrainTask;
        private readonly object _disposeSync = new();
        private readonly Action? _onWriteStarted;
        private Task? _disposeTask;
        private volatile bool _closed;

        public BrowserHostSession(Process process, int epoch, Action? onWriteStarted = null)
        {
            _process = process;
            Epoch = epoch;
            Pid = process.Id;
            _onWriteStarted = onWriteStarted;
            _stdin = process.StandardInput.BaseStream;
            _stdout = process.StandardOutput.BaseStream;
            _stderrDrainTask = DrainStderrAsync(process.StandardError, _readerCts.Token);
            _readLoopTask = ReadLoopAsync(_readerCts.Token);
        }

        public int Epoch { get; }
        public int Pid { get; }
        public bool HasExited => _closed || _process.HasExited;

        public async Task<(IpcResponse Response, bool TimedOut, bool Crashed)> SendAsync(
            IpcRequest request,
            CancellationToken deadlineCt,
            CancellationToken callerCt)
        {
            var tcs = new TaskCompletionSource<IpcResponse>(TaskCreationOptions.RunContinuationsAsynchronously);
            _pending[request.RequestId] = tcs;

            bool lockTaken = false;
            bool writeStarted = false;
            bool dispatched = false;

            try
            {
                try
                {
                    await _writeLock.WaitAsync(deadlineCt).ConfigureAwait(false);
                    lockTaken = true;
                }
                catch (OperationCanceledException) when (!callerCt.IsCancellationRequested)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(request.RequestId, false, ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                            $"Timed out acquiring browser-host stdin ({request.TimeoutMs}ms).", Dispatched: false, PayloadJson: null),
                        TimedOut: true,
                        Crashed: false);
                }

                if (HasExited)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(request.RequestId, false, ErrorCode.ERR_WORKER_RESTARTED,
                            "browser-host exited before dispatch.", Dispatched: false, PayloadJson: null),
                        TimedOut: false,
                        Crashed: true);
                }

                callerCt.ThrowIfCancellationRequested();

                try
                {
                    writeStarted = true;
                    _onWriteStarted?.Invoke();
                    await FrameCodec.WriteFrameAsync(_stdin, request, PhantomWinJsonContext.Default.IpcRequest, deadlineCt).ConfigureAwait(false);
                    dispatched = true;
                }
                catch (Exception ex)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(request.RequestId, false, ErrorCode.ERR_WORKER_RESTARTED,
                            $"Failed writing to browser-host: {ex.Message}", Dispatched: writeStarted || dispatched, PayloadJson: null),
                        TimedOut: false,
                        Crashed: true);
                }
            }
            finally
            {
                if (!writeStarted)
                {
                    _pending.TryRemove(request.RequestId, out _);
                }

                if (lockTaken)
                {
                    try
                    {
                        _writeLock.Release();
                    }
                    catch
                    {
                    }
                }
            }

            try
            {
                IpcResponse response = await tcs.Task.WaitAsync(deadlineCt).ConfigureAwait(false);
                bool crashed = !response.Success && response.Error == ErrorCode.ERR_WORKER_RESTARTED;
                return (response, TimedOut: false, Crashed: crashed);
            }
            catch (OperationCanceledException)
            {
                _pending.TryRemove(request.RequestId, out _);
                return (
                    new IpcResponse(request.RequestId, false, ErrorCode.ERR_TARGET_HUNG,
                        $"browser-host exceeded {request.TimeoutMs}ms.", Dispatched: true, PayloadJson: null),
                    TimedOut: true,
                    Crashed: false);
            }
        }

        public async Task GracefulShutdownAsync(CancellationToken ct)
        {
            if (HasExited)
            {
                return;
            }

            try
            {
                using var shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                shutdownCts.CancelAfter(4500);
                var req = new IpcRequest($"mb-shutdown-{Epoch}", $"mb-shutdown-{Epoch}", IpcMethod.Shutdown, 4000, "{}");
                await SendAsync(req, shutdownCts.Token, shutdownCts.Token).ConfigureAwait(false);
                await _process.WaitForExitAsync(shutdownCts.Token).ConfigureAwait(false);
            }
            catch
            {
                ForceKill();
            }
        }

        public void ForceKill()
        {
            _closed = true;
            try
            {
                if (!_process.HasExited)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            FailAllPending(ErrorCode.ERR_WORKER_RESTARTED, "browser-host session terminated.");
        }

        public async Task WaitForProcessExitBestEffortAsync(TimeSpan timeout)
        {
            try
            {
                if (!_process.HasExited)
                {
                    using var cts = new CancellationTokenSource(timeout);
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }

        public ValueTask DisposeAsync()
        {
            Task task;
            lock (_disposeSync)
            {
                _disposeTask ??= DisposeCoreAsync();
                task = _disposeTask;
            }

            return new ValueTask(task);
        }

        private async Task DisposeCoreAsync()
        {
            _closed = true;
            try
            {
                _readerCts.Cancel();
            }
            catch
            {
            }

            try
            {
                await _stdin.DisposeAsync().ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                await Task.WhenAll(_readLoopTask, _stderrDrainTask).WaitAsync(TimeSpan.FromSeconds(2)).ConfigureAwait(false);
            }
            catch
            {
            }

            try
            {
                _readerCts.Dispose();
                _process.Dispose();
            }
            catch
            {
            }
        }

        private async Task ReadLoopAsync(CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    IpcResponse? response = await FrameCodec.ReadFrameAsync(
                        _stdout,
                        PhantomWinJsonContext.Default.IpcResponse,
                        ct).ConfigureAwait(false);
                    if (response is null)
                    {
                        break;
                    }

                    if (_pending.TryRemove(response.RequestId, out TaskCompletionSource<IpcResponse>? tcs))
                    {
                        tcs.TrySetResult(response);
                    }
                }
            }
            catch (OperationCanceledException)
            {
                _closed = true;
            }
            catch (Exception ex)
            {
                _closed = true;
                FailAllPending(ErrorCode.ERR_WORKER_RESTARTED, $"browser-host stdout failed: {ex.Message}");
                return;
            }

            _closed = true;
            FailAllPending(ErrorCode.ERR_WORKER_RESTARTED, "browser-host stdout closed unexpectedly.");
        }

        private void FailAllPending(ErrorCode error, string reason)
        {
            foreach (KeyValuePair<string, TaskCompletionSource<IpcResponse>> kvp in _pending)
            {
                if (_pending.TryRemove(kvp.Key, out TaskCompletionSource<IpcResponse>? tcs))
                {
                    tcs.TrySetResult(new IpcResponse(kvp.Key, false, error, reason, Dispatched: true, PayloadJson: null));
                }
            }
        }

        private static async Task DrainStderrAsync(StreamReader stderr, CancellationToken ct)
        {
            try
            {
                while (!ct.IsCancellationRequested)
                {
                    string? line = await stderr.ReadLineAsync(ct).ConfigureAwait(false);
                    if (line is null)
                    {
                        break;
                    }

                    await Console.Error.WriteLineAsync($"[BrowserHost] {line}").ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }
}
