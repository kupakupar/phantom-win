using System.Drawing;
using PhantomWin.Contracts.Geometry;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Core.Identity;

public static unsafe partial class WindowIdentityResolver
{
    private const uint WsExLayered = 0x00080000;
    private const uint WsExTransparent = 0x00000020;
    private const uint BsTypeMask = 0x0000000F;
    private const uint BsGroupBox = 0x00000007;
    private const uint WsDisabled = 0x08000000;
    private const uint WsChild = 0x40000000;

    /// <summary>纯只读解析到的 Win32 子控件描述信息。</summary>
    public sealed record Win32ChildControlInfo(
        long Hwnd,
        int ProcessId,
        string ClassName,
        string Text,
        ScreenRect Bounds,
        bool IsEnabled,
        bool IsVisible,
        bool IsPasswordStyle);

    /// <summary>
    /// 通过只读 Z-order（<c>GetTopWindow</c> + <c>GW_HWNDNEXT</c>）从前景到背景遍历子窗口，
    /// 结合父容器裁剪矩形、<c>BS_GROUPBOX</c>/<c>WS_EX_TRANSPARENT</c> 穿透、非白名单同级遮挡阻断与祖先启用链，
    /// 精准查找包含物理屏幕坐标的最顶层标准 Win32 <c>EDIT</c> / <c>BUTTON</c> 子控件。
    /// </summary>
    public static Win32ChildControlInfo? FindDeepestAllowedWin32ChildAtScreenPoint(long rootHwnd, ScreenPx screenPt)
    {
        if (!IsWindowValid(rootHwnd))
        {
            return null;
        }

        var rootHandle = new HWND((nint)rootHwnd);
        if (!PInvoke.GetWindowRect(rootHandle, out RECT rootRaw))
        {
            return null;
        }

        var rootWindowRect = new ScreenRect(rootRaw.left, rootRaw.top, rootRaw.right, rootRaw.bottom);
        ScreenRect rootClip = TryGetClientScreenRect(rootHandle) ?? rootWindowRect;
        rootClip = IntersectScreenRects(rootWindowRect, rootClip);
        if (!ContainsScreenPoint(rootClip, screenPt))
        {
            return null;
        }

        int rootPid = GetWindowProcessId(rootHwnd);
        bool rootEnabled = IsSingleWindowEnabled(rootHandle);
        int visited = 0;
        var seenHandles = new HashSet<nint>();

        (_, Win32ChildControlInfo? hit) = FindChildInZOrderAtPoint(
            rootHandle,
            rootPid,
            screenPt,
            rootClip,
            rootEnabled,
            ref visited,
            seenHandles);

        return hit;
    }

    /// <summary>
    /// 只读解析指定窗口或子控件句柄对应的顶层根窗口（GA_ROOT）HWND。
    /// </summary>
    public static long GetRootWindowHwnd(long hwnd)
    {
        if (!IsWindowValid(hwnd))
        {
            return 0;
        }

        HWND root = PInvoke.GetAncestor(new HWND((nint)hwnd), GET_ANCESTOR_FLAGS.GA_ROOT);
        if (!root.IsNull)
        {
            long rootHwnd = (long)(nint)root;
            if (rootHwnd != 0 && IsWindowValid(rootHwnd))
            {
                return rootHwnd;
            }
        }

        return hwnd;
    }

