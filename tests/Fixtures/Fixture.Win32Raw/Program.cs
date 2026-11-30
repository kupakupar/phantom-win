using System;
using System.Collections.Concurrent;
using System.Drawing;
using System.Runtime.InteropServices;
using System.Threading;
using Fixture.Shared;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;
using Windows.Win32.System.Memory;
using Windows.Win32.UI.Controls;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Fixture.Win32Raw;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        FixtureOptions options = FixtureOptions.Parse(args, "Fixture.Win32Raw");
        ApplyProcessDpiMode(options.DpiMode);

        INITCOMMONCONTROLSEX icc = new()
        {
            dwSize = (uint)Marshal.SizeOf<INITCOMMONCONTROLSEX>(),
            dwICC = INITCOMMONCONTROLSEX_ICC.ICC_STANDARD_CLASSES | INITCOMMONCONTROLSEX_ICC.ICC_WIN95_CLASSES
        };
        _ = PInvoke.InitCommonControlsEx(icc);

        EventLogWriter eventLogger = new(options.EventsFile);
        using Win32RawHost host = new(options, eventLogger);
        return host.Run();
    }

    private static void ApplyProcessDpiMode(FixtureDpiMode mode)
    {
        DPI_AWARENESS_CONTEXT ctx = mode switch
        {
            FixtureDpiMode.Unaware => new DPI_AWARENESS_CONTEXT((nint)(-1)),
            FixtureDpiMode.System => new DPI_AWARENESS_CONTEXT((nint)(-2)),
            _ => new DPI_AWARENESS_CONTEXT((nint)(-4))
        };

        _ = PInvoke.SetProcessDpiAwarenessContext(ctx);
    }
}

internal sealed unsafe class Win32RawHost : IFixtureBehaviorHost, IDisposable
{
    private const uint WmDestroy = 0x0002;
    private const uint WmPaint = 0x000F;
    private const uint WmClose = 0x0010;
    private const uint WmActivate = 0x0006;
    private const uint WmKillFocus = 0x0008;
    private const uint WmSetFont = 0x0030;
    private const uint WmGetObject = 0x003D;
    private const uint WmCommand = 0x0111;
    private const uint WmTimer = 0x0113;

    private const uint WmAppReady = 0x8001;
    private const uint WmAppRunAction = 0x8002;
    private const uint WmAppShutdown = 0x8003;

    private const int WaInactive = 0;

    private const int IdBtnSubmit = 1001;
    private const int IdEditInput = 1002;
    private const int IdChkOption = 1003;
    private const int IdCmbOptions = 1004;
    private const int IdLstItems = 1005;
    private const int IdBtnDelete = 1006;
    private const int IdLblCount = 1007;
    private const int IdLblActionStatus = 1008;
    private const int IdMenuReset = 1010;
    private const int IdModalOk = 2001;

    private const int BnClicked = 0;
    private const uint BsPushButton = 0x00000000;
    private const uint BsAutoCheckbox = 0x00000003;
    private const uint EsAutoHScroll = 0x0080;
    private const uint CbsDropDownList = 0x0003;
    private const uint CbsHasStrings = 0x0200;
    private const uint LbsNotify = 0x0001;
    private const uint LbsHasStrings = 0x0040;
    private const uint SsLeft = 0x00000000;

    private const uint CbAddString = 0x0143;
    private const uint CbSetCurSel = 0x014E;
    private const uint LbAddString = 0x0180;
    private const uint LbSetCurSel = 0x0186;
    private const uint CfUnicodeText = 13;

    private const string MainClassName = "PhantomWin_Fixture_Win32Raw_Main";
    private const string ModalClassName = "PhantomWin_Fixture_Win32Raw_Modal";
    private const string DispatchClassName = "PhantomWin_Fixture_Win32Raw_Dispatch";

    private static Win32RawHost? s_instance;
    private static readonly WNDPROC s_mainWndProc = MainWndProc;
    private static readonly WNDPROC s_modalWndProc = ModalWndProc;
    private static readonly WNDPROC s_dispatchWndProc = DispatchWndProc;

