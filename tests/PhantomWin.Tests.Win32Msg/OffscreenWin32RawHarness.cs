using System.Diagnostics;
using System.Globalization;
using System.Runtime.InteropServices;
using System.Text.Json;
using PhantomWin.Adapters.Win32Msg;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;
using Xunit;

namespace PhantomWin.Tests.Win32Msg;

[CollectionDefinition(Name, DisableParallelization = true)]
public sealed class Win32MsgOffscreenCollection
{
    public const string Name = "Win32MsgOffscreenSerial";
}

internal sealed record FixtureReadyInfo(
    int Pid,
    long Hwnd,
    string Title,
    FixtureBoundsInfo Bounds,
    FixturePointInfo ClientOrigin,
    int Dpi);

internal sealed record FixtureBoundsInfo(int Left, int Top, int Right, int Bottom);

internal sealed record FixturePointInfo(int X, int Y);

internal sealed record ChildControlSnapshot(
    long Hwnd,
    int ControlId,
    string ClassName,
    string Text);

/// <summary>
/// 仅启动离屏 Fixture.Win32Raw（--bounds -2400,-2400,520,400，SW_SHOWNOACTIVATE）的隔离测试宿主。
/// 绝不拉起可见前台窗口或 Sentinel。
/// </summary>
internal sealed class OffscreenWin32RawSession : IAsyncDisposable
{
    private const uint WmGetText = 0x000D;
    private const uint WmGetTextLength = 0x000E;

    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly Process _process;
    private readonly string _instanceDir;
    private readonly string _stopFile;

    private OffscreenWin32RawSession(
        Process process,
        string instanceDir,
        string stopFile,
        FixtureReadyInfo ready,
        WindowIdentity identity)
    {
        _process = process;
        _instanceDir = instanceDir;
        _stopFile = stopFile;
        Ready = ready;
        Identity = identity;
    }

    public FixtureReadyInfo Ready { get; }
    public WindowIdentity Identity { get; }
    public long MainHwnd => Ready.Hwnd;

    public static async Task<OffscreenWin32RawSession> StartAsync(
        string title,
        string state = "normal",
        string bounds = "-2400,-2400,520,400",
        CancellationToken ct = default)
    {
        string repoRoot = FindRepoRoot();
        string exePath = ResolveFixtureExe(repoRoot);

        string instanceDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.Win32MsgTest.{Guid.NewGuid():N}");
        Directory.CreateDirectory(instanceDir);

        string readyFile = Path.Combine(instanceDir, "ready.json");
        string stopFile = Path.Combine(instanceDir, "stop.signal");

        var psi = new ProcessStartInfo
        {
            FileName = exePath,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(exePath) ?? instanceDir
        };

        psi.ArgumentList.Add("--title");
        psi.ArgumentList.Add(title);
        psi.ArgumentList.Add("--ready-file");
        psi.ArgumentList.Add(readyFile);
        psi.ArgumentList.Add("--stop-file");
        psi.ArgumentList.Add(stopFile);
        psi.ArgumentList.Add("--dpi");
        psi.ArgumentList.Add("pmv2");
        psi.ArgumentList.Add("--state");
        psi.ArgumentList.Add(state);
        psi.ArgumentList.Add("--bounds");
        psi.ArgumentList.Add(bounds);

        Process process = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 Fixture.Win32Raw: {exePath}");

        try
        {
            FixtureReadyInfo ready = await WaitForReadyAsync(process, readyFile, ct).ConfigureAwait(false);
            WindowIdentity? identity = WindowIdentityResolver.ResolveIdentity(ready.Hwnd, hostEpoch: 1, generation: 1);
            if (identity is null)
            {
                throw new InvalidOperationException($"无法解析 Fixture.Win32Raw 窗口身份 (HWND=0x{ready.Hwnd:X})。");
            }

            return new OffscreenWin32RawSession(process, instanceDir, stopFile, ready, identity);
        }
        catch
        {
            TryCleanupProcess(process, stopFile);
            TryDeleteDir(instanceDir);
            throw;
        }
    }

