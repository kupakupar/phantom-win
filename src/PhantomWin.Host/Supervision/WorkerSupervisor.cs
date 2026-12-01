using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Ipc;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.JobObjects;

namespace PhantomWin.Host.Supervision;

public sealed record WorkerCallResult(
    IpcResponse Response,
    int WorkerEpoch,
    bool TimedOut,
    bool WorkerRestarted);

/// <summary>
/// 管理 Worker 进程生命周期：Job Object 关联销毁、按需拉起、5 分钟空闲回收、
/// 按窗口串行写锁、以及已派发/未派发超时区分。
/// </summary>
public sealed class WorkerSupervisor : IAsyncDisposable, IDisposable
{
    public const string StrictSiblingWorkerEnvVar = "PHANTOMWIN_STRICT_SIBLING_WORKER";
    public static readonly TimeSpan DefaultIdleTimeout = TimeSpan.FromMinutes(5);
    public const int DefaultRequestTimeoutMs = 5000;
    private const long SeqBaseStride = 1_000L;
    private const long MaxAllowedSeqBase = int.MaxValue - 10_000L;

    private readonly string _workerExecutablePath;
    private readonly TimeSpan _idleTimeout;
    private readonly SemaphoreSlim _lifecycleLock = new(1, 1);
    private readonly ConcurrentDictionary<long, SemaphoreSlim> _windowWriteLocks = new();
    private readonly object _jobLock = new();
    private readonly Timer _idleTimer;

    private HANDLE _jobHandle;
    private WorkerSession? _session;
    private int _currentEpoch;
    private long _lastIssuedSeqBase;
    private long _highestSnapshotSeqObserved;
    private int _sequenceSpaceExhausted;
    private long _requestCounter;
    private int _inFlightCount;
    private DateTimeOffset _lastActivityUtc = DateTimeOffset.UtcNow;
    private bool _disposed;

    public WorkerSupervisor(
        string? workerExecutablePath = null,
        TimeSpan? idleTimeout = null,
        bool strictSiblingOnly = false)
    {
        _workerExecutablePath = ResolveWorkerExecutablePath(workerExecutablePath, strictSiblingOnly);
        _idleTimeout = idleTimeout ?? DefaultIdleTimeout;
        _jobHandle = CreateKillOnCloseJob();
        TimeSpan pollInterval = _idleTimeout < TimeSpan.FromSeconds(10)
            ? TimeSpan.FromMilliseconds(Math.Max(200, _idleTimeout.TotalMilliseconds / 2))
            : TimeSpan.FromSeconds(15);
        _idleTimer = new Timer(OnIdleTimerTick, null, pollInterval, pollInterval);
    }

    public int CurrentEpoch => Volatile.Read(ref _currentEpoch);

    public int? ActiveWorkerPid => _session is { HasExited: false } s ? s.Pid : null;

    public string WorkerExecutablePath => _workerExecutablePath;

    internal bool IsSequenceSpaceExhausted => Volatile.Read(ref _sequenceSpaceExhausted) != 0;