    private readonly FixtureOptions _options;
    private readonly EventLogWriter _eventLogger;
    private readonly StopFileWatcher _stopWatcher;
    private readonly FixtureBehaviorRunner _behaviorRunner;
    private readonly ConcurrentQueue<Action> _uiQueue = new();
    private readonly HINSTANCE _hInstance;

    private HWND _dispatchHwnd;
    private HWND _mainHwnd;
    private HWND _lblCountHwnd;
    private HWND _lblActionStatusHwnd;
    private HWND _activeModalHwnd;
    private HWND _bounceHelperHwnd;
    private DeleteObjectHFONTSafeHandle? _uiFont;
    private int _clickCount;
    private int _readyCompleted;
    private bool _isRecreating;
    private bool _classesRegistered;

    public Win32RawHost(FixtureOptions options, EventLogWriter eventLogger)
    {
        s_instance = this;
        _options = options;
        _eventLogger = eventLogger;
        _hInstance = new HINSTANCE(Marshal.GetHINSTANCE(typeof(Program).Module));
        _stopWatcher = new StopFileWatcher(options.StopFile, RequestGracefulExit);
        _behaviorRunner = new FixtureBehaviorRunner(options, this, _stopWatcher);
    }

    public nint MainHwnd => (nint)_mainHwnd.Value;

