using System.Drawing;
using System.IO;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Dwm;
using Windows.Win32.Security;
using Windows.Win32.System.Diagnostics.ToolHelp;
using Windows.Win32.System.StationsAndDesktops;
using Windows.Win32.System.Threading;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Core.Identity;

/// <summary>
/// 只读 Win32/DWM 窗口身份、可视化状态、DPI、完整性级别与框架指纹解析器。
/// 不调用任何激活、聚焦、修改窗口位置/样式或合成输入的 Win32 API。
/// </summary>
public static unsafe class WindowIdentityResolver
{
    private const uint WdaMonitor = 0x00000001;
    private const uint WdaExcludeFromCapture = 0x00000011;
    private const uint ErrorBadLength = 24;
    private const int MaxOcclusionWalk = 4096;
    private const int MaxChildWalk = 256;

    private static readonly HashSet<string> KnownWin32Classes = new(StringComparer.OrdinalIgnoreCase)
    {
        "#32770",
        "Notepad",
        "Button",
        "Edit",
        "Static",
        "ListBox",
        "ComboBox",
        "ConsoleWindowClass",
        "CASCADIA_HOSTING_WINDOW_CLASS",
        "CabinetWClass",
        "ExploreWClass",
        "RichEditD2DPT",
        "Scintilla"
    };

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

    public static WindowIdentity? ResolveIdentity(long hwnd, int hostEpoch, long generation)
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
        long processStartTimeUtcTicks = GetProcessStartTimeUtcTicks((int)pid);
        string className = GetClassName(hwnd);

