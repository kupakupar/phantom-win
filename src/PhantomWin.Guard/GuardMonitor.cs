using System.Collections.Concurrent;
using System.ComponentModel;
using System.Diagnostics;
using System.Drawing;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Guard;

/// <summary>
/// 焦点守卫监听器：在独立 STA 消息循环线程上安装只读 WinEvent 钩子
/// （EVENT_SYSTEM_FOREGROUND / EVENT_SYSTEM_CAPTURESTART / EVENT_OBJECT_FOCUS），
/// 并在观测窗口与 tailWindowMs 期间叠加基线采样轮询以捕捉焦点回弹、捕获切换、光标异常与新建模态弹窗。
/// 所有 Win32 探测均兼容 exebox-* 等受限桌面环境。
/// </summary>
public sealed class GuardMonitor : IGuardMonitor
{
    private const uint GuiObjectCaret = 0xFFFFFFF8u; // OBJID_CARET (-8)
    private const uint GuiObjectCursor = 0xFFFFFFF7u; // OBJID_CURSOR (-9)
    private const uint WsPopup = 0x80000000u;
    private const int DefaultSampleIntervalMs = 15;
    private const int MaxProcessNameCacheEntries = 512;

    private static readonly TimeSpan StartupTimeout = TimeSpan.FromSeconds(5);
    private static readonly TimeSpan ShutdownTimeout = TimeSpan.FromSeconds(3);
    private static readonly long ProcessCacheTtlTicks = Stopwatch.Frequency;
    private static int _windowClassSequence;

    private readonly CircuitBreaker _circuitBreaker;
    private readonly TimeProvider _timeProvider;
    private readonly int _sampleIntervalMs;
    private readonly Lock _lifecycleLock = new();
    private readonly Lock _handoffLock = new();
    private readonly ConcurrentDictionary<string, ObservationSession> _sessions = new(StringComparer.Ordinal);
    private readonly ConcurrentDictionary<int, (string? Name, long CachedAtTicks)> _processNameCache = new();
    private readonly ConcurrentDictionary<int, (long StartTicks, long CachedAtTicks)> _processStartTicksCache = new();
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