    /// <summary>
    /// 在指定顶层窗口内沿只读 Z-order（<c>GetTopWindow</c> + <c>GW_HWNDNEXT</c>）查找包含目标物理屏幕坐标的最深可见同进程子窗口；
    /// 对无子 HWND 控件的 WPF/DirectUI 窗口则返回根窗口自身，用于白名单显式授权下的跨框架后台坐标消息投递。
    /// </summary>
    public static Win32ChildControlInfo? FindDeepestVisibleSameProcessChildAtScreenPoint(long rootHwnd, ScreenPx screenPt)
    {
        if (!IsWindowValid(rootHwnd))
        {
            return null;
        }

        var rootHandle = new HWND((nint)rootHwnd);
        if (!PInvoke.IsWindowVisible(rootHandle) ||
            IsDwmCloaked(rootHandle) ||
            !PInvoke.GetWindowRect(rootHandle, out RECT rootRaw))
        {
            return null;
        }

        var rootWindowRect = new ScreenRect(rootRaw.left, rootRaw.top, rootRaw.right, rootRaw.bottom);
        ScreenRect rootClip = TryGetClientScreenRect(rootHandle) ?? rootWindowRect;
        rootClip = IntersectScreenRects(rootWindowRect, rootClip);
        if (rootClip.IsEmpty)
        {
            rootClip = rootWindowRect;
        }

        if (!ContainsScreenPoint(rootClip, screenPt))
        {
            return null;
        }

        int rootPid = GetWindowProcessId(rootHwnd);
        if (rootPid <= 0)
        {
            return null;
        }

        string rootClass = GetClassName(rootHwnd);
        int contentPid = string.Equals(rootClass, "ApplicationFrameWindow", StringComparison.Ordinal)
            ? ResolveUwpContent(rootHwnd, rootPid).ContentPid
            : 0;
        bool rootEnabled = IsSingleWindowEnabled(rootHandle);
        int visited = 0;
        var seenHandles = new HashSet<nint>();

        (bool childMatchedOrOccluded, Win32ChildControlInfo? hit) = FindSameProcessChildInZOrderAtPoint(
            rootHandle,
            rootPid,
            contentPid,
            screenPt,
            rootClip,
            rootEnabled,
            ref visited,
            seenHandles);

        if (childMatchedOrOccluded)
        {
            return hit;
        }

        return new Win32ChildControlInfo(
            Hwnd: rootHwnd,
            ProcessId: contentPid > 0 ? contentPid : rootPid,
            ClassName: rootClass,
            Text: GetWindowText(rootHwnd),
            Bounds: rootWindowRect,
            IsEnabled: rootEnabled,
            IsVisible: true,
            IsPasswordStyle: false);
    }