    public int Run()
    {
        RegisterClasses();
        CreateDispatchWindow();

        LOGFONTW logFont = new()
        {
            lfHeight = -15,
            lfWeight = 400,
            lfCharSet = FONT_CHARSET.DEFAULT_CHARSET,
            lfOutPrecision = FONT_OUTPUT_PRECISION.OUT_DEFAULT_PRECIS,
            lfClipPrecision = FONT_CLIP_PRECISION.CLIP_DEFAULT_PRECIS,
            lfQuality = FONT_QUALITY.CLEARTYPE_QUALITY,
            lfFaceName = "Microsoft YaHei UI"
        };
        _uiFont = PInvoke.CreateFontIndirect(in logFont);

        _mainHwnd = CreateAndShowMainWindow();

        while (PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0))
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        return 0;
    }

    private void RegisterClasses()
    {
        if (_classesRegistered)
        {
            return;
        }

        HCURSOR arrow = PInvoke.LoadCursor(HINSTANCE.Null, new PCWSTR((char*)32512));

        fixed (char* pMain = MainClassName)
        {
            WNDCLASSEXW wcex = new()
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = WNDCLASS_STYLES.CS_HREDRAW | WNDCLASS_STYLES.CS_VREDRAW,
                lpfnWndProc = s_mainWndProc,
                hInstance = _hInstance,
                hCursor = arrow,
                hbrBackground = new HBRUSH((nint)6),
                lpszClassName = pMain
            };
            if (PInvoke.RegisterClassEx(wcex) == 0)
            {
                throw new InvalidOperationException($"RegisterClassEx failed for {MainClassName}: {Marshal.GetLastWin32Error()}");
            }
        }

        fixed (char* pModal = ModalClassName)
        {
            WNDCLASSEXW wcexModal = new()
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                style = WNDCLASS_STYLES.CS_HREDRAW | WNDCLASS_STYLES.CS_VREDRAW,
                lpfnWndProc = s_modalWndProc,
                hInstance = _hInstance,
                hCursor = arrow,
                hbrBackground = new HBRUSH((nint)6),
                lpszClassName = pModal
            };
            if (PInvoke.RegisterClassEx(wcexModal) == 0)
            {
                throw new InvalidOperationException($"RegisterClassEx failed for {ModalClassName}: {Marshal.GetLastWin32Error()}");
            }
        }

        fixed (char* pDispatch = DispatchClassName)
        {
            WNDCLASSEXW wcexDispatch = new()
            {
                cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                lpfnWndProc = s_dispatchWndProc,
                hInstance = _hInstance,
                lpszClassName = pDispatch
            };
            if (PInvoke.RegisterClassEx(wcexDispatch) == 0)
            {
                throw new InvalidOperationException($"RegisterClassEx failed for dispatch class: {Marshal.GetLastWin32Error()}");
            }
        }

        _classesRegistered = true;
    }

    private HWND CreateWindowRaw(
        WINDOW_EX_STYLE exStyle,
        string className,
        string windowName,
        WINDOW_STYLE style,
        int x,
        int y,
        int width,
        int height,
        HWND parent,
        HMENU menu)
    {
        fixed (char* pClass = className)
        fixed (char* pTitle = windowName)
        {
            return PInvoke.CreateWindowEx(
                exStyle,
                new PCWSTR(pClass),
                new PCWSTR(pTitle),
                style,
                x,
                y,
                width,
                height,
                parent,
                menu,
                _hInstance,
                null);
        }
    }

    private void CreateDispatchWindow()
    {
        _dispatchHwnd = CreateWindowRaw(
            0,
            DispatchClassName,
            "Dispatch",
            0,
            0,
            0,
            0,
            0,
            new HWND((nint)(-3)), // HWND_MESSAGE
            HMENU.Null);
    }

    private HWND CreateAndShowMainWindow()
    {
        Interlocked.Exchange(ref _readyCompleted, 0);
        _clickCount = 0;

        int virtualLeft = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
        int virtualWidth = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
        ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(_options, virtualLeft, virtualWidth);

        HMENU menuBar = CreateMainMenu();

        HWND hwnd = CreateWindowRaw(
            0,
            MainClassName,
            _options.Title,
            WINDOW_STYLE.WS_OVERLAPPEDWINDOW | WINDOW_STYLE.WS_CLIPCHILDREN,
            target.Left,
            target.Top,
            target.Right - target.Left,
            target.Bottom - target.Top,
            HWND.Null,
            menuBar);

        if (hwnd == HWND.Null)
        {
            if (menuBar != HMENU.Null)
            {
                PInvoke.DestroyMenu(menuBar);
            }

            throw new InvalidOperationException($"CreateWindowEx failed: {Marshal.GetLastWin32Error()}");
        }

        CreateChildControls(hwnd);

        if (_options.WindowState == FixtureWindowState.Minimized)
        {
            PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_SHOWMINNOACTIVE);
        }
        else
        {
            PInvoke.SetWindowPos(
                hwnd,
                HWND.Null,
                target.Left,
                target.Top,
                target.Right - target.Left,
                target.Bottom - target.Top,
                SET_WINDOW_POS_FLAGS.SWP_NOZORDER | SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
            PInvoke.ShowWindow(hwnd, SHOW_WINDOW_CMD.SW_SHOWNOACTIVATE);
            PInvoke.UpdateWindow(hwnd);
        }

        PInvoke.PostMessage(hwnd, WmAppReady, default, default);
        return hwnd;
    }

    private static HMENU CreateMainMenu()
    {
        HMENU menuBar = PInvoke.CreateMenu();
        HMENU subMenu = PInvoke.CreatePopupMenu();
        fixed (char* pReset = "重置计数(&R)")
        fixed (char* pActions = "操作(&A)")
        {
            PInvoke.AppendMenu(subMenu, MENU_ITEM_FLAGS.MF_STRING, (nuint)IdMenuReset, new PCWSTR(pReset));
            PInvoke.AppendMenu(menuBar, MENU_ITEM_FLAGS.MF_POPUP, (nuint)subMenu.Value, new PCWSTR(pActions));
        }

        return menuBar;
    }

    private void CreateChildControls(HWND parent)
    {
        int dpi = checked((int)PInvoke.GetDpiForWindow(parent));
        double scale = dpi > 0 ? dpi / 96.0 : 1.0;
        int S(int v) => (int)Math.Round(v * scale);

        HWND CreateCtrl(string className, string text, uint style, int x, int y, int w, int h, int id)
        {
            HWND child = CreateWindowRaw(
                0,
                className,
                text,
                (WINDOW_STYLE)style,
                S(x),
                S(y),
                S(w),
                S(h),
                parent,
                new HMENU((nint)id));

            if (child != HWND.Null && _uiFont is { IsInvalid: false })
            {
                PInvoke.SendMessage(child, WmSetFont, new WPARAM((nuint)_uiFont.DangerousGetHandle()), new LPARAM(1));
            }

            return child;
        }

        uint baseChild = (uint)(WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_VISIBLE);
        uint tabChild = baseChild | (uint)WINDOW_STYLE.WS_TABSTOP;
        uint borderTabChild = tabChild | (uint)WINDOW_STYLE.WS_BORDER;

        _ = CreateCtrl("BUTTON", "提交", tabChild | BsPushButton, 20, 20, 110, 34, IdBtnSubmit);
        _lblCountHwnd = CreateCtrl("STATIC", "count:0", baseChild | SsLeft, 145, 27, 130, 24, IdLblCount);
        _ = CreateCtrl("BUTTON", "删除", tabChild | BsPushButton, 290, 20, 110, 34, IdBtnDelete);
        _lblActionStatusHwnd = CreateCtrl("STATIC", "action:ready", baseChild | SsLeft, 415, 27, 180, 24, IdLblActionStatus);

        _ = CreateCtrl("STATIC", "输入框:", baseChild | SsLeft, 20, 72, 70, 22, 1009);
        _ = CreateCtrl("EDIT", string.Empty, borderTabChild | EsAutoHScroll, 95, 68, 305, 28, IdEditInput);

        _ = CreateCtrl("BUTTON", "启用选项", tabChild | BsAutoCheckbox, 20, 112, 160, 28, IdChkOption);

        HWND cmb = CreateCtrl(
            "COMBOBOX",
            string.Empty,
            tabChild | (uint)WINDOW_STYLE.WS_VSCROLL | CbsDropDownList | CbsHasStrings,
            20,
            152,
            200,
            180,
            IdCmbOptions);
        AddComboOrListItem(cmb, CbAddString, "选项A");
        AddComboOrListItem(cmb, CbAddString, "选项B");
        AddComboOrListItem(cmb, CbAddString, "选项C");
        PInvoke.SendMessage(cmb, CbSetCurSel, default, default);

        HWND lst = CreateCtrl(
            "LISTBOX",
            string.Empty,
            borderTabChild | (uint)WINDOW_STYLE.WS_VSCROLL | LbsNotify | LbsHasStrings,
            20,
            198,
            240,
            120,
            IdLstItems);
        AddComboOrListItem(lst, LbAddString, "项目1");
        AddComboOrListItem(lst, LbAddString, "项目2");
        AddComboOrListItem(lst, LbAddString, "项目3");
        PInvoke.SendMessage(lst, LbSetCurSel, default, default);
    }

    private static void AddComboOrListItem(HWND ctrl, uint msg, string text)
    {
        if (ctrl == HWND.Null)
        {
            return;
        }

        fixed (char* pText = text)
        {
            PInvoke.SendMessage(ctrl, msg, default, new LPARAM((nint)pText));
        }
    }

    private static LRESULT MainWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        Win32RawHost? host = s_instance;
        if (host is null)
        {
            return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
        }

        switch (msg)
        {
            case WmGetObject:
                if (Volatile.Read(ref host._readyCompleted) != 0 &&
                    host._options.Behavior.Kind == FixtureBehaviorKind.HangProvider &&
                    !host._stopWatcher.IsStopRequested)
                {
                    host._stopWatcher.StopSignal.Wait(Math.Max(0, host._options.Behavior.ParameterMs));
                }
                break;

            case WmActivate:
                if (Volatile.Read(ref host._readyCompleted) != 0 &&
                    !host._stopWatcher.IsStopRequested &&
                    !host._isRecreating &&
                    ((wParam.Value & 0xFFFF) == WaInactive))
                {
                    host._eventLogger.Append("WM_ACTIVATE_INACTIVE", ((nint)hwnd.Value).ToInt64());
                }
                break;

            case WmKillFocus:
                if (Volatile.Read(ref host._readyCompleted) != 0 &&
                    !host._stopWatcher.IsStopRequested &&
                    !host._isRecreating)
                {
                    host._eventLogger.Append("WM_KILLFOCUS", ((nint)hwnd.Value).ToInt64());
                }
                break;

            case WmAppReady:
                if (hwnd == host._mainHwnd)
                {
                    Interlocked.Exchange(ref host._readyCompleted, 1);
                    ReadyPayload payload = host.BuildReadyPayload(hwnd);
                    ReadyFileWriter.WriteAtomic(host._options.ReadyFile, payload);
                    host._behaviorRunner.ScheduleAutoTriggerIfEnabled();
                }
                return new LRESULT(0);

            case WmCommand:
                int id = unchecked((int)(wParam.Value & 0xFFFF));
                int notify = unchecked((int)((wParam.Value >> 16) & 0xFFFF));
                if (id == IdBtnSubmit && notify == BnClicked)
                {
                    host._clickCount++;
                    PInvoke.SetWindowText(host._lblCountHwnd, $"count:{host._clickCount}");
                    host._behaviorRunner.TriggerOnPrimaryInvoke();
                    return new LRESULT(0);
                }

                if (id == IdBtnDelete && notify == BnClicked)
                {
                    PInvoke.SetWindowText(host._lblActionStatusHwnd, "action:deleted");
                    return new LRESULT(0);
                }

                if (id == IdMenuReset)
                {
                    host._clickCount = 0;
                    PInvoke.SetWindowText(host._lblCountHwnd, "count:0");
                    PInvoke.SetWindowText(host._lblActionStatusHwnd, "action:reset");
                    return new LRESULT(0);
                }
                break;

            case WmPaint:
                PInvoke.BeginPaint(hwnd, out PAINTSTRUCT ps);
                PInvoke.EndPaint(hwnd, ps);
                return new LRESULT(0);

            case WmClose:
                if (hwnd == host._mainHwnd)
                {
                    PInvoke.DestroyWindow(hwnd);
                    return new LRESULT(0);
                }
                break;

            case WmDestroy:
                if (!host._isRecreating && hwnd == host._mainHwnd)
                {
                    host._stopWatcher.NotifyExternalShutdown();
                    PInvoke.PostQuitMessage(0);
                }
                return new LRESULT(0);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static LRESULT ModalWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        Win32RawHost? host = s_instance;
        if (host is null)
        {
            return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
        }

        switch (msg)
        {
            case WmCommand:
                int id = unchecked((int)(wParam.Value & 0xFFFF));
                if (id == IdModalOk)
                {
                    PInvoke.DestroyWindow(hwnd);
                    return new LRESULT(0);
                }
                break;

            case WmTimer:
                if (hwnd == host._bounceHelperHwnd)
                {
                    PInvoke.DestroyWindow(hwnd);
                    return new LRESULT(0);
                }
                break;

            case WmClose:
                PInvoke.DestroyWindow(hwnd);
                return new LRESULT(0);

            case WmDestroy:
                if (hwnd == host._activeModalHwnd)
                {
                    host._activeModalHwnd = HWND.Null;
                }

                if (hwnd == host._bounceHelperHwnd)
                {
                    host._bounceHelperHwnd = HWND.Null;
                }
                return new LRESULT(0);
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    private static LRESULT DispatchWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam)
    {
        Win32RawHost? host = s_instance;
        if (host is not null)
        {
            if (msg == WmAppRunAction)
            {
                while (host._uiQueue.TryDequeue(out Action? action))
                {
                    action();
                }
                return new LRESULT(0);
            }

            if (msg == WmAppShutdown)
            {
                if (host._activeModalHwnd != HWND.Null && PInvoke.IsWindow(host._activeModalHwnd))
                {
                    PInvoke.DestroyWindow(host._activeModalHwnd);
                }

                if (host._bounceHelperHwnd != HWND.Null && PInvoke.IsWindow(host._bounceHelperHwnd))
                {
                    PInvoke.DestroyWindow(host._bounceHelperHwnd);
                }

                if (host._mainHwnd != HWND.Null && PInvoke.IsWindow(host._mainHwnd))
                {
                    PInvoke.DestroyWindow(host._mainHwnd);
                }
                else
                {
                    PInvoke.PostQuitMessage(0);
                }

                return new LRESULT(0);
            }
        }

        return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
    }

    public void PostToUiThread(Action action)
    {
        _uiQueue.Enqueue(action);
        if (_dispatchHwnd != HWND.Null)
        {
            PInvoke.PostMessage(_dispatchHwnd, WmAppRunAction, default, default);
        }
    }

    public nint GetForegroundHwnd() => (nint)PInvoke.GetForegroundWindow().Value;

    public bool IsValidWindow(nint hwnd) => hwnd != 0 && PInvoke.IsWindow(new HWND(hwnd));

    public void ForceForeground(nint hwnd)
    {
        if (hwnd == 0 || !PInvoke.IsWindow(new HWND(hwnd)))
        {
            return;
        }

        HWND target = new(hwnd);
        if (PInvoke.SetForegroundWindow(target))
        {
            PInvoke.BringWindowToTop(target);
            PInvoke.SetActiveWindow(target);
            return;
        }

        HWND fg = PInvoke.GetForegroundWindow();
        uint fgThread = fg != HWND.Null ? PInvoke.GetWindowThreadProcessId(fg, null) : 0;
        uint curThread = PInvoke.GetCurrentThreadId();
        bool attached = false;

        if (fgThread != 0 && fgThread != curThread)
        {
            attached = PInvoke.AttachThreadInput(curThread, fgThread, true);
        }

        try
        {
            PInvoke.BringWindowToTop(target);
            PInvoke.SetForegroundWindow(target);
            PInvoke.SetActiveWindow(target);
            PInvoke.SetFocus(target);
        }
        finally
        {
            if (attached)
            {
                PInvoke.AttachThreadInput(curThread, fgThread, false);
            }
        }
    }

    public void ShowBounceHelperWindowAndBounceBack(Action onComplete)
    {
        if (_mainHwnd == HWND.Null || _stopWatcher.IsStopRequested)
        {
            return;
        }

        HWND helper = CreateWindowRaw(
            WINDOW_EX_STYLE.WS_EX_TOOLWINDOW,
            ModalClassName,
            $"{_options.Title} - Bounce",
            WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_CAPTION | WINDOW_STYLE.WS_VISIBLE,
            _options.Bounds.X + 40,
            _options.Bounds.Y + 40,
            260,
            120,
            _mainHwnd,
            HMENU.Null);

        if (helper == HWND.Null)
        {
            return;
        }

        _bounceHelperHwnd = helper;
        ForceForeground((nint)helper.Value);

        using System.Threading.Timer closeTimer = new(_ =>
        {
            PostToUiThread(() =>
            {
                if (_bounceHelperHwnd != HWND.Null && PInvoke.IsWindow(_bounceHelperHwnd))
                {
                    PInvoke.DestroyWindow(_bounceHelperHwnd);
                }
            });
        }, null, 60, Timeout.Infinite);

        while (_bounceHelperHwnd != HWND.Null &&
               PInvoke.IsWindow(_bounceHelperHwnd) &&
               !_stopWatcher.IsStopRequested &&
               PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0))
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        onComplete();
    }

    public void ShowDelayedModal(string title, string message)
    {
        if (_mainHwnd == HWND.Null || !PInvoke.IsWindow(_mainHwnd) || _stopWatcher.IsStopRequested)
        {
            return;
        }

        HWND owner = _mainHwnd;
        HWND modal = CreateWindowRaw(
            WINDOW_EX_STYLE.WS_EX_TOPMOST,
            ModalClassName,
            title,
            WINDOW_STYLE.WS_POPUP | WINDOW_STYLE.WS_CAPTION | WINDOW_STYLE.WS_SYSMENU | WINDOW_STYLE.WS_VISIBLE,
            _options.Bounds.X + 80,
            _options.Bounds.Y + 80,
            360,
            160,
            owner,
            HMENU.Null);

        if (modal == HWND.Null)
        {
            return;
        }

        _ = CreateWindowRaw(
            0,
            "STATIC",
            message,
            WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_VISIBLE,
            16,
            20,
            320,
            52,
            modal,
            HMENU.Null);

        HWND okBtn = CreateWindowRaw(
            0,
            "BUTTON",
            "确定",
            WINDOW_STYLE.WS_CHILD | WINDOW_STYLE.WS_VISIBLE | WINDOW_STYLE.WS_TABSTOP,
            130,
            82,
            100,
            30,
            modal,
            new HMENU((nint)IdModalOk));

        _activeModalHwnd = modal;
        PInvoke.EnableWindow(owner, false);
        ForceForeground((nint)modal.Value);
        if (okBtn != HWND.Null)
        {
            PInvoke.SetFocus(okBtn);
        }

        try
        {
            while (_activeModalHwnd != HWND.Null &&
                   PInvoke.IsWindow(_activeModalHwnd) &&
                   !_stopWatcher.IsStopRequested &&
                   PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0))
            {
                PInvoke.TranslateMessage(msg);
                PInvoke.DispatchMessage(msg);
            }
        }
        finally
        {
            if (PInvoke.IsWindow(owner))
            {
                PInvoke.EnableWindow(owner, true);
            }

            _activeModalHwnd = HWND.Null;
        }

        if (_stopWatcher.IsStopRequested && PInvoke.IsWindow(owner))
        {
            PInvoke.DestroyWindow(owner);
        }
    }

    public void WriteClipboard(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (!PInvoke.OpenClipboard(_mainHwnd))
            {
                Thread.Sleep(10);
                continue;
            }

            try
            {
                _ = PInvoke.EmptyClipboard();
                nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
                HGLOBAL hGlobal = PInvoke.GlobalAlloc(GLOBAL_ALLOC_FLAGS.GMEM_MOVEABLE, bytes);
                if (hGlobal == HGLOBAL.Null)
                {
                    return;
                }

                void* ptr = PInvoke.GlobalLock(hGlobal);
                if (ptr is null)
                {
                    PInvoke.GlobalFree(hGlobal);
                    return;
                }

                try
                {
                    Span<char> dest = new(ptr, text.Length + 1);
                    text.AsSpan().CopyTo(dest);
                    dest[text.Length] = '\0';
                }
                finally
                {
                    PInvoke.GlobalUnlock(hGlobal);
                }

                if (PInvoke.SetClipboardData(CfUnicodeText, new HANDLE(hGlobal.Value)) == HANDLE.Null)
                {
                    PInvoke.GlobalFree(hGlobal);
                }

                return;
            }
            finally
            {
                PInvoke.CloseClipboard();
            }
        }
    }

    public void RecreateWindow()
    {
        if (_stopWatcher.IsStopRequested)
        {
            return;
        }

        HWND oldHwnd = _mainHwnd;
        _isRecreating = true;
        try
        {
            HWND newHwnd = CreateAndShowMainWindow();
            _mainHwnd = newHwnd;
            if (oldHwnd != HWND.Null && PInvoke.IsWindow(oldHwnd))
            {
                PInvoke.DestroyWindow(oldHwnd);
            }
        }
        finally
        {
            _isRecreating = false;
        }
    }

    private void RequestGracefulExit()
    {
        if (_dispatchHwnd != HWND.Null)
        {
            PInvoke.PostMessage(_dispatchHwnd, WmAppShutdown, default, default);
        }
    }

    private ReadyPayload BuildReadyPayload(HWND hwnd)
    {
        PInvoke.GetWindowRect(hwnd, out RECT rect);
        Point origin = default;
        PInvoke.ClientToScreen(hwnd, ref origin);
        int dpi = checked((int)PInvoke.GetDpiForWindow(hwnd));
        if (dpi <= 0)
        {
            dpi = 96;
        }

        return new ReadyPayload(
            Environment.ProcessId,
            ((nint)hwnd.Value).ToInt64(),
            _options.Title,
            new ReadyBounds(rect.left, rect.top, rect.right, rect.bottom),
            new ReadyPoint(origin.X, origin.Y),
            dpi,
            _options.Behavior.RawValue);
    }

    public void Dispose()
    {
        _behaviorRunner.Dispose();
        _stopWatcher.Dispose();

        if (_dispatchHwnd != HWND.Null && PInvoke.IsWindow(_dispatchHwnd))
        {
            PInvoke.DestroyWindow(_dispatchHwnd);
            _dispatchHwnd = HWND.Null;
        }

        _uiFont?.Dispose();
        _uiFont = null;

        s_instance = null;
    }
}