        List<ObservationSession>? supersedeCandidates = null;
        if (allowTargetProcessInternalFocus && target.Hwnd != 0)
        {
            foreach (var pair in _sessions)
            {
                ObservationSession existing = pair.Value;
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
                : ResolveProcessStartTicks(target.ContentPid);
        }

        long baselineEventTickMs = unchecked((uint)Environment.TickCount);
        uint baselineTickU32 = unchecked((uint)baselineEventTickMs);
        long baselineCutoffSeq = Interlocked.Read(ref _sequence);
        long baselineCutoffMonoUs = GetCurrentMonotonicMicroseconds();
        ObservationBaseline baseline = CaptureBaseline(target);
        bool baselineFgIsManagedBrowser = allowTargetProcessInternalFocus &&
            baseline.ForegroundHwnd != 0 &&
            IsManagedBrowserTargetOwnership(
                target,
                contentProcessStartTicks,
                GetWindowProcessId(baseline.ForegroundHwnd),
                baseline.ForegroundHwnd);
        var session = new ObservationSession(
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
                long supersedeCutoffMonoUs = GetCurrentMonotonicMicroseconds();
                uint supersedeCutoffEventTickMs = unchecked((uint)Environment.TickCount);
                long supersedeCutoffSequence = Interlocked.Read(ref _sequence);
                session.UpdatePredecessorCutoff(supersedeCutoffMonoUs, supersedeCutoffEventTickMs, supersedeCutoffSequence);
                foreach (ObservationSession existing in supersedeCandidates)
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

        if (_sessions.TryGetValue(operationId, out ObservationSession? session))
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

        if (!_sessions.TryGetValue(operationId, out ObservationSession? session))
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

        if (!_sessions.TryGetValue(operationId, out ObservationSession? session))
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
            if (_sessions.TryRemove(pair.Key, out ObservationSession? session))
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

        string? processName = pid > 0 ? ResolveProcessName((int)pid) : null;
        var (cursorX, cursorY, hCursor, hasCursorPos) = TryReadCursorSnapshot();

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

            string? processName = pid > 0 ? ResolveProcessName((int)pid) : null;
            var (cursorX, cursorY, hCursor, hasCursorPos) = TryReadCursorSnapshot();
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
                uint fgTid = fgHwnd.IsNull ? 0 : GetWindowThreadId(fgHwnd);
                int fgPid = fgRaw != 0 ? GetWindowProcessId(fgRaw) : 0;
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

    private void RunSamplerLoop(CancellationToken ct)
    {
        while (!ct.IsCancellationRequested)
        {
            try
            {
                if (_sessions.IsEmpty)
                {
                    _samplerWakeEvent?.WaitOne(100);
                    continue;
                }

                SamplerDesktopTickSnapshot tick = CaptureSamplerDesktopTickSnapshot();
                foreach (var pair in _sessions)
                {
                    if (ct.IsCancellationRequested)
                    {
                        break;
                    }

                    try
                    {
                        SampleSession(pair.Value, tick);
                    }
                    catch (OperationCanceledException) when (ct.IsCancellationRequested)
                    {
                        return;
                    }
                    catch (Exception ex)
                    {
                        long errNum = Interlocked.Increment(ref _samplerErrorCount);
                        if (errNum <= 5)
                        {
                            _ = Console.Error.WriteLineAsync($"[GuardMonitor] SampleSession exception #{errNum}: {ex.Message}");
                        }
                    }
                }

                ct.WaitHandle.WaitOne(_sampleIntervalMs);
            }
            catch (OperationCanceledException) when (ct.IsCancellationRequested)
            {
                break;
            }
            catch (Exception ex)
            {
                long errNum = Interlocked.Increment(ref _samplerErrorCount);
                if (errNum <= 5)
                {
                    _ = Console.Error.WriteLineAsync($"[GuardMonitor] RunSamplerLoop exception #{errNum}: {ex.Message}");
                }
            }
        }
    }

    private ObservationBaseline CaptureBaseline(WindowIdentity target)
    {
        long baselineWallClockUtcTicks = DateTime.UtcNow.Ticks;
        HWND fgHwnd = PInvoke.GetForegroundWindow();
        long fgHwndRaw = ((IntPtr)fgHwnd).ToInt64();

        GUITHREADINFO fgGui = default;
        bool hasGuiInfo = TryGetGuiThreadInfo(0, out fgGui);
        uint targetTid = target.Hwnd != 0 && WindowIdentityResolver.IsWindowValid(target.Hwnd)
            ? GetWindowThreadId(new HWND((nint)target.Hwnd))
            : 0;
        GUITHREADINFO targetGui = default;
        bool hasTargetGuiInfo = targetTid != 0 && TryGetGuiThreadInfo(targetTid, out targetGui);

        uint contentTid = target.ContentHwnd != 0 &&
                          target.ContentHwnd != target.Hwnd &&
                          WindowIdentityResolver.IsWindowValid(target.ContentHwnd)
            ? GetWindowThreadId(new HWND((nint)target.ContentHwnd))
            : 0;
        GUITHREADINFO contentGui = default;
        bool hasContentGuiInfo = contentTid != 0 && contentTid != targetTid && TryGetGuiThreadInfo(contentTid, out contentGui);

        bool hasCursorPos = PInvoke.GetCursorPos(out Point cursorPt);
        bool hasCursorShape = TryGetCursorInfo(out CURSORINFO cursorInfo);
        bool hasClipCursor = PInvoke.GetClipCursor(out RECT clipRect);
        bool hasLastInput = TryGetLastInput(out uint lastInputDwTime);

        HashSet<long> targetVisiblePopups = SnapshotTargetVisibleTopLevelWindows(target);

        return new ObservationBaseline(
            BaselineWallClockUtcTicks: baselineWallClockUtcTicks,
            ForegroundHwnd: fgHwndRaw,
            HasForegroundGuiInfo: hasGuiInfo,
            ForegroundGuiFocusHwnd: hasGuiInfo ? ((IntPtr)fgGui.hwndFocus).ToInt64() : 0,
            ForegroundGuiCaptureHwnd: hasGuiInfo ? ((IntPtr)fgGui.hwndCapture).ToInt64() : 0,
            HasTargetGuiInfo: hasTargetGuiInfo,
            TargetGuiFocusHwnd: hasTargetGuiInfo ? ((IntPtr)targetGui.hwndFocus).ToInt64() : 0,
            TargetGuiCaptureHwnd: hasTargetGuiInfo ? ((IntPtr)targetGui.hwndCapture).ToInt64() : 0,
            HasContentGuiInfo: hasContentGuiInfo,
            ContentGuiFocusHwnd: hasContentGuiInfo ? ((IntPtr)contentGui.hwndFocus).ToInt64() : 0,
            ContentGuiCaptureHwnd: hasContentGuiInfo ? ((IntPtr)contentGui.hwndCapture).ToInt64() : 0,
            HasCursorPos: hasCursorPos,
            CursorX: hasCursorPos ? cursorPt.X : 0,
            CursorY: hasCursorPos ? cursorPt.Y : 0,
            HasCursorShape: hasCursorShape,
            HCursor: hasCursorShape ? ((IntPtr)cursorInfo.hCursor).ToInt64() : 0,
            HasClipCursor: hasClipCursor,
            ClipRect: hasClipCursor ? clipRect : default,
            HasLastInput: hasLastInput,
            LastInputDwTime: lastInputDwTime,
            TargetVisibleWindows: targetVisiblePopups);
    }

    private void SampleSession(ObservationSession session, SamplerDesktopTickSnapshot? sharedTick = null)
    {
        lock (session.SampleLock)
        {
            if (session.IsClosed)
            {
                return;
            }

            SamplerDesktopTickSnapshot tick = sharedTick ?? CaptureSamplerDesktopTickSnapshot();
            long fgHwndRaw = tick.ForegroundHwnd;
            GUITHREADINFO fgGui = tick.ForegroundGui;
            bool hasGuiInfo = tick.HasForegroundGuiInfo;
            bool hasTargetGuiInfo = tick.TryGetWindowGuiInfo(session.Target.Hwnd, out uint targetTid, out GUITHREADINFO targetGui);

            uint contentTid = 0;
            GUITHREADINFO contentGui = default;
            bool hasContentGuiInfo = false;
            if (session.Target.ContentHwnd != 0 && session.Target.ContentHwnd != session.Target.Hwnd)
            {
                bool gotContent = tick.TryGetWindowGuiInfo(session.Target.ContentHwnd, out contentTid, out contentGui);
                hasContentGuiInfo = gotContent && contentTid != targetTid;
            }

            bool hasCursorPos = tick.HasCursorPos;
            Point cursorPt = tick.CursorPos;
            bool hasCursorShape = tick.HasCursorShape;
            long tickHCursor = tick.HCursor;
            bool hasClipCursor = tick.HasClipCursor;
            RECT clipRect = tick.ClipRect;
            bool hasLastInput = tick.HasLastInput;
            uint lastInputDwTime = tick.LastInputDwTime;

            int cursorX = hasCursorPos ? cursorPt.X : session.LastCursorX;
            int cursorY = hasCursorPos ? cursorPt.Y : session.LastCursorY;
            long hCursor = hasCursorShape ? tickHCursor : session.LastHCursor;

            if (fgHwndRaw != session.LastForegroundHwnd)
            {
                long prev = session.LastForegroundHwnd;
                session.LastForegroundHwnd = fgHwndRaw;
                int fgPid = GetWindowProcessId(fgHwndRaw);
                int prevPid = prev != 0 ? GetWindowProcessId(prev) : 0;
                bool relatedTransition =
                    IsTargetRelatedWindow(session, fgPid, fgHwndRaw) ||
                    IsTargetRelatedWindow(session, prevPid, prev);
                bool recentHuman = tick.RecentHardwareInput;
                if (relatedTransition)
                {
                    bool cursorInsideTarget = hasCursorPos &&
                                              IsCursorInsideTargetOrEventWindow(session, fgHwndRaw, hasCursorPos: true, cursorX, cursorY);
                    bool degradeToSuspect = ShouldDegradeTargetIntrusionToSuspect(
                        recentHuman,
                        cursorInsideTarget,
                        GuardEventKind.ForegroundChanged);
                    string fgDetail = degradeToSuspect
                        ? "severity=suspect;human_input_adjacent;poll=foreground"
                        : "poll=foreground";
                    RecordSessionEvent(
                        session,
                        GuardEventKind.ForegroundChanged,
                        pid: fgPid,
                        hwnd: fgHwndRaw,
                        processName: fgPid > 0 ? ResolveProcessName(fgPid) : null,
                        cursorX: cursorX,
                        cursorY: cursorY,
                        hCursor: hCursor,
                        detail: fgDetail);
                }
                else if (!recentHuman)
                {
                    RecordSessionEvent(
                        session,
                        GuardEventKind.ForegroundChanged,
                        pid: fgPid,
                        hwnd: fgHwndRaw,
                        processName: fgPid > 0 ? ResolveProcessName(fgPid) : null,
                        cursorX: cursorX,
                        cursorY: cursorY,
                        hCursor: hCursor,
                        detail: "poll=foreground");
                }
            }

            if (fgHwndRaw != 0 && fgHwndRaw != session.InitialForegroundHwnd)
            {
                session.MarkObservedForegroundLeaveInitial();
            }

            int tickFgPid = fgHwndRaw != 0 ? GetWindowProcessId(fgHwndRaw) : 0;

            if (hasGuiInfo)
            {
                SampleGuiThreadInfo(
                    session,
                    fgGui,
                    slot: GuiThreadSlot.Foreground,
                    trackCapture: true,
                    liveForegroundHwnd: fgHwndRaw,
                    liveForegroundPid: tickFgPid,
                    cursorX,
                    cursorY,
                    hCursor);
            }

            uint fgTid = tick.ForegroundTid;
            if (hasTargetGuiInfo)
            {
                bool targetIsForegroundThread = targetTid != 0 && targetTid == fgTid;
                SampleGuiThreadInfo(
                    session,
                    targetGui,
                    slot: GuiThreadSlot.Target,
                    trackCapture: targetIsForegroundThread,
                    liveForegroundHwnd: fgHwndRaw,
                    liveForegroundPid: tickFgPid,
                    cursorX,
                    cursorY,
                    hCursor);
            }

            if (hasContentGuiInfo)
            {
                bool contentIsForegroundThread = contentTid != 0 && contentTid == fgTid;
                SampleGuiThreadInfo(
                    session,
                    contentGui,
                    slot: GuiThreadSlot.Content,
                    trackCapture: contentIsForegroundThread,
                    liveForegroundHwnd: fgHwndRaw,
                    liveForegroundPid: tickFgPid,
                    cursorX,
                    cursorY,
                    hCursor);
            }

            // 先更新系统最近硬件输入时间戳：正常用户移动鼠标或按键属于前台正常使用，不应将用户自身交互误判为后台入侵事件。
            bool recentHardwareInput = false;
            if (hasLastInput)
            {
                if (!session.HasLastInput)
                {
                    session.HasLastInput = true;
                    session.LastInputDwTime = lastInputDwTime;
                }
                else if (lastInputDwTime != session.LastInputDwTime)
                {
                    session.LastInputDwTime = lastInputDwTime;
                    session.LastHardwareInputMonoTicks = Stopwatch.GetTimestamp();
                }

                if (session.LastHardwareInputMonoTicks != 0)
                {
                    long elapsedMs = (Stopwatch.GetTimestamp() - session.LastHardwareInputMonoTicks) * 1000 / Stopwatch.Frequency;
                    recentHardwareInput = elapsedMs <= 150;
                }
            }

            // 受限桌面下 GetCursorPos 返回 false 时，按不可用安全跳过光标比对。
            if (hasCursorPos)
            {
                if (!session.HasCursorPos)
                {
                    session.HasCursorPos = true;
                    session.LastCursorX = cursorPt.X;
                    session.LastCursorY = cursorPt.Y;
                }
                else if (cursorPt.X != session.LastCursorX || cursorPt.Y != session.LastCursorY)
                {
                    int prevX = session.LastCursorX;
                    int prevY = session.LastCursorY;
                    session.LastCursorX = cursorPt.X;
                    session.LastCursorY = cursorPt.Y;
                    if (!recentHardwareInput)
                    {
                        RecordSessionEvent(
                            session,
                            GuardEventKind.CursorMoved,
                            cursorX: cursorPt.X,
                            cursorY: cursorPt.Y,
                            hCursor: hCursor,
                            detail: $"poll=cursor_pos;prev=({prevX},{prevY})");
                    }
                }
            }

            if (hasCursorShape)
            {
                if (!session.HasCursorShape)
                {
                    session.HasCursorShape = true;
                    session.LastHCursor = hCursor;
                }
                else if (hCursor != session.LastHCursor)
                {
                    session.LastHCursor = hCursor;
                    if (!recentHardwareInput)
                    {
                        RecordSessionEvent(
                            session,
                            GuardEventKind.CursorShapeChanged,
                            cursorX: cursorX,
                            cursorY: cursorY,
                            hCursor: hCursor,
                            detail: "severity=suspect;poll=cursor_shape");
                    }
                }
            }

            // 受限桌面下 GetClipCursor 返回 false 时，安全跳过裁剪区域比对。
            if (hasClipCursor)
            {
                if (!session.HasClipCursor)
                {
                    session.HasClipCursor = true;
                    session.LastClipRect = clipRect;
                }
                else if (!RectsEqual(clipRect, session.LastClipRect))
                {
                    RECT prev = session.LastClipRect;
                    session.LastClipRect = clipRect;
                    RecordSessionEvent(
                        session,
                        GuardEventKind.CursorMoved,
                        cursorX: cursorX,
                        cursorY: cursorY,
                        hCursor: hCursor,
                        detail: $"severity=suspect;poll=clip_cursor;prev=({prev.left},{prev.top},{prev.right},{prev.bottom});curr=({clipRect.left},{clipRect.top},{clipRect.right},{clipRect.bottom})");
                }
            }

            DetectNewTargetPopups(session, tick, cursorX, cursorY, hCursor);
        }
    }

    private void SampleGuiThreadInfo(
        ObservationSession session,
        in GUITHREADINFO guiInfo,
        GuiThreadSlot slot,
        bool trackCapture,
        long liveForegroundHwnd,
        int liveForegroundPid,
        int cursorX,
        int cursorY,
        long hCursor)
    {
        long focusHwnd = ((IntPtr)guiInfo.hwndFocus).ToInt64();
        long captureHwnd = ((IntPtr)guiInfo.hwndCapture).ToInt64();
        bool isTargetSlot = slot != GuiThreadSlot.Foreground;
        bool hasBaseline = slot switch
        {
            GuiThreadSlot.Foreground => session.HasForegroundGuiInfo,
            GuiThreadSlot.Target => session.HasTargetGuiInfo,
            _ => session.HasContentGuiInfo
        };

        if (!hasBaseline)
        {
            SetGuiBaseline(session, slot, focusHwnd, captureHwnd);
            return;
        }

        string prefix = slot switch
        {
            GuiThreadSlot.Foreground => "gui",
            GuiThreadSlot.Target => "target_gui",
            _ => "content_gui"
        };

        long prevFocus = slot switch
        {
            GuiThreadSlot.Foreground => session.LastForegroundGuiFocusHwnd,
            GuiThreadSlot.Target => session.LastTargetGuiFocusHwnd,
            _ => session.LastContentGuiFocusHwnd
        };

        if (focusHwnd != prevFocus && focusHwnd != 0)
        {
            int pid = GetWindowProcessId(focusHwnd);
            if (isTargetSlot || !IsHumanForegroundNoise(session, GuardEventKind.FocusChanged, pid, focusHwnd))
            {
                string detail = isTargetSlot && ShouldDegradeManagedBrowserFocusEvent(session, pid, focusHwnd, liveForegroundHwnd, liveForegroundPid)
                    ? $"severity=suspect;managed_browser_internal_focus;poll={prefix}_focus"
                    : $"poll={prefix}_focus";
                RecordSessionEvent(
                    session,
                    GuardEventKind.FocusChanged,
                    pid: pid,
                    hwnd: focusHwnd,
                    processName: pid > 0 ? ResolveProcessName(pid) : null,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: detail);
            }
        }

        long prevCapture = slot switch
        {
            GuiThreadSlot.Foreground => session.LastForegroundGuiCaptureHwnd,
            GuiThreadSlot.Target => session.LastTargetGuiCaptureHwnd,
            _ => session.LastContentGuiCaptureHwnd
        };

        if (trackCapture && captureHwnd != prevCapture && captureHwnd != 0)
        {
            int pid = GetWindowProcessId(captureHwnd);
            if (isTargetSlot || !IsHumanForegroundNoise(session, GuardEventKind.FocusChanged, pid, captureHwnd))
            {
                string detail = isTargetSlot && ShouldDegradeManagedBrowserFocusEvent(session, pid, captureHwnd, liveForegroundHwnd, liveForegroundPid)
                    ? $"severity=suspect;managed_browser_internal_focus;poll={prefix}_capture"
                    : $"poll={prefix}_capture";
                RecordSessionEvent(
                    session,
                    GuardEventKind.FocusChanged,
                    pid: pid,
                    hwnd: captureHwnd,
                    processName: pid > 0 ? ResolveProcessName(pid) : null,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: detail);
            }
        }

        SetGuiState(session, slot, focusHwnd, captureHwnd);
    }

    private static void SetGuiBaseline(ObservationSession session, GuiThreadSlot slot, long focusHwnd, long captureHwnd)
    {
        switch (slot)
        {
            case GuiThreadSlot.Foreground:
                session.HasForegroundGuiInfo = true;
                break;
            case GuiThreadSlot.Target:
                session.HasTargetGuiInfo = true;
                break;
            default:
                session.HasContentGuiInfo = true;
                break;
        }

        SetGuiState(session, slot, focusHwnd, captureHwnd);
    }

    private static void SetGuiState(ObservationSession session, GuiThreadSlot slot, long focusHwnd, long captureHwnd)
    {
        switch (slot)
        {
            case GuiThreadSlot.Foreground:
                session.LastForegroundGuiFocusHwnd = focusHwnd;
                session.LastForegroundGuiCaptureHwnd = captureHwnd;
                break;
            case GuiThreadSlot.Target:
                session.LastTargetGuiFocusHwnd = focusHwnd;
                session.LastTargetGuiCaptureHwnd = captureHwnd;
                break;
            default:
                session.LastContentGuiFocusHwnd = focusHwnd;
                session.LastContentGuiCaptureHwnd = captureHwnd;
                break;
        }
    }

    private void DetectNewTargetPopups(
        ObservationSession session,
        SamplerDesktopTickSnapshot tick,
        int cursorX,
        int cursorY,
        long hCursor)
    {
        long fgRaw = tick.ForegroundHwnd;
        long fgFocusRaw = tick.HasForegroundGuiInfo
            ? ((IntPtr)tick.ForegroundGui.hwndFocus).ToInt64()
            : 0L;

        foreach (VisibleWindowEntry entry in tick.VisibleTopLevelWindows)
        {
            if (!IsTargetVisibleWindowCandidate(in entry, session.Target))
            {
                continue;
            }

            long hwndRaw = entry.Hwnd;
            if (!session.KnownTargetWindows.Add(hwndRaw))
            {
                continue;
            }

            if (hwndRaw == session.Target.Hwnd || hwndRaw == session.Target.ContentHwnd)
            {
                continue;
            }

            string cls = WindowIdentityResolver.GetClassName(hwndRaw);
            if (IsIgnoredAuxiliaryClass(cls))
            {
                continue;
            }

            var handle = new HWND((nint)hwndRaw);
            uint style = unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            bool isDialogOrPopup = string.Equals(cls, "#32770", StringComparison.Ordinal) ||
                                   entry.OwnerHwnd != 0 ||
                                   (style & WsPopup) != 0;

            if (!isDialogOrPopup)
            {
                continue;
            }

            bool stoleForegroundOrFocus = fgRaw == hwndRaw || fgFocusRaw == hwndRaw;
            string detail = stoleForegroundOrFocus
                ? $"poll=modal_popup;class={cls};hasOwner={(entry.OwnerHwnd != 0 ? "1" : "0")}"
                : $"severity=suspect;poll=nonfg_popup;class={cls};hasOwner={(entry.OwnerHwnd != 0 ? "1" : "0")}";

            int pid = entry.Pid > 0 ? entry.Pid : GetWindowProcessId(hwndRaw);
            RecordSessionEvent(
                session,
                GuardEventKind.FocusChanged,
                pid: pid,
                hwnd: hwndRaw,
                processName: pid > 0 ? ResolveProcessName(pid) : null,
                cursorX: cursorX,
                cursorY: cursorY,
                hCursor: hCursor,
                detail: detail);
        }
    }

    private static SamplerDesktopTickSnapshot CaptureSamplerDesktopTickSnapshot()
    {
        long fgHwndRaw = ((IntPtr)PInvoke.GetForegroundWindow()).ToInt64();
        bool hasGuiInfo = TryGetGuiThreadInfo(0, out GUITHREADINFO fgGui);
        uint fgTid = fgHwndRaw != 0 ? GetWindowThreadId(new HWND((nint)fgHwndRaw)) : 0;
        bool hasCursorPos = PInvoke.GetCursorPos(out Point cursorPt);
        bool hasCursorShape = TryGetCursorInfo(out CURSORINFO cursorInfo);
        long hCursor = hasCursorShape ? ((IntPtr)cursorInfo.hCursor).ToInt64() : 0;
        bool hasClipCursor = PInvoke.GetClipCursor(out RECT clipRect);
        bool hasLastInput = TryGetLastInput(out uint lastInputDwTime);
        bool recentHardwareInput = hasLastInput && unchecked((uint)Environment.TickCount - lastInputDwTime) <= 350u;
        IReadOnlyList<VisibleWindowEntry> visibleWindows = CaptureVisibleTopLevelWindows();

        return new SamplerDesktopTickSnapshot(
            ForegroundHwnd: fgHwndRaw,
            HasForegroundGuiInfo: hasGuiInfo,
            ForegroundGui: fgGui,
            ForegroundTid: fgTid,
            HasCursorPos: hasCursorPos,
            CursorPos: cursorPt,
            HasCursorShape: hasCursorShape,
            HCursor: hCursor,
            HasClipCursor: hasClipCursor,
            ClipRect: clipRect,
            HasLastInput: hasLastInput,
            LastInputDwTime: lastInputDwTime,
            RecentHardwareInput: recentHardwareInput,
            VisibleTopLevelWindows: visibleWindows);
    }

    private static List<VisibleWindowEntry> CaptureVisibleTopLevelWindows()
    {
        IReadOnlyList<long> topLevel = WindowIdentityResolver.EnumerateTopLevelWindows();
        var result = new List<VisibleWindowEntry>(topLevel.Count);

        foreach (long hwndRaw in topLevel)
        {
            var handle = new HWND((nint)hwndRaw);
            if (!PInvoke.IsWindowVisible(handle))
            {
                continue;
            }

            int pid = GetWindowProcessId(hwndRaw);
            HWND owner = PInvoke.GetWindow(handle, GET_WINDOW_CMD.GW_OWNER);
            long ownerRaw = ((IntPtr)owner).ToInt64();
            result.Add(new VisibleWindowEntry(hwndRaw, pid, ownerRaw));
        }

        return result;
    }

    private static bool IsTargetVisibleWindowCandidate(in VisibleWindowEntry entry, WindowIdentity target)
    {
        bool matchesPid = (target.Pid > 0 && entry.Pid == target.Pid) ||
                          (target.ContentPid > 0 && entry.Pid == target.ContentPid);
        if (matchesPid)
        {
            return true;
        }

        return entry.OwnerHwnd != 0 &&
               (entry.OwnerHwnd == target.Hwnd || entry.OwnerHwnd == target.ContentHwnd);
    }

    private static HashSet<long> SnapshotTargetVisibleTopLevelWindows(WindowIdentity target)
    {
        var result = new HashSet<long>();
        foreach (VisibleWindowEntry entry in CaptureVisibleTopLevelWindows())
        {
            if (IsTargetVisibleWindowCandidate(in entry, target))
            {
                result.Add(entry.Hwnd);
            }
        }

        return result;
    }

    private (long Seq, DateTimeOffset Now, long MonoUs, List<ObservationSession> Targets) SnapshotDispatchTargetsLocked(
        uint? eventTickMs,
        long? sequenceOverride,
        long? monoUsOverride)
    {
        lock (_handoffLock)
        {
            long seq = sequenceOverride ?? Interlocked.Increment(ref _sequence);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            long monoUs = monoUsOverride ?? GetCurrentMonotonicMicroseconds();
            var targets = new List<ObservationSession>();
            foreach (var pair in _sessions)
            {
                ObservationSession session = pair.Value;
                if (!session.IsClosed &&
                    !session.ShouldIgnoreAsPredecessorWinEvent(eventTickMs, seq, monoUs) &&
                    !session.IsSupersededForDispatch(eventTickMs, seq, monoUs))
                {
                    targets.Add(session);
                }
            }

            return (seq, now, monoUs, targets);
        }
    }

    private void DispatchCaptureStartToActiveSessions(
        int pid,
        long hwnd,
        string? processName,
        bool hasCursorPos,
        int cursorX,
        int cursorY,
        long hCursor,
        uint idEventThread,
        uint fgTid,
        int fgPid,
        long fgHwnd,
        uint? eventTickMs = null)
    {
        bool recentHuman = HasRecentHardwareInput();
        (long seq, DateTimeOffset now, long monoUs, List<ObservationSession> targets) =
            SnapshotDispatchTargetsLocked(eventTickMs, sequenceOverride: null, monoUsOverride: null);
        if (targets.Count == 0)
        {
            return;
        }

        var record = new GuardEventRecord(
            Sequence: seq,
            TimestampUtc: now,
            MonotonicMicroseconds: monoUs,
            Kind: GuardEventKind.FocusChanged,
            Pid: pid,
            Hwnd: hwnd,
            ProcessName: processName,
            CursorX: cursorX,
            CursorY: cursorY,
            HCursor: hCursor,
            Detail: $"winevent=capture_start;thread={idEventThread}");

        foreach (ObservationSession session in targets)
        {
            if (fgHwnd != 0 && fgHwnd != session.InitialForegroundHwnd)
            {
                session.MarkObservedForegroundLeaveInitial();
            }

            bool foregroundIsTarget = fgHwnd != 0 &&
                (session.AllowTargetProcessInternalFocus
                    ? IsManagedBrowserInternalEvent(session, fgPid, fgHwnd)
                    : IsTargetRelatedWindow(session, fgPid, fgHwnd));
            bool isForegroundThreadCapture = fgTid != 0 && idEventThread == fgTid;

            // 仅在捕获发生在当前前台线程或前景窗口已属目标家族时才检测越界；
            // 纯后台控件在自身线程的内部 SetCapture（如 Win32 CheckBox BM_CLICK、WPF ComboBox Expand）不影响前台。
            if (!isForegroundThreadCapture && !foregroundIsTarget)
            {
                continue;
            }

            bool targetRelated = foregroundIsTarget ||
                (session.AllowTargetProcessInternalFocus
                    ? IsManagedBrowserInternalEvent(session, pid, hwnd)
                    : IsTargetRelatedWindow(session, pid, hwnd));
            if (targetRelated)
            {
                if (ShouldDegradeManagedBrowserFocusEvent(session, pid, hwnd, fgHwnd, fgPid))
                {
                    session.AddEvent(record with { Detail = $"severity=suspect;managed_browser_internal_focus;{record.Detail}" }, eventTickMs);
                    continue;
                }

                bool cursorInsideTarget =
                    IsCursorInsideTargetOrEventWindow(session, hwnd, hasCursorPos, cursorX, cursorY) ||
                    IsCursorInsideTargetOrEventWindow(session, fgHwnd, hasCursorPos, cursorX, cursorY);
                GuardEventRecord effective = ShouldDegradeTargetIntrusionToSuspect(recentHuman, cursorInsideTarget, GuardEventKind.FocusChanged)
                    ? record with { Detail = $"severity=suspect;human_input_adjacent;{record.Detail}" }
                    : record;
                session.AddEvent(effective, eventTickMs);
            }
            else if (!recentHuman)
            {
                session.AddEvent(record with { Detail = $"severity=suspect;{record.Detail}" }, eventTickMs);
            }
        }
    }

    private void DispatchEventToActiveSessions(
        GuardEventKind kind,
        int pid,
        long hwnd,
        string? processName,
        bool hasCursorPos,
        int cursorX,
        int cursorY,
        long hCursor,
        string? detail,
        uint? eventTickMs = null)
    {
        DispatchEventToActiveSessionsCore(
            kind,
            pid,
            hwnd,
            processName,
            hasCursorPos,
            cursorX,
            cursorY,
            hCursor,
            detail,
            HasRecentHardwareInput(),
            eventTickMs);
    }

    internal void DispatchClipboardEventForTest(int pid, long hwnd, string? detail, bool recentHumanInput)
    {
        DispatchEventToActiveSessionsCore(
            GuardEventKind.ClipboardUpdated,
            pid,
            hwnd,
            processName: null,
            hasCursorPos: false,
            cursorX: 0,
            cursorY: 0,
            hCursor: 0,
            detail: detail,
            recentHuman: recentHumanInput);
    }

    internal void DispatchFocusChangedForTest(
        int pid,
        long hwnd,
        string? detail,
        bool recentHumanInput = false,
        uint? eventTickMs = null,
        long? sequenceOverride = null,
        long? monoUsOverride = null)
    {
        DispatchEventToActiveSessionsCore(
            GuardEventKind.FocusChanged,
            pid,
            hwnd,
            processName: null,
            hasCursorPos: false,
            cursorX: 0,
            cursorY: 0,
            hCursor: 0,
            detail: detail,
            recentHuman: recentHumanInput,
            eventTickMs: eventTickMs,
            sequenceOverride: sequenceOverride,
            monoUsOverride: monoUsOverride);
    }

    internal bool TryGetPredecessorCutoffForTest(
        string operationId,
        out uint? cutoffEventTickMs,
        out long cutoffSequence,
        out long cutoffMonoUs)
    {
        if (_sessions.TryGetValue(operationId, out ObservationSession? session))
        {
            return session.TryGetPredecessorCutoff(out cutoffEventTickMs, out cutoffSequence, out cutoffMonoUs);
        }

        cutoffEventTickMs = null;
        cutoffSequence = 0;
        cutoffMonoUs = 0;
        return false;
    }

    internal bool TryHasObservedForegroundLeaveInitialForTest(string operationId) =>
        _sessions.TryGetValue(operationId, out ObservationSession? session) &&
        session.HasObservedForegroundLeaveInitial;

    internal void DispatchForegroundChangedForTest(
        int pid,
        long hwnd,
        string? detail = null,
        bool recentHumanInput = false,
        uint? eventTickMs = null)
    {
        DispatchEventToActiveSessionsCore(
            GuardEventKind.ForegroundChanged,
            pid,
            hwnd,
            processName: null,
            hasCursorPos: false,
            cursorX: 0,
            cursorY: 0,
            hCursor: 0,
            detail: detail,
            recentHuman: recentHumanInput,
            eventTickMs: eventTickMs);
    }

    private void DispatchEventToActiveSessionsCore(
        GuardEventKind kind,
        int pid,
        long hwnd,
        string? processName,
        bool hasCursorPos,
        int cursorX,
        int cursorY,
        long hCursor,
        string? detail,
        bool recentHuman,
        uint? eventTickMs = null,
        long? sequenceOverride = null,
        long? monoUsOverride = null)
    {
        (long seq, DateTimeOffset now, long monoUs, List<ObservationSession> targets) =
            SnapshotDispatchTargetsLocked(eventTickMs, sequenceOverride, monoUsOverride);
        if (targets.Count == 0)
        {
            return;
        }

        var baseRecord = new GuardEventRecord(
            Sequence: seq,
            TimestampUtc: now,
            MonotonicMicroseconds: monoUs,
            Kind: kind,
            Pid: pid,
            Hwnd: hwnd,
            ProcessName: processName,
            CursorX: cursorX,
            CursorY: cursorY,
            HCursor: hCursor,
            Detail: detail);

        bool isFocusOrForegroundOrClipboard = kind is GuardEventKind.ForegroundChanged or GuardEventKind.FocusChanged or GuardEventKind.ClipboardUpdated;
        long liveFgHwnd = 0;
        int liveFgPid = 0;
        bool liveFgResolved = false;
        foreach (ObservationSession session in targets)
        {
            if (kind == GuardEventKind.ForegroundChanged &&
                hwnd != 0 &&
                hwnd != session.InitialForegroundHwnd)
            {
                session.MarkObservedForegroundLeaveInitial();
            }

            bool targetRelated = IsTargetRelatedWindow(session, pid, hwnd);
            bool managedInternalFocus = kind == GuardEventKind.FocusChanged &&
                session.AllowTargetProcessInternalFocus &&
                IsManagedBrowserInternalEvent(session, pid, hwnd);

            if (ShouldDropExternalEventOnHumanInput(kind, targetRelated || managedInternalFocus, recentHuman))
            {
                continue;
            }

            GuardEventRecord effective = baseRecord;
            if (managedInternalFocus)
            {
                if (!liveFgResolved)
                {
                    liveFgHwnd = ((IntPtr)PInvoke.GetForegroundWindow()).ToInt64();
                    liveFgPid = liveFgHwnd != 0 ? GetWindowProcessId(liveFgHwnd) : 0;
                    liveFgResolved = true;
                }

                if (liveFgHwnd != 0 && liveFgHwnd != session.InitialForegroundHwnd)
                {
                    session.MarkObservedForegroundLeaveInitial();
                }

                if (ShouldDegradeManagedBrowserFocusEvent(session, pid, hwnd, liveFgHwnd, liveFgPid))
                {
                    string suspectDetail = string.IsNullOrWhiteSpace(detail)
                        ? "severity=suspect;managed_browser_internal_focus"
                        : $"severity=suspect;managed_browser_internal_focus;{detail}";
                    effective = baseRecord with { Detail = suspectDetail };
                    session.AddEvent(effective, eventTickMs);
                    continue;
                }
            }

            if (isFocusOrForegroundOrClipboard && targetRelated)
            {
                bool cursorInsideTarget = kind != GuardEventKind.ClipboardUpdated &&
                                          IsCursorInsideTargetOrEventWindow(session, hwnd, hasCursorPos, cursorX, cursorY);
                if (ShouldDegradeTargetIntrusionToSuspect(recentHuman, cursorInsideTarget, kind))
                {
                    string suspectDetail = string.IsNullOrWhiteSpace(detail)
                        ? "severity=suspect;human_input_adjacent"
                        : $"severity=suspect;human_input_adjacent;{detail}";
                    effective = baseRecord with { Detail = suspectDetail };
                }
            }
            else if (kind == GuardEventKind.ClipboardUpdated)
            {
                string suspectDetail = string.IsNullOrWhiteSpace(detail)
                    ? "severity=suspect;clipboard_external"
                    : $"severity=suspect;{detail}";
                effective = baseRecord with { Detail = suspectDetail };
            }

            session.AddEvent(effective, eventTickMs);
        }
    }

    public static bool ShouldDropExternalEventOnHumanInput(
        GuardEventKind kind,
        bool targetRelated,
        bool recentHumanInput) =>
        !targetRelated &&
        recentHumanInput &&
        kind is GuardEventKind.ForegroundChanged or GuardEventKind.FocusChanged;

    public static bool ShouldDegradeTargetIntrusionToSuspect(
        bool recentHumanInput,
        bool cursorInsideTargetOrEventWindow,
        GuardEventKind kind) =>
        recentHumanInput &&
        cursorInsideTargetOrEventWindow &&
        kind is GuardEventKind.ForegroundChanged or GuardEventKind.FocusChanged;

    private static bool IsCursorInsideTargetOrEventWindow(
        ObservationSession session,
        long eventHwnd,
        bool hasCursorPos,
        int cursorX,
        int cursorY)
    {
        if (!hasCursorPos)
        {
            return false;
        }

        return IsPointInsideWindow(cursorX, cursorY, eventHwnd) ||
               IsPointInsideWindow(cursorX, cursorY, session.Target.Hwnd) ||
               (session.Target.ContentHwnd != 0 && IsPointInsideWindow(cursorX, cursorY, session.Target.ContentHwnd));
    }

    private static bool IsPointInsideWindow(int x, int y, long hwnd)
    {
        if (hwnd == 0)
        {
            return false;
        }

        ScreenRect rect = WindowIdentityResolver.GetExtendedFrameBounds(hwnd);
        if (rect.Width <= 0 || rect.Height <= 0)
        {
            return false;
        }

        return x >= rect.Left && x < rect.Right && y >= rect.Top && y < rect.Bottom;
    }

    private bool IsHumanForegroundNoise(ObservationSession session, GuardEventKind kind, int pid, long hwnd)
    {
        if (kind is not (GuardEventKind.ForegroundChanged or GuardEventKind.FocusChanged or GuardEventKind.ClipboardUpdated))
        {
            return false;
        }

        if (IsTargetRelatedWindow(session, pid, hwnd))
        {
            return false;
        }

        return HasRecentHardwareInput();
    }

    private static bool HasRecentHardwareInput(uint windowMs = 350u) =>
        TryGetLastInput(out uint dwTime) &&
        unchecked((uint)Environment.TickCount - dwTime) <= windowMs;

    private bool IsTargetRelatedWindow(ObservationSession session, int pid, long hwnd)
    {
        WindowIdentity target = session.Target;
        if (pid != 0 &&
            (pid == target.Pid ||
             (target.ContentPid > 0 && pid == target.ContentPid) ||
             pid == Environment.ProcessId))
        {
            return true;
        }

        if (hwnd != 0 && (hwnd == target.Hwnd || (target.ContentHwnd != 0 && hwnd == target.ContentHwnd)))
        {
            return true;
        }

        if (hwnd != 0 && WindowIdentityResolver.IsWindowValid(hwnd))
        {
            HWND cursor = new((nint)hwnd);
            for (int depth = 0; depth < 8; depth++)
            {
                HWND owner = PInvoke.GetWindow(cursor, GET_WINDOW_CMD.GW_OWNER);
                if (owner.IsNull)
                {
                    break;
                }

                long ownerRaw = ((IntPtr)owner).ToInt64();
                if (ownerRaw == target.Hwnd || (target.ContentHwnd != 0 && ownerRaw == target.ContentHwnd))
                {
                    return true;
                }

                int ownerPid = GetWindowProcessId(ownerRaw);
                if (ownerPid != 0 &&
                    (ownerPid == target.Pid || (target.ContentPid > 0 && ownerPid == target.ContentPid)))
                {
                    return true;
                }

                cursor = owner;
            }
        }

        if (session.AllowTargetProcessInternalFocus &&
            pid != 0 &&
            ((target.Pid > 0 && target.ProcessStartTimeUtcTicks > 0 &&
              WindowIdentityResolver.IsSameOrDescendantProcess(target.Pid, target.ProcessStartTimeUtcTicks, pid)) ||
             (target.ContentPid > 0 && session.ContentProcessStartTimeUtcTicks > 0 &&
              WindowIdentityResolver.IsSameOrDescendantProcess(target.ContentPid, session.ContentProcessStartTimeUtcTicks, pid))))
        {
            return true;
        }

        // 严格恢复 M1/M2 (allowTargetProcessInternalFocus=false) 基线语义：
        // 允许在基线前 200ms 内及之后启动的进程焦点事件归入 targetRelated，避免近期人类输入下将新启动进程焦点作为外部噪声丢弃。
        // Tier3 (allowTargetProcessInternalFocus=true) 禁用该 200ms 启发式。
        if (!session.AllowTargetProcessInternalFocus && pid != 0)
        {
            long startTicks = ResolveProcessStartTicks(pid);
            if (startTicks > 0 &&
                startTicks >= session.BaselineWallClockUtcTicks - TimeSpan.FromMilliseconds(200).Ticks)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsManagedBrowserInternalEvent(ObservationSession session, int pid, long hwnd) =>
        IsManagedBrowserTargetOwnership(
            session.Target,
            session.ContentProcessStartTimeUtcTicks,
            pid,
            hwnd);

    private static bool IsManagedTargetProcessPid(WindowIdentity target, long contentProcessStartTimeUtcTicks, int pid)
    {
        if (pid <= 0)
        {
            return false;
        }

        if (target.Pid > 0 &&
            target.ProcessStartTimeUtcTicks > 0 &&
            WindowIdentityResolver.IsSameOrDescendantProcess(target.Pid, target.ProcessStartTimeUtcTicks, pid))
        {
            return true;
        }

        return target.ContentPid > 0 &&
               contentProcessStartTimeUtcTicks > 0 &&
               WindowIdentityResolver.IsSameOrDescendantProcess(target.ContentPid, contentProcessStartTimeUtcTicks, pid);
    }

    private static bool IsManagedBrowserTargetOwnership(
        WindowIdentity target,
        long contentProcessStartTimeUtcTicks,
        int pid,
        long hwnd)
    {
        if (hwnd != 0)
        {
            if (WindowIdentityResolver.IsWindowValid(hwnd))
            {
                int effectivePid = pid > 0 ? pid : GetWindowProcessId(hwnd);
                if (!IsManagedTargetProcessPid(target, contentProcessStartTimeUtcTicks, effectivePid))
                {
                    return false;
                }

                return hwnd == target.Hwnd ||
                       (target.ContentHwnd != 0 && hwnd == target.ContentHwnd) ||
                       WindowIdentityResolver.IsChildOrOwnedByWindow(hwnd, target.Hwnd) ||
                       (target.ContentHwnd != 0 && WindowIdentityResolver.IsChildOrOwnedByWindow(hwnd, target.ContentHwnd));
            }

            // 非真实 Win32 句柄（如合成测试句柄）：要求进程属于目标进程树且不放行无对应归属的其他句柄
            return pid > 0 && IsManagedTargetProcessPid(target, contentProcessStartTimeUtcTicks, pid);
        }

        return pid > 0 && IsManagedTargetProcessPid(target, contentProcessStartTimeUtcTicks, pid);
    }

    private static bool ShouldDegradeManagedBrowserFocusEvent(
        ObservationSession session,
        int pid,
        long hwnd,
        long liveForegroundHwnd,
        int liveForegroundPid)
    {
        if (!session.AllowTargetProcessInternalFocus || !IsManagedBrowserInternalEvent(session, pid, hwnd))
        {
            return false;
        }

        if (liveForegroundHwnd != 0 && liveForegroundHwnd != session.InitialForegroundHwnd)
        {
            session.MarkObservedForegroundLeaveInitial();
        }

        bool foregroundIsTarget = liveForegroundHwnd != 0 &&
            IsManagedBrowserInternalEvent(session, liveForegroundPid, liveForegroundHwnd);

        // 未抢占前台（且已验证属于目标窗口自身树内节点）时放行降级；
        // 若基线起就在目标初始前台且从未观测到离开过初始前台，内部控件切换同样降级；
        // 一旦离开初始前台再切回、或从非目标前台切入/同进程切窗，一律保留为 Violated。
        return !foregroundIsTarget ||
               (session.BaselineForegroundWasManagedBrowser &&
                liveForegroundHwnd == session.InitialForegroundHwnd &&
                !session.HasObservedForegroundLeaveInitial);
    }

    private static long GetCurrentMonotonicMicroseconds() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    private long ResolveProcessStartTicks(int pid)
    {
        long now = Stopwatch.GetTimestamp();
        if (_processStartTicksCache.TryGetValue(pid, out var cached) &&
            (now - cached.CachedAtTicks) < ProcessCacheTtlTicks)
        {
            return cached.StartTicks;
        }

        long ticks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(pid);
        if (_processStartTicksCache.Count >= MaxProcessNameCacheEntries)
        {
            _processStartTicksCache.Clear();
        }

        _processStartTicksCache[pid] = (ticks, now);
        return ticks;
    }

    private void RecordSessionEvent(
        ObservationSession session,
        GuardEventKind kind,
        int pid = 0,
        long hwnd = 0,
        string? processName = null,
        int cursorX = 0,
        int cursorY = 0,
        long hCursor = 0,
        string? detail = null)
    {
        long seq = Interlocked.Increment(ref _sequence);
        long monoUs = (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
        var record = new GuardEventRecord(
            Sequence: seq,
            TimestampUtc: _timeProvider.GetUtcNow(),
            MonotonicMicroseconds: monoUs,
            Kind: kind,
            Pid: pid,
            Hwnd: hwnd,
            ProcessName: processName,
            CursorX: cursorX,
            CursorY: cursorY,
            HCursor: hCursor,
            Detail: detail);

        session.AddEvent(record);
    }

    private string? ResolveProcessName(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        if (_processNameCache.TryGetValue(pid, out var cached) &&
            (now - cached.CachedAtTicks) < ProcessCacheTtlTicks)
        {
            return cached.Name;
        }

        string? name = null;
        string? imagePath = WindowIdentityResolver.GetProcessImagePath(pid);
        if (!string.IsNullOrEmpty(imagePath))
        {
            name = Path.GetFileNameWithoutExtension(imagePath);
        }
        else
        {
            try
            {
                using Process proc = Process.GetProcessById(pid);
                name = proc.ProcessName;
            }
            catch
            {
                name = null;
            }
        }

        if (_processNameCache.Count >= MaxProcessNameCacheEntries)
        {
            _processNameCache.Clear();
        }

        _processNameCache[pid] = (name, now);
        return name;
    }

    private static (int CursorX, int CursorY, long HCursor, bool HasCursorPos) TryReadCursorSnapshot()
    {
        int x = 0;
        int y = 0;
        long hCursor = 0;
        bool hasCursorPos = PInvoke.GetCursorPos(out Point pt);
        if (hasCursorPos)
        {
            x = pt.X;
            y = pt.Y;
        }

        if (TryGetCursorInfo(out CURSORINFO ci))
        {
            hCursor = ((IntPtr)ci.hCursor).ToInt64();
        }

        return (x, y, hCursor, hasCursorPos);
    }

    private static unsafe int GetWindowProcessId(long hwnd)
    {
        if (hwnd == 0)
        {
            return 0;
        }

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(new HWND((nint)hwnd), &pid);
        return (int)pid;
    }

    private static unsafe uint GetWindowThreadId(HWND hwnd)
    {
        if (hwnd.IsNull)
        {
            return 0;
        }

        uint pid = 0;
        return PInvoke.GetWindowThreadProcessId(hwnd, &pid);
    }

    private static unsafe bool TryGetGuiThreadInfo(uint threadId, out GUITHREADINFO info)
    {
        info = new GUITHREADINFO
        {
            cbSize = (uint)sizeof(GUITHREADINFO)
        };
        return PInvoke.GetGUIThreadInfo(threadId, ref info);
    }

    private static unsafe bool TryGetCursorInfo(out CURSORINFO info)
    {
        info = new CURSORINFO
        {
            cbSize = (uint)sizeof(CURSORINFO)
        };
        return PInvoke.GetCursorInfo(ref info);
    }

    private static unsafe bool TryGetLastInput(out uint dwTime)
    {
        var lii = new LASTINPUTINFO
        {
            cbSize = (uint)sizeof(LASTINPUTINFO)
        };
        if (PInvoke.GetLastInputInfo(ref lii))
        {
            dwTime = lii.dwTime;
            return true;
        }

        dwTime = 0;
        return false;
    }

    private static bool RectsEqual(RECT a, RECT b) =>
        a.left == b.left &&
        a.top == b.top &&
        a.right == b.right &&
        a.bottom == b.bottom;

    private static bool IsIgnoredAuxiliaryClass(string className) =>
        string.Equals(className, "IME", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(className, "MSCTFIME UI", StringComparison.OrdinalIgnoreCase);

    private enum GuiThreadSlot
    {
        Foreground = 0,
        Target = 1,
        Content = 2
    }

    private readonly record struct VisibleWindowEntry(long Hwnd, int Pid, long OwnerHwnd);

    private sealed record SamplerDesktopTickSnapshot(
        long ForegroundHwnd,
        bool HasForegroundGuiInfo,
        GUITHREADINFO ForegroundGui,
        uint ForegroundTid,
        bool HasCursorPos,
        Point CursorPos,
        bool HasCursorShape,
        long HCursor,
        bool HasClipCursor,
        RECT ClipRect,
        bool HasLastInput,
        uint LastInputDwTime,
        bool RecentHardwareInput,
        IReadOnlyList<VisibleWindowEntry> VisibleTopLevelWindows)
    {
        private Dictionary<long, (uint Tid, bool HasGuiInfo, GUITHREADINFO Gui)>? _windowGuiCache;

        public bool TryGetWindowGuiInfo(long hwnd, out uint tid, out GUITHREADINFO gui)
        {
            if (hwnd == 0)
            {
                tid = 0;
                gui = default;
                return false;
            }

            _windowGuiCache ??= new Dictionary<long, (uint Tid, bool HasGuiInfo, GUITHREADINFO Gui)>(4);
            if (_windowGuiCache.TryGetValue(hwnd, out var cached))
            {
                tid = cached.Tid;
                gui = cached.Gui;
                return cached.HasGuiInfo;
            }

            tid = WindowIdentityResolver.IsWindowValid(hwnd)
                ? GetWindowThreadId(new HWND((nint)hwnd))
                : 0;
            gui = default;
            bool hasInfo = tid != 0 && TryGetGuiThreadInfo(tid, out gui);
            _windowGuiCache[hwnd] = (tid, hasInfo, gui);
            return hasInfo;
        }
    }

    private sealed record ObservationBaseline(
        long BaselineWallClockUtcTicks,
        long ForegroundHwnd,
        bool HasForegroundGuiInfo,
        long ForegroundGuiFocusHwnd,
        long ForegroundGuiCaptureHwnd,
        bool HasTargetGuiInfo,
        long TargetGuiFocusHwnd,
        long TargetGuiCaptureHwnd,
        bool HasContentGuiInfo,
        long ContentGuiFocusHwnd,
        long ContentGuiCaptureHwnd,
        bool HasCursorPos,
        int CursorX,
        int CursorY,
        bool HasCursorShape,
        long HCursor,
        bool HasClipCursor,
        RECT ClipRect,
        bool HasLastInput,
        uint LastInputDwTime,
        HashSet<long> TargetVisibleWindows);

    private sealed class ObservationSession
    {
        private readonly Lock _lock = new();
        private readonly List<GuardEventRecord> _events = [];
        private uint? _predecessorCutoffEventTickMs;
        private long _predecessorCutoffMonoUs;
        private long _predecessorCutoffSequence;
        private bool _closed;
        private bool _enteredTailWindow;
        private bool _hasObservedForegroundLeaveInitial;
        private long _supersededAtMonoUs;
        private uint? _supersededAtEventTickMs;
        private long _supersededAtSequence;

        public ObservationSession(
            string operationId,
            WindowIdentity target,
            ObservationBaseline baseline,
            bool allowTargetProcessInternalFocus = false,
            bool baselineForegroundWasManagedBrowser = false,
            long contentProcessStartTimeUtcTicks = 0,
            uint? predecessorCutoffEventTickMs = null,
            long predecessorCutoffMonoUs = 0,
            long predecessorCutoffSequence = 0)
        {
            OperationId = operationId;
            Target = target;
            AllowTargetProcessInternalFocus = allowTargetProcessInternalFocus;
            BaselineForegroundWasManagedBrowser = baselineForegroundWasManagedBrowser;
            ContentProcessStartTimeUtcTicks = contentProcessStartTimeUtcTicks;
            _predecessorCutoffEventTickMs = predecessorCutoffEventTickMs;
            _predecessorCutoffMonoUs = predecessorCutoffMonoUs;
            _predecessorCutoffSequence = predecessorCutoffSequence;
            InitialForegroundHwnd = baseline.ForegroundHwnd;
            BaselineWallClockUtcTicks = baseline.BaselineWallClockUtcTicks;
            LastForegroundHwnd = baseline.ForegroundHwnd;
            HasForegroundGuiInfo = baseline.HasForegroundGuiInfo;
            LastForegroundGuiFocusHwnd = baseline.ForegroundGuiFocusHwnd;
            LastForegroundGuiCaptureHwnd = baseline.ForegroundGuiCaptureHwnd;
            HasTargetGuiInfo = baseline.HasTargetGuiInfo;
            LastTargetGuiFocusHwnd = baseline.TargetGuiFocusHwnd;
            LastTargetGuiCaptureHwnd = baseline.TargetGuiCaptureHwnd;
            HasContentGuiInfo = baseline.HasContentGuiInfo;
            LastContentGuiFocusHwnd = baseline.ContentGuiFocusHwnd;
            LastContentGuiCaptureHwnd = baseline.ContentGuiCaptureHwnd;
            HasCursorPos = baseline.HasCursorPos;
            LastCursorX = baseline.CursorX;
            LastCursorY = baseline.CursorY;
            HasCursorShape = baseline.HasCursorShape;
            LastHCursor = baseline.HCursor;
            HasClipCursor = baseline.HasClipCursor;
            LastClipRect = baseline.ClipRect;
            HasLastInput = baseline.HasLastInput;
            LastInputDwTime = baseline.LastInputDwTime;
            KnownTargetWindows = baseline.TargetVisibleWindows;
        }

        public Lock SampleLock { get; } = new();
        public string OperationId { get; }
        public WindowIdentity Target { get; }
        public bool AllowTargetProcessInternalFocus { get; }
        public bool BaselineForegroundWasManagedBrowser { get; }
        public long ContentProcessStartTimeUtcTicks { get; }
        public long InitialForegroundHwnd { get; }
        public long BaselineWallClockUtcTicks { get; }
        public long LastForegroundHwnd { get; set; }
        public bool HasObservedForegroundLeaveInitial => Volatile.Read(ref _hasObservedForegroundLeaveInitial);
        public void MarkObservedForegroundLeaveInitial() => Volatile.Write(ref _hasObservedForegroundLeaveInitial, true);
        public bool HasForegroundGuiInfo { get; set; }
        public long LastForegroundGuiFocusHwnd { get; set; }
        public long LastForegroundGuiCaptureHwnd { get; set; }
        public bool HasTargetGuiInfo { get; set; }
        public long LastTargetGuiFocusHwnd { get; set; }
        public long LastTargetGuiCaptureHwnd { get; set; }
        public bool HasContentGuiInfo { get; set; }
        public long LastContentGuiFocusHwnd { get; set; }
        public long LastContentGuiCaptureHwnd { get; set; }
        public bool HasCursorPos { get; set; }
        public int LastCursorX { get; set; }
        public int LastCursorY { get; set; }
        public bool HasCursorShape { get; set; }
        public long LastHCursor { get; set; }
        public bool HasClipCursor { get; set; }
        public RECT LastClipRect { get; set; }
        public bool HasLastInput { get; set; }
        public uint LastInputDwTime { get; set; }
        public long LastHardwareInputMonoTicks { get; set; }
        public HashSet<long> KnownTargetWindows { get; }

        public bool IsClosed
        {
            get
            {
                lock (_lock)
                {
                    return _closed;
                }
            }
        }

        public bool HasEnteredTailWindow
        {
            get
            {
                lock (_lock)
                {
                    return _enteredTailWindow;
                }
            }
        }

        public void MarkEnteredTailWindow()
        {
            lock (_lock)
            {
                _enteredTailWindow = true;
            }
        }

        public void UpdatePredecessorCutoff(long cutoffMonoUs, uint cutoffEventTickMs, long cutoffSequence)
        {
            lock (_lock)
            {
                if (_predecessorCutoffEventTickMs.HasValue)
                {
                    _predecessorCutoffEventTickMs = cutoffEventTickMs;
                    _predecessorCutoffMonoUs = Math.Max(_predecessorCutoffMonoUs, cutoffMonoUs);
                    _predecessorCutoffSequence = Math.Max(_predecessorCutoffSequence, cutoffSequence);
                }
            }
        }

        public void MarkSuperseded(long cutoffMonoUs, uint? cutoffEventTickMs = null, long cutoffSequence = 0)
        {
            lock (_lock)
            {
                if (cutoffMonoUs > 0 && (_supersededAtMonoUs == 0 || cutoffMonoUs < _supersededAtMonoUs))
                {
                    _supersededAtMonoUs = cutoffMonoUs;
                    _supersededAtEventTickMs = cutoffEventTickMs;
                    _supersededAtSequence = cutoffSequence;
                }
            }
        }

        public bool TryGetPredecessorCutoff(out uint? cutoffEventTickMs, out long cutoffSequence, out long cutoffMonoUs)
        {
            lock (_lock)
            {
                cutoffEventTickMs = _predecessorCutoffEventTickMs;
                cutoffSequence = _predecessorCutoffSequence;
                cutoffMonoUs = _predecessorCutoffMonoUs;
                return _predecessorCutoffEventTickMs.HasValue;
            }
        }

        public bool ShouldIgnoreAsPredecessorWinEvent(uint? eventTickMs, long recordSequence = 0, long recordMonoUs = 0)
        {
            uint? cutoffTick;
            long cutoffMonoUs;
            long cutoffSeq;
            lock (_lock)
            {
                if (!_predecessorCutoffEventTickMs.HasValue)
                {
                    return false;
                }

                cutoffTick = _predecessorCutoffEventTickMs;
                cutoffMonoUs = _predecessorCutoffMonoUs;
                cutoffSeq = _predecessorCutoffSequence;
            }

            if (eventTickMs.HasValue && cutoffTick.HasValue)
            {
                int deltaMs = unchecked((int)(eventTickMs.Value - cutoffTick.Value));
                if (deltaMs < 0 && deltaMs > -60_000)
                {
                    return true;
                }

                if (deltaMs > 0)
                {
                    return false;
                }
            }

            return (recordSequence > 0 && cutoffSeq > 0 && recordSequence <= cutoffSeq) ||
                   (recordMonoUs > 0 && cutoffMonoUs > 0 && recordMonoUs <= cutoffMonoUs);
        }

        public bool IsSupersededForDispatch(uint? eventTickMs, long recordSequence, long recordMonoUs)
        {
            lock (_lock)
            {
                return IsSupersededCoreLocked(eventTickMs, recordSequence, recordMonoUs);
            }
        }

        private bool IsSupersededCoreLocked(uint? eventTickMs, long recordSequence, long recordMonoUs)
        {
            if (_supersededAtMonoUs <= 0)
            {
                return false;
            }

            if (_supersededAtEventTickMs.HasValue && eventTickMs.HasValue)
            {
                int deltaMs = unchecked((int)(eventTickMs.Value - _supersededAtEventTickMs.Value));
                return deltaMs > 0 ||
                       (deltaMs == 0 &&
                        recordMonoUs > _supersededAtMonoUs &&
                        (_supersededAtSequence == 0 || recordSequence > _supersededAtSequence));
            }

            return recordMonoUs > _supersededAtMonoUs &&
                   (_supersededAtSequence == 0 || recordSequence > _supersededAtSequence);
        }

        public void AddEvent(GuardEventRecord record, uint? eventTickMs = null)
        {
            lock (_lock)
            {
                if (_closed || IsSupersededCoreLocked(eventTickMs, record.Sequence, record.MonotonicMicroseconds))
                {
                    return;
                }

                _events.Add(record);
            }
        }

        public IReadOnlyList<GuardEventRecord> SnapshotEvents()
        {
            lock (_lock)
            {
                return _events.OrderBy(e => e.Sequence).ToArray();
            }
        }

        public IReadOnlyList<GuardEventRecord> CompleteAndSnapshot()
        {
            lock (_lock)
            {
                _closed = true;
                return _events.OrderBy(e => e.Sequence).ToArray();
            }
        }

        public void MarkClosed()
        {
            lock (_lock)
            {
                _closed = true;
            }
        }
    }

    private sealed class ObservationScope(GuardMonitor monitor, ObservationSession session) : IDisposable
    {
        private int _disposed;

        public void Dispose()
        {
            if (Interlocked.Exchange(ref _disposed, 1) != 0)
            {
                return;
            }

            if (monitor._sessions.TryGetValue(session.OperationId, out ObservationSession? current) &&
                ReferenceEquals(current, session))
            {
                monitor._sessions.TryRemove(session.OperationId, out _);
                session.MarkClosed();
            }
        }
    }
}
