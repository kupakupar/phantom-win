using System.Collections.Concurrent;
using System.Diagnostics;
using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;
using System.Text.Json;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;
using Xunit;

namespace PhantomWin.Tests.Capture;

[CollectionDefinition("CaptureSequential", DisableParallelization = true)]
public sealed class CaptureSequentialCollection
{
}

internal static class TestWin32
{
    public const uint GrGdiObjects = 0;
    public const uint GrUserObjects = 1;

    public const uint WsPopup = 0x80000000;
    public const uint WsVisible = 0x10000000;
    public const uint WsExToolWindow = 0x00000080;
    public const uint WsExNoActivate = 0x08000000;

    public const uint WmQuit = 0x0012;
    public const uint WmPaint = 0x000F;
    public const uint WmDestroy = 0x0002;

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

    [StructLayout(LayoutKind.Sequential)]
    public struct MSG
    {
        public nint hwnd;
        public uint message;
        public nuint wParam;
        public nint lParam;
        public uint time;
        public POINT pt;
    }

    [StructLayout(LayoutKind.Sequential)]
    public struct PAINTSTRUCT
    {
        public nint hdc;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fErase;
        public RECT rcPaint;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fRestore;
        [MarshalAs(UnmanagedType.Bool)]
        public bool fIncUpdate;
        [MarshalAs(UnmanagedType.ByValArray, SizeConst = 32)]
        public byte[]? rgbReserved;
    }

    [UnmanagedFunctionPointer(CallingConvention.StdCall)]
    public delegate nint WndProcDelegate(nint hwnd, uint msg, nuint wParam, nint lParam);

    [StructLayout(LayoutKind.Sequential, CharSet = CharSet.Unicode)]
    public struct WNDCLASSEXW
    {
        public uint cbSize;
        public uint style;
        public nint lpfnWndProc;
        public int cbClsExtra;
        public int cbWndExtra;
        public nint hInstance;
        public nint hIcon;
        public nint hCursor;
        public nint hbrBackground;
        public nint lpszMenuName;
        public nint lpszClassName;
        public nint hIconSm;
    }

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetProcessDpiAwarenessContext(nint value);

    [DllImport("user32.dll")]
    public static extern nint GetForegroundWindow();

    [DllImport("user32.dll")]
    public static extern uint GetGuiResources(nint hProcess, uint uiFlags);