    private static (bool Occluded, Win32ChildControlInfo? Hit) FindSameProcessChildInZOrderAtPoint(
        HWND parentHandle,
        int rootPid,
        int contentPid,
        ScreenPx screenPt,
        ScreenRect parentClip,
        bool ancestorsEnabled,
        ref int visited,
        HashSet<nint> seenHandles)
    {
        HWND child = PInvoke.GetTopWindow(parentHandle);
        while (!child.IsNull)
        {
            if (++visited > MaxOcclusionWalk || !seenHandles.Add((nint)child))
            {
                return (true, null);
            }

            HWND nextSibling = PInvoke.GetWindow(child, GET_WINDOW_CMD.GW_HWNDNEXT);
            if (!PInvoke.IsWindowVisible(child) || !PInvoke.GetWindowRect(child, out RECT rawRect))
            {
                child = nextSibling;
                continue;
            }

            uint exStyle = unchecked((uint)PInvoke.GetWindowLongPtr(child, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE));
            if ((exStyle & (WsExLayered | WsExTransparent)) == (WsExLayered | WsExTransparent) ||
                (exStyle & WsExTransparent) != 0)
            {
                child = nextSibling;
                continue;
            }

            var childBounds = new ScreenRect(rawRect.left, rawRect.top, rawRect.right, rawRect.bottom);
            ScreenRect clippedBounds = IntersectScreenRects(parentClip, childBounds);
            if (!ContainsScreenPoint(clippedBounds, screenPt))
            {
                child = nextSibling;
                continue;
            }

            uint style = unchecked((uint)PInvoke.GetWindowLongPtr(child, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            long childHwnd = (long)(nint)child;
            string className = GetClassName(childHwnd);
            bool isGroupBox = string.Equals(className, "BUTTON", StringComparison.OrdinalIgnoreCase) &&
                              (style & BsTypeMask) == BsGroupBox;
            if (isGroupBox)
            {
                child = nextSibling;
                continue;
            }

            bool childEnabled = ancestorsEnabled && IsSingleWindowEnabled(child, style);
            ScreenRect childClientClip = TryGetClientScreenRect(child) ?? childBounds;
            ScreenRect recursiveClip = IntersectScreenRects(clippedBounds, childClientClip);
            if (ContainsScreenPoint(recursiveClip, screenPt))
            {
                (bool deeperMatched, Win32ChildControlInfo? deeperHit) = FindSameProcessChildInZOrderAtPoint(
                    child,
                    rootPid,
                    contentPid,
                    screenPt,
                    recursiveClip,
                    childEnabled,
                    ref visited,
                    seenHandles);
                if (deeperMatched)
                {
                    return (true, deeperHit);
                }
            }

            int childPid = GetWindowProcessId(childHwnd);
            bool sameProcess = childPid > 0 && (childPid == rootPid || (contentPid > 0 && childPid == contentPid));
            if (!sameProcess)
            {
                return (true, null);
            }

            bool isPasswordStyle = SecurityPrimitives.IsEditLikePasswordControl(className, style);
            string text = isPasswordStyle ? string.Empty : GetWindowText(childHwnd);

            var info = new Win32ChildControlInfo(
                Hwnd: childHwnd,
                ProcessId: childPid,
                ClassName: className,
                Text: text,
                Bounds: childBounds,
                IsEnabled: childEnabled,
                IsVisible: true,
                IsPasswordStyle: isPasswordStyle);
            return (true, info);
        }

        return (false, null);
    }

    private static (bool Occluded, Win32ChildControlInfo? Hit) FindChildInZOrderAtPoint(
        HWND parentHandle,
        int rootPid,
        ScreenPx screenPt,
        ScreenRect parentClip,
        bool ancestorsEnabled,
        ref int visited,
        HashSet<nint> seenHandles)
    {
        HWND child = PInvoke.GetTopWindow(parentHandle);
        while (!child.IsNull)
        {
            if (++visited > MaxOcclusionWalk || !seenHandles.Add((nint)child))
            {
                return (true, null);
            }

            HWND nextSibling = PInvoke.GetWindow(child, GET_WINDOW_CMD.GW_HWNDNEXT);
            if (!PInvoke.IsWindowVisible(child) || !PInvoke.GetWindowRect(child, out RECT rawRect))
            {
                child = nextSibling;
                continue;
            }

            var childBounds = new ScreenRect(rawRect.left, rawRect.top, rawRect.right, rawRect.bottom);
            ScreenRect clippedBounds = IntersectScreenRects(parentClip, childBounds);
            if (!ContainsScreenPoint(clippedBounds, screenPt))
            {
                child = nextSibling;
                continue;
            }

            uint style = unchecked((uint)PInvoke.GetWindowLongPtr(child, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            uint exStyle = unchecked((uint)PInvoke.GetWindowLongPtr(child, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE));
            bool childEnabled = ancestorsEnabled && IsSingleWindowEnabled(child, style);

            ScreenRect childClientClip = TryGetClientScreenRect(child) ?? childBounds;
            ScreenRect recursiveClip = IntersectScreenRects(clippedBounds, childClientClip);
            if (ContainsScreenPoint(recursiveClip, screenPt))
            {
                (bool childOccluded, Win32ChildControlInfo? childHit) = FindChildInZOrderAtPoint(
                    child,
                    rootPid,
                    screenPt,
                    recursiveClip,
                    childEnabled,
                    ref visited,
                    seenHandles);
                if (childOccluded)
                {
                    return (true, childHit);
                }
            }

            long childHwnd = (long)(nint)child;
            string className = GetClassName(childHwnd);
            bool isButton = string.Equals(className, "BUTTON", StringComparison.OrdinalIgnoreCase);
            bool isEdit = string.Equals(className, "EDIT", StringComparison.OrdinalIgnoreCase);
            bool isGroupBox = isButton && (style & BsTypeMask) == BsGroupBox;
            bool isTransparent = (exStyle & WsExTransparent) != 0;

            if (isGroupBox || isTransparent)
            {
                child = nextSibling;
                continue;
            }

            if (!isEdit && !isButton)
            {
                // 上层非 EDIT/BUTTON 且非透明控件已遮挡该屏幕坐标，严禁穿透点击下层兄弟控件。
                return (true, null);
            }

            int childPid = GetWindowProcessId(childHwnd);
            if (rootPid > 0 && childPid != rootPid)
            {
                return (true, null);
            }

            bool isPasswordStyle = isEdit && SecurityPrimitives.HasPasswordWindowStyle(style);
            string text = isPasswordStyle ? string.Empty : GetWindowText(childHwnd);

            var info = new Win32ChildControlInfo(
                Hwnd: childHwnd,
                ProcessId: childPid,
                ClassName: className,
                Text: text,
                Bounds: childBounds,
                IsEnabled: childEnabled,
                IsVisible: true,
                IsPasswordStyle: isPasswordStyle);
            return (true, info);
        }

        return (false, null);
    }

    private static bool IsSingleWindowEnabled(HWND handle, uint? preloadedStyle = null)
    {
        if (!PInvoke.IsWindowEnabled(handle))
        {
            return false;
        }

        uint style = preloadedStyle ?? unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        return (style & WsDisabled) == 0;
    }

    private static bool IsWindowAndAncestorsEnabled(HWND handle)
    {
        HWND current = handle;
        bool reachedTopLevel = false;
        for (int depth = 0; depth < 64 && !current.IsNull; depth++)
        {
            uint style = unchecked((uint)PInvoke.GetWindowLongPtr(current, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            if (!IsSingleWindowEnabled(current, style))
            {
                return false;
            }

            if ((style & WsChild) == 0)
            {
                reachedTopLevel = true;
                break;
            }

            HWND parent = PInvoke.GetAncestor(current, GET_ANCESTOR_FLAGS.GA_PARENT);
            if (parent.IsNull || parent == current)
            {
                return false;
            }

            current = parent;
        }

        return reachedTopLevel;
    }

    private static ScreenRect? TryGetClientScreenRect(HWND handle)
    {
        if (!PInvoke.GetClientRect(handle, out RECT clientRect))
        {
            return null;
        }

        var topLeft = new Point(clientRect.left, clientRect.top);
        var bottomRight = new Point(clientRect.right, clientRect.bottom);
        if (!PInvoke.ClientToScreen(handle, ref topLeft) ||
            !PInvoke.ClientToScreen(handle, ref bottomRight))
        {
            return null;
        }

        return new ScreenRect(topLeft.X, topLeft.Y, bottomRight.X, bottomRight.Y);
    }

    private static ScreenRect IntersectScreenRects(ScreenRect a, ScreenRect b)
    {
        int left = Math.Max(a.Left, b.Left);
        int top = Math.Max(a.Top, b.Top);
        int right = Math.Min(a.Right, b.Right);
        int bottom = Math.Min(a.Bottom, b.Bottom);
        return left < right && top < bottom
            ? new ScreenRect(left, top, right, bottom)
            : default;
    }

    private static bool ContainsScreenPoint(ScreenRect rect, ScreenPx pt) =>
        !rect.IsEmpty &&
        pt.X >= rect.Left &&
        pt.X < rect.Right &&
        pt.Y >= rect.Top &&
        pt.Y < rect.Bottom;

    /// <summary>读取指定子窗口的只读类名、文本、屏幕矩形、可用性与密码样式状态。</summary>
    public static bool TryGetWin32ChildInfo(long childHwnd, out Win32ChildControlInfo? info)
    {
        info = null;
        if (!IsWindowValid(childHwnd))
        {
            return false;
        }

        var handle = new HWND((nint)childHwnd);
        int pid = GetWindowProcessId(childHwnd);
        string className = GetClassName(childHwnd);
        RECT rawRect;
        ScreenRect bounds = PInvoke.GetWindowRect(handle, out rawRect)
            ? new ScreenRect(rawRect.left, rawRect.top, rawRect.right, rawRect.bottom)
            : default;
        bool isVisible = PInvoke.IsWindowVisible(handle);
        uint style = unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        bool isEnabled = IsWindowAndAncestorsEnabled(handle);
        bool isPasswordStyle = string.Equals(className, "EDIT", StringComparison.OrdinalIgnoreCase) &&
                               SecurityPrimitives.HasPasswordWindowStyle(style);
        string text = isPasswordStyle ? string.Empty : GetWindowText(childHwnd);

        info = new Win32ChildControlInfo(
            Hwnd: childHwnd,
            ProcessId: pid,
            ClassName: className,
            Text: text,
            Bounds: bounds,
            IsEnabled: isEnabled,
            IsVisible: isVisible,
            IsPasswordStyle: isPasswordStyle);
        return true;
    }

    /// <summary>在指定顶层窗口下查找首个匹配类名且可见的非空矩形子窗口（例如 Chromium 渲染视口）。</summary>
    public static Win32ChildControlInfo? FindFirstChildWindowByClass(long rootHwnd, string expectedClassName)
    {
        if (!IsWindowValid(rootHwnd) || string.IsNullOrWhiteSpace(expectedClassName))
        {
            return null;
        }

        Win32ChildControlInfo? found = null;
        int visited = 0;
        PInvoke.EnumChildWindows(new HWND((nint)rootHwnd), (child, _) =>
        {
            if (++visited > MaxOcclusionWalk)
            {
                return false;
            }

            long childHwnd = (long)(nint)child;
            if (!TryGetWin32ChildInfo(childHwnd, out Win32ChildControlInfo? info) || info is null)
            {
                return true;
            }

            if (info.IsVisible &&
                !info.Bounds.IsEmpty &&
                string.Equals(info.ClassName, expectedClassName, StringComparison.OrdinalIgnoreCase))
            {
                found = info;
                return false;
            }

            return true;
        }, 0);

        return found;
    }

    /// <summary>
    /// 只读检查顶层 Win32 窗口标题及其可见非密码子控件文本是否包含指定 <paramref name="expectedText"/>。
    /// </summary>
    public static bool ContainsVisibleWindowText(long rootHwnd, string expectedText)
    {
        if (!IsWindowValid(rootHwnd) || string.IsNullOrWhiteSpace(expectedText))
        {
            return false;
        }

        if (GetWindowText(rootHwnd).Contains(expectedText, StringComparison.Ordinal))
        {
            return true;
        }

        bool matched = false;
        int visited = 0;
        PInvoke.EnumChildWindows(new HWND((nint)rootHwnd), (child, _) =>
        {
            if (++visited > MaxOcclusionWalk)
            {
                return false;
            }

            long childHwnd = (long)(nint)child;
            if (!TryGetWin32ChildInfo(childHwnd, out Win32ChildControlInfo? info) || info is null)
            {
                return true;
            }

            if (!info.IsVisible || info.IsPasswordStyle)
            {
                return true;
            }

            if (info.Text.Contains(expectedText, StringComparison.Ordinal))
            {
                matched = true;
                return false;
            }

            return true;
        }, 0);

        return matched;
    }

    public static bool IsChildOrOwnedByWindow(long candidateHwnd, long targetRootHwnd)
    {
        if (candidateHwnd == 0 || targetRootHwnd == 0)
        {
            return false;
        }

        if (candidateHwnd == targetRootHwnd)
        {
            return true;
        }

        if (!IsWindowValid(candidateHwnd))
        {
            return false;
        }

        var handle = new HWND((nint)candidateHwnd);
        HWND root = PInvoke.GetAncestor(handle, GET_ANCESTOR_FLAGS.GA_ROOT);
        if (!root.IsNull && ((IntPtr)root).ToInt64() == targetRootHwnd)
        {
            return true;
        }

        HWND rootOwner = PInvoke.GetAncestor(handle, GET_ANCESTOR_FLAGS.GA_ROOTOWNER);
        if (!rootOwner.IsNull && ((IntPtr)rootOwner).ToInt64() == targetRootHwnd)
        {
            return true;
        }

        return false;
    }
}