    public IReadOnlyList<ChildControlSnapshot> EnumerateChildControls()
    {
        var list = new List<ChildControlSnapshot>();
        PInvoke.EnumChildWindows(new HWND((nint)MainHwnd), (child, _) =>
        {
            long childHwnd = ((IntPtr)child).ToInt64();
            string cls = ReadClassName(child);
            int ctrlId = PInvoke.GetDlgCtrlID(child);
            string text = ReadControlText(child);
            list.Add(new ChildControlSnapshot(childHwnd, ctrlId, cls, text));
            return true;
        }, 0);
        return list;
    }

    public ChildControlSnapshot FindControlById(int controlId) =>
        EnumerateChildControls().First(c => c.ControlId == controlId);

    public string ReadControlTextById(int controlId)
    {
        ChildControlSnapshot ctrl = FindControlById(controlId);
        return ReadControlText(new HWND((nint)ctrl.Hwnd));
    }

    public FrameGeometry CaptureLiveFrameGeometry(string frameId = "frame-1", long geometryVersion = 1)
    {
        ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(MainHwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(MainHwnd);
        DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(MainHwnd);

        return new FrameGeometry(
            FrameId: frameId,
            WindowRef: new WindowRef($"w32-{MainHwnd:X}"),
            GeometryVersion: geometryVersion,
            ExtFrameBounds: extBounds,
            ClientOrigin: clientOrigin,
            ContentSize: new PixelSize(extBounds.Width, extBounds.Height),
            CropOrigin: new FramePx(0, 0),
            Scale: 1.0,
            MonitorDpi: dpiInfo.MonitorDpi,
            SystemDpi: dpiInfo.SystemDpi,
            TargetAwareness: dpiInfo.Awareness);
    }

    public ScreenPx GetControlCenterScreenPx(long controlHwnd)
    {
        var handle = new HWND((nint)controlHwnd);
        Assert.True(PInvoke.GetWindowRect(handle, out RECT rect));
        return new ScreenPx((rect.left + rect.right) / 2, (rect.top + rect.bottom) / 2);
    }

    public static unsafe (long ForegroundHwnd, int CursorX, int CursorY, long HCursor) CaptureDesktopBaseline()
    {
        long fg = ((IntPtr)PInvoke.GetForegroundWindow()).ToInt64();
        PInvoke.GetCursorPos(out System.Drawing.Point pt);
        var ci = default(CURSORINFO);
        ci.cbSize = (uint)sizeof(CURSORINFO);
        long hCursor = PInvoke.GetCursorInfo(ref ci) ? ((IntPtr)ci.hCursor).ToInt64() : 0;
        return (fg, pt.X, pt.Y, hCursor);
    }

    public async ValueTask DisposeAsync()
    {
        try
        {
            if (!_process.HasExited)
            {
                await File.WriteAllTextAsync(_stopFile, "stop").ConfigureAwait(false);
                using var cts = new CancellationTokenSource(TimeSpan.FromSeconds(3));
                try
                {
                    await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
                }
                catch (OperationCanceledException)
                {
                    _process.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
            TryCleanupProcess(_process, _stopFile);
        }
        finally
        {
            _process.Dispose();
            TryDeleteDir(_instanceDir);
        }
    }

    private static string ReadClassName(HWND hwnd)
    {
        Span<char> buffer = stackalloc char[256];
        int len = PInvoke.GetClassName(hwnd, buffer);
        return len > 0 ? new string(buffer[..len]) : string.Empty;
    }

    private static unsafe string ReadControlText(HWND hwnd)
    {
        nuint rawLen = 0;
        LRESULT lenRes = PInvoke.SendMessageTimeout(
            hwnd,
            WmGetTextLength,
            default,
            default,
            SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG,
            1000,
            &rawLen);
        if (lenRes == 0 || rawLen == 0)
        {
            return string.Empty;
        }

        int len = checked((int)Math.Min(rawLen, 65536u));
        char[] buf = new char[len + 1];
        fixed (char* pBuf = buf)
        {
            nuint copied = 0;
            LRESULT txtRes = PInvoke.SendMessageTimeout(
                hwnd,
                WmGetText,
                new WPARAM((nuint)buf.Length),
                new LPARAM((nint)pBuf),
                SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG,
                1000,
                &copied);
            if (txtRes == 0)
            {
                return string.Empty;
            }

            int actual = checked((int)Math.Min(copied, (nuint)len));
            return new string(buf, 0, actual);
        }
    }

    private static async Task<FixtureReadyInfo> WaitForReadyAsync(Process process, string readyFile, CancellationToken ct)
    {
        var sw = Stopwatch.StartNew();
        while (sw.Elapsed < TimeSpan.FromSeconds(10))
        {
            ct.ThrowIfCancellationRequested();
            if (process.HasExited)
            {
                throw new InvalidOperationException($"Fixture.Win32Raw 提前退出 (ExitCode={process.ExitCode})。");
            }

            if (File.Exists(readyFile))
            {
                string json = await File.ReadAllTextAsync(readyFile, ct).ConfigureAwait(false);
                FixtureReadyInfo? info = JsonSerializer.Deserialize<FixtureReadyInfo>(json, JsonOptions);
                if (info is not null && info.Hwnd != 0)
                {
                    return info;
                }
            }

            await Task.Delay(30, ct).ConfigureAwait(false);
        }

        throw new TimeoutException($"等待 Fixture.Win32Raw ready 文件超时: {readyFile}");
    }

    private static void TryCleanupProcess(Process process, string stopFile)
    {
        try
        {
            if (!process.HasExited)
            {
                File.WriteAllText(stopFile, "stop");
                if (!process.WaitForExit(1500))
                {
                    process.Kill(entireProcessTree: true);
                }
            }
        }
        catch
        {
        }
    }

    private static void TryDeleteDir(string dir)
    {
        try
        {
            if (Directory.Exists(dir))
            {
                Directory.Delete(dir, recursive: true);
            }
        }
        catch
        {
        }
    }

    public static string FindRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            var dir = new DirectoryInfo(start);
            while (dir is not null)
            {
                if (File.Exists(Path.Combine(dir.FullName, "PhantomWin.sln")))
                {
                    return dir.FullName;
                }

                dir = dir.Parent;
            }
        }

        throw new DirectoryNotFoundException("无法定位包含 PhantomWin.sln 的仓库根目录。");
    }

    private static string ResolveFixtureExe(string repoRoot)
    {
        string releasePath = Path.Combine(
            repoRoot,
            "tests",
            "Fixtures",
            "Fixture.Win32Raw",
            "bin",
            "Release",
            "net10.0-windows10.0.26100.0",
            "Fixture.Win32Raw.exe");
        if (File.Exists(releasePath))
        {
            return releasePath;
        }

        string debugPath = Path.Combine(
            repoRoot,
            "tests",
            "Fixtures",
            "Fixture.Win32Raw",
            "bin",
            "Debug",
            "net10.0-windows10.0.26100.0",
            "Fixture.Win32Raw.exe");
        if (File.Exists(debugPath))
        {
            return debugPath;
        }

        throw new FileNotFoundException($"找不到已编译的 Fixture.Win32Raw.exe，请先构建 Fixture.Win32Raw: {releasePath}");
    }
}

/// <summary>
/// 在独立后台线程创建隐藏离屏原始 Win32 控件（禁用、只读、密码 EDIT 等边界用例），
/// 全程不调用任何显示、置前或聚焦 API。
/// </summary>
internal sealed unsafe class BackgroundUnshownRawControlsHost : IDisposable
{
    private const uint WmQuit = 0x0012;
    private const uint WsChild = 0x40000000;
    private const uint WsDisabled = 0x08000000;
    private const uint WsPopup = 0x80000000;
    private const uint EsPassword = 0x0020;
    private const uint EsReadOnly = 0x0800;

