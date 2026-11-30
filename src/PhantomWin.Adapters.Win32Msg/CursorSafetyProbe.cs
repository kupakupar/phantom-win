using System.Drawing;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// 只读光标形状与前台状态安全探针：
/// 在投递鼠标消息与 WM_SETCURSOR 前后执行只读快照核验，
/// 确保不会引发前台窗口变化、鼠标抓捕冲突或全局 <c>hCursor</c> 形状污染。
/// </summary>
public static unsafe class CursorSafetyProbe
{
    private const uint GuiInMenuMode = 0x00000004; // GUI_INMENUMODE

    /// <summary>
    /// 投递前执行纯只读光标与前台状态探针。
    /// </summary>
    public static CursorSafetyReport ProbeBeforeDispatch(long rootWindowHwnd, long controlHwnd)
    {
        var rootHandle = new HWND((nint)rootWindowHwnd);
        var controlHandle = new HWND((nint)controlHwnd);

        HWND fgHwnd = PInvoke.GetForegroundWindow();
        long fgHwndRaw = ((IntPtr)fgHwnd).ToInt64();
        uint fgTid = !fgHwnd.IsNull ? PInvoke.GetWindowThreadProcessId(fgHwnd, null) : 0;
        uint targetTid = PInvoke.GetWindowThreadProcessId(controlHandle, null);

        bool targetIsForegroundThread =
            fgHwndRaw == rootWindowHwnd ||
            fgHwndRaw == controlHwnd ||
            (fgTid != 0 && targetTid != 0 && fgTid == targetTid);

        bool hasCursorPos = PInvoke.GetCursorPos(out Point cursorPt);
        bool physicalCursorInsideTarget = false;
        if (hasCursorPos)
        {
            if (PInvoke.GetWindowRect(controlHandle, out RECT ctrlRect) &&
                PointInRect(cursorPt, ctrlRect))
            {
                physicalCursorInsideTarget = true;
            }
            else if (rootWindowHwnd != controlHwnd &&
                     PInvoke.GetWindowRect(rootHandle, out RECT rootRect) &&
                     PointInRect(cursorPt, rootRect))
            {
                physicalCursorInsideTarget = true;
            }
        }

        bool hasFgGui = TryGetGuiThreadInfo(0, out GUITHREADINFO fgGui);
        bool foregroundHasCapture = hasFgGui && !fgGui.hwndCapture.IsNull;
        bool foregroundInMenuMode = hasFgGui && ((uint)fgGui.flags & GuiInMenuMode) != 0;

        bool targetHasCapture = false;
        bool targetInMenuMode = false;
        if (targetTid != 0 && TryGetGuiThreadInfo(targetTid, out GUITHREADINFO targetGui))
        {
            targetHasCapture = !targetGui.hwndCapture.IsNull;
            targetInMenuMode = ((uint)targetGui.flags & GuiInMenuMode) != 0;
        }

        bool hasCursorInfo = TryGetCursorInfo(out CURSORINFO cursorInfo);
        long baselineHCursor = hasCursorInfo ? ((IntPtr)cursorInfo.hCursor).ToInt64() : 0;

        nuint classCursorPtr = PInvoke.GetClassLongPtr(controlHandle, GET_CLASS_LONG_INDEX.GCLP_HCURSOR);
        long targetClassHCursor = unchecked((long)classCursorPtr);

        return EvaluatePreDispatchSafety(
            baselineForegroundHwnd: fgHwndRaw,
            fgTid: fgTid,
            targetTid: targetTid,
            targetIsForegroundThread: targetIsForegroundThread,
            physicalCursorInsideTarget: physicalCursorInsideTarget,
            foregroundHasCapture: foregroundHasCapture,
            targetHasCapture: targetHasCapture,
            targetInMenuMode: targetInMenuMode || foregroundInMenuMode,
            hasCursorInfo: hasCursorInfo,
            baselineHCursor: baselineHCursor,
            hasCursorPos: hasCursorPos,
            cursorX: hasCursorPos ? cursorPt.X : 0,
            cursorY: hasCursorPos ? cursorPt.Y : 0,
            targetClassHCursor: targetClassHCursor);
    }

    /// <summary>
    /// 投递后复核全局 <c>hCursor</c>、光标位置与前台窗口是否发生未预期污染。
    /// </summary>
    public static CursorSafetyReport VerifyAfterDispatch(CursorSafetyReport baseline)
    {
        ArgumentNullException.ThrowIfNull(baseline);

        HWND postFg = PInvoke.GetForegroundWindow();
        long postFgRaw = ((IntPtr)postFg).ToInt64();
        bool hasCursorInfo = TryGetCursorInfo(out CURSORINFO postCursorInfo);
        long postHCursor = hasCursorInfo ? ((IntPtr)postCursorInfo.hCursor).ToInt64() : baseline.BaselineHCursor;
        bool hasCursorPos = PInvoke.GetCursorPos(out Point postPt);

        return EvaluatePostDispatchSafety(
            baseline,
            postForegroundHwnd: postFgRaw,
            hasPostCursorInfo: hasCursorInfo,
            postHCursor: postHCursor,
            hasPostCursorPos: hasCursorPos,
            postCursorX: hasCursorPos ? postPt.X : baseline.BaselineCursorX,
            postCursorY: hasCursorPos ? postPt.Y : baseline.BaselineCursorY);
    }

