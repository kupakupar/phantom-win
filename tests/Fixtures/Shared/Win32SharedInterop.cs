using System;
using System.Runtime.InteropServices;

namespace Fixture.Shared;

internal static class Win32SharedInterop
{
    public const int WmGetObject = 0x003D;
    public const int WmActivate = 0x0006;
    public const int WmKillFocus = 0x0008;
    public const int WaInactive = 0;

    public const int SmXVirtualScreen = 76;
    public const int SmCxVirtualScreen = 78;

    public const uint SwpNoZOrder = 0x0004;
    public const uint SwpNoActivate = 0x0010;
    public const uint SwpShowWindow = 0x0040;
    public const uint WdaExcludeFromCapture = 0x00000011;

    public static readonly nint HwndTopMost = -1;

    private static readonly nint DpiAwarenessContextUnaware = -1;
    private static readonly nint DpiAwarenessContextSystemAware = -2;
    private static readonly nint DpiAwarenessContextPerMonitorAwareV2 = -4;

    [StructLayout(LayoutKind.Sequential)]
    public struct RECT
    {
        public int Left;
        public int Top;
        public int Right;
        public int Bottom;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct POINT
    {
        public int X;
        public int Y;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool SetProcessDpiAwarenessContext(nint value);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool GetWindowRect(nint hWnd, out RECT lpRect);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool ClientToScreen(nint hWnd, ref POINT lpPoint);

    [DllImport("user32.dll")]
    private static extern uint GetDpiForWindow(nint hwnd);

    [DllImport("user32.dll")]
    public static extern int GetSystemMetrics(int nIndex);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowDisplayAffinity(nint hWnd, uint dwAffinity);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetForegroundWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool IsIconic(nint hWnd);

    [DllImport("user32.dll")]
    public static extern uint GetWindowThreadProcessId(nint hWnd, out uint lpdwProcessId);

    [DllImport("kernel32.dll")]
    private static extern uint GetCurrentThreadId();

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool AttachThreadInput(uint idAttach, uint idAttachTo, [MarshalAs(UnmanagedType.Bool)] bool fAttach);

    [DllImport("user32.dll")]
    private static extern nint SetFocus(nint hWnd);

    [DllImport("user32.dll")]
    private static extern nint SetActiveWindow(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    private static extern bool BringWindowToTop(nint hWnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool ShowWindow(nint hWnd, int nCmdShow);

    public static void ApplyProcessDpiMode(FixtureDpiMode mode)
    {
        nint ctx = mode switch
        {
            FixtureDpiMode.Unaware => DpiAwarenessContextUnaware,
            FixtureDpiMode.System => DpiAwarenessContextSystemAware,
            _ => DpiAwarenessContextPerMonitorAwareV2
        };

        _ = SetProcessDpiAwarenessContext(ctx);
    }

    public static ReadyPayload BuildReadyPayload(
        nint hwnd,
        string title,
        FixtureOptions options,
        ReadySize? clientSize = null,
        IReadOnlyList<CanvasTargetMarker>? markers = null,
        IReadOnlyList<CanvasExpectedText>? expectedTexts = null)
    {
        GetWindowRect(hwnd, out RECT rect);
        POINT pt = default;
        ClientToScreen(hwnd, ref pt);
        int dpi = checked((int)GetDpiForWindow(hwnd));
        if (dpi <= 0)
        {
            dpi = 96;
        }

        return new ReadyPayload(
            Environment.ProcessId,
            hwnd.ToInt64(),
            title,
            new ReadyBounds(rect.Left, rect.Top, rect.Right, rect.Bottom),
            new ReadyPoint(pt.X, pt.Y),
            dpi,
            options.Behavior.RawValue,
            clientSize,
            markers,
            expectedTexts);
    }

    public static void ForceForeground(nint targetHwnd)
    {
        if (targetHwnd == 0 || !IsWindow(targetHwnd))
        {
            return;
        }

        if (SetForegroundWindow(targetHwnd))
        {
            BringWindowToTop(targetHwnd);
            SetActiveWindow(targetHwnd);
            return;
        }

        nint fg = GetForegroundWindow();
        uint fgThread = fg != 0 ? GetWindowThreadProcessId(fg, out _) : 0;
        uint curThread = GetCurrentThreadId();
        bool attached = false;

        if (fgThread != 0 && fgThread != curThread)
        {
            attached = AttachThreadInput(curThread, fgThread, true);
        }

        try
        {
            BringWindowToTop(targetHwnd);
            SetForegroundWindow(targetHwnd);
            SetActiveWindow(targetHwnd);
            SetFocus(targetHwnd);
        }
        finally
        {
            if (attached)
            {
                AttachThreadInput(curThread, fgThread, false);
            }
        }
    }
}