    private static readonly WNDPROC s_wndProc = DefaultWndProc;
    private readonly string _className = $"PW_Win32Msg_TestHost_{Guid.NewGuid():N}";
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;
    private uint _threadId;
    private Exception? _initException;

    public BackgroundUnshownRawControlsHost()
    {
        _thread = new Thread(RunThread)
        {
            IsBackground = true,
            Name = "Win32Msg.HiddenTestHost"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
        if (_initException is not null)
        {
            throw _initException;
        }
    }

    public long RootHwnd { get; private set; }
    public long DisabledEditHwnd { get; private set; }
    public long PasswordEditHwnd { get; private set; }
    public long ReadOnlyEditHwnd { get; private set; }
    public long DisabledButtonHwnd { get; private set; }

    private void RunThread()
    {
        try
        {
            _threadId = PInvoke.GetCurrentThreadId();
            var hInst = new HINSTANCE(Marshal.GetHINSTANCE(typeof(BackgroundUnshownRawControlsHost).Module));

            fixed (char* pClass = _className)
            {
                WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = s_wndProc,
                    hInstance = hInst,
                    lpszClassName = pClass
                };
                if (PInvoke.RegisterClassEx(wc) == 0)
                {
                    throw new InvalidOperationException($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
                }
            }

            HWND root = CreateRaw(_className, "HiddenTestRoot", (WINDOW_STYLE)WsPopup, -2400, -2400, 300, 200, HWND.Null, 0, hInst);
            RootHwnd = ((IntPtr)root).ToInt64();
            DisabledEditHwnd = ((IntPtr)CreateRaw("EDIT", "disabled", (WINDOW_STYLE)(WsChild | WsDisabled), 10, 10, 100, 24, root, 3001, hInst)).ToInt64();
            PasswordEditHwnd = ((IntPtr)CreateRaw("EDIT", "secret", (WINDOW_STYLE)(WsChild | EsPassword), 10, 40, 100, 24, root, 3002, hInst)).ToInt64();
            ReadOnlyEditHwnd = ((IntPtr)CreateRaw("EDIT", "readonly", (WINDOW_STYLE)(WsChild | EsReadOnly), 10, 70, 100, 24, root, 3003, hInst)).ToInt64();
            DisabledButtonHwnd = ((IntPtr)CreateRaw("BUTTON", "disabledBtn", (WINDOW_STYLE)(WsChild | WsDisabled), 10, 100, 100, 24, root, 3004, hInst)).ToInt64();
        }
        catch (Exception ex)
        {
            _initException = ex;
        }
        finally
        {
            _ready.Set();
        }

        while (PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0))
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        if (RootHwnd != 0)
        {
            PInvoke.DestroyWindow(new HWND((nint)RootHwnd));
        }

        var hInstCleanup = new HINSTANCE(Marshal.GetHINSTANCE(typeof(BackgroundUnshownRawControlsHost).Module));
        fixed (char* pClass = _className)
        {
            _ = PInvoke.UnregisterClass(new PCWSTR(pClass), hInstCleanup);
        }
    }