    /// <summary>纯逻辑评估投递前光标与前台安全条件。</summary>
    public static CursorSafetyReport EvaluatePreDispatchSafety(
        long baselineForegroundHwnd,
        uint fgTid,
        uint targetTid,
        bool targetIsForegroundThread,
        bool physicalCursorInsideTarget,
        bool foregroundHasCapture,
        bool targetHasCapture,
        bool targetInMenuMode,
        bool hasCursorInfo,
        long baselineHCursor,
        bool hasCursorPos,
        int cursorX,
        int cursorY,
        long targetClassHCursor)
    {
        bool isSafe =
            !targetIsForegroundThread &&
            !physicalCursorInsideTarget &&
            !foregroundHasCapture &&
            !targetHasCapture &&
            !targetInMenuMode;

        string detail = isSafe
            ? $"光标安全探针通过: fgTid={fgTid}, targetTid={targetTid}, hasCursorInfo={hasCursorInfo}, hasCursorPos={hasCursorPos}"
            : $"光标安全探针阻断: targetIsFgThread={targetIsForegroundThread}, cursorInsideTarget={physicalCursorInsideTarget}, fgCapture={foregroundHasCapture}, targetCapture={targetHasCapture}, menuMode={targetInMenuMode}";

        return new CursorSafetyReport(
            IsSafe: isSafe,
            BaselineForegroundHwnd: baselineForegroundHwnd,
            PostForegroundHwnd: baselineForegroundHwnd,
            BaselineHCursor: baselineHCursor,
            PostHCursor: baselineHCursor,
            BaselineCursorX: cursorX,
            BaselineCursorY: cursorY,
            PostCursorX: cursorX,
            PostCursorY: cursorY,
            TargetClassHCursor: targetClassHCursor,
            TargetIsForegroundThread: targetIsForegroundThread,
            PhysicalCursorInsideTarget: physicalCursorInsideTarget,
            ForegroundOrTargetHasCapture: foregroundHasCapture || targetHasCapture,
            TargetInMenuMode: targetInMenuMode,
            HCursorChanged: false,
            ForegroundChanged: false,
            CursorMoved: false,
            Detail: detail);
    }

    /// <summary>纯逻辑评估投递后全局 <c>hCursor</c>、光标位置与前台是否发生侧漏。</summary>
    public static CursorSafetyReport EvaluatePostDispatchSafety(
        CursorSafetyReport baseline,
        long postForegroundHwnd,
        bool hasPostCursorInfo,
        long postHCursor,
        bool hasPostCursorPos,
        int postCursorX,
        int postCursorY)
    {
        ArgumentNullException.ThrowIfNull(baseline);

        bool fgChanged = postForegroundHwnd != baseline.BaselineForegroundHwnd;
        bool hCursorChanged = hasPostCursorInfo &&
                              baseline.BaselineHCursor != 0 &&
                              postHCursor != baseline.BaselineHCursor;
        bool cursorMoved = hasPostCursorPos &&
                           (postCursorX != baseline.BaselineCursorX || postCursorY != baseline.BaselineCursorY);

        bool stillSafe = baseline.IsSafe && !fgChanged && !hCursorChanged && !cursorMoved;
        string detail = stillSafe
            ? $"投递后光标与前台复核干净: pos=({postCursorX},{postCursorY})"
            : $"投递后检测到侧漏: fgChanged={fgChanged}, hCursorChanged={hCursorChanged}, cursorMoved={cursorMoved}";

        return baseline with
        {
            IsSafe = stillSafe,
            PostForegroundHwnd = postForegroundHwnd,
            PostHCursor = postHCursor,
            PostCursorX = postCursorX,
            PostCursorY = postCursorY,
            HCursorChanged = hCursorChanged,
            ForegroundChanged = fgChanged,
            CursorMoved = cursorMoved,
            Detail = detail
        };
    }

    private static bool PointInRect(Point pt, RECT rect) =>
        pt.X >= rect.left && pt.X < rect.right && pt.Y >= rect.top && pt.Y < rect.bottom;

    private static bool TryGetGuiThreadInfo(uint threadId, out GUITHREADINFO info)
    {
        info = default;
        info.cbSize = (uint)sizeof(GUITHREADINFO);
        return PInvoke.GetGUIThreadInfo(threadId, ref info);
    }

    private static bool TryGetCursorInfo(out CURSORINFO info)
    {
        info = default;
        info.cbSize = (uint)sizeof(CURSORINFO);
        return PInvoke.GetCursorInfo(ref info);
    }
}