    internal void SetSequenceWatermarkForTest(long lastIssuedSeqBase, long highestObservedSeq)
    {
        _lifecycleLock.Wait();
        try
        {
            _lastIssuedSeqBase = lastIssuedSeqBase;
            AdvanceObservedSeqWatermark(highestObservedSeq);
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    internal async Task RecycleActiveSessionForTestAsync()
    {
        WorkerSession? session = _session;
        if (session is not null)
        {
            await InvalidateAndKillSessionAsync(session).ConfigureAwait(false);
        }
    }

    internal async Task RecycleSameSessionConcurrentlyForTestAsync(int concurrency = 4)
    {
        WorkerSession? session = _session;
        if (session is null || concurrency <= 0)
        {
            return;
        }

        Task[] tasks = new Task[concurrency];
        for (int i = 0; i < concurrency; i++)
        {
            tasks[i] = InvalidateAndKillSessionAsync(session);
        }

        await Task.WhenAll(tasks).ConfigureAwait(false);
    }

    public void RecordObservedSnapshotSeq(int snapshotSeq)
    {
        if (snapshotSeq <= 0)
        {
            return;
        }

        AdvanceObservedSeqWatermark(snapshotSeq);
    }

    public static bool TryComputeNextEpochSeqBase(
        int epoch,
        long lastIssuedSeqBase,
        long highestObservedSeq,
        out int seqBase)
    {
        if (epoch <= 1)
        {
            seqBase = 0;
            return true;
        }

        long floor = Math.Max(highestObservedSeq, lastIssuedSeqBase);
        long computed = floor + SeqBaseStride;
        if (computed <= lastIssuedSeqBase || computed > MaxAllowedSeqBase)
        {
            seqBase = 0;
            return false;
        }

        seqBase = (int)computed;
        return true;
    }

    private void AdvanceObservedSeqWatermark(long snapshotSeq)
    {
        if (snapshotSeq <= 0)
        {
            return;
        }

        while (true)
        {
            long current = Volatile.Read(ref _highestSnapshotSeqObserved);
            if (snapshotSeq <= current)
            {
                return;
            }

            if (Interlocked.CompareExchange(ref _highestSnapshotSeqObserved, snapshotSeq, current) == current)
            {
                return;
            }
        }
    }

    private void AbsorbSessionSequenceUpperBound(WorkerSession session)
    {
        long upperBound = session.SeqBase + session.SnapshotOpsDispatched;
        AdvanceObservedSeqWatermark(upperBound);
    }

    public async Task<int> EnsureStartedAsync(CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        WorkerSession session = await GetOrStartSessionAsync(ct).ConfigureAwait(false);
        return session.Epoch;
    }

    /// <summary>
    /// 主动对 Worker 发起 Ping 并校验构建版本与 IPC 协议版本与当前 Host 完全一致（供更新激活门禁与启动自检使用）。
    /// </summary>
    public async Task<PingResult> PingAndVerifyIdentityAsync(int timeoutMs = 4000, CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        WorkerCallResult call = await SendRequestAsync(
            IpcMethod.Ping,
            operationId: $"probe-ping-{Guid.NewGuid():N}",
            payloadJson: "{}",
            timeoutMs: timeoutMs,
            ct: ct).ConfigureAwait(false);

        if (!call.Response.Success || string.IsNullOrWhiteSpace(call.Response.PayloadJson))
        {
            throw new InvalidOperationException(
                $"Worker Ping 失败（error={call.Response.Error}, detail={call.Response.ErrorMessage ?? "empty"}）。");
        }

        PingResult ping = FrameCodec.DeserializePayload(call.Response.PayloadJson, PhantomWinJsonContext.Default.PingResult);
        if (!string.Equals(ping.BuildVersion, PhantomWinBuildInfo.CurrentVersion, StringComparison.Ordinal))
        {
            throw new InvalidOperationException(
                $"Host/Worker 构建版本不匹配（host={PhantomWinBuildInfo.CurrentVersion}, worker={ping.BuildVersion ?? "<null>"}）。");
        }

        if (ping.IpcProtocolVersion != PhantomWinBuildInfo.IpcProtocolVersion)
        {
            throw new InvalidOperationException(
                $"Host/Worker IPC 协议版本不匹配（host={PhantomWinBuildInfo.IpcProtocolVersion}, worker={ping.IpcProtocolVersion}）。");
        }

        return ping;
    }

    public async Task<WorkerCallResult> SendRequestAsync(
        IpcMethod method,
        string operationId,
        string payloadJson,
        WindowIdentity? writeLockTarget = null,
        int timeoutMs = DefaultRequestTimeoutMs,
        CancellationToken ct = default,
        int? expectedWorkerEpoch = null)
    {
        ObjectDisposedException.ThrowIf(_disposed, this);
        int effectiveTimeoutMs = timeoutMs > 0 ? timeoutMs : DefaultRequestTimeoutMs;
        string requestId = $"req-{Interlocked.Increment(ref _requestCounter)}";

        using CancellationTokenSource deadlineCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
        deadlineCts.CancelAfter(effectiveTimeoutMs);

        SemaphoreSlim? writeGate = writeLockTarget is not null
            ? _windowWriteLocks.GetOrAdd(writeLockTarget.Hwnd, static _ => new SemaphoreSlim(1, 1))
            : null;

        bool acquiredWriteGate = false;
        Interlocked.Increment(ref _inFlightCount);
        _lastActivityUtc = DateTimeOffset.UtcNow;

        try
        {
            if (writeGate is not null)
            {
                try
                {
                    await writeGate.WaitAsync(deadlineCts.Token).ConfigureAwait(false);
                    acquiredWriteGate = true;
                }
                catch (OperationCanceledException) when (!ct.IsCancellationRequested)
                {
                    return CreatePreDispatchTimeoutResult(requestId, CurrentEpoch, effectiveTimeoutMs);
                }
            }

            if (expectedWorkerEpoch.HasValue && expectedWorkerEpoch.Value > 0)
            {
                WorkerSession? existingSession = _session;
                if (existingSession is null ||
                    existingSession.HasExited ||
                    existingSession.Epoch != expectedWorkerEpoch.Value)
                {
                    return CreateEpochMismatchResult(requestId, existingSession?.Epoch ?? CurrentEpoch, expectedWorkerEpoch.Value);
                }
            }

            WorkerSession session;
            try
            {
                session = await GetOrStartSessionAsync(deadlineCts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException) when (!ct.IsCancellationRequested)
            {
                return CreatePreDispatchTimeoutResult(requestId, CurrentEpoch, effectiveTimeoutMs);
            }
            catch (InvalidOperationException ex)
            {
                return new WorkerCallResult(
                    new IpcResponse(
                        requestId,
                        Success: false,
                        ErrorCode.ERR_INTERNAL,
                        ErrorMessage: ex.Message,
                        Dispatched: false,
                        PayloadJson: null),
                    WorkerEpoch: CurrentEpoch,
                    TimedOut: false,
                    WorkerRestarted: false);
            }

            if (expectedWorkerEpoch.HasValue &&
                expectedWorkerEpoch.Value > 0 &&
                session.Epoch != expectedWorkerEpoch.Value)
            {
                return CreateEpochMismatchResult(requestId, session.Epoch, expectedWorkerEpoch.Value);
            }

            if (method is IpcMethod.ObserveTree or IpcMethod.WaitFor)
            {
                long dispatchedCount = session.RecordSnapshotOpDispatched();
                AdvanceObservedSeqWatermark(session.SeqBase + dispatchedCount);
            }

            IpcRequest request = new(requestId, operationId, method, effectiveTimeoutMs, payloadJson);
            (IpcResponse response, bool timedOut, bool crashed) =
                await session.SendAsync(request, deadlineCts.Token, ct).ConfigureAwait(false);

            bool workerReportedHung = !response.Success && response.Error == ErrorCode.ERR_TARGET_HUNG;
            if (timedOut || crashed || workerReportedHung)
            {
                try
                {
                    await InvalidateAndKillSessionAsync(session).ConfigureAwait(false);
                }
                catch
                {
                }
            }

            _lastActivityUtc = DateTimeOffset.UtcNow;
            return new WorkerCallResult(response, session.Epoch, timedOut || workerReportedHung, crashed);
        }
        finally
        {
            if (acquiredWriteGate && writeGate is not null)
            {
                writeGate.Release();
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
                (Volatile.Read(ref _inFlightCount) > 0 ||
                 DateTimeOffset.UtcNow - _lastActivityUtc < _idleTimeout))
            {
                return;
            }

            WorkerSession? session = _session;
            _session = null;
            if (session is not null)
            {
                AbsorbSessionSequenceUpperBound(session);
                await session.GracefulShutdownAsync(ct).ConfigureAwait(false);
                await session.DisposeAsync().ConfigureAwait(false);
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

        WorkerSession? session = Interlocked.Exchange(ref _session, null);
        if (session is not null)
        {
            session.ForceKill();
            await session.DisposeAsync().ConfigureAwait(false);
        }

        CloseJobHandle();
        _lifecycleLock.Dispose();
    }

    public void Dispose()
    {
        DisposeAsync().AsTask().GetAwaiter().GetResult();
    }

    private async Task<WorkerSession> GetOrStartSessionAsync(CancellationToken ct)
    {
        WorkerSession? existing = _session;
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

            if (Volatile.Read(ref _sequenceSpaceExhausted) != 0)
            {
                throw new InvalidOperationException(
                    "Worker 快照序号空间已耗尽（终态锁定），拒绝启动可能发生序号复用的新代 Worker。请重启 Host。");
            }

            if (_session is not null)
            {
                WorkerSession stale = _session;
                _session = null;
                AbsorbSessionSequenceUpperBound(stale);
                stale.ForceKill();
                await stale.WaitForProcessExitBestEffortAsync(TimeSpan.FromMilliseconds(500)).ConfigureAwait(false);
                await stale.DisposeAsync().ConfigureAwait(false);
            }

            int currentEpoch = Volatile.Read(ref _currentEpoch);
            if (currentEpoch >= int.MaxValue)
            {
                Volatile.Write(ref _sequenceSpaceExhausted, 1);
                throw new InvalidOperationException(
                    $"Worker 纪元空间已耗尽（epoch={currentEpoch}），已锁定为终态，拒绝启动新代 Worker。请重启 Host。");
            }

            int nextEpoch = currentEpoch + 1;
            if (!TryComputeNextEpochSeqBase(
                    nextEpoch,
                    _lastIssuedSeqBase,
                    Volatile.Read(ref _highestSnapshotSeqObserved),
                    out int seqBase))
            {
                Volatile.Write(ref _sequenceSpaceExhausted, 1);
                throw new InvalidOperationException(
                    $"Worker 快照序号空间已耗尽（epoch={nextEpoch}, lastBase={_lastIssuedSeqBase}），拒绝启动可能发生序号复用的新代 Worker。请重启 Host。");
            }

            WorkerSession created = StartWorkerSession(nextEpoch, seqBase);
            Volatile.Write(ref _currentEpoch, nextEpoch);
            _lastIssuedSeqBase = seqBase;
            _session = created;
            _lastActivityUtc = DateTimeOffset.UtcNow;
            return created;
        }
        finally
        {
            _lifecycleLock.Release();
        }
    }

    private WorkerSession StartWorkerSession(int epoch, int seqBase)
    {
        if (!File.Exists(_workerExecutablePath))
        {
            throw new FileNotFoundException(
                $"PhantomWin.Worker executable was not found at '{_workerExecutablePath}'.",
                _workerExecutablePath);
        }

        ProcessStartInfo psi = new()
        {
            FileName = _workerExecutablePath,
            Arguments = $"--parent-pid {Environment.ProcessId} --epoch {epoch} --seq-base {seqBase}",
            UseShellExecute = false,
            CreateNoWindow = true,
            RedirectStandardInput = true,
            RedirectStandardOutput = true,
            RedirectStandardError = true,
            WorkingDirectory = Path.GetDirectoryName(_workerExecutablePath) ?? AppContext.BaseDirectory
        };

        Process process = new()
        {
            StartInfo = psi,
            EnableRaisingEvents = true
        };

        if (!process.Start())
        {
            process.Dispose();
            throw new InvalidOperationException("Failed to start PhantomWin.Worker process.");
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

        return new WorkerSession(process, epoch, seqBase);
    }

    private async Task InvalidateAndKillSessionAsync(WorkerSession faulted)
    {
        await _lifecycleLock.WaitAsync().ConfigureAwait(false);
        try
        {
            if (ReferenceEquals(_session, faulted))
            {
                _session = null;
            }

            AbsorbSessionSequenceUpperBound(faulted);
        }
        finally
        {
            _lifecycleLock.Release();
        }

        try
        {
            faulted.ForceKill();
        }
        catch
        {
        }

        try
        {
            await faulted.WaitForProcessExitBestEffortAsync(TimeSpan.FromSeconds(1)).ConfigureAwait(false);
        }
        catch
        {
        }

        try
        {
            await faulted.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }
    }

    private void OnIdleTimerTick(object? state)
    {
        if (_disposed || Volatile.Read(ref _inFlightCount) > 0)
        {
            return;
        }

        WorkerSession? current = _session;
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
                throw new ObjectDisposedException(nameof(WorkerSupervisor));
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

    private static WorkerCallResult CreatePreDispatchTimeoutResult(string requestId, int epoch, int timeoutMs)
    {
        return new WorkerCallResult(
            new IpcResponse(
                requestId,
                Success: false,
                ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                ErrorMessage: $"Request timed out after {timeoutMs}ms before dispatch to Worker.",
                Dispatched: false,
                PayloadJson: null),
            WorkerEpoch: epoch,
            TimedOut: true,
            WorkerRestarted: false);
    }

    private static WorkerCallResult CreateEpochMismatchResult(string requestId, int actualEpoch, int expectedEpoch)
    {
        return new WorkerCallResult(
            new IpcResponse(
                requestId,
                Success: false,
                ErrorCode.ERR_STALE_TARGET,
                ErrorMessage: $"Worker epoch changed before dispatch (expected={expectedEpoch}, actual={actualEpoch}).",
                Dispatched: false,
                PayloadJson: null),
            WorkerEpoch: actualEpoch,
            TimedOut: false,
            WorkerRestarted: false);
    }

    public static string ResolveWorkerExecutablePath(string? explicitPath, bool strictSiblingOnly = false)
    {
        if (!string.IsNullOrWhiteSpace(explicitPath))
        {
            return Path.GetFullPath(explicitPath);
        }

        string sibling = Path.Combine(AppContext.BaseDirectory, "PhantomWin.Worker.exe");
        bool enforceSibling = strictSiblingOnly || IsTruthyEnv(Environment.GetEnvironmentVariable(StrictSiblingWorkerEnvVar));
        if (enforceSibling)
        {
            // 发布包与更新激活门禁模式下严格锁定同目录 Worker，绝不读取 PHANTOMWIN_WORKER_PATH 或回退至源码开发目录。
            return sibling;
        }

        string? envPath = Environment.GetEnvironmentVariable("PHANTOMWIN_WORKER_PATH");
        if (!string.IsNullOrWhiteSpace(envPath))
        {
            return Path.GetFullPath(envPath);
        }

        if (File.Exists(sibling))
        {
            return sibling;
        }

        DirectoryInfo? dir = new(AppContext.BaseDirectory);
        string[] configs = DetectBuildConfigurationOrder();
        while (dir is not null)
        {
            string workerDir = Path.Combine(dir.FullName, "src", "PhantomWin.Worker");
            if (Directory.Exists(workerDir))
            {
                foreach (string config in configs)
                {
                    string[] candidates =
                    [
                        Path.Combine(workerDir, "bin", config, "net10.0-windows10.0.26100.0", "PhantomWin.Worker.exe"),
                        Path.Combine(workerDir, "bin", "x64", config, "net10.0-windows10.0.26100.0", "PhantomWin.Worker.exe"),
                        Path.Combine(workerDir, "bin", config, "net10.0-windows10.0.26100.0", "win-x64", "PhantomWin.Worker.exe")
                    ];

                    foreach (string candidate in candidates)
                    {
                        if (File.Exists(candidate))
                        {
                            return candidate;
                        }
                    }
                }
            }

            dir = dir.Parent;
        }

        return sibling;
    }

    private static string[] DetectBuildConfigurationOrder()
    {
        return AppContext.BaseDirectory.Contains($"{Path.DirectorySeparatorChar}Release{Path.DirectorySeparatorChar}", StringComparison.OrdinalIgnoreCase)
            ? ["Release", "Debug"]
            : ["Debug", "Release"];
    }

    private static bool IsTruthyEnv(string? raw) =>
        string.Equals(raw?.Trim(), "1", StringComparison.Ordinal) ||
        string.Equals(raw?.Trim(), "true", StringComparison.OrdinalIgnoreCase);

    private sealed class WorkerSession : IAsyncDisposable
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
        private Task? _disposeTask;
        private long _snapshotOpsDispatched;
        private volatile bool _closed;

        public WorkerSession(Process process, int epoch, int seqBase)
        {
            _process = process;
            Epoch = epoch;
            SeqBase = seqBase;
            Pid = process.Id;
            _stdin = process.StandardInput.BaseStream;
            _stdout = process.StandardOutput.BaseStream;
            _stderrDrainTask = DrainStderrAsync(process.StandardError, _readerCts.Token);
            _readLoopTask = ReadLoopAsync(_readerCts.Token);
        }

        public int Epoch { get; }
        public int SeqBase { get; }
        public int Pid { get; }
        public long SnapshotOpsDispatched => Volatile.Read(ref _snapshotOpsDispatched);
        public bool HasExited => _closed || _process.HasExited;

        public long RecordSnapshotOpDispatched() => Interlocked.Increment(ref _snapshotOpsDispatched);

        public async Task<(IpcResponse Response, bool TimedOut, bool Crashed)> SendAsync(
            IpcRequest request,
            CancellationToken deadlineCt,
            CancellationToken callerCt)
        {
            TaskCompletionSource<IpcResponse> tcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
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
                        new IpcResponse(
                            request.RequestId,
                            false,
                            ErrorCode.ERR_TIMEOUT_NOT_DISPATCHED,
                            $"Timed out acquiring Worker stdin pipe before dispatch ({request.TimeoutMs}ms).",
                            Dispatched: false,
                            PayloadJson: null),
                        TimedOut: true,
                        Crashed: false);
                }
                catch (ObjectDisposedException)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(
                            request.RequestId,
                            false,
                            ErrorCode.ERR_WORKER_RESTARTED,
                            "Worker session was disposed before request dispatch.",
                            Dispatched: false,
                            PayloadJson: null),
                        TimedOut: false,
                        Crashed: true);
                }

                if (HasExited)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(
                            request.RequestId,
                            false,
                            ErrorCode.ERR_WORKER_RESTARTED,
                            "Worker had already exited before request dispatch.",
                            Dispatched: false,
                            PayloadJson: null),
                        TimedOut: false,
                        Crashed: true);
                }

                callerCt.ThrowIfCancellationRequested();

                try
                {
                    writeStarted = true;
                    await FrameCodec.WriteFrameAsync(
                        _stdin,
                        request,
                        PhantomWinJsonContext.Default.IpcRequest,
                        deadlineCt).ConfigureAwait(false);
                    dispatched = true;
                }
                catch (OperationCanceledException)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(
                            request.RequestId,
                            false,
                            ErrorCode.ERR_TARGET_HUNG,
                            $"Worker write was interrupted after frame write started ({request.TimeoutMs}ms); outcome unknown.",
                            Dispatched: true,
                            PayloadJson: null),
                        TimedOut: true,
                        Crashed: true);
                }
                catch (Exception ex)
                {
                    _pending.TryRemove(request.RequestId, out _);
                    return (
                        new IpcResponse(
                            request.RequestId,
                            false,
                            ErrorCode.ERR_WORKER_RESTARTED,
                            $"Failed writing request to Worker: {ex.Message}",
                            Dispatched: writeStarted || dispatched,
                            PayloadJson: null),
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
                    catch (ObjectDisposedException)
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
                string message = callerCt.IsCancellationRequested
                    ? "Caller cancelled request after frame was dispatched to Worker; outcome unknown."
                    : $"Worker exceeded {request.TimeoutMs}ms after request dispatch.";
                return (
                    new IpcResponse(
                        request.RequestId,
                        false,
                        ErrorCode.ERR_TARGET_HUNG,
                        message,
                        Dispatched: true,
                        PayloadJson: null),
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
                using CancellationTokenSource shutdownCts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                shutdownCts.CancelAfter(1500);
                IpcRequest shutdownReq = new($"shutdown-{Epoch}", $"shutdown-{Epoch}", IpcMethod.Shutdown, 1000, "{}");
                await SendAsync(shutdownReq, shutdownCts.Token, shutdownCts.Token).ConfigureAwait(false);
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

            FailAllPending(ErrorCode.ERR_WORKER_RESTARTED, "Worker session terminated.");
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
            }
            catch
            {
            }

            try
            {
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
                FailAllPending(ErrorCode.ERR_WORKER_RESTARTED, $"Worker stdout read failed: {ex.Message}");
                return;
            }

            _closed = true;
            FailAllPending(ErrorCode.ERR_WORKER_RESTARTED, "Worker stdout closed unexpectedly.");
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

                    await Console.Error.WriteLineAsync($"[Worker] {line}").ConfigureAwait(false);
                }
            }
            catch
            {
            }
        }
    }
}
