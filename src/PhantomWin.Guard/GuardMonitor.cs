using System.Collections.Concurrent;
using System.ComponentModel;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Guard;

/// <summary>
/// 焦点守卫监听器：在独立 STA 消息循环线程上安装只读 WinEvent 钩子
/// （EVENT_SYSTEM_FOREGROUND / EVENT_SYSTEM_CAPTURESTART / EVENT_OBJECT_FOCUS），
/// 并在观测窗口与 tailWindowMs 期间叠加基线采样轮询以捕捉焦点回弹、捕获切换、光标异常与新建模态弹窗。
/// 所有 Win32 探测均兼容 exebox-* 等受限桌面环境。
/// </summary>
public sealed partial class GuardMonitor : IGuardMonitor
{
    private const uint GuiObjectCaret = 0xFFFFFFF8u; // OBJID_CARET (-8)
    private const uint GuiObjectCursor = 0xFFFFFFF7u; // OBJID_CURSOR (-9)
    private const uint WsPopup = 0x80000000u;
    private const int DefaultSampleIntervalMs = 15;

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);
    private static int _windowClassSequence;

    private readonly CircuitBreaker _circuitBreaker;
    private readonly TimeProvider _timeProvider;
    private readonly int _sampleIntervalMs;
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _handoffLock = new();
    private readonly ConcurrentDictionary<string, GuardObservationSession> _sessions = new(StringComparer.Ordinal);
    private readonly GuardProcessCache _processCache = new();
    private readonly WINEVENTPROC _winEventProc;
    private readonly WNDPROC _wndProc;

    private Thread? _messageLoopThread;
    private uint _messageThreadId;
    private Task? _samplerTask;
    private CancellationTokenSource? _samplerCts;
    private AutoResetEvent? _samplerWakeEvent;
    private long _sequence;
    private long _samplerErrorCount;
    private long _hookErrorCount;
    private int _clipboardListenerHealthy;
    private bool _started;
    private int _disposed;

    public GuardMonitor()
        : this(circuitBreaker: null, timeProvider: null, sampleIntervalMs: DefaultSampleIntervalMs)
    {
    }

    public GuardMonitor(
        CircuitBreaker? circuitBreaker,
        TimeProvider? timeProvider = null,
        int sampleIntervalMs = DefaultSampleIntervalMs)
    {
        if (sampleIntervalMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(sampleIntervalMs), "采样间隔必须大于 0 ms。");
        }

        _circuitBreaker = circuitBreaker ?? new CircuitBreaker(timeProvider: timeProvider);
        _timeProvider = timeProvider ?? TimeProvider.System;
        _sampleIntervalMs = sampleIntervalMs;
        _winEventProc = OnWinEvent;
        _wndProc = OnMessageWindowProc;
    }

    public CircuitBreaker CircuitBreaker => _circuitBreaker;

    public bool IsGlobalFrozen => _circuitBreaker.IsGlobalFrozen;

    public long SamplerErrorCount => Volatile.Read(ref _samplerErrorCount);

    public bool IsHealthy =>
        _started &&
        Volatile.Read(ref _disposed) == 0 &&
        _messageLoopThread is { IsAlive: true } &&
        _samplerTask is { IsCompleted: false } &&
        Volatile.Read(ref _samplerErrorCount) == 0 &&
        Volatile.Read(ref _hookErrorCount) == 0 &&
        Volatile.Read(ref _clipboardListenerHealthy) == 1;

    public bool IsWindowFrozen(WindowRef windowRef) => _circuitBreaker.IsWindowFrozen(windowRef);

    public void Start()
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

        lock (_lifecycleLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_started)
            {
                return;
            }

            var readyTcs = new TaskCompletionSource(TaskCreationOptions.RunContinuationsAsynchronously);
            uint threadId = 0;

            var thread = new Thread(() => RunMessageLoop(readyTcs, ref threadId))
            {
                IsBackground = true,
                Name = "PhantomWin.Guard.MsgLoop"
            };
            thread.SetApartmentState(ApartmentState.STA);
            thread.Start();

            if (!readyTcs.Task.Wait(StartupTimeout))
            {
                if (threadId != 0)
                {
                    _ = PInvoke.PostThreadMessage(threadId, PInvoke.WM_QUIT, default, default);
                }

                thread.Join(ShutdownTimeout);
                throw new TimeoutException("GuardMonitor 消息循环线程启动超时。");
            }

            readyTcs.Task.GetAwaiter().GetResult();

            _messageLoopThread = thread;
            _messageThreadId = threadId;
            _samplerCts = new CancellationTokenSource();
            _samplerWakeEvent = new AutoResetEvent(false);
            _samplerTask = Task.Run(() => RunSamplerLoop(_samplerCts.Token));
            _started = true;
        }
    }

    public IDisposable BeginObservation(string operationId, WindowIdentity target) =>
        BeginObservation(operationId, target, allowTargetProcessInternalFocus: false);

    public IDisposable BeginObservation(
        string operationId,
        WindowIdentity target,
        bool allowTargetProcessInternalFocus)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);
        ArgumentNullException.ThrowIfNull(target);

        if (!_started)
        {
            Start();
        }

        List<GuardObservationSession>? supersedeCandidates = null;
        if (allowTargetProcessInternalFocus && target.Hwnd != 0)
        {
            foreach (var pair in _sessions)
            {
                GuardObservationSession existing = pair.Value;
                if (!existing.IsClosed &&
                    existing.AllowTargetProcessInternalFocus &&
                    existing.Target.Hwnd == target.Hwnd &&
                    existing.Target.Generation == target.Generation &&
                    existing.HasEnteredTailWindow)
                {
                    supersedeCandidates ??= [];
                    supersedeCandidates.Add(existing);
                    SampleSession(existing);
                }
            }
        }

        long contentProcessStartTicks = 0;
        if (target.ContentPid > 0)
        {
            contentProcessStartTicks = target.ContentPid == target.Pid
                ? target.ProcessStartTimeUtcTicks
                : _processCache.ResolveProcessStartTicks(target.ContentPid);
        }

        long baselineEventTickMs = unchecked((uint)Environment.TickCount);
        uint baselineTickU32 = unchecked((uint)baselineEventTickMs);
        long baselineCutoffSeq = Interlocked.Read(ref _sequence);
        long baselineCutoffMonoUs = GuardWin32Probes.GetCurrentMonotonicMicroseconds();
        ObservationBaseline baseline = CaptureBaseline(target);
        bool baselineFgIsManagedBrowser = allowTargetProcessInternalFocus &&
            baseline.ForegroundHwnd != 0 &&
            IsManagedBrowserTargetOwnership(
                target,
                contentProcessStartTicks,
                GuardWin32Probes.GetWindowProcessId(baseline.ForegroundHwnd),
                baseline.ForegroundHwnd);
        var session = new GuardObservationSession(
            operationId,
            target,
            baseline,
            allowTargetProcessInternalFocus,
            baselineFgIsManagedBrowser,
            contentProcessStartTicks,
            predecessorCutoffEventTickMs: supersedeCandidates is not null ? baselineTickU32 : null,
            predecessorCutoffMonoUs: supersedeCandidates is not null ? baselineCutoffMonoUs : 0,
            predecessorCutoffSequence: supersedeCandidates is not null ? baselineCutoffSeq : 0);

        // 在完成旧会话同步补采与新会话基线采集后，通过 _handoffLock 将截断时刻写入、前驱 MarkSuperseded 与新会话入表合并为原子交接，
        // 消除并发 WinEvent 回调在 TryAdd 与 MarkSuperseded 之间落入两边的重复记账窗口。
        lock (_handoffLock)
        {
            if (_sessions.ContainsKey(operationId))
            {
                throw new InvalidOperationException($"操作 '{operationId}' 已存在活跃的 Guard 观测会话。");
            }

            if (supersedeCandidates is not null)
            {
                long supersedeCutoffMonoUs = GuardWin32Probes.GetCurrentMonotonicMicroseconds();
                uint supersedeCutoffEventTickMs = unchecked((uint)Environment.TickCount);
                long supersedeCutoffSequence = Interlocked.Read(ref _sequence);
                session.UpdatePredecessorCutoff(supersedeCutoffMonoUs, supersedeCutoffEventTickMs, supersedeCutoffSequence);
                foreach (GuardObservationSession existing in supersedeCandidates)
                {
                    existing.MarkSuperseded(supersedeCutoffMonoUs, supersedeCutoffEventTickMs, supersedeCutoffSequence);
                }
            }

            if (!_sessions.TryAdd(operationId, session))
            {
                throw new InvalidOperationException($"操作 '{operationId}' 已存在活跃的 Guard 观测会话。");
            }
        }

        _samplerWakeEvent?.Set();
        return new ObservationScope(this, session);
    }

    public void MarkEnteredTailWindow(string operationId)
    {
        if (string.IsNullOrWhiteSpace(operationId))
        {
            return;
        }

        if (_sessions.TryGetValue(operationId, out GuardObservationSession? session))
        {
            session.MarkEnteredTailWindow();
        }
    }

    public async Task<IReadOnlyList<GuardEventRecord>> SnapshotAfterDelayAsync(
        string operationId,
        int delayMs,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        if (delayMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(delayMs), "即时采样窗口时长不能为负数。");
        }

        if (!_sessions.TryGetValue(operationId, out GuardObservationSession? session))
        {
            throw new InvalidOperationException($"找不到操作 '{operationId}' 的 Guard 观测会话。");
        }

        if (delayMs > 0)
        {
            await Task.Delay(TimeSpan.FromMilliseconds(delayMs), _timeProvider, ct).ConfigureAwait(false);
        }
        else
        {
            ct.ThrowIfCancellationRequested();
        }

        SampleSession(session);
        session.MarkEnteredTailWindow();
        return session.SnapshotEvents();
    }

    public async Task<IReadOnlyList<GuardEventRecord>> CompleteObservationAsync(
        string operationId,
        int tailWindowMs,
        CancellationToken ct)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentException.ThrowIfNullOrWhiteSpace(operationId);

        if (tailWindowMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(tailWindowMs), "尾窗守望时长不能为负数。");
        }

        if (!_sessions.TryGetValue(operationId, out GuardObservationSession? session))
        {
            throw new InvalidOperationException($"找不到操作 '{operationId}' 的 Guard 观测会话。");
        }

        try
        {
            if (tailWindowMs > 0)
            {
                await Task.Delay(TimeSpan.FromMilliseconds(tailWindowMs), _timeProvider, ct).ConfigureAwait(false);
            }
            else
            {
                ct.ThrowIfCancellationRequested();
            }

            SampleSession(session);
            return session.CompleteAndSnapshot();
        }
        finally
        {
            _sessions.TryRemove(operationId, out _);
            session.MarkClosed();
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        Thread? threadToJoin;
        uint threadId;
        CancellationTokenSource? samplerCts;
        AutoResetEvent? wakeEvent;
        Task? samplerTask;

        lock (_lifecycleLock)
        {
            _started = false;
            threadToJoin = _messageLoopThread;
            threadId = _messageThreadId;
            samplerCts = _samplerCts;
            wakeEvent = _samplerWakeEvent;
            samplerTask = _samplerTask;

            _messageLoopThread = null;
            _messageThreadId = 0;
            _samplerCts = null;
            _samplerWakeEvent = null;
            _samplerTask = null;
            Volatile.Write(ref _clipboardListenerHealthy, 0);
        }

        foreach (var pair in _sessions)
        {
            if (_sessions.TryRemove(pair.Key, out GuardObservationSession? session))
            {
                session.MarkClosed();
            }
        }

        if (samplerCts is not null)
        {
            try
            {
                samplerCts.Cancel();
            }
            catch
            {
            }
        }

        try
        {
            wakeEvent?.Set();
        }
        catch
        {
        }

        if (samplerTask is not null)
        {
            try
            {
                samplerTask.Wait(ShutdownTimeout);
            }
            catch
            {
            }
        }

        if (threadId != 0 && threadToJoin is { IsAlive: true })
        {
            _ = PInvoke.PostThreadMessage(threadId, PInvoke.WM_QUIT, default, default);
            threadToJoin.Join(ShutdownTimeout);
        }

        samplerCts?.Dispose();
        wakeEvent?.Dispose();
    }

    private unsafe void RunMessageLoop(TaskCompletionSource readyTcs, ref uint threadId)
    {
        string className = $"PhantomWin_Guard_{Environment.ProcessId}_{Interlocked.Increment(ref _windowClassSequence)}";
        HWND msgHwnd = HWND.Null;
        bool classRegistered = false;
        bool clipboardListening = false;
        HWINEVENTHOOK foregroundHook = HWINEVENTHOOK.Null;
        HWINEVENTHOOK captureHook = HWINEVENTHOOK.Null;
        HWINEVENTHOOK focusHook = HWINEVENTHOOK.Null;
        FreeLibrarySafeHandle? moduleHandle = null;

        try
        {
            threadId = PInvoke.GetCurrentThreadId();

            // 强制初始化当前线程消息队列，避免 PostThreadMessage(WM_QUIT) 竞态失败。
            _ = PInvoke.PeekMessage(out _, HWND.Null, 0, 0, PEEK_MESSAGE_REMOVE_TYPE.PM_NOREMOVE);

            foregroundHook = InstallWinEventHook(PInvoke.EVENT_SYSTEM_FOREGROUND, "EVENT_SYSTEM_FOREGROUND");
            captureHook = InstallWinEventHook(PInvoke.EVENT_SYSTEM_CAPTURESTART, "EVENT_SYSTEM_CAPTURESTART");
            focusHook = InstallWinEventHook(PInvoke.EVENT_OBJECT_FOCUS, "EVENT_OBJECT_FOCUS");

            // 剪贴板监听在受限桌面下按尽力而为方式挂载，不阻塞核心焦点守卫启动；实际成败反映于 IsHealthy。
            TryInstallClipboardListener(
                className,
                out moduleHandle,
                out classRegistered,
                out msgHwnd,
                out clipboardListening);
            Volatile.Write(ref _clipboardListenerHealthy, clipboardListening ? 1 : 0);

            readyTcs.TrySetResult();

            while (true)
            {
                int msgResult = PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0).Value;
                if (msgResult == 0)
                {
                    break;
                }

                if (msgResult < 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GuardMonitor GetMessageW 失败。");
                }

                _ = PInvoke.TranslateMessage(in msg);
                _ = PInvoke.DispatchMessage(in msg);
            }
        }
        catch (Exception ex)
        {
            readyTcs.TrySetException(ex);
        }
        finally
        {
            Volatile.Write(ref _clipboardListenerHealthy, 0);
            if (!focusHook.IsNull)
            {
                _ = PInvoke.UnhookWinEvent(focusHook);
            }

            if (!captureHook.IsNull)
            {
                _ = PInvoke.UnhookWinEvent(captureHook);
            }

            if (!foregroundHook.IsNull)
            {
                _ = PInvoke.UnhookWinEvent(foregroundHook);
            }

            if (clipboardListening && !msgHwnd.IsNull)
            {
                _ = PInvoke.RemoveClipboardFormatListener(msgHwnd);
            }

            if (!msgHwnd.IsNull)
            {
                _ = PInvoke.DestroyWindow(msgHwnd);
            }

            if (classRegistered && moduleHandle is not null)
            {
                _ = PInvoke.UnregisterClass(className, moduleHandle);
            }

            moduleHandle?.Dispose();

            GC.KeepAlive(_winEventProc);
            GC.KeepAlive(_wndProc);
        }
    }

    private HWINEVENTHOOK InstallWinEventHook(uint eventId, string eventName)
    {
        HWINEVENTHOOK hook = PInvoke.SetWinEventHook(
            eventId,
            eventId,
            HMODULE.Null,
            _winEventProc,
            0,
            0,
            PInvoke.WINEVENT_OUTOFCONTEXT);

        if (hook.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), $"SetWinEventHook({eventName}) 失败。");
        }

        return hook;
    }

    private unsafe void TryInstallClipboardListener(
        string className,
        out FreeLibrarySafeHandle? moduleHandle,
        out bool classRegistered,
        out HWND msgHwnd,
        out bool clipboardListening)
    {
        moduleHandle = null;
        classRegistered = false;
        msgHwnd = HWND.Null;
        clipboardListening = false;

        try
        {
            moduleHandle = PInvoke.GetModuleHandle((string?)null);
            var hInstance = new HINSTANCE(moduleHandle.DangerousGetHandle());

            fixed (char* pClassName = className)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = _wndProc,
                    hInstance = hInstance,
                    lpszClassName = new PCWSTR(pClassName)
                };

                if (PInvoke.RegisterClassEx(in wc) == 0)
                {
                    return;
                }

                classRegistered = true;
            }

            msgHwnd = PInvoke.CreateWindowEx(
                0,
                className,
                "PhantomWin.Guard",
                0,
                0,
                0,
                0,
                0,
                HWND.HWND_MESSAGE,
                null,
                moduleHandle,
                null);

            if (msgHwnd.IsNull)
            {
                return;
            }

            clipboardListening = PInvoke.AddClipboardFormatListener(msgHwnd);
        }
        catch
        {
            // 受限桌面下静默跳过剪贴板监听。
        }
    }

    private LRESULT OnMessageWindowProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        if (msg == PInvoke.WM_CLIPBOARDUPDATE)
        {
            try
            {
                EmitClipboardEvent();
            }
            catch
            {
                // 保持消息循环稳定。
            }

            return default;
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private unsafe void EmitClipboardEvent()
    {
        if (_sessions.IsEmpty)
        {
            return;
        }

        HWND owner = PInvoke.GetClipboardOwner();
        uint pid = 0;
        if (!owner.IsNull)
        {
            _ = PInvoke.GetWindowThreadProcessId(owner, &pid);
        }

        string? processName = pid > 0 ? _processCache.ResolveProcessName((int)pid) : null;
        var (cursorX, cursorY, hCursor, hasCursorPos) = GuardWin32Probes.TryReadCursorSnapshot();

        DispatchEventToActiveSessions(
            GuardEventKind.ClipboardUpdated,
            pid: (int)pid,
            hwnd: ((IntPtr)owner).ToInt64(),
            processName: processName,
            hasCursorPos: hasCursorPos,
            cursorX: cursorX,
            cursorY: cursorY,
            hCursor: hCursor,
            detail: owner.IsNull ? "owner=none" : null);
    }

    private unsafe void OnWinEvent(
        HWINEVENTHOOK hWinEventHook,
        uint eventType,
        HWND hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        try
        {
            if (_sessions.IsEmpty)
            {
                return;
            }

            if (eventType == PInvoke.EVENT_OBJECT_FOCUS)
            {
                if (hwnd.IsNull)
                {
                    return;
                }

                uint objId = unchecked((uint)idObject);
                if (objId == GuiObjectCaret || objId == GuiObjectCursor)
                {
                    return;
                }
            }

            uint pid = 0;
            if (!hwnd.IsNull)
            {
                _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            }

            string? processName = pid > 0 ? _processCache.ResolveProcessName((int)pid) : null;
            var (cursorX, cursorY, hCursor, hasCursorPos) = GuardWin32Probes.TryReadCursorSnapshot();
            long rawHwnd = ((IntPtr)hwnd).ToInt64();

            if (eventType == PInvoke.EVENT_SYSTEM_FOREGROUND)
            {
                DispatchEventToActiveSessions(
                    GuardEventKind.ForegroundChanged,
                    pid: (int)pid,
                    hwnd: rawHwnd,
                    processName: processName,
                    hasCursorPos: hasCursorPos,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: $"winevent=foreground;thread={idEventThread}",
                    eventTickMs: dwmsEventTime);
            }
            else if (eventType == PInvoke.EVENT_SYSTEM_CAPTURESTART)
            {
                HWND fgHwnd = PInvoke.GetForegroundWindow();
                long fgRaw = ((IntPtr)fgHwnd).ToInt64();
                uint fgTid = fgHwnd.IsNull ? 0 : GuardWin32Probes.GetWindowThreadId(fgHwnd);
                int fgPid = fgRaw != 0 ? GuardWin32Probes.GetWindowProcessId(fgRaw) : 0;
                DispatchCaptureStartToActiveSessions(
                    pid: (int)pid,
                    hwnd: rawHwnd,
                    processName: processName,
                    hasCursorPos: hasCursorPos,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    idEventThread: idEventThread,
                    fgTid: fgTid,
                    fgPid: fgPid,
                    fgHwnd: fgRaw,
                    eventTickMs: dwmsEventTime);
            }
            else if (eventType == PInvoke.EVENT_OBJECT_FOCUS)
            {
                DispatchEventToActiveSessions(
                    GuardEventKind.FocusChanged,
                    pid: (int)pid,
                    hwnd: rawHwnd,
                    processName: processName,
                    hasCursorPos: hasCursorPos,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: $"winevent=focus;obj={idObject};child={idChild}",
                    eventTickMs: dwmsEventTime);
            }
        }
        catch
        {
            // 绝不允许托管异常穿透 Win32 钩子回调边界，并记录异常使健康检查 fail-closed。
            Interlocked.Increment(ref _hookErrorCount);
        }
    }

    private sealed class ObservationScope(GuardMonitor monitor, GuardObservationSession session) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (monitor._sessions.TryGetValue(session.OperationId, out GuardObservationSession? current) &&
                ReferenceEquals(current, session))
            {
                monitor._sessions.TryRemove(session.OperationId, out _);
                session.MarkClosed();
            }
        }
    }
}
