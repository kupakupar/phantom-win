using PhantomWin.Contracts.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.UI.HiDpi;

namespace PhantomWin.Core.Identity;

/// <summary>窗口所在显示器的物理 DPI、系统 DPI 及目标窗口的 DPI 感知模式。</summary>
public readonly record struct DpiInfo(int MonitorDpi, int SystemDpi, DpiAwarenessKind Awareness);

/// <summary>只读 Win32 DPI 与感知模式查询辅助类。</summary>
public static class DpiHelpers
{
    private const int DefaultDpi = 96;
    private static readonly DPI_AWARENESS_CONTEXT PerMonitorAwareV2Context = (DPI_AWARENESS_CONTEXT)(nint)(-4);

    public static DpiInfo GetDpiInfo(long hwnd) =>
        new(GetMonitorDpi(hwnd), GetSystemDpi(), GetWindowDpiAwareness(hwnd));

    public static int GetSystemDpi()
    {
        uint dpi = PInvoke.GetDpiForSystem();
        return dpi > 0 ? (int)dpi : DefaultDpi;
    }

    public static int GetMonitorDpi(long hwnd)
    {
        var handle = new HWND((nint)hwnd);
        if (!handle.IsNull && PInvoke.IsWindow(handle))
        {
            var hMonitor = PInvoke.MonitorFromWindow(handle, MONITOR_FROM_FLAGS.MONITOR_DEFAULTTOPRIMARY);
            if (!hMonitor.IsNull &&
                PInvoke.GetDpiForMonitor(hMonitor, MONITOR_DPI_TYPE.MDT_EFFECTIVE_DPI, out uint dpiX, out _).Succeeded &&
                dpiX > 0)
            {
                return (int)dpiX;
            }

            uint windowDpi = PInvoke.GetDpiForWindow(handle);
            if (windowDpi > 0)
            {
                return (int)windowDpi;
            }
        }

        return GetSystemDpi();
    }

    public static DpiAwarenessKind GetWindowDpiAwareness(long hwnd)
    {
        var handle = new HWND((nint)hwnd);
        if (handle.IsNull || !PInvoke.IsWindow(handle))
        {
            return DpiAwarenessKind.Unaware;
        }

        DPI_AWARENESS_CONTEXT context = PInvoke.GetWindowDpiAwarenessContext(handle);
        if ((nint)context == 0)
        {
            return DpiAwarenessKind.Unaware;
        }

        bool isV2 = PInvoke.AreDpiAwarenessContextsEqual(context, PerMonitorAwareV2Context);
        DPI_AWARENESS awareness = PInvoke.GetAwarenessFromDpiAwarenessContext(context);
        return ClassifyDpiAwareness(awareness, isV2);
    }

    internal static DpiAwarenessKind ClassifyDpiAwareness(DPI_AWARENESS awareness, bool isPerMonitorV2)
    {
        if (isPerMonitorV2)
        {
            return DpiAwarenessKind.PerMonitorV2;
        }

        return awareness switch
        {
            DPI_AWARENESS.DPI_AWARENESS_PER_MONITOR_AWARE => DpiAwarenessKind.PerMonitorV1,
            DPI_AWARENESS.DPI_AWARENESS_SYSTEM_AWARE => DpiAwarenessKind.SystemAware,
            _ => DpiAwarenessKind.Unaware
        };
    }
}
