using System.Diagnostics;
using System.IO;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Core.Identity;

/// <summary>
/// 单次枚举或实时探测得到的窗口完整元数据快照。
/// </summary>
public sealed record EnumeratedWindow(
    WindowIdentity Identity,
    string ExeName,
    string ExePath,
    string? ExeVersion,
    string Title,
    string ClassName,
    WindowFramework Framework,
    IntegrityLevel Integrity,
    ScreenRect ExtendedFrameBounds,
    int MonitorDpi,
    DpiAwarenessKind Awareness,
    WindowVisualState State,
    bool CaptureProtected,
    bool IsManagedBrowser = false);

/// <summary>
/// 面向 M1 Host 的只读顶层窗口枚举与 UWP 内容穿透解析辅助类。
/// 过滤空/无标题且不可交互的幽灵工具窗口，保留最小化、遮挡、离屏 UI 窗口与全部 Fixture.*.exe 窗口。
/// </summary>
public static unsafe class WindowEnumerator
{
    private const uint WsDisabled = 0x08000000;
    private const uint WsChild = 0x40000000;

    private static readonly HashSet<string> ShellGhostClasses = new(StringComparer.Ordinal)
    {
        "Progman",
        "WorkerW",
        "Shell_TrayWnd",
        "Shell_SecondaryTrayWnd",
        "NotifyIconOverflowWindow",
        "TopLevelWindowForOverflowXamlIsland",
        "DummyDWMListenerWindow",
        "EdgeUiInputTopWndClass",
        "EdgeUiInputWndClass",
        "Windows.UI.Core.CoreWindow",
        "UAC_InputIndicatorOverlayWnd",
        "MSCTFIME UI",
        "CiceroUIWndFrame"
    };

    /// <summary>获取当前进程所属 Windows 会话 ID。</summary>
    public static int GetCurrentSessionId()
    {
        return PInvoke.ProcessIdToSessionId((uint)Environment.ProcessId, out uint sessionId)
            ? (int)sessionId
            : Process.GetCurrentProcess().SessionId;
    }

    /// <summary>获取当前线程所属的桌面名称（通常为 Default）。</summary>
    public static string GetCurrentDesktopName()
    {
        uint tid = PInvoke.GetCurrentThreadId();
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

    /// <summary>
    /// 枚举当前桌面可见或受托管 UI 窗口（含最小化、遮挡和离屏窗口以及全部 Fixture.*.exe 窗口），
    /// 自动穿透 UWP ApplicationFrameWindow 解析真实子内容进程信息。
    /// </summary>
    public static IReadOnlyList<EnumeratedWindow> EnumerateVisibleOrManagedWindows(
        int hostEpoch = 1,
        Func<long, long>? generationProvider = null,
        Func<long, int, bool>? isManagedBrowserPredicate = null) =>
        EnumerateVisibleOrManagedWindows(
            hostEpoch,
            generationProvider,
            isManagedBrowserPredicate,
            earlyProcessFilter: null);

    /// <summary>
    /// 枚举当前桌面可见或受托管 UI 窗口，并允许在执行耗时跨进程框架/版本/遮挡探测前通过 <paramref name="earlyProcessFilter"/> 前置剪枝。
    /// </summary>
    public static IReadOnlyList<EnumeratedWindow> EnumerateVisibleOrManagedWindows(
        int hostEpoch,
        Func<long, long>? generationProvider,
        Func<long, int, bool>? isManagedBrowserPredicate,
        Func<string, string, long, int, bool>? earlyProcessFilter)
    {
        IReadOnlyList<long> topLevelHandles = WindowIdentityResolver.EnumerateTopLevelWindows();
        var results = new List<EnumeratedWindow>(topLevelHandles.Count);

        foreach (long hwnd in topLevelHandles)
        {
            long generation = generationProvider is not null ? generationProvider(hwnd) : 1L;
            EnumeratedWindow? snapshot = TryBuildSnapshot(
                hwnd,
                hostEpoch,
                generation,
                applyGhostFilter: true,
                isManagedBrowserPredicate,
                earlyProcessFilter);
            if (snapshot is not null)
            {
                results.Add(snapshot);
            }
        }

        return results;
    }

    /// <summary>
    /// 按指定 HWND 与代数实时构建单个窗口快照（不应用枚举列表幽灵过滤，仅检查窗口有效性）。
    /// </summary>
    public static EnumeratedWindow? InspectWindow(
        long hwnd,
        int hostEpoch = 1,
        long generation = 1,
        Func<long, int, bool>? isManagedBrowserPredicate = null)
    {
        return TryBuildSnapshot(
            hwnd,
            hostEpoch,
            generation,
            applyGhostFilter: false,
            isManagedBrowserPredicate,
            earlyProcessFilter: null);
    }

    private static EnumeratedWindow? TryBuildSnapshot(
        long hwnd,
        int hostEpoch,
        long generation,
        bool applyGhostFilter,
        Func<long, int, bool>? isManagedBrowserPredicate,
        Func<string, string, long, int, bool>? earlyProcessFilter)
    {
        if (!WindowIdentityResolver.IsWindowValid(hwnd))
        {
            return null;
        }

        var handle = new HWND((nint)hwnd);
        uint style = unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        if ((style & WsChild) != 0)
        {
            return null;
        }

        bool isVisible = PInvoke.IsWindowVisible(handle);
        bool isIconic = PInvoke.IsIconic(handle);
        if (applyGhostFilter && !isVisible && !isIconic)
        {
            return null;
        }

        uint exStyle = unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE));
        bool isClickThrough = IsClickThroughOverlay(exStyle);
        if (applyGhostFilter && isClickThrough)
        {
            return null;
        }

