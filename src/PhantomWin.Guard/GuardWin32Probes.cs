using System.Collections.Concurrent;
using System.Diagnostics;
using System.Drawing;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Input.KeyboardAndMouse;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Guard;

/// <summary>
/// 焦点守卫只读 Win32 桌面/光标/线程状态探针与快照采集工具。
/// 所有探针均按受限桌面（如 exebox-*）fail-safe 语义实现。
/// </summary>
internal static class GuardWin32Probes
{
    public static long GetCurrentMonotonicMicroseconds() =>
        (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);

    public static (int CursorX, int CursorY, long HCursor, bool HasCursorPos) TryReadCursorSnapshot()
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

    public static unsafe int GetWindowProcessId(long hwnd)
    {
        if (hwnd == 0)
        {
            return 0;
        }

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(new HWND((nint)hwnd), &pid);
        return (int)pid;
    }

    public static unsafe uint GetWindowThreadId(HWND hwnd)
    {
        if (hwnd.IsNull)
        {
            return 0;
        }

        uint pid = 0;
        return PInvoke.GetWindowThreadProcessId(hwnd, &pid);
    }

    public static unsafe bool TryGetGuiThreadInfo(uint threadId, out GUITHREADINFO info)
    {
        info = new GUITHREADINFO
        {
            cbSize = (uint)sizeof(GUITHREADINFO)
        };
        return PInvoke.GetGUIThreadInfo(threadId, ref info);
    }

    public static unsafe bool TryGetCursorInfo(out CURSORINFO info)
    {
        info = new CURSORINFO
        {
            cbSize = (uint)sizeof(CURSORINFO)
        };
        return PInvoke.GetCursorInfo(ref info);
    }

    public static unsafe bool TryGetLastInput(out uint dwTime)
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

    public static bool HasRecentHardwareInput(uint windowMs = 350u) =>
        TryGetLastInput(out uint dwTime) &&
        unchecked((uint)Environment.TickCount - dwTime) <= windowMs;

    public static bool IsPointInsideWindow(int x, int y, long hwnd)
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

    public static bool RectsEqual(RECT a, RECT b) =>
        a.left == b.left &&
        a.top == b.top &&
        a.right == b.right &&
        a.bottom == b.bottom;

    public static bool IsIgnoredAuxiliaryClass(string className) =>
        string.Equals(className, "IME", StringComparison.OrdinalIgnoreCase) ||
        string.Equals(className, "MSCTFIME UI", StringComparison.OrdinalIgnoreCase);

    public static SamplerDesktopTickSnapshot CaptureSamplerDesktopTickSnapshot()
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

    public static List<VisibleWindowEntry> CaptureVisibleTopLevelWindows()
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

    public static bool IsTargetVisibleWindowCandidate(in VisibleWindowEntry entry, WindowIdentity target)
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

    public static HashSet<long> SnapshotTargetVisibleTopLevelWindows(WindowIdentity target)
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
}

/// <summary>
/// Guard 热点路径使用的带 TTL 与容量上限的进程名及进程启动时间缓存。
/// </summary>
internal sealed class GuardProcessCache
{
    private const int MaxEntries = 512;
    private static readonly long CacheTtlTicks = Stopwatch.Frequency;

    private readonly ConcurrentDictionary<int, (string? Name, long CachedAtTicks)> _nameCache = new();
    private readonly ConcurrentDictionary<int, (long StartTicks, long CachedAtTicks)> _startTicksCache = new();

    public long ResolveProcessStartTicks(int pid)
    {
        long now = Stopwatch.GetTimestamp();
        if (_startTicksCache.TryGetValue(pid, out var cached) &&
            (now - cached.CachedAtTicks) < CacheTtlTicks)
        {
            return cached.StartTicks;
        }

        long ticks = WindowIdentityResolver.GetProcessStartTimeUtcTicks(pid);
        if (_startTicksCache.Count >= MaxEntries)
        {
            _startTicksCache.Clear();
        }

        _startTicksCache[pid] = (ticks, now);
        return ticks;
    }

    public string? ResolveProcessName(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        long now = Stopwatch.GetTimestamp();
        if (_nameCache.TryGetValue(pid, out var cached) &&
            (now - cached.CachedAtTicks) < CacheTtlTicks)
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

        if (_nameCache.Count >= MaxEntries)
        {
            _nameCache.Clear();
        }

        _nameCache[pid] = (name, now);
        return name;
    }
}