    private static HWND CreateRaw(
        string className,
        string text,
        WINDOW_STYLE style,
        int x,
        int y,
        int w,
        int h,
        HWND parent,
        int id,
        HINSTANCE hInst,
        WINDOW_EX_STYLE exStyle = 0)
    {
        fixed (char* pCls = className)
        fixed (char* pTxt = text)
        {
            return PInvoke.CreateWindowEx(
                exStyle,
                new PCWSTR(pCls),
                new PCWSTR(pTxt),
                style,
                x,
                y,
                w,
                h,
                parent,
                id > 0 ? new HMENU((nint)id) : HMENU.Null,
                hInst,
                null);
        }
    }

    private static LRESULT DefaultWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam) =>
        PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);

    public void Dispose()
    {
        if (_threadId != 0)
        {
            _ = PInvoke.PostThreadMessage(_threadId, WmQuit, default, default);
            _thread.Join(TimeSpan.FromSeconds(3));
        }

        _ready.Dispose();
    }
}

/// <summary>
/// 在离屏 (-2400,-2400) 区域构造零激活可见子控件层级，专用于测试 Win32 Z-order 命中、
/// BS_GROUPBOX 穿透、非白名单遮挡阻断、禁用父容器继承链与父窗口裁剪边界。
/// </summary>
internal sealed unsafe class OffscreenVisibleWin32ZOrderHost : IDisposable
{
    private const uint WmQuit = 0x0012;
    private const uint WsChild = 0x40000000;
    private const uint WsVisible = 0x10000000;
    private const uint WsDisabled = 0x08000000;
    private const uint WsPopup = 0x80000000;
    private const uint BsGroupBox = 0x00000007;
    private const uint WsExToolWindow = 0x00000080;
    private const uint WsExNoActivate = 0x08000000;

