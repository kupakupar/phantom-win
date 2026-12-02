using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Guard;

public sealed partial class GuardMonitor
{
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

    private (long Seq, DateTimeOffset Now, long MonoUs, List<GuardObservationSession> Targets) SnapshotDispatchTargetsLocked(
        uint? eventTickMs,
        long? sequenceOverride,
        long? monoUsOverride)
    {
        lock (_handoffLock)
        {
            long seq = sequenceOverride ?? Interlocked.Increment(ref _sequence);
            DateTimeOffset now = _timeProvider.GetUtcNow();
            long monoUs = monoUsOverride ?? GuardWin32Probes.GetCurrentMonotonicMicroseconds();
            var targets = new List<GuardObservationSession>();
            foreach (var pair in _sessions)
            {
                GuardObservationSession session = pair.Value;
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
        bool recentHuman = GuardWin32Probes.HasRecentHardwareInput();
        (long seq, DateTimeOffset now, long monoUs, List<GuardObservationSession> targets) =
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

        foreach (GuardObservationSession session in targets)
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
            GuardWin32Probes.HasRecentHardwareInput(),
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
        if (_sessions.TryGetValue(operationId, out GuardObservationSession? session))
        {
            return session.TryGetPredecessorCutoff(out cutoffEventTickMs, out cutoffSequence, out cutoffMonoUs);
        }

        cutoffEventTickMs = null;
        cutoffSequence = 0;
        cutoffMonoUs = 0;
        return false;
    }

    internal bool TryHasObservedForegroundLeaveInitialForTest(string operationId) =>
        _sessions.TryGetValue(operationId, out GuardObservationSession? session) &&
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
        (long seq, DateTimeOffset now, long monoUs, List<GuardObservationSession> targets) =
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
        foreach (GuardObservationSession session in targets)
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
                    liveFgPid = liveFgHwnd != 0 ? GuardWin32Probes.GetWindowProcessId(liveFgHwnd) : 0;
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

    private static bool IsCursorInsideTargetOrEventWindow(
        GuardObservationSession session,
        long eventHwnd,
        bool hasCursorPos,
        int cursorX,
        int cursorY)
    {
        if (!hasCursorPos)
        {
            return false;
        }

        return GuardWin32Probes.IsPointInsideWindow(cursorX, cursorY, eventHwnd) ||
               GuardWin32Probes.IsPointInsideWindow(cursorX, cursorY, session.Target.Hwnd) ||
               (session.Target.ContentHwnd != 0 && GuardWin32Probes.IsPointInsideWindow(cursorX, cursorY, session.Target.ContentHwnd));
    }

    private bool IsHumanForegroundNoise(GuardObservationSession session, GuardEventKind kind, int pid, long hwnd)
    {
        if (kind is not (GuardEventKind.ForegroundChanged or GuardEventKind.FocusChanged or GuardEventKind.ClipboardUpdated))
        {
            return false;
        }

        if (IsTargetRelatedWindow(session, pid, hwnd))
        {
            return false;
        }

        return GuardWin32Probes.HasRecentHardwareInput();
    }

    private bool IsTargetRelatedWindow(GuardObservationSession session, int pid, long hwnd)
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

                int ownerPid = GuardWin32Probes.GetWindowProcessId(ownerRaw);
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
            long startTicks = _processCache.ResolveProcessStartTicks(pid);
            if (startTicks > 0 &&
                startTicks >= session.BaselineWallClockUtcTicks - TimeSpan.FromMilliseconds(200).Ticks)
            {
                return true;
            }
        }

        return false;
    }

    private static bool IsManagedBrowserInternalEvent(GuardObservationSession session, int pid, long hwnd) =>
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
                int effectivePid = pid > 0 ? pid : GuardWin32Probes.GetWindowProcessId(hwnd);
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
        GuardObservationSession session,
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

    private void RecordSessionEvent(
        GuardObservationSession session,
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
        long monoUs = GuardWin32Probes.GetCurrentMonotonicMicroseconds();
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
}