        int contentPid = 0;
        long contentHwnd = 0;
        if (string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal))
        {
            (contentPid, contentHwnd) = ResolveUwpContent(hwnd, (int)pid);
        }

        return new WindowIdentity(
            SessionId: sessionId,
            DesktopName: desktopName,
            Pid: (int)pid,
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

    public static IntegrityLevel GetIntegrityLevel(int pid)
    {
        if (pid <= 0)
        {
            return IntegrityLevel.Unknown;
        }

        long startTicks = GetProcessStartTimeUtcTicks(pid);
        if (startTicks > 0 && ProcessMetadataCache.TryGetIntegrityLevel(pid, startTicks, out IntegrityLevel cachedIntegrity))
        {
            return cachedIntegrity;
        }

        using var hProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProcess.IsInvalid)
        {
            return IntegrityLevel.Unknown;
        }

        if (!PInvoke.OpenProcessToken(hProcess, TOKEN_ACCESS_MASK.TOKEN_QUERY, out var hToken))
        {
            return IntegrityLevel.Unknown;
        }

        using (hToken)
        {
            PInvoke.GetTokenInformation(hToken, TOKEN_INFORMATION_CLASS.TokenIntegrityLevel, null, 0, out uint needed);
            if (needed == 0 || needed > 4096)
            {
                return IntegrityLevel.Unknown;
            }

            byte[] buffer = new byte[needed];
            fixed (byte* pBuffer = buffer)
            {
                if (!PInvoke.GetTokenInformation(
                        hToken,
                        TOKEN_INFORMATION_CLASS.TokenIntegrityLevel,
                        pBuffer,
                        needed,
                        out _))
                {
                    return IntegrityLevel.Unknown;
                }

                var label = (TOKEN_MANDATORY_LABEL*)pBuffer;
                byte* subAuthorityCountPtr = PInvoke.GetSidSubAuthorityCount(label->Label.Sid);
                if (subAuthorityCountPtr == null || *subAuthorityCountPtr == 0)
                {
                    return IntegrityLevel.Unknown;
                }

                uint* ridPtr = PInvoke.GetSidSubAuthority(label->Label.Sid, (uint)(*subAuthorityCountPtr - 1));
                IntegrityLevel resolved = ridPtr == null ? IntegrityLevel.Unknown : MapIntegrityRid(*ridPtr);
                if (startTicks > 0 && resolved != IntegrityLevel.Unknown)
                {
                    ProcessMetadataCache.StoreIntegrityLevel(pid, startTicks, resolved);
                }

                return resolved;
            }
        }
    }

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

    public static WindowFramework DetectFramework(long hwnd, int pid, string className)
    {
        string resolvedClass = className ?? string.Empty;
        bool validHwnd = IsWindowValid(hwnd);

        if (string.IsNullOrEmpty(resolvedClass) && validHwnd)
        {
            resolvedClass = GetClassName(hwnd);
        }

        int effectivePid = pid;
        if (effectivePid <= 0 && validHwnd)
        {
            uint rawPid = 0;
            PInvoke.GetWindowThreadProcessId(new HWND((nint)hwnd), &rawPid);
            effectivePid = (int)rawPid;
        }

        if (string.Equals(resolvedClass, "ApplicationFrameWindow", StringComparison.Ordinal) &&
            validHwnd &&
            effectivePid > 0)
        {
            var (contentPid, _) = ResolveUwpContent(hwnd, effectivePid);
            if (contentPid > 0)
            {
                effectivePid = contentPid;
            }
        }

        HashSet<string> childClasses = validHwnd
            ? CollectChildClassNames(hwnd)
            : new HashSet<string>(StringComparer.Ordinal);

        string? exePath = effectivePid > 0 ? GetProcessImagePath(effectivePid) : null;
        var (modules, modulesEnumerated) = effectivePid > 0
            ? EnumerateProcessModules(effectivePid)
            : (new HashSet<string>(StringComparer.OrdinalIgnoreCase), false);

        return ClassifyFramework(resolvedClass, exePath, modules, childClasses, modulesEnumerated);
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

    public static string? GetProcessImagePath(int pid)
    {
        if (pid <= 0)
        {
            return null;
        }

        long startTicks = GetProcessStartTimeUtcTicks(pid);
        if (startTicks > 0 && ProcessMetadataCache.TryGetExePath(pid, startTicks, out string? cachedPath))
        {
            return cachedPath;
        }

        using var hProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProcess.IsInvalid)
        {
            return null;
        }

        Span<char> buffer = stackalloc char[1024];
        uint size = (uint)buffer.Length;
        string? resolved = PInvoke.QueryFullProcessImageName(hProcess, 0, buffer, ref size) && size > 0
            ? new string(buffer[..(int)size])
            : null;

        if (startTicks > 0 && !string.IsNullOrEmpty(resolved))
        {
            ProcessMetadataCache.StoreExePath(pid, startTicks, resolved);
        }

        return resolved;
    }

    internal static IntegrityLevel MapIntegrityRid(uint rid) => rid switch
    {
        < 0x1000 => IntegrityLevel.Untrusted,
        < 0x2000 => IntegrityLevel.Low,
        < 0x2100 => IntegrityLevel.Medium,
        < 0x3000 => IntegrityLevel.MediumPlus,
        < 0x4000 => IntegrityLevel.High,
        < 0x5000 => IntegrityLevel.System,
        _ => IntegrityLevel.Protected
    };

    internal static WindowFramework ClassifyFramework(
        string className,
        string? exePath,
        IReadOnlySet<string> moduleNames,
        IReadOnlySet<string> childClassNames,
        bool modulesEnumerated)
    {
        if (string.Equals(className, "WinUIDesktopWin32WindowClass", StringComparison.Ordinal) ||
            childClassNames.Contains("Microsoft.UI.Content.DesktopChildSiteBridge") ||
            moduleNames.Contains("microsoft.ui.xaml.dll"))
        {
            return WindowFramework.WinUi3;
        }

        if (string.Equals(className, "ApplicationFrameWindow", StringComparison.Ordinal) ||
            string.Equals(className, "Windows.UI.Core.CoreWindow", StringComparison.Ordinal) ||
            childClassNames.Contains("Windows.UI.Core.CoreWindow") ||
            moduleNames.Contains("windows.ui.xaml.dll"))
        {
            return WindowFramework.Uwp;
        }

        if (className.StartsWith("HwndWrapper[", StringComparison.Ordinal) ||
            moduleNames.Contains("presentationcore.dll") ||
            moduleNames.Contains("presentationframework.dll") ||
            moduleNames.Contains("wpfgfx_cor3.dll") ||
            moduleNames.Contains("wpfgfx_v0400.dll"))
        {
            return WindowFramework.Wpf;
        }

        if (className.StartsWith("WindowsForms10.", StringComparison.Ordinal) ||
            moduleNames.Contains("system.windows.forms.dll") ||
            moduleNames.Contains("system.windows.forms.ni.dll"))
        {
            return WindowFramework.WinForms;
        }

        string exeName = string.IsNullOrEmpty(exePath)
            ? string.Empty
            : Path.GetFileName(exePath);

        bool hasWebView2Marker =
            className.Contains("WebView2", StringComparison.OrdinalIgnoreCase) ||
            moduleNames.Contains("webview2loader.dll") ||
            moduleNames.Contains("embeddedbrowserwebview.dll") ||
            string.Equals(exeName, "msedgewebview2.exe", StringComparison.OrdinalIgnoreCase);

        if (hasWebView2Marker)
        {
            return WindowFramework.WebView2;
        }

        bool hasChromiumSurface =
            className.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal) ||
            childClassNames.Any(c => c.StartsWith("Chrome_WidgetWin_", StringComparison.Ordinal)) ||
            moduleNames.Contains("libcef.dll") ||
            moduleNames.Contains("chrome.dll") ||
            moduleNames.Contains("msedge.dll");

        if (hasChromiumSurface)
        {
            if (IsElectronProcess(exePath, exeName, moduleNames))
            {
                return WindowFramework.Electron;
            }

            if (IsEmbeddedCefProcess(exeName, moduleNames, modulesEnumerated))
            {
                return WindowFramework.Cef;
            }

            return WindowFramework.Chromium;
        }

        if (KnownWin32Classes.Contains(className) ||
            (modulesEnumerated && !string.IsNullOrEmpty(className) &&
             (moduleNames.Contains("user32.dll") || moduleNames.Contains("comctl32.dll"))))
        {
            return WindowFramework.Win32Raw;
        }

        return WindowFramework.Unknown;
    }

    private static bool IsElectronProcess(string? exePath, string exeName, IReadOnlySet<string> moduleNames)
    {
        if (string.Equals(exeName, "electron.exe", StringComparison.OrdinalIgnoreCase) ||
            moduleNames.Contains("electron.exe") ||
            moduleNames.Contains("node.dll"))
        {
            return true;
        }

        if (!string.IsNullOrEmpty(exePath))
        {
            string? dir = Path.GetDirectoryName(exePath);
            if (!string.IsNullOrEmpty(dir))
            {
                string resourcesDir = Path.Combine(dir, "resources");
                if (File.Exists(Path.Combine(resourcesDir, "app.asar")) ||
                    File.Exists(Path.Combine(resourcesDir, "default_app.asar")))
                {
                    return true;
                }
            }
        }

        return false;
    }

    private static bool IsEmbeddedCefProcess(
        string exeName,
        IReadOnlySet<string> moduleNames,
        bool modulesEnumerated)
    {
        // A-11 fail-closed：模块枚举失败或未加载明确 CEF 库时一律回落为 Chromium，绝不仅凭子窗类名放行未列名浏览器。
        if (!modulesEnumerated)
        {
            return false;
        }

        if (!string.IsNullOrEmpty(exeName) && BrowserCatalog.IsStandaloneBrowserExe(exeName))
        {
            return false;
        }

        if (moduleNames.Contains("chrome.dll") || moduleNames.Contains("msedge.dll"))
        {
            return false;
        }

        return moduleNames.Contains("libcef.dll") || moduleNames.Contains("qcefview.dll");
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
            PInvoke.IsIconic(candidate) ||
            IsDwmCloaked(candidate))
        {
            return false;
        }

        uint exStyle = unchecked((uint)PInvoke.GetWindowLongPtr(candidate, WINDOW_LONG_PTR_INDEX.GWL_EXSTYLE));
        const uint layered = (uint)WINDOW_EX_STYLE.WS_EX_LAYERED;
        const uint transparent = (uint)WINDOW_EX_STYLE.WS_EX_TRANSPARENT;

        if ((exStyle & (layered | transparent)) == (layered | transparent))
        {
            return false;
        }

        if ((exStyle & layered) != 0)
        {
            COLORREF key = default;
            byte alpha = 255;
            LAYERED_WINDOW_ATTRIBUTES_FLAGS flags = default;
            if (PInvoke.GetLayeredWindowAttributes(candidate, &key, &alpha, &flags) &&
                (flags & LAYERED_WINDOW_ATTRIBUTES_FLAGS.LWA_ALPHA) != 0 &&
                alpha == 0)
            {
                return false;
            }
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

    public static long GetProcessStartTimeUtcTicks(int pid)
    {
        using var hProcess = PInvoke.OpenProcess_SafeHandle(
            PROCESS_ACCESS_RIGHTS.PROCESS_QUERY_LIMITED_INFORMATION,
            false,
            (uint)pid);
        if (hProcess.IsInvalid)
        {
            return 0;
        }

        if (!PInvoke.GetProcessTimes(
                hProcess,
                out var creationTime,
                out _,
                out _,
                out _))
        {
            return 0;
        }

        long fileTime = ((long)(uint)creationTime.dwHighDateTime << 32) | (uint)creationTime.dwLowDateTime;
        return fileTime > 0 ? DateTime.FromFileTimeUtc(fileTime).Ticks : 0;
    }

    private static HashSet<string> CollectChildClassNames(long hwnd)
    {
        var classes = new HashSet<string>(StringComparer.Ordinal);
        int count = 0;
        PInvoke.EnumChildWindows(new HWND((nint)hwnd), (child, _) =>
        {
            if (++count > MaxChildWalk)
            {
                return false;
            }

            string cls = GetClassName((long)(nint)child);
            if (!string.IsNullOrEmpty(cls))
            {
                classes.Add(cls);
            }

            return true;
        }, 0);
        return classes;
    }

    private static (IReadOnlySet<string> Modules, bool Enumerated) EnumerateProcessModules(int pid)
    {
        long startTicks = GetProcessStartTimeUtcTicks(pid);
        if (startTicks > 0 && ProcessMetadataCache.TryGetModules(pid, startTicks, out IReadOnlySet<string> cachedModules))
        {
            return (cachedModules, true);
        }

        var modules = new HashSet<string>(StringComparer.OrdinalIgnoreCase);

        for (int attempt = 0; attempt < 3; attempt++)
        {
            using var snapshot = PInvoke.CreateToolhelp32Snapshot_SafeHandle(
                CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPMODULE | CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPMODULE32,
                (uint)pid);

            if (snapshot.IsInvalid)
            {
                if (Marshal.GetLastPInvokeError() == ErrorBadLength)
                {
                    continue;
                }

                return (modules, false);
            }

            var entry = new MODULEENTRY32W { dwSize = (uint)sizeof(MODULEENTRY32W) };
            if (!PInvoke.Module32FirstW(snapshot, ref entry))
            {
                return (modules, false);
            }

            do
            {
                string moduleName = entry.szModule.ToString();
                if (!string.IsNullOrEmpty(moduleName))
                {
                    modules.Add(moduleName);
                }
            }
            while (PInvoke.Module32NextW(snapshot, ref entry));

            if (startTicks > 0 && modules.Count > 0)
            {
                ProcessMetadataCache.StoreModules(pid, startTicks, modules, modulesEnumerated: true);
            }

            return (modules, true);
        }

        return (modules, false);
    }

    /// <summary>
    /// 实时核验主窗口与 UWP 内容子窗口（ContentHwnd / ContentPid）的句柄有效性与进程归属，
    /// 供 Host、Capture 与 UIA 共用，防止句柄复用或 UWP 内容子窗口热替换。
    /// </summary>
    public static bool TryValidateLiveWindowIdentity(
        WindowIdentity target,
        out PhantomWin.Contracts.Errors.ErrorCode error,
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
        out PhantomWin.Contracts.Errors.ErrorCode error,
        out string? reason)
    {
        ArgumentNullException.ThrowIfNull(target);
        ArgumentNullException.ThrowIfNull(getClassName);
        ArgumentNullException.ThrowIfNull(resolveUwpContent);

        if (target.Hwnd == 0)
        {
            error = PhantomWin.Contracts.Errors.ErrorCode.ERR_INVALID_ARGUMENT;
            reason = "目标 WindowIdentity.Hwnd 不能为 0。";
            return false;
        }

        if (!IsWindowValid(target.Hwnd))
        {
            error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
            reason = "目标窗口已关闭或无效。";
            return false;
        }

        int livePid = GetWindowProcessId(target.Hwnd);
        if (livePid <= 0 || (target.Pid > 0 && livePid != target.Pid))
        {
            error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
            reason = $"目标窗口归属 PID 不匹配 (expected={target.Pid}, actual={livePid})。";
            return false;
        }

        if (target.ProcessStartTimeUtcTicks > 0)
        {
            long liveStartTicks = GetProcessStartTimeUtcTicks(livePid);
            if (liveStartTicks != target.ProcessStartTimeUtcTicks)
            {
                error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
                reason = $"目标进程 {livePid} 启动时间不匹配（疑似句柄/PID 复用或进程无权校验）。";
                return false;
            }
        }

        if (target.ContentHwnd != 0 || target.ContentPid > 0)
        {
            if (target.ContentHwnd == 0 || !IsWindowValid(target.ContentHwnd))
            {
                error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
                reason = "目标内容子窗口已关闭或无效。";
                return false;
            }

            int liveContentHwndPid = GetWindowProcessId(target.ContentHwnd);
            if (liveContentHwndPid <= 0 || (target.ContentPid > 0 && liveContentHwndPid != target.ContentPid))
            {
                error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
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
                    error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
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
                    error = PhantomWin.Contracts.Errors.ErrorCode.ERR_STALE_WINDOW;
                    reason = $"UWP 宿主窗口已挂载新内容子窗口 (pid={liveContentPid})，需重新解析窗口身份。";
                    return false;
                }
            }
        }

        error = PhantomWin.Contracts.Errors.ErrorCode.None;
        reason = null;
        return true;
    }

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
    /// 只读枚举属于指定主进程（或可选 UWP 内容子进程）的所有有效顶层窗口 HWND 集合。
    /// </summary>
    public static HashSet<long> EnumerateProcessTopLevelHwnds(int pid, int contentPid = 0)
    {
        var hwnds = new HashSet<long>();
        if (pid <= 0 && contentPid <= 0)
        {
            return hwnds;
        }

        PInvoke.EnumWindows((h, _) =>
        {
            long rawHwnd = (long)(nint)h;
            if (!IsWindowValid(rawHwnd))
            {
                return true;
            }

            int wndPid = GetWindowProcessId(rawHwnd);
            if (wndPid > 0 && (wndPid == pid || (contentPid > 0 && wndPid == contentPid)))
            {
                hwnds.Add(rawHwnd);
            }

            return true;
        }, 0);

        return hwnds;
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
        const uint wsExLayered = 0x00080000;
        const uint wsExTransparent = 0x00000020;
        const uint bsTypeMask = 0x0000000F;
        const uint bsGroupBox = 0x00000007;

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
            if ((exStyle & (wsExLayered | wsExTransparent)) == (wsExLayered | wsExTransparent) ||
                (exStyle & wsExTransparent) != 0)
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
                              (style & bsTypeMask) == bsGroupBox;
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
        const uint wsExTransparent = 0x00000020;
        const uint bsTypeMask = 0x0000000F;
        const uint bsGroupBox = 0x00000007;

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
            bool isGroupBox = isButton && (style & bsTypeMask) == bsGroupBox;
            bool isTransparent = (exStyle & wsExTransparent) != 0;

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

        const uint wsDisabled = 0x08000000;
        uint style = preloadedStyle ?? unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        return (style & wsDisabled) == 0;
    }

    private static bool IsWindowAndAncestorsEnabled(HWND handle)
    {
        const uint wsChild = 0x40000000;
        HWND current = handle;
        bool reachedTopLevel = false;
        for (int depth = 0; depth < 64 && !current.IsNull; depth++)
        {
            uint style = unchecked((uint)PInvoke.GetWindowLongPtr(current, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
            if (!IsSingleWindowEnabled(current, style))
            {
                return false;
            }

            if ((style & wsChild) == 0)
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

        var topLeft = new System.Drawing.Point(clientRect.left, clientRect.top);
        var bottomRight = new System.Drawing.Point(clientRect.right, clientRect.bottom);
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

    private static readonly System.Threading.Lock ParentMapSync = new();
    private static Dictionary<int, int>? _cachedParentByPid;
    private static long _cachedParentSnapshotTimestamp;
    private static long _cachedParentSnapshotUtcTicks;

    public static bool IsSameOrDescendantProcess(int ancestorPid, long ancestorStartTimeUtcTicks, int candidatePid)
    {
        if (ancestorPid <= 0 || candidatePid <= 0 || ancestorStartTimeUtcTicks <= 0)
        {
            return false;
        }

        if (candidatePid == ancestorPid)
        {
            long sameStartTicks = GetProcessStartTimeUtcTicks(candidatePid);
            return sameStartTicks > 0 && sameStartTicks == ancestorStartTimeUtcTicks;
        }

        long candidateStartTicks = GetProcessStartTimeUtcTicks(candidatePid);
        if (candidateStartTicks <= 0 || candidateStartTicks < ancestorStartTimeUtcTicks)
        {
            return false;
        }

        Dictionary<int, int>? parentByPid = GetOrRefreshParentByPid(candidatePid, candidateStartTicks);
        if (parentByPid is null)
        {
            return false;
        }

        int current = candidatePid;
        long childStartTicks = candidateStartTicks;
        var visited = new HashSet<int> { current };
        for (int depth = 0; depth < 16; depth++)
        {
            if (!parentByPid.TryGetValue(current, out int parentPid) || parentPid <= 0)
            {
                return false;
            }

            long parentStartTicks = GetProcessStartTimeUtcTicks(parentPid);
            if (parentStartTicks <= 0 || parentStartTicks > childStartTicks)
            {
                return false;
            }

            if (parentPid == ancestorPid)
            {
                return parentStartTicks == ancestorStartTimeUtcTicks;
            }

            if (!visited.Add(parentPid))
            {
                return false;
            }

            current = parentPid;
            childStartTicks = parentStartTicks;
        }

        return false;
    }

    private static Dictionary<int, int>? GetOrRefreshParentByPid(int candidatePid, long candidateStartTicks)
    {
        long nowTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
        long maxAgeTicks = System.Diagnostics.Stopwatch.Frequency / 40; // 25ms TTL：在高频 WinEvent 回调下复用快照，同时按候选进程启动时间拦截 PID 复用
        lock (ParentMapSync)
        {
            if (_cachedParentByPid is not null &&
                (nowTimestamp - _cachedParentSnapshotTimestamp) <= maxAgeTicks &&
                _cachedParentSnapshotUtcTicks >= candidateStartTicks &&
                _cachedParentByPid.ContainsKey(candidatePid))
            {
                return _cachedParentByPid;
            }
        }

        long capturedUtcTicks = DateTime.UtcNow.Ticks;
        var fresh = new Dictionary<int, int>();
        using var snapshot = PInvoke.CreateToolhelp32Snapshot_SafeHandle(
            CREATE_TOOLHELP_SNAPSHOT_FLAGS.TH32CS_SNAPPROCESS,
            0);
        if (snapshot.IsInvalid)
        {
            return null;
        }

        var entry = new PROCESSENTRY32W { dwSize = (uint)Marshal.SizeOf<PROCESSENTRY32W>() };
        if (PInvoke.Process32FirstW(snapshot, ref entry))
        {
            do
            {
                int pid = checked((int)entry.th32ProcessID);
                int parentPid = checked((int)entry.th32ParentProcessID);
                fresh[pid] = parentPid;
            }
            while (PInvoke.Process32NextW(snapshot, ref entry));
        }

        lock (ParentMapSync)
        {
            _cachedParentByPid = fresh;
            _cachedParentSnapshotTimestamp = System.Diagnostics.Stopwatch.GetTimestamp();
            _cachedParentSnapshotUtcTicks = capturedUtcTicks;
            return fresh;
        }
    }
}