    private static readonly WNDPROC s_wndProc = DefaultWndProc;
    private readonly string _className = $"PW_Win32Msg_ZOrderHost_{Guid.NewGuid():N}";
    private readonly ManualResetEventSlim _ready = new(false);
    private readonly Thread _thread;
    private uint _threadId;
    private Exception? _initException;

    public OffscreenVisibleWin32ZOrderHost()
    {
        _thread = new Thread(RunThread)
        {
            IsBackground = true,
            Name = "Win32Msg.ZOrderTestHost"
        };
        _thread.SetApartmentState(ApartmentState.STA);
        _thread.Start();
        _ready.Wait(TimeSpan.FromSeconds(5));
        if (_initException is not null)
        {
            throw _initException;
        }
    }

    public long RootHwnd { get; private set; }
    public long GroupBoxHwnd { get; private set; }
    public long GroupInnerButtonHwnd { get; private set; }
    public long PartiallyOccludedButtonHwnd { get; private set; }
    public long LargeUpperButtonHwnd { get; private set; }
    public long SmallLowerButtonHwnd { get; private set; }
    public long ChildOfDisabledPanelButtonHwnd { get; private set; }
    public long ClippedChildButtonHwnd { get; private set; }

    public ScreenPx RootOriginScreen { get; private set; }

    private void RunThread()
    {
        try
        {
            _threadId = PInvoke.GetCurrentThreadId();
            var hInst = new HINSTANCE(Marshal.GetHINSTANCE(typeof(OffscreenVisibleWin32ZOrderHost).Module));

            fixed (char* pClass = _className)
            {
                WNDCLASSEXW wc = new()
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = s_wndProc,
                    hInstance = hInst,
                    lpszClassName = pClass
                };
                if (PInvoke.RegisterClassEx(wc) == 0)
                {
                    throw new InvalidOperationException($"RegisterClassEx failed: {Marshal.GetLastWin32Error()}");
                }
            }

            HWND root = CreateRaw(
                _className,
                "ZOrderTestRoot",
                (WINDOW_STYLE)WsPopup,
                -2400,
                -2400,
                500,
                400,
                HWND.Null,
                0,
                hInst,
                (WINDOW_EX_STYLE)(WsExToolWindow | WsExNoActivate));
            RootHwnd = ((IntPtr)root).ToInt64();

            // 1. BS_GROUPBOX 位于 Z-order 顶部包裹内部 BUTTON -> 必须穿透 GroupBox 命中内部按钮
            HWND groupInnerBtn = CreateRaw("BUTTON", "InnerBtn", (WINDOW_STYLE)(WsChild | WsVisible), 30, 30, 110, 40, root, 4001, hInst);
            HWND groupBox = CreateRaw("BUTTON", "GroupBox", (WINDOW_STYLE)(WsChild | WsVisible | BsGroupBox), 10, 10, 170, 80, root, 4002, hInst);
            GroupInnerButtonHwnd = ((IntPtr)groupInnerBtn).ToInt64();
            GroupBoxHwnd = ((IntPtr)groupBox).ToInt64();
            BringControlToTop(groupBox);

            // 2. 不透明 STATIC 兄弟覆盖 BUTTON 左半区 -> 遮挡点必须返回 null，未遮挡右半区命中 BUTTON
            HWND exposedBtn = CreateRaw("BUTTON", "ExposedBtn", (WINDOW_STYLE)(WsChild | WsVisible), 10, 100, 170, 70, root, 4003, hInst);
            HWND opaqueOverlay = CreateRaw("STATIC", "BlockingStatic", (WINDOW_STYLE)(WsChild | WsVisible), 10, 100, 80, 70, root, 4004, hInst);
            PartiallyOccludedButtonHwnd = ((IntPtr)exposedBtn).ToInt64();
            BringControlToTop(opaqueOverlay);

            // 3. 两个重叠 BUTTON：大面积上层按钮盖住小面积下层按钮 -> 必须按 Z-order 命中上层大按钮而非小面积按钮
            HWND smallLower = CreateRaw("BUTTON", "SmallLower", (WINDOW_STYLE)(WsChild | WsVisible), 260, 30, 70, 40, root, 4005, hInst);
            HWND largeUpper = CreateRaw("BUTTON", "LargeUpper", (WINDOW_STYLE)(WsChild | WsVisible), 220, 15, 220, 90, root, 4006, hInst);
            SmallLowerButtonHwnd = ((IntPtr)smallLower).ToInt64();
            LargeUpperButtonHwnd = ((IntPtr)largeUpper).ToInt64();
            BringControlToTop(largeUpper);

            // 4. 禁用父容器包裹自身未禁用的子 BUTTON -> 继承禁用态且 Win32MessageAllowlist 必须拒收 ERR_ELEMENT_DISABLED
            HWND disabledPanel = CreateRaw("STATIC", "DisabledPanel", (WINDOW_STYLE)(WsChild | WsVisible | WsDisabled), 200, 140, 260, 80, root, 4007, hInst);
            HWND childOfDisabled = CreateRaw("BUTTON", "DisabledChild", (WINDOW_STYLE)(WsChild | WsVisible), 20, 15, 140, 50, disabledPanel, 4008, hInst);
            ChildOfDisabledPanelButtonHwnd = ((IntPtr)childOfDisabled).ToInt64();

            // 5. 父容器裁剪：子 BUTTON 向右超出 ClipPanel 边界 -> 超出裁剪边界部分不可命中
            HWND clipPanel = CreateRaw("STATIC", "ClipPanel", (WINDOW_STYLE)(WsChild | WsVisible), 200, 240, 100, 80, root, 4009, hInst);
            HWND clippedChild = CreateRaw("BUTTON", "ClippedChild", (WINDOW_STYLE)(WsChild | WsVisible), 10, 10, 210, 50, clipPanel, 4010, hInst);
            ClippedChildButtonHwnd = ((IntPtr)clippedChild).ToInt64();

            // 以 HWND_BOTTOM + SWP_NOACTIVATE 无激活方式显现离屏测试窗口（不干扰前台焦点）
            PInvoke.SetWindowPos(
                root,
                new HWND((nint)1),
                0,
                0,
                0,
                0,
                SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
                SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
                SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE |
                SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);

            PInvoke.GetWindowRect(root, out RECT wr);
            RootOriginScreen = new ScreenPx(wr.left, wr.top);
        }
        catch (Exception ex)
        {
            _initException = ex;
        }
        finally
        {
            _ready.Set();
        }

