using PhantomWin.Adapters.Chromium.Cdp;

namespace PhantomWin.Adapters.Chromium.Launch;

/// <summary>可观测的受控进程与通道启动后端抽象（支持测试替身注入，避免 Wave 1 启动真实浏览器窗口）。</summary>
public interface IChromiumProcessBackend
{
    bool SupportsDynamicZeroPort => false;

    Task<LaunchedProcessHandle> StartWithPipeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        CancellationToken ct);

    Task<LaunchedProcessHandle> StartWithPipeAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation,
        CancellationToken ct) =>
        StartWithPipeAsync(executablePath, arguments, ct);

    Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int loopbackPort,
        TimeSpan handshakeTimeout,
        CancellationToken ct);

    Task<LaunchedProcessHandle> StartWithLoopbackPortAsync(
        string executablePath,
        IReadOnlyList<string> arguments,
        int loopbackPort,
        TimeSpan handshakeTimeout,
        string? expectedPhysicalExecutablePath,
        string? expectedSha256,
        bool requireStandardInstallLocation,
        CancellationToken ct) =>
        StartWithLoopbackPortAsync(executablePath, arguments, loopbackPort, handshakeTimeout, ct);
}

/// <summary>已启动浏览器进程与通道句柄封装。</summary>
public sealed class LaunchedProcessHandle : IAsyncDisposable
{
    private readonly Func<CancellationToken, Task>? _gracefulStopAsync;
    private readonly Action? _forceTerminate;
    private readonly Func<bool>? _confirmForceTerminate;
    private readonly Func<ValueTask>? _disposeResourcesAsync;
    private readonly Func<bool>? _hasExitedProbe;
    private int _disposed;

    public LaunchedProcessHandle(
        int processId,
        CdpPipeClient client,
        Uri? loopbackDebuggerUri,
        Func<CancellationToken, Task>? gracefulStopAsync = null,
        Action? forceTerminate = null,
        Func<ValueTask>? disposeResourcesAsync = null,
        Func<bool>? hasExitedProbe = null,
        Func<bool>? confirmForceTerminate = null)
    {
        ProcessId = processId;
        Client = client ?? throw new ArgumentNullException(nameof(client));
        LoopbackDebuggerUri = loopbackDebuggerUri;
        _gracefulStopAsync = gracefulStopAsync;
        _forceTerminate = forceTerminate;
        _disposeResourcesAsync = disposeResourcesAsync;
        _hasExitedProbe = hasExitedProbe;
        _confirmForceTerminate = confirmForceTerminate;
    }

    public int ProcessId { get; }

    public CdpPipeClient Client { get; }

    public Uri? LoopbackDebuggerUri { get; }

    public bool HasExited => _hasExitedProbe?.Invoke() ?? Volatile.Read(ref _disposed) != 0;

    /// <summary>释放会话时是否已明确观测或等待确认底层进程完全退出。</summary>
    public bool ExitConfirmed { get; private set; }

    public async Task ShutdownAsync(TimeSpan gracefulTimeout, CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return;
        }

        if (_gracefulStopAsync is not null)
        {
            try
            {
                using var cts = CancellationTokenSource.CreateLinkedTokenSource(ct);
                cts.CancelAfter(gracefulTimeout);
                await _gracefulStopAsync(cts.Token).ConfigureAwait(false);
            }
            catch
            {
                if (_confirmForceTerminate is not null)
                {
                    _ = _confirmForceTerminate();
                }
                else
                {
                    _forceTerminate?.Invoke();
                }
            }
        }
        else if (_confirmForceTerminate is not null)
        {
            _ = _confirmForceTerminate();
        }
        else
        {
            _forceTerminate?.Invoke();
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await Client.DisposeAsync().ConfigureAwait(false);
        }
        catch
        {
        }

        bool exited = false;
        if (_hasExitedProbe is not null)
        {
            try
            {
                exited = _hasExitedProbe();
            }
            catch
            {
                exited = false;
            }
        }

        if (!exited)
        {
            if (_confirmForceTerminate is not null)
            {
                try
                {
                    exited = _confirmForceTerminate();
                }
                catch
                {
                    exited = false;
                }
            }
            else
            {
                try
                {
                    _forceTerminate?.Invoke();
                }
                catch
                {
                }

                try
                {
                    exited = _hasExitedProbe?.Invoke() ?? true;
                }
                catch
                {
                    exited = false;
                }
            }
        }

        ExitConfirmed = exited;

        if (_disposeResourcesAsync is not null)
        {
            try
            {
                await _disposeResourcesAsync().ConfigureAwait(false);
            }
            catch
            {
            }
        }
    }
}