    [DllImport("kernel32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint GetModuleHandleW(string? lpModuleName);

    [DllImport("kernel32.dll")]
    public static extern uint GetCurrentThreadId();

    [DllImport("user32.dll", SetLastError = true)]
    public static extern ushort RegisterClassExW(ref WNDCLASSEXW lpwcx);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UnregisterClassW(string lpClassName, nint hInstance);

    [DllImport("user32.dll", CharSet = CharSet.Unicode, SetLastError = true)]
    public static extern nint CreateWindowExW(
        uint dwExStyle,
        string lpClassName,
        string lpWindowName,
        uint dwStyle,
        int x,
        int y,
        int nWidth,
        int nHeight,
        nint hWndParent,
        nint hMenu,
        nint hInstance,
        nint lpParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DestroyWindow(nint hwnd);

    [DllImport("user32.dll")]
    public static extern nint DefWindowProcW(nint hwnd, uint msg, nuint wParam, nint lParam);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool MoveWindow(nint hwnd, int x, int y, int width, int height, [MarshalAs(UnmanagedType.Bool)] bool repaint);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowPos(nint hWnd, nint hWndInsertAfter, int X, int Y, int cx, int cy, uint uFlags);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool SetWindowDisplayAffinity(nint hwnd, uint dwAffinity);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool InvalidateRect(nint hwnd, nint lpRect, [MarshalAs(UnmanagedType.Bool)] bool bErase);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool UpdateWindow(nint hwnd);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool GetClientRect(nint hwnd, out RECT lpRect);

    [DllImport("user32.dll")]
    public static extern nint BeginPaint(nint hwnd, out PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool EndPaint(nint hwnd, ref PAINTSTRUCT lpPaint);

    [DllImport("user32.dll")]
    public static extern int FillRect(nint hdc, ref RECT lprc, nint hbr);

    [DllImport("gdi32.dll")]
    public static extern nint CreateSolidBrush(uint colorBgr);

    [DllImport("gdi32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool DeleteObject(nint ho);

    [DllImport("user32.dll")]
    public static extern int GetMessageW(out MSG lpMsg, nint hwnd, uint wMsgFilterMin, uint wMsgFilterMax);

    [DllImport("user32.dll")]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool TranslateMessage(ref MSG lpMsg);

    [DllImport("user32.dll")]
    public static extern nint DispatchMessageW(ref MSG lpMsg);

    [DllImport("user32.dll", SetLastError = true)]
    [return: MarshalAs(UnmanagedType.Bool)]
    public static extern bool PostThreadMessageW(uint idThread, uint msg, nuint wParam, nint lParam);
}

internal static class CaptureTestBootstrap
{
    private static readonly nint PerMonitorV2 = -4;

    [ModuleInitializer]
    internal static void Initialize()
    {
        try
        {
            _ = TestWin32.SetProcessDpiAwarenessContext(PerMonitorV2);
        }
        catch
        {
        }
    }
}

internal sealed class ManualTimeProvider : TimeProvider
{
    private readonly object _lock = new();
    private readonly List<ManualTimer> _timers = [];
    private DateTimeOffset _utcNow;
    private long _timestamp;

    public ManualTimeProvider(DateTimeOffset? initialUtcNow = null)
    {
        _utcNow = initialUtcNow ?? new DateTimeOffset(2026, 11, 26, 12, 0, 0, TimeSpan.Zero);
        _timestamp = 1_000_000_000;
    }

    public override long TimestampFrequency => 10_000_000; // 100ns ticks

    public override DateTimeOffset GetUtcNow()
    {
        lock (_lock)
        {
            return _utcNow;
        }
    }

    public override long GetTimestamp()
    {
        lock (_lock)
        {
            return _timestamp;
        }
    }

    public void Advance(TimeSpan delta)
    {
        long targetTicks;
        lock (_lock)
        {
            targetTicks = _timestamp + delta.Ticks;
        }

        while (true)
        {
            ManualTimer? nextTimer = null;
            long nextFireTicks = long.MaxValue;

            lock (_lock)
            {
                foreach (ManualTimer timer in _timers)
                {
                    if (!timer.Disposed && timer.NextFireTicks <= targetTicks && timer.NextFireTicks < nextFireTicks)
                    {
                        nextTimer = timer;
                        nextFireTicks = timer.NextFireTicks;
                    }
                }

                if (nextTimer is null)
                {
                    long remaining = targetTicks - _timestamp;
                    if (remaining > 0)
                    {
                        _utcNow = _utcNow.AddTicks(remaining);
                        _timestamp = targetTicks;
                    }

                    break;
                }

                long step = nextFireTicks - _timestamp;
                if (step > 0)
                {
                    _utcNow = _utcNow.AddTicks(step);
                    _timestamp = nextFireTicks;
                }

                nextTimer.AdvanceSchedule(nextFireTicks);
            }

            nextTimer.InvokeCallback();
        }
    }

    public override ITimer CreateTimer(TimerCallback callback, object? state, TimeSpan dueTime, TimeSpan period)
    {
        long nowTicks = GetTimestamp();
        long dueTicks = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : nowTicks + dueTime.Ticks;
        long periodTicks = period == Timeout.InfiniteTimeSpan ? -1 : period.Ticks;

        var timer = new ManualTimer(this, callback, state, dueTicks, periodTicks);
        lock (_lock)
        {
            _timers.Add(timer);
        }

        return timer;
    }

    internal void RemoveTimer(ManualTimer timer)
    {
        lock (_lock)
        {
            _timers.Remove(timer);
        }
    }

    internal sealed class ManualTimer : ITimer
    {
        private readonly ManualTimeProvider _owner;
        private readonly TimerCallback _callback;
        private readonly object? _state;

        public ManualTimer(
            ManualTimeProvider owner,
            TimerCallback callback,
            object? state,
            long nextFireTicks,
            long periodTicks)
        {
            _owner = owner;
            _callback = callback;
            _state = state;
            NextFireTicks = nextFireTicks;
            PeriodTicks = periodTicks;
        }

        public long NextFireTicks { get; private set; }

        public long PeriodTicks { get; private set; }

        public bool Disposed { get; private set; }

        public bool Change(TimeSpan dueTime, TimeSpan period)
        {
            if (Disposed)
            {
                return false;
            }

            long now = _owner.GetTimestamp();
            NextFireTicks = dueTime == Timeout.InfiniteTimeSpan ? long.MaxValue : now + dueTime.Ticks;
            PeriodTicks = period == Timeout.InfiniteTimeSpan ? -1 : period.Ticks;
            return true;
        }

        public void AdvanceSchedule(long firedAtTicks)
        {
            if (Disposed)
            {
                return;
            }

            NextFireTicks = PeriodTicks > 0 ? firedAtTicks + PeriodTicks : long.MaxValue;
        }

        public void InvokeCallback()
        {
            if (Disposed)
            {
                return;
            }

            _callback(_state);
        }

        public void Dispose()
        {
            Disposed = true;
            _owner.RemoveTimer(this);
        }

        public ValueTask DisposeAsync()
        {
            Dispose();
            return ValueTask.CompletedTask;
        }
    }
}

/// <summary>
/// 离屏非激活 Win32 测试窗口：
/// - 始终使用 WS_EX_NOACTIVATE | WS_EX_TOOLWINDOW 置于离屏坐标（如 -2400,-2400）；
/// - 绝对不调用 ShowWindow / SetForegroundWindow，Wave 1 下零桌面污染；
/// - 支持测试真实 WDA_EXCLUDEFROMCAPTURE、WDA_MONITOR、移动/缩放、Chromium 类名自动检测。
/// </summary>
internal sealed class OffscreenTestWindow : IDisposable
{
    public const uint WdaNone = 0x00000000;
    public const uint WdaMonitor = 0x00000001;
    public const uint WdaExcludeFromCapture = 0x00000011;

    private const uint WmInvokeAction = 0x8000 + 42;

    private readonly string _className;
    private readonly int _initialX;
    private readonly int _initialY;
    private readonly int _initialWidth;
    private readonly int _initialHeight;
    private readonly TaskCompletionSource<long> _readyTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private readonly Thread _uiThread;
    private readonly TestWin32.WndProcDelegate _wndProcDelegate;
    private readonly ConcurrentQueue<Action> _pendingActions = new();

    private uint _uiThreadId;
    private nint _hwnd;
    private uint _primaryColorBgr = 0x002B78E4;
    private uint _secondaryColorBgr = 0x0034A853;
    private int _disposed;

    public OffscreenTestWindow(
        string? className = null,
        string title = "PhantomWin-Offscreen-Test",
        int x = -2400,
        int y = -2400,
        int width = 320,
        int height = 240)
    {
        _className = className ?? $"PhantomWinCapTest_{Guid.NewGuid():N}";
        Title = title;
        _initialX = x;
        _initialY = y;
        _initialWidth = width;
        _initialHeight = height;
        _wndProcDelegate = WndProc;

        _uiThread = new Thread(UiThreadMain)
        {
            IsBackground = true,
            Name = $"OffscreenTestWnd-{_className}"
        };
        _uiThread.SetApartmentState(ApartmentState.STA);
        _uiThread.Start();

        long hwndValue = _readyTcs.Task.GetAwaiter().GetResult();
        Hwnd = hwndValue;
        Identity = WindowIdentityResolver.ResolveIdentity(hwndValue, hostEpoch: 1, generation: 1)
            ?? throw new InvalidOperationException($"无法解析测试窗口身份: 0x{hwndValue:X}");
    }

    public string Title { get; }

    public long Hwnd { get; }

    public WindowIdentity Identity { get; }

    public static async Task<OffscreenTestWindow> CreateAsync(
        string? className = null,
        string title = "PhantomWin-Offscreen-Test",
        int x = -2400,
        int y = -2400,
        int width = 320,
        int height = 240)
    {
        var window = new OffscreenTestWindow(className, title, x, y, width, height);
        await Task.Delay(40).ConfigureAwait(false);
        return window;
    }

    public Task<bool> MoveAndResizeAsync(int x, int y, int width, int height) =>
        InvokeOnUiAsync(() =>
        {
            bool ok = TestWin32.MoveWindow(_hwnd, x, y, width, height, repaint: true);
            _ = TestWin32.InvalidateRect(_hwnd, 0, bErase: true);
            _ = TestWin32.UpdateWindow(_hwnd);
            return ok;
        });

    public Task<bool> SetDisplayAffinityAsync(uint affinity) =>
        InvokeOnUiAsync(() => TestWin32.SetWindowDisplayAffinity(_hwnd, affinity));

    public Task<bool> SetVisibleAsync(bool visible) =>
        InvokeOnUiAsync(() =>
        {
            const uint SwpNoMove = 0x0002;
            const uint SwpNoSize = 0x0001;
            const uint SwpNoZOrder = 0x0004;
            const uint SwpNoActivate = 0x0010;
            const uint SwpShowWindow = 0x0040;
            const uint SwpHideWindow = 0x0080;
            return TestWin32.SetWindowPos(
                _hwnd,
                0,
                0,
                0,
                0,
                0,
                SwpNoMove | SwpNoSize | SwpNoZOrder | SwpNoActivate | (visible ? SwpShowWindow : SwpHideWindow));
        });

    public Task RepaintWithColorsAsync(uint primaryBgr, uint secondaryBgr) =>
        InvokeOnUiAsync(() =>
        {
            _primaryColorBgr = primaryBgr;
            _secondaryColorBgr = secondaryBgr;
            _ = TestWin32.InvalidateRect(_hwnd, 0, bErase: true);
            _ = TestWin32.UpdateWindow(_hwnd);
            return true;
        });

    private Task<T> InvokeOnUiAsync<T>(Func<T> action)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(OffscreenTestWindow));
        }

        var tcs = new TaskCompletionSource<T>(TaskCreationOptions.RunContinuationsAsynchronously);
        _pendingActions.Enqueue(() =>
        {
            try
            {
                tcs.SetResult(action());
            }
            catch (Exception ex)
            {
                tcs.SetException(ex);
            }
        });
        _ = TestWin32.PostThreadMessageW(_uiThreadId, WmInvokeAction, 0, 0);
        return tcs.Task;
    }

    private unsafe void UiThreadMain()
    {
        nint hwnd = 0;
        nint hInstance = TestWin32.GetModuleHandleW(null);
        bool registered = false;

        try
        {
            _uiThreadId = TestWin32.GetCurrentThreadId();
            nint wndProcPtr = Marshal.GetFunctionPointerForDelegate(_wndProcDelegate);

            fixed (char* pClassName = _className)
            {
                var wc = new TestWin32.WNDCLASSEXW
                {
                    cbSize = (uint)sizeof(TestWin32.WNDCLASSEXW),
                    lpfnWndProc = wndProcPtr,
                    hInstance = hInstance,
                    lpszClassName = (nint)pClassName
                };

                ushort atom = TestWin32.RegisterClassExW(ref wc);
                if (atom == 0)
                {
                    int err = Marshal.GetLastPInvokeError();
                    const int ErrorClassAlreadyExists = 1410;
                    if (err != ErrorClassAlreadyExists)
                    {
                        throw new InvalidOperationException($"RegisterClassExW('{_className}') 失败: Win32={err}");
                    }
                }
                else
                {
                    registered = true;
                }
            }

            // WS_POPUP | WS_VISIBLE 配合 WS_EX_NOACTIVATE 在离屏直接创建，无需 ShowWindow 且不抢前台。
            hwnd = TestWin32.CreateWindowExW(
                TestWin32.WsExNoActivate | TestWin32.WsExToolWindow,
                _className,
                Title,
                TestWin32.WsPopup | TestWin32.WsVisible,
                _initialX,
                _initialY,
                _initialWidth,
                _initialHeight,
                0,
                0,
                hInstance,
                0);

            if (hwnd == 0)
            {
                int err = Marshal.GetLastPInvokeError();
                throw new InvalidOperationException($"CreateWindowExW('{_className}') 失败: Win32={err}");
            }

            _hwnd = hwnd;
            _ = TestWin32.UpdateWindow(hwnd);
            _readyTcs.SetResult(hwnd.ToInt64());

            while (TestWin32.GetMessageW(out TestWin32.MSG msg, 0, 0, 0) > 0)
            {
                if (msg.message == WmInvokeAction)
                {
                    while (_pendingActions.TryDequeue(out Action? act))
                    {
                        act();
                    }

                    continue;
                }

                _ = TestWin32.TranslateMessage(ref msg);
                _ = TestWin32.DispatchMessageW(ref msg);
            }
        }
        catch (Exception ex)
        {
            _readyTcs.TrySetException(ex);
        }
        finally
        {
            if (hwnd != 0)
            {
                _ = TestWin32.DestroyWindow(hwnd);
            }

            if (registered)
            {
                _ = TestWin32.UnregisterClassW(_className, hInstance);
            }

            GC.KeepAlive(_wndProcDelegate);
        }
    }

    private nint WndProc(nint hwnd, uint msg, nuint wParam, nint lParam)
    {
        if (msg == TestWin32.WmPaint)
        {
            nint hdc = TestWin32.BeginPaint(hwnd, out TestWin32.PAINTSTRUCT ps);
            try
            {
                _ = TestWin32.GetClientRect(hwnd, out TestWin32.RECT clientRect);
                nint bgBrush = TestWin32.CreateSolidBrush(_primaryColorBgr);
                nint stripeBrush = TestWin32.CreateSolidBrush(_secondaryColorBgr);
                try
                {
                    _ = TestWin32.FillRect(hdc, ref clientRect, bgBrush);
                    var stripe = new TestWin32.RECT
                    {
                        Left = clientRect.Left + 16,
                        Top = clientRect.Top + 16,
                        Right = Math.Max(clientRect.Left + 32, clientRect.Right - 16),
                        Bottom = Math.Min(clientRect.Bottom, clientRect.Top + 72)
                    };
                    _ = TestWin32.FillRect(hdc, ref stripe, stripeBrush);
                }
                finally
                {
                    _ = TestWin32.DeleteObject(bgBrush);
                    _ = TestWin32.DeleteObject(stripeBrush);
                }
            }
            finally
            {
                _ = TestWin32.EndPaint(hwnd, ref ps);
            }

            return 0;
        }

        if (msg == TestWin32.WmDestroy)
        {
            return 0;
        }

        return TestWin32.DefWindowProcW(hwnd, msg, wParam, lParam);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        if (_uiThreadId != 0)
        {
            _ = TestWin32.PostThreadMessageW(_uiThreadId, TestWin32.WmQuit, 0, 0);
            if (_uiThread.IsAlive)
            {
                _uiThread.Join(3000);
            }
        }
    }
}

/// <summary>
/// 离屏 Fixture.Wpf 测试会话管理器，强制 --bounds -2400,-2400,520,400 确保 Wave 1 零桌面污染。
/// </summary>
internal sealed class OffscreenFixtureWpfSession : IAsyncDisposable, IDisposable
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        PropertyNameCaseInsensitive = true
    };

    private readonly string _sessionDir;
    private readonly string _readyFile;
    private readonly string _stopFile;
    private readonly Process _process;
    private int _disposed;

    private OffscreenFixtureWpfSession(
        string sessionDir,
        string readyFile,
        string stopFile,
        Process process,
        WindowIdentity identity)
    {
        _sessionDir = sessionDir;
        _readyFile = readyFile;
        _stopFile = stopFile;
        _process = process;
        Identity = identity;
    }

    public WindowIdentity Identity { get; }

    public long Hwnd => Identity.Hwnd;

    public static async Task<OffscreenFixtureWpfSession> StartAsync(
        string title = "M2-Capture-Fixture-Wpf",
        string state = "normal",
        string bounds = "-2400,-2400,520,400",
        CancellationToken ct = default)
    {
        string repoRoot = CaptureTestPaths.FindRepoRoot();
        string fixtureExe = CaptureTestPaths.ResolveFixtureWpfExe(repoRoot);
        string sessionDir = Path.Combine(Path.GetTempPath(), $"PhantomWin.CapTest.{Guid.NewGuid():N}");
        Directory.CreateDirectory(sessionDir);

        string readyFile = Path.Combine(sessionDir, "ready.json");
        string stopFile = Path.Combine(sessionDir, "stop.signal");

        var psi = new ProcessStartInfo
        {
            FileName = fixtureExe,
            UseShellExecute = false,
            CreateNoWindow = true,
            WorkingDirectory = Path.GetDirectoryName(fixtureExe) ?? sessionDir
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
        psi.ArgumentList.Add("--behavior");
        psi.ArgumentList.Add("none");

        Process proc = Process.Start(psi)
            ?? throw new InvalidOperationException($"无法启动 Fixture.Wpf: {fixtureExe}");

        try
        {
            var sw = Stopwatch.StartNew();
            FixtureReadyDto? ready = null;
            while (sw.ElapsedMilliseconds < 12000)
            {
                ct.ThrowIfCancellationRequested();
                if (proc.HasExited)
                {
                    throw new InvalidOperationException($"Fixture.Wpf 提前退出 ExitCode={proc.ExitCode}");
                }

                if (File.Exists(readyFile))
                {
                    try
                    {
                        string json = await File.ReadAllTextAsync(readyFile, ct).ConfigureAwait(false);
                        FixtureReadyDto? parsed = JsonSerializer.Deserialize<FixtureReadyDto>(json, JsonOptions);
                        if (parsed is not null && parsed.Hwnd != 0)
                        {
                            ready = parsed;
                            break;
                        }
                    }
                    catch (IOException)
                    {
                    }
                    catch (JsonException)
                    {
                    }
                }

                await Task.Delay(25, ct).ConfigureAwait(false);
            }

            if (ready is null)
            {
                throw new TimeoutException($"等待 Fixture.Wpf ReadyFile 超时: {readyFile}");
            }

            await Task.Delay(80, ct).ConfigureAwait(false);

            WindowIdentity identity = WindowIdentityResolver.ResolveIdentity(ready.Hwnd, hostEpoch: 1, generation: 1)
                ?? throw new InvalidOperationException($"无法解析 Fixture.Wpf 窗口身份: 0x{ready.Hwnd:X}");

            return new OffscreenFixtureWpfSession(sessionDir, readyFile, stopFile, proc, identity);
        }
        catch
        {
            try
            {
                if (!proc.HasExited)
                {
                    proc.Kill(entireProcessTree: true);
                }
            }
            catch
            {
            }

            proc.Dispose();
            TryDeleteDirectory(sessionDir);
            throw;
        }
    }

    public async Task StopAndWaitAsync()
    {
        try
        {
            if (!File.Exists(_stopFile))
            {
                await File.WriteAllTextAsync(_stopFile, "stop").ConfigureAwait(false);
            }
        }
        catch
        {
        }

        if (!_process.HasExited)
        {
            using var cts = new CancellationTokenSource(5000);
            try
            {
                await _process.WaitForExitAsync(cts.Token).ConfigureAwait(false);
            }
            catch (OperationCanceledException)
            {
                try
                {
                    _process.Kill(entireProcessTree: true);
                    _process.WaitForExit(2000);
                }
                catch
                {
                }
            }
        }
    }

    public async ValueTask DisposeAsync()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            await StopAndWaitAsync().ConfigureAwait(false);
        }
        finally
        {
            _process.Dispose();
            TryDeleteDirectory(_sessionDir);
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        try
        {
            if (!File.Exists(_stopFile))
            {
                File.WriteAllText(_stopFile, "stop");
            }
        }
        catch
        {
        }

        try
        {
            if (!_process.HasExited && !_process.WaitForExit(3000))
            {
                _process.Kill(entireProcessTree: true);
                _process.WaitForExit(2000);
            }
        }
        catch
        {
        }
        finally
        {
            _process.Dispose();
            TryDeleteDirectory(_sessionDir);
        }
    }

    private static void TryDeleteDirectory(string dir)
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

    private sealed record FixtureReadyDto(int Pid, long Hwnd, string Title, int Dpi, string Behavior);
}

internal static class CaptureTestPaths
{
    public static string FindRepoRoot()
    {
        foreach (string start in new[] { AppContext.BaseDirectory, Directory.GetCurrentDirectory() })
        {
            if (string.IsNullOrWhiteSpace(start))
            {
                continue;
            }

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

    public static string ResolveFixtureWpfExe(string repoRoot)
    {
        string projectDir = Path.Combine(repoRoot, "tests", "Fixtures", "Fixture.Wpf");
        string[] candidates =
        [
            Path.Combine(projectDir, "bin", "Release", "net10.0-windows10.0.26100.0", "Fixture.Wpf.exe"),
            Path.Combine(projectDir, "bin", "x64", "Release", "net10.0-windows10.0.26100.0", "Fixture.Wpf.exe"),
            Path.Combine(projectDir, "bin", "Debug", "net10.0-windows10.0.26100.0", "Fixture.Wpf.exe"),
            Path.Combine(projectDir, "bin", "x64", "Debug", "net10.0-windows10.0.26100.0", "Fixture.Wpf.exe")
        ];

        foreach (string candidate in candidates)
        {
            if (File.Exists(candidate))
            {
                return candidate;
            }
        }

        throw new FileNotFoundException(
            $"未找到已构建的 Fixture.Wpf.exe，请先构建 tests/Fixtures/Fixture.Wpf/Fixture.Wpf.csproj -c Release。搜索路径: {projectDir}");
    }
}

internal static class PngTestDecoder
{
    public static async Task<(int Width, int Height, byte[] BgraPixels)> DecodeBase64PngAsync(string base64Png)
    {
        byte[] pngBytes = Convert.FromBase64String(base64Png);
        using var ras = new InMemoryRandomAccessStream();
        using (var writer = new DataWriter(ras))
        {
            writer.WriteBytes(pngBytes);
            await writer.StoreAsync().AsTask().ConfigureAwait(false);
            await writer.FlushAsync().AsTask().ConfigureAwait(false);
            _ = writer.DetachStream();
        }

        ras.Seek(0);
        BitmapDecoder decoder = await BitmapDecoder.CreateAsync(BitmapDecoder.PngDecoderId, ras).AsTask().ConfigureAwait(false);
        PixelDataProvider provider = await decoder.GetPixelDataAsync(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            new BitmapTransform(),
            ExifOrientationMode.IgnoreExifOrientation,
            ColorManagementMode.DoNotColorManage).AsTask().ConfigureAwait(false);

        byte[] pixels = provider.DetachPixelData();
        return ((int)decoder.PixelWidth, (int)decoder.PixelHeight, pixels);
    }

    public static bool HasNonUniformPixels(ReadOnlySpan<byte> bgraPixels)
    {
        if (bgraPixels.Length < 8)
        {
            return false;
        }

        ReadOnlySpan<uint> pixels = MemoryMarshal.Cast<byte, uint>(bgraPixels);
        uint first = pixels[0];
        for (int i = 1; i < pixels.Length; i += 4)
        {
            if (pixels[i] != first)
            {
                return true;
            }
        }

        return false;
    }

    public static double Percentile(List<double> samples, double quantile)
    {
        Assert.NotEmpty(samples);
        var sorted = samples.OrderBy(x => x).ToList();
        int idx = (int)Math.Ceiling(quantile * sorted.Count) - 1;
        return sorted[Math.Clamp(idx, 0, sorted.Count - 1)];
    }
}