        string className = WindowIdentityResolver.GetClassName(hwnd);
        string title = WindowIdentityResolver.GetWindowText(hwnd);
        ScreenRect bounds = WindowIdentityResolver.GetExtendedFrameBounds(hwnd);

        WindowIdentity? identity = WindowIdentityResolver.ResolveIdentity(hwnd, hostEpoch, generation);
        if (identity is null)
        {
            return null;
        }

        string hostExePath = WindowIdentityResolver.GetProcessImagePath(identity.Pid) ?? string.Empty;
        string hostExeName = string.IsNullOrEmpty(hostExePath) ? string.Empty : Path.GetFileName(hostExePath);

        if (identity.ContentPid == 0 && IsApplicationFrameHost(className, hostExeName))
        {
            (int contentPid, long contentHwnd) = WindowIdentityResolver.ResolveUwpContent(hwnd, identity.Pid);
            if (contentPid > 0)
            {
                identity = identity with { ContentPid = contentPid, ContentHwnd = contentHwnd };
            }
        }

        int effectivePid = identity.ContentPid > 0 ? identity.ContentPid : identity.Pid;
        string effectiveExePath;
        string exeName;
        if (identity.ContentPid > 0)
        {
            // UWP ContentPid 穿透失败时严禁回退为 ApplicationFrameHost，确保 fail-closed 拒绝未知内容。
            effectiveExePath = WindowIdentityResolver.GetProcessImagePath(identity.ContentPid) ?? string.Empty;
            exeName = string.IsNullOrEmpty(effectiveExePath)
                ? string.Empty
                : Path.GetFileName(effectiveExePath);
        }
        else
        {
            effectiveExePath = hostExePath;
            exeName = string.IsNullOrEmpty(effectiveExePath)
                ? hostExeName
                : Path.GetFileName(effectiveExePath);
        }

        if (earlyProcessFilter is not null && !earlyProcessFilter(effectiveExePath, exeName, hwnd, effectivePid))
        {
            return null;
        }

        long effectiveStartTicks = effectivePid == identity.Pid
            ? identity.ProcessStartTimeUtcTicks
            : WindowIdentityResolver.GetProcessStartTimeUtcTicks(effectivePid);
        string? exeVersion = TryGetExeVersion(effectiveExePath, effectivePid, effectiveStartTicks);

        bool isFixture = IsFixtureExe(exeName) || IsFixtureExe(hostExeName);

        if (applyGhostFilter)
        {
            if (ShellGhostClasses.Contains(className))
            {
                return null;
            }

            if (isFixture)
            {
                // 保留全部 Fixture.*.exe 测试主窗（含最小化、遮挡、离屏甚至无标题测试窗口），仅跳过 0x0 且非最小化的内部辅助窗口或系统无标题悬浮工具窗。
                bool isUntitledOverlay = string.IsNullOrWhiteSpace(title) &&
                                         (IsToolWindow(exStyle) ||
                                          ((exStyle & (uint)WINDOW_EX_STYLE.WS_EX_NOACTIVATE) != 0 &&
                                           (exStyle & (uint)WINDOW_EX_STYLE.WS_EX_APPWINDOW) == 0));
                if (isUntitledOverlay || (!isIconic && bounds.IsEmpty && string.IsNullOrWhiteSpace(title)))
                {
                    return null;
                }
            }
            else if (IsEarlyGhostWindow(handle, style, exStyle, isIconic, bounds, title, className))
            {
                return null;
            }
        }

        WindowVisualState state = WindowIdentityResolver.GetVisualState(hwnd);

        if (applyGhostFilter && !isFixture && state == WindowVisualState.Cloaked)
        {
            bool isToolWindow = IsToolWindow(exStyle);
            bool isEmptyAppFrame = IsApplicationFrameHost(className, hostExeName) && identity.ContentPid == 0;
            if (isToolWindow || string.IsNullOrWhiteSpace(title) || isEmptyAppFrame)
            {
                return null;
            }
        }

        WindowFramework framework = ResolveFrameworkWithUwpContent(hwnd, identity, effectivePid, className);

        if (applyGhostFilter && !isFixture && string.IsNullOrWhiteSpace(title) && framework == WindowFramework.Unknown)
        {
            return null;
        }

        DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(hwnd);
        IntegrityLevel integrity = WindowIdentityResolver.GetIntegrityLevel(effectivePid);

        bool captureProtected = WindowIdentityResolver.IsCaptureProtected(hwnd);
        bool isManagedBrowser = isManagedBrowserPredicate is not null && isManagedBrowserPredicate(hwnd, effectivePid);

        return new EnumeratedWindow(
            Identity: identity,
            ExeName: exeName,
            ExePath: effectiveExePath,
            ExeVersion: exeVersion,
            Title: title,
            ClassName: className,
            Framework: framework,
            Integrity: integrity,
            ExtendedFrameBounds: bounds,
            MonitorDpi: dpiInfo.MonitorDpi,
            Awareness: dpiInfo.Awareness,
            State: state,
            CaptureProtected: captureProtected,
            IsManagedBrowser: isManagedBrowser);
    }

    private static WindowFramework ResolveFrameworkWithUwpContent(
        long hwnd,
        WindowIdentity identity,
        int effectivePid,
        string className)
    {
        WindowFramework framework = WindowIdentityResolver.DetectFramework(hwnd, effectivePid, className);
        if (framework != WindowFramework.Unknown)
        {
            return framework;
        }

        if (identity.ContentPid > 0 && identity.ContentHwnd != 0)
        {
            string contentClass = WindowIdentityResolver.GetClassName(identity.ContentHwnd);
            WindowFramework contentFramework = WindowIdentityResolver.DetectFramework(
                identity.ContentHwnd,
                identity.ContentPid,
                contentClass);
            if (contentFramework != WindowFramework.Unknown)
            {
                return contentFramework;
            }
        }

        return string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal)
            ? WindowFramework.Uwp
            : WindowFramework.Unknown;
    }

    private static bool IsEarlyGhostWindow(
        HWND handle,
        uint style,
        uint exStyle,
        bool isIconic,
        ScreenRect bounds,
        string title,
        string className)
    {
        if (!isIconic && bounds.IsEmpty)
        {
            return true;
        }

        if (!string.IsNullOrWhiteSpace(title))
        {
            return false;
        }

        if (ShellGhostClasses.Contains(className))
        {
            return true;
        }

        bool isToolWindow = IsToolWindow(exStyle);
        bool isNoActivate = (exStyle & (uint)WINDOW_EX_STYLE.WS_EX_NOACTIVATE) != 0 &&
                            (exStyle & (uint)WINDOW_EX_STYLE.WS_EX_APPWINDOW) == 0;
        bool isDisabled = (style & WsDisabled) != 0;
        bool hasOwner = !PInvoke.GetWindow(handle, GET_WINDOW_CMD.GW_OWNER).IsNull &&
                        (exStyle & (uint)WINDOW_EX_STYLE.WS_EX_APPWINDOW) == 0;

        return isToolWindow || isNoActivate || isDisabled || hasOwner;
    }

    private static bool IsToolWindow(uint exStyle) =>
        (exStyle & (uint)WINDOW_EX_STYLE.WS_EX_TOOLWINDOW) != 0 &&
        (exStyle & (uint)WINDOW_EX_STYLE.WS_EX_APPWINDOW) == 0;

    private static bool IsClickThroughOverlay(uint exStyle)
    {
        const uint layered = (uint)WINDOW_EX_STYLE.WS_EX_LAYERED;
        const uint transparent = (uint)WINDOW_EX_STYLE.WS_EX_TRANSPARENT;
        return (exStyle & (layered | transparent)) == (layered | transparent);
    }

    private static bool IsApplicationFrameHost(string className, string hostExeName) =>
        string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal) ||
        string.Equals(hostExeName, "ApplicationFrameHost.exe", StringComparison.OrdinalIgnoreCase);

    private static bool IsFixtureExe(string exeName) =>
        !string.IsNullOrEmpty(exeName) &&
        exeName.StartsWith("Fixture.", StringComparison.OrdinalIgnoreCase);

    private static string? TryGetExeVersion(string? exePath, int pid, long startTicks)
    {
        if (string.IsNullOrWhiteSpace(exePath))
        {
            return null;
        }

        if (pid > 0 &&
            startTicks > 0 &&
            ProcessMetadataCache.TryGetExeVersion(pid, startTicks, exePath, out string? cachedVersion))
        {
            return cachedVersion;
        }

        if (!File.Exists(exePath))
        {
            return null;
        }

        try
        {
            var info = FileVersionInfo.GetVersionInfo(exePath);
            string? resolved = !string.IsNullOrWhiteSpace(info.FileVersion)
                ? info.FileVersion
                : (string.IsNullOrWhiteSpace(info.ProductVersion) ? null : info.ProductVersion);

            if (pid > 0 && startTicks > 0 && !string.IsNullOrWhiteSpace(resolved))
            {
                ProcessMetadataCache.StoreExeVersion(pid, startTicks, exePath, resolved);
            }

            return resolved;
        }
        catch
        {
            return null;
        }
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