        while (PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0))
        {
            PInvoke.TranslateMessage(msg);
            PInvoke.DispatchMessage(msg);
        }

        if (RootHwnd != 0)
        {
            PInvoke.DestroyWindow(new HWND((nint)RootHwnd));
        }

        var hInstCleanup = new HINSTANCE(Marshal.GetHINSTANCE(typeof(OffscreenVisibleWin32ZOrderHost).Module));
        fixed (char* pClass = _className)
        {
            _ = PInvoke.UnregisterClass(new PCWSTR(pClass), hInstCleanup);
        }
    }

    private static void BringControlToTop(HWND child)
    {
        PInvoke.SetWindowPos(
            child,
            HWND.Null,
            0,
            0,
            0,
            0,
            SET_WINDOW_POS_FLAGS.SWP_NOMOVE |
            SET_WINDOW_POS_FLAGS.SWP_NOSIZE |
            SET_WINDOW_POS_FLAGS.SWP_NOACTIVATE);
    }

    private static HWND CreateRaw(
        string className,
        string text,
        WINDOW_STYLE style,
        int x,
        int y,
        int w,
        int h,
        HWND parent,
        int id,
        HINSTANCE hInst,
        WINDOW_EX_STYLE exStyle = 0)
    {
        fixed (char* pCls = className)
        fixed (char* pTxt = text)
        {
            return PInvoke.CreateWindowEx(
                exStyle,
                new PCWSTR(pCls),
                new PCWSTR(pTxt),
                style,
                x,
                y,
                w,
                h,
                parent,
                id > 0 ? new HMENU((nint)id) : HMENU.Null,
                hInst,
                null);
        }
    }

    private static LRESULT DefaultWndProc(HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam) =>
        PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);

    public void Dispose()
    {
        if (_threadId != 0)
        {
            _ = PInvoke.PostThreadMessage(_threadId, WmQuit, default, default);
            _thread.Join(TimeSpan.FromSeconds(3));
        }

        _ready.Dispose();
    }
}
