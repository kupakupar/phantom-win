using System.Drawing;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Core.Identity;

/// <summary>
/// 只读 Win32/DWM 窗口身份、可视化状态、DPI、完整性级别与框架指纹解析器。
/// 不调用任何激活、聚焦、修改窗口位置/样式或合成输入的 Win32 API。
/// </summary>
public static unsafe partial class WindowIdentityResolver
{
    private const uint WdaMonitor = 0x00000001;
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const int MaxOcclusionWalk = 4096;

    public static bool IsWindowValid(long hwnd) =>
        hwnd != 0 && PInvoke.IsWindow(new HWND((nint)hwnd));

    public static int GetWindowProcessId(long hwnd)
    {
        if (hwnd == 0)
        {
            return 0;
        }

        uint pid = 0;
        _ = PInvoke.GetWindowThreadProcessId(new HWND((nint)hwnd), &pid);
        return (int)pid;
    }

    public static WindowIdentity? ResolveIdentity(long hwnd, int hostEpoch, long generation) =>
        ResolveIdentity(hwnd, hostEpoch, generation, knownClassName: null, pidStartTicksCache: null);

    internal static WindowIdentity? ResolveIdentity(
        long hwnd,
        int hostEpoch,
        long generation,
        string? knownClassName,
        Dictionary<int, long>? pidStartTicksCache)
    {
        if (!IsWindowValid(hwnd))
        {
            return null;
        }

        var handle = new HWND((nint)hwnd);
        uint pid = 0;
        uint tid = PInvoke.GetWindowThreadProcessId(handle, &pid);
        if (tid == 0 || pid == 0)
        {
            return null;
        }

        int sessionId = PInvoke.ProcessIdToSessionId(pid, out uint rawSessionId)
            ? (int)rawSessionId
            : 0;

        string desktopName = GetThreadDesktopName(tid);
        int intPid = (int)pid;
        long processStartTimeUtcTicks;
        if (pidStartTicksCache is not null)
        {
            if (!pidStartTicksCache.TryGetValue(intPid, out processStartTimeUtcTicks))
            {
                processStartTimeUtcTicks = GetProcessStartTimeUtcTicks(intPid);
                pidStartTicksCache[intPid] = processStartTimeUtcTicks;
            }
        }
        else
        {
            processStartTimeUtcTicks = GetProcessStartTimeUtcTicks(intPid);
        }

        string className = knownClassName ?? GetClassName(hwnd);

        int contentPid = 0;
        long contentHwnd = 0;
        if (string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal))
        {
            (contentPid, contentHwnd) = ResolveUwpContent(hwnd, intPid);
        }

