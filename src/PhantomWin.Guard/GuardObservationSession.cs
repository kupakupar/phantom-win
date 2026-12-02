using System.Drawing;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Guard;

internal enum GuiThreadSlot
{
    Foreground = 0,
    Target = 1,
    Content = 2
}

internal readonly record struct VisibleWindowEntry(long Hwnd, int Pid, long OwnerHwnd);

internal sealed record SamplerDesktopTickSnapshot(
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
            ? GuardWin32Probes.GetWindowThreadId(new HWND((nint)hwnd))
            : 0;
        gui = default;
        bool hasInfo = tid != 0 && GuardWin32Probes.TryGetGuiThreadInfo(tid, out gui);
        _windowGuiCache[hwnd] = (tid, hasInfo, gui);
        return hasInfo;
    }
}

internal sealed record ObservationBaseline(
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

/// <summary>
/// 单次操作的焦点守卫观测会话状态机，封装基线追踪、前驱截断、尾窗接管（supersede）与事件序列快照。
/// </summary>
internal sealed class GuardObservationSession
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

    public GuardObservationSession(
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
    public bool HasForegroundGuiInfo { get; private set; }
    public long LastForegroundGuiFocusHwnd { get; private set; }
    public long LastForegroundGuiCaptureHwnd { get; private set; }
    public bool HasTargetGuiInfo { get; private set; }
    public long LastTargetGuiFocusHwnd { get; private set; }
    public long LastTargetGuiCaptureHwnd { get; private set; }
    public bool HasContentGuiInfo { get; private set; }
    public long LastContentGuiFocusHwnd { get; private set; }
    public long LastContentGuiCaptureHwnd { get; private set; }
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

    public bool TryGetGuiState(GuiThreadSlot slot, out long prevFocusHwnd, out long prevCaptureHwnd)
    {
        switch (slot)
        {
            case GuiThreadSlot.Foreground:
                prevFocusHwnd = LastForegroundGuiFocusHwnd;
                prevCaptureHwnd = LastForegroundGuiCaptureHwnd;
                return HasForegroundGuiInfo;
            case GuiThreadSlot.Target:
                prevFocusHwnd = LastTargetGuiFocusHwnd;
                prevCaptureHwnd = LastTargetGuiCaptureHwnd;
                return HasTargetGuiInfo;
            default:
                prevFocusHwnd = LastContentGuiFocusHwnd;
                prevCaptureHwnd = LastContentGuiCaptureHwnd;
                return HasContentGuiInfo;
        }
    }

    public void SetGuiBaseline(GuiThreadSlot slot, long focusHwnd, long captureHwnd)
    {
        switch (slot)
        {
            case GuiThreadSlot.Foreground:
                HasForegroundGuiInfo = true;
                break;
            case GuiThreadSlot.Target:
                HasTargetGuiInfo = true;
                break;
            default:
                HasContentGuiInfo = true;
                break;
        }

        UpdateGuiState(slot, focusHwnd, captureHwnd);
    }

    public void UpdateGuiState(GuiThreadSlot slot, long focusHwnd, long captureHwnd)
    {
        switch (slot)
        {
            case GuiThreadSlot.Foreground:
                LastForegroundGuiFocusHwnd = focusHwnd;
                LastForegroundGuiCaptureHwnd = captureHwnd;
                break;
            case GuiThreadSlot.Target:
                LastTargetGuiFocusHwnd = focusHwnd;
                LastTargetGuiCaptureHwnd = captureHwnd;
                break;
            default:
                LastContentGuiFocusHwnd = focusHwnd;
                LastContentGuiCaptureHwnd = captureHwnd;
                break;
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
