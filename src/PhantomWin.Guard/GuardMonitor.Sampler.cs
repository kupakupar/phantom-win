using System.Diagnostics;
using System.Drawing;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Guard;

public sealed partial class GuardMonitor
{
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

                SamplerDesktopTickSnapshot tick = GuardWin32Probes.CaptureSamplerDesktopTickSnapshot();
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

    private static ObservationBaseline CaptureBaseline(WindowIdentity target)
    {
        long baselineWallClockUtcTicks = DateTime.UtcNow.Ticks;
        HWND fgHwnd = PInvoke.GetForegroundWindow();
        long fgHwndRaw = ((IntPtr)fgHwnd).ToInt64();

        bool hasGuiInfo = GuardWin32Probes.TryGetGuiThreadInfo(0, out GUITHREADINFO fgGui);
        uint targetTid = target.Hwnd != 0 && WindowIdentityResolver.IsWindowValid(target.Hwnd)
            ? GuardWin32Probes.GetWindowThreadId(new HWND((nint)target.Hwnd))
            : 0;
        GUITHREADINFO targetGui = default;
        bool hasTargetGuiInfo = targetTid != 0 && GuardWin32Probes.TryGetGuiThreadInfo(targetTid, out targetGui);

        uint contentTid = target.ContentHwnd != 0 &&
                          target.ContentHwnd != target.Hwnd &&
                          WindowIdentityResolver.IsWindowValid(target.ContentHwnd)
            ? GuardWin32Probes.GetWindowThreadId(new HWND((nint)target.ContentHwnd))
            : 0;
        GUITHREADINFO contentGui = default;
        bool hasContentGuiInfo = contentTid != 0 && contentTid != targetTid && GuardWin32Probes.TryGetGuiThreadInfo(contentTid, out contentGui);

        bool hasCursorPos = PInvoke.GetCursorPos(out Point cursorPt);
        bool hasCursorShape = GuardWin32Probes.TryGetCursorInfo(out CURSORINFO cursorInfo);
        bool hasClipCursor = PInvoke.GetClipCursor(out RECT clipRect);
        bool hasLastInput = GuardWin32Probes.TryGetLastInput(out uint lastInputDwTime);

        HashSet<long> targetVisiblePopups = GuardWin32Probes.SnapshotTargetVisibleTopLevelWindows(target);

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

    private void SampleSession(GuardObservationSession session, SamplerDesktopTickSnapshot? sharedTick = null)
    {
        lock (session.SampleLock)
        {
            if (session.IsClosed)
            {
                return;
            }

            SamplerDesktopTickSnapshot tick = sharedTick ?? GuardWin32Probes.CaptureSamplerDesktopTickSnapshot();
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
                int fgPid = GuardWin32Probes.GetWindowProcessId(fgHwndRaw);
                int prevPid = prev != 0 ? GuardWin32Probes.GetWindowProcessId(prev) : 0;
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
                        processName: fgPid > 0 ? _processCache.ResolveProcessName(fgPid) : null,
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
                        processName: fgPid > 0 ? _processCache.ResolveProcessName(fgPid) : null,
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

            int tickFgPid = fgHwndRaw != 0 ? GuardWin32Probes.GetWindowProcessId(fgHwndRaw) : 0;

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
                else if (!GuardWin32Probes.RectsEqual(clipRect, session.LastClipRect))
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
        GuardObservationSession session,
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

        if (!session.TryGetGuiState(slot, out long prevFocus, out long prevCapture))
        {
            session.SetGuiBaseline(slot, focusHwnd, captureHwnd);
            return;
        }

        string prefix = slot switch
        {
            GuiThreadSlot.Foreground => "gui",
            GuiThreadSlot.Target => "target_gui",
            _ => "content_gui"
        };

        if (focusHwnd != prevFocus && focusHwnd != 0)
        {
            int pid = GuardWin32Probes.GetWindowProcessId(focusHwnd);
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
                    processName: pid > 0 ? _processCache.ResolveProcessName(pid) : null,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: detail);
            }
        }

        if (trackCapture && captureHwnd != prevCapture && captureHwnd != 0)
        {
            int pid = GuardWin32Probes.GetWindowProcessId(captureHwnd);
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
                    processName: pid > 0 ? _processCache.ResolveProcessName(pid) : null,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: detail);
            }
        }

        session.UpdateGuiState(slot, focusHwnd, captureHwnd);
    }

    private void DetectNewTargetPopups(
        GuardObservationSession session,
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
            if (!GuardWin32Probes.IsTargetVisibleWindowCandidate(in entry, session.Target))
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
            if (GuardWin32Probes.IsIgnoredAuxiliaryClass(cls))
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

            int pid = entry.Pid > 0 ? entry.Pid : GuardWin32Probes.GetWindowProcessId(hwndRaw);
            RecordSessionEvent(
                session,
                GuardEventKind.FocusChanged,
                pid: pid,
                hwnd: hwndRaw,
                processName: pid > 0 ? _processCache.ResolveProcessName(pid) : null,
                cursorX: cursorX,
                cursorY: cursorY,
                hCursor: hCursor,
                detail: detail);
        }
    }
}