        return new WindowIdentity(
            SessionId: sessionId,
            DesktopName: desktopName,
            Pid: intPid,
            ProcessStartTimeUtcTicks: processStartTimeUtcTicks,
            Hwnd: hwnd,
            Generation: generation,
            HostEpoch: hostEpoch,
            ContentPid: contentPid,
            ContentHwnd: contentHwnd);
    }

    public static WindowVisualState GetVisualState(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return WindowVisualState.Cloaked;
        }

        var handle = new HWND((nint)hwnd);
        if (PInvoke.IsIconic(handle))
        {
            return WindowVisualState.Minimized;
        }

        if (IsDwmCloaked(handle) || !PInvoke.IsWindowVisible(handle))
        {
            return WindowVisualState.Cloaked;
        }

        ScreenRect targetBounds = GetExtendedFrameBounds(hwnd);
        if (targetBounds.IsEmpty)
        {
            return WindowVisualState.Visible;
        }

        HWND current = PInvoke.GetWindow(handle, GET_WINDOW_CMD.GW_HWNDPREV);
        int remaining = MaxOcclusionWalk;
        while (!current.IsNull && remaining-- > 0)
        {
            if (IsOccludingWindow(current, handle, targetBounds))
            {
                return WindowVisualState.Occluded;
            }

            current = PInvoke.GetWindow(current, GET_WINDOW_CMD.GW_HWNDPREV);
        }

        return WindowVisualState.Visible;
    }

    public static ScreenRect GetExtendedFrameBounds(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return default;
        }

        var handle = new HWND((nint)hwnd);
        RECT rect = default;
        if (PInvoke.DwmGetWindowAttribute(
                handle,
                DWMWINDOWATTRIBUTE.DWMWA_EXTENDED_FRAME_BOUNDS,
                &rect,
                (uint)sizeof(RECT)).Succeeded)
        {
            return new ScreenRect(rect.left, rect.top, rect.right, rect.bottom);
        }

        return PInvoke.GetWindowRect(handle, out rect)
            ? new ScreenRect(rect.left, rect.top, rect.right, rect.bottom)
            : default;
    }

    public static ScreenRect GetWindowBounds(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return default;
        }

        var handle = new HWND((nint)hwnd);
        return PInvoke.GetWindowRect(handle, out RECT rect)
            ? new ScreenRect(rect.left, rect.top, rect.right, rect.bottom)
            : default;
    }

    public static bool MatchesChromiumDipBounds(
        ScreenRect cdpDipBounds,
        ScreenRect candidatePhysicalRect,
        int monitorDpi,
        double tolerancePx = 16.0)
    {
        if (cdpDipBounds.Width <= 0 ||
            cdpDipBounds.Height <= 0 ||
            candidatePhysicalRect.Width <= 0 ||
            candidatePhysicalRect.Height <= 0)
        {
            return false;
        }

        double dpiScale = monitorDpi > 0 ? monitorDpi / 96.0 : 1.0;
        double expectedLeft = cdpDipBounds.Left * dpiScale;
        double expectedTop = cdpDipBounds.Top * dpiScale;
        double expectedWidth = cdpDipBounds.Width * dpiScale;
        double expectedHeight = cdpDipBounds.Height * dpiScale;

        return Math.Abs(expectedLeft - candidatePhysicalRect.Left) <= tolerancePx &&
               Math.Abs(expectedTop - candidatePhysicalRect.Top) <= tolerancePx &&
               Math.Abs(expectedWidth - candidatePhysicalRect.Width) <= tolerancePx &&
               Math.Abs(expectedHeight - candidatePhysicalRect.Height) <= tolerancePx;
    }

    public static bool MatchesChromiumWindowBounds(
        long candidateHwnd,
        ScreenRect cdpDipBounds,
        double tolerancePx = 16.0)
    {
        if (candidateHwnd == 0 || !IsWindowValid(candidateHwnd))
        {
            return false;
        }

        ScreenRect physicalRect = GetWindowBounds(candidateHwnd);
        if (physicalRect.Width <= 0 || physicalRect.Height <= 0)
        {
            physicalRect = GetExtendedFrameBounds(candidateHwnd);
        }

        DpiInfo dpiInfo = GetDpiInfo(candidateHwnd);
        return MatchesChromiumDipBounds(cdpDipBounds, physicalRect, dpiInfo.MonitorDpi, tolerancePx);
    }

    public static ScreenPx GetClientOrigin(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return default;
        }

        var handle = new HWND((nint)hwnd);
        var pt = new Point(0, 0);
        return PInvoke.ClientToScreen(handle, ref pt)
            ? new ScreenPx(pt.X, pt.Y)
            : default;
    }

    public static DpiInfo GetDpiInfo(long hwnd) => DpiHelpers.GetDpiInfo(hwnd);

    public static bool IsCaptureProtected(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return false;
        }

        var handle = new HWND((nint)hwnd);
        if (!PInvoke.GetWindowDisplayAffinity(handle, out uint affinity))
        {
            return false;
        }

        return affinity == WdaMonitor ||
               affinity == WdaExcludeFromCapture ||
               (affinity & (WdaMonitor | WdaExcludeFromCapture)) != 0;
    }

    public static string GetClassName(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return string.Empty;
        }

        Span<char> buffer = stackalloc char[256];
        int length = PInvoke.GetClassName(new HWND((nint)hwnd), buffer);
        return length > 0 ? new string(buffer[..length]) : string.Empty;
    }

    public static string GetWindowText(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return string.Empty;
        }

        var handle = new HWND((nint)hwnd);
        int textLength = PInvoke.GetWindowTextLength(handle);
        if (textLength <= 0)
        {
            return string.Empty;
        }

        int capacity = Math.Min(textLength + 1, 4096);
        char[] buffer = new char[capacity];
        int actualLength = PInvoke.GetWindowText(handle, buffer);
        return actualLength > 0 ? new string(buffer, 0, actualLength) : string.Empty;
    }

    public static IReadOnlyList<long> EnumerateTopLevelWindows()
    {
        var windows = new List<long>();
        PInvoke.EnumWindows((h, _) =>
        {
            windows.Add((long)(nint)h);
            return true;
        }, 0);
        return windows;
    }

    public static (int ContentPid, long ContentHwnd) ResolveUwpContent(long hwnd, int hostPid)
    {
        if (!IsWindowValid(hwnd))
        {
            return (0, 0);
        }

        int fallbackPid = 0;
        long fallbackHwnd = 0;
        int corePid = 0;
        long coreHwnd = 0;

        PInvoke.EnumChildWindows(new HWND((nint)hwnd), (child, _) =>
        {
            uint childPid = 0;
            PInvoke.GetWindowThreadProcessId(child, &childPid);
            if (childPid != 0 && (int)childPid != hostPid)
            {
                string childClass = GetClassName((long)(nint)child);
                if (string.Equals(childClass, "Windows.UI.Core.CoreWindow", StringComparison.Ordinal))
                {
                    corePid = (int)childPid;
                    coreHwnd = (long)(nint)child;
                    return false;
                }

                if (fallbackPid == 0)
                {
                    fallbackPid = (int)childPid;
                    fallbackHwnd = (long)(nint)child;
                }
            }

            return true;
        }, 0);

        return corePid > 0 ? (corePid, coreHwnd) : (fallbackPid, fallbackHwnd);
    }

    /// <summary>
    /// 实时核验主窗口与 UWP 内容子窗口（ContentHwnd / ContentPid）的句柄有效性与进程归属，
    /// 供 Host、Capture 与 UIA 共用，防止句柄复用或 UWP 内容子窗口热替换。
    /// </summary>
    public static bool TryValidateLiveWindowIdentity(
        WindowIdentity target,
        out ErrorCode error,
        out string? reason) =>
        TryValidateLiveWindowIdentity(
            target,
            GetClassName,
            ResolveUwpContent,
            out error,
            out reason);

    internal static bool TryValidateLiveWindowIdentity(
        WindowIdentity target,
        Func<long, string> getClassName,
        Func<long, int, (int ContentPid, long ContentHwnd)> resolveUwpContent,
        out ErrorCode error,
        out string? reason)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(getClassName);
        ArgumentNullException.ThrowIfNull(resolveUwpContent);

        if (target.Hwnd == 0)
        {
            error = ErrorCode.ERR_INVALID_ARGUMENT;
            reason = "目标 WindowIdentity.Hwnd 不能为 0。";
            return false;
        }

        if (!IsWindowValid(target.Hwnd))
        {
            error = ErrorCode.ERR_STALE_WINDOW;
            reason = "目标窗口已关闭或无效。";
            return false;
        }

        int livePid = GetWindowProcessId(target.Hwnd);
        if (livePid <= 0 || (target.Pid > 0 && livePid != target.Pid))
        {
            error = ErrorCode.ERR_STALE_WINDOW;
            reason = $"目标窗口归属 PID 不匹配 (expected={target.Pid}, actual={livePid})。";
            return false;
        }

        if (target.ProcessStartTimeUtcTicks > 0)
        {
            long liveStartTicks = GetProcessStartTimeUtcTicks(livePid);
            if (liveStartTicks != target.ProcessStartTimeUtcTicks)
            {
                error = ErrorCode.ERR_STALE_WINDOW;
                reason = $"目标进程 {livePid} 启动时间不匹配（疑似句柄/PID 复用或进程无权校验）。";
                return false;
            }
        }

        if (target.ContentHwnd != 0 || target.ContentPid > 0)
        {
            if (target.ContentHwnd == 0 || !IsWindowValid(target.ContentHwnd))
            {
                error = ErrorCode.ERR_STALE_WINDOW;
                reason = "目标内容子窗口已关闭或无效。";
                return false;
            }

            int liveContentHwndPid = GetWindowProcessId(target.ContentHwnd);
            if (liveContentHwndPid <= 0 || (target.ContentPid > 0 && liveContentHwndPid != target.ContentPid))
            {
                error = ErrorCode.ERR_STALE_WINDOW;
                reason = $"目标内容子窗口归属 PID 不匹配 (expected={target.ContentPid}, actual={liveContentHwndPid})。";
                return false;
            }

            string hostClass = getClassName(target.Hwnd);
            if (string.Equals(hostClass, "ApplicationFrameWindow", StringComparison.Ordinal))
            {
                (int liveContentPid, long liveContentHwnd) = resolveUwpContent(target.Hwnd, livePid);
                if (liveContentHwnd != target.ContentHwnd ||
                    (target.ContentPid > 0 && liveContentPid != target.ContentPid))
                {
                    error = ErrorCode.ERR_STALE_WINDOW;
                    reason = $"UWP 内容子窗口已更换或分离 (expectedPid={target.ContentPid}, actualPid={liveContentPid})。";
                    return false;
                }
            }
        }
        else
        {
            string hostClass = getClassName(target.Hwnd);
            if (string.Equals(hostClass, "ApplicationFrameWindow", StringComparison.Ordinal))
            {
                (int liveContentPid, long liveContentHwnd) = resolveUwpContent(target.Hwnd, livePid);
                if (liveContentHwnd != 0 || liveContentPid != 0)
                {
                    error = ErrorCode.ERR_STALE_WINDOW;
                    reason = $"UWP 宿主窗口已挂载新内容子窗口 (pid={liveContentPid})，需重新解析窗口身份。";
                    return false;
                }
            }
        }

        error = ErrorCode.None;
        reason = null;
        return true;
    }

    internal static bool IsDwmCloakedHandle(HWND handle) => IsDwmCloaked(handle);

    internal static bool IsZeroAlphaLayeredWindow(HWND handle, uint exStyle)
    {
        const uint layered = (uint)WINDOW_EX_STYLE.WS_EX_LAYERED;
        if ((exStyle & layered) == 0)
        {
            return false;
        }

        COLORREF key = default;
        byte alpha = 255;
        LAYERED_WINDOW_ATTRIBUTES_FLAGS flags = default;
        return PInvoke.GetLayeredWindowAttributes(handle, &key, &alpha, &flags) &&
               (flags & LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA) != 0 &&
               alpha == 0;
    }

    private static bool IsDwmCloaked(HWND handle)
    {
        uint cloaked = 0;
        return PInvoke.DwmGetWindowAttribute(
                   handle,
                   DWMWINDOWATTRIBUTE.DWMWA_CLOAKED,
                   &cloaked,
                   sizeof(uint)).Succeeded &&
               cloaked != 0;
    }

    private static bool IsOccludingWindow(HWND candidate, HWND targetHwnd, ScreenRect targetBounds)
    {
        if (candidate == targetHwnd ||
            !PInvoke.IsWindowVisible(candidate) ||
            PInvoke.IsIconic(candidate))
        {
            return false;
        }

        uint exStyle = unchecked((uint)PInvoke.GetWindowLongPtr(candidate, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE));
        const uint layered = (uint)WINDOW_EX_STYLE.WS_EX_LAYERED;
        const uint transparent = (uint)WINDOW_EX_STYLE.WS_EX_TRANSPARENT;

        if ((exStyle & (layered | transparent)) == (layered | transparent) ||
            IsZeroAlphaLayeredWindow(candidate, exStyle))
        {
            return false;
        }

        // 先用极轻量的本地 GetWindowRect 做粗碰撞剪枝（GetWindowRect 恒为 DWMWA_EXTENDED_FRAME_BOUNDS 的超集），
        // 非相交上层窗直接跳过两次跨进程 DWM ALPC 往返。
        if (PInvoke.GetWindowRect(candidate, out RECT rawRect))
        {
            if (rawRect.right <= rawRect.left ||
                rawRect.bottom <= rawRect.top ||
                rawRect.right <= targetBounds.Left ||
                rawRect.left >= targetBounds.Right ||
                rawRect.bottom <= targetBounds.Top ||
                rawRect.top >= targetBounds.Bottom)
            {
                return false;
            }
        }

        if (IsDwmCloaked(candidate))
        {
            return false;
        }

        ScreenRect candidateBounds = GetExtendedFrameBounds((long)(nint)candidate);
        if (candidateBounds.IsEmpty)
        {
            return false;
        }

        int left = Math.Max(targetBounds.Left, candidateBounds.Left);
        int top = Math.Max(targetBounds.Top, candidateBounds.Top);
        int right = Math.Min(targetBounds.Right, candidateBounds.Right);
        int bottom = Math.Min(targetBounds.Bottom, candidateBounds.Bottom);
        return right > left && bottom > top;
    }

    private static string GetThreadDesktopName(uint tid)
    {
        var hDesk = PInvoke.GetThreadDesktop(tid);
        if (hDesk.IsNull)
        {
            return string.Empty;
        }

        Span<byte> buffer = stackalloc byte[512];
        uint needed = 0;
        fixed (byte* pBuffer = buffer)
        {
            if (PInvoke.GetUserObjectInformation(
                    new HANDLE(hDesk.Value),
                    USER_OBJECT_INFORMATION_INDEX.UOI_NAME,
                    pBuffer,
                    (uint)buffer.Length,
                    &needed))
            {
                int byteLen = (int)Math.Min(needed, (uint)buffer.Length);
                return DecodeUnicodeNullTerminated(buffer[..byteLen]);
            }
        }

        if (needed == 0 || needed > 8192)
        {
            return string.Empty;
        }

        byte[] heapBuffer = new byte[needed];
        fixed (byte* pHeap = heapBuffer)
        {
            if (!PInvoke.GetUserObjectInformation(
                    new HANDLE(hDesk.Value),
                    USER_OBJECT_INFORMATION_INDEX.UOI_NAME,
                    pHeap,
                    needed,
                    &needed))
            {
                return string.Empty;
            }
        }

        return DecodeUnicodeNullTerminated(heapBuffer.AsSpan(0, (int)Math.Min(needed, (uint)heapBuffer.Length)));
    }

    private static string DecodeUnicodeNullTerminated(ReadOnlySpan<byte> bytes)
    {
        if (bytes.Length < 2)
        {
            return string.Empty;
        }

        ReadOnlySpan<char> chars = MemoryMarshal.Cast<byte, char>(bytes);
        int nullIndex = chars.IndexOf('\0');
        return nullIndex >= 0 ? new string(chars[..nullIndex]) : new string(chars);
    }
}
