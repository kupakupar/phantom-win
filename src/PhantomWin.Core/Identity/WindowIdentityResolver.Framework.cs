using System.IO;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Diagnostics.ToolHelp;

namespace PhantomWin.Core.Identity;

public static unsafe partial class WindowIdentityResolver
{
    private const uint ErrorBadLength = 24;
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
}
