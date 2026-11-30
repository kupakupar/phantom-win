using System;
using System.Drawing;
using System.Drawing.Text;
using System.Threading;
using System.Windows.Forms;
using Fixture.Shared;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.HiDpi;
using Windows.Win32.UI.WindowsAndMessaging;

namespace Fixture.Sentinel;

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        FixtureOptions options = FixtureOptions.Parse(args, "Fixture.Sentinel");
        ApplyProcessDpiMode(options.DpiMode);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        EventLogWriter eventLogger = new(options.EventsFile);
        using SentinelHost host = new(options, eventLogger);
        return host.Run();
    }

    private static unsafe void ApplyProcessDpiMode(FixtureDpiMode mode)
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

internal sealed class SentinelHost : IFixtureBehaviorHost, IDisposable
{
    private const int WmGetObject = 0x003D;
    private const int WmActivate = 0x0006;
    private const int WmKillFocus = 0x0008;
    private const int WaInactive = 0;

    private readonly FixtureOptions _options;
    private readonly EventLogWriter _eventLogger;
    private readonly StopFileWatcher _stopWatcher;
    private readonly FixtureBehaviorRunner _behaviorRunner;
    private readonly ApplicationContext _appContext;
    private SentinelForm _form;
    private Form? _activeModal;
    private int _deactivationCount;
    private int _readyCompleted;
    private bool _isRecreating;

    public SentinelHost(FixtureOptions options, EventLogWriter eventLogger)
    {
        _options = options;
        _eventLogger = eventLogger;
        _stopWatcher = new StopFileWatcher(options.StopFile, RequestGracefulExit);
        _behaviorRunner = new FixtureBehaviorRunner(options, this, _stopWatcher);
        _form = CreateForm();
        _appContext = new ApplicationContext(_form);
    }

    public nint MainHwnd => _form.IsHandleCreated ? _form.Handle : 0;

    public int Run()
    {
        Application.Run(_appContext);
        return 0;
    }

    private SentinelForm CreateForm()
    {
        SentinelForm form = new(this, _options);
        form.FormClosed += (_, _) =>
        {
            if (!_isRecreating)
            {
                _stopWatcher.NotifyExternalShutdown();
                _appContext.ExitThread();
            }
        };
        return form;
    }

    internal void OnFormShownAndPainted(SentinelForm form)
    {
        if (!ReferenceEquals(form, _form))
        {
            return;
        }

        if (_options.WindowState == FixtureWindowState.Normal)
        {
            ForceForeground(form.Handle);
        }

        Interlocked.Exchange(ref _readyCompleted, 1);

        ReadyPayload payload = BuildReadyPayload(form.Handle, form.Text);
        ReadyFileWriter.WriteAtomic(_options.ReadyFile, payload);
        _behaviorRunner.ScheduleAutoTriggerIfEnabled();
    }

    internal void OnFormDeactivatedMessage(nint hwnd, int msg, nint wParam)
    {
        if (Volatile.Read(ref _readyCompleted) == 0 || _stopWatcher.IsStopRequested || _isRecreating)
        {
            return;
        }

        if (msg == WmActivate)
        {
            int state = unchecked((int)(wParam.ToInt64() & 0xFFFF));
            if (state == WaInactive)
            {
                Interlocked.Increment(ref _deactivationCount);
                _eventLogger.Append("WM_ACTIVATE_INACTIVE", hwnd.ToInt64());
                _form.Invalidate();
            }
        }
        else if (msg == WmKillFocus)
        {
            _eventLogger.Append("WM_KILLFOCUS", hwnd.ToInt64());
        }
    }

    internal void MaybeHangProvider()
    {
        if (Volatile.Read(ref _readyCompleted) != 0 &&
            _options.Behavior.Kind == FixtureBehaviorKind.HangProvider &&
            !_stopWatcher.IsStopRequested)
        {
            _stopWatcher.StopSignal.Wait(Math.Max(0, _options.Behavior.ParameterMs));
        }
    }

    internal int DeactivationCount => Volatile.Read(ref _deactivationCount);

    public void PostToUiThread(Action action)
    {
        SentinelForm form = _form;
        if (form.IsDisposed)
        {
            return;
        }

        if (form.InvokeRequired)
        {
            try
            {
                form.BeginInvoke(action);
            }
            catch (ObjectDisposedException)
            {
            }
            catch (InvalidOperationException)
            {
            }
        }
        else
        {
            action();
        }
    }

    public unsafe nint GetForegroundHwnd() => (nint)PInvoke.GetForegroundWindow().Value;

    public bool IsValidWindow(nint hwnd) => hwnd != 0 && PInvoke.IsWindow((HWND)hwnd);

    public unsafe void ForceForeground(nint hwnd)
    {
        if (hwnd == 0 || !PInvoke.IsWindow((HWND)hwnd))
        {
            return;
        }

        HWND target = (HWND)hwnd;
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
        using Form helper = new()
        {
            Text = $"{_options.Title} - Bounce",
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(_options.Bounds.X + 40, _options.Bounds.Y + 40, 260, 120),
            ShowInTaskbar = false
        };

        System.Windows.Forms.Timer timer = new() { Interval = 60 };
        helper.Shown += (_, _) =>
        {
            ForceForeground(helper.Handle);
            timer.Start();
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            timer.Dispose();
            helper.Close();
        };

        helper.ShowDialog(_form);
        onComplete();
    }

    public void ShowDelayedModal(string title, string message)
    {
        if (_form.IsDisposed || _stopWatcher.IsStopRequested)
        {
            return;
        }

        using Form modal = new()
        {
            Text = title,
            StartPosition = FormStartPosition.CenterParent,
            FormBorderStyle = FormBorderStyle.FixedDialog,
            MinimizeBox = false,
            MaximizeBox = false,
            Size = new Size(360, 160),
            TopMost = true
        };

        Label label = new()
        {
            Text = message,
            Dock = DockStyle.Fill,
            TextAlign = ContentAlignment.MiddleCenter,
            Padding = new Padding(12)
        };
        Button okButton = new()
        {
            Text = "确定",
            Dock = DockStyle.Bottom,
            Height = 36,
            DialogResult = DialogResult.OK
        };
        modal.Controls.Add(label);
        modal.Controls.Add(okButton);
        modal.AcceptButton = okButton;

        modal.Shown += (_, _) => ForceForeground(modal.Handle);

        _activeModal = modal;
        try
        {
            modal.ShowDialog(_form);
        }
        finally
        {
            _activeModal = null;
        }

        if (_stopWatcher.IsStopRequested && !_form.IsDisposed)
        {
            _form.Close();
        }
    }

    public void WriteClipboard(string text)
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            try
            {
                Clipboard.SetText(text, TextDataFormat.UnicodeText);
                return;
            }
            catch
            {
                Thread.Sleep(10);
            }
        }
    }

    public void RecreateWindow()
    {
        if (_stopWatcher.IsStopRequested)
        {
            return;
        }

        SentinelForm oldForm = _form;
        _isRecreating = true;
        try
        {
            Interlocked.Exchange(ref _readyCompleted, 0);
            SentinelForm newForm = CreateForm();
            _form = newForm;
            _appContext.MainForm = newForm;
            newForm.Show();
            oldForm.Close();
            oldForm.Dispose();
        }
        finally
        {
            _isRecreating = false;
        }
    }

    private void RequestGracefulExit()
    {
        PostToUiThread(() =>
        {
            if (_activeModal is { IsDisposed: false })
            {
                _activeModal.Close();
            }

            if (!_form.IsDisposed)
            {
                _form.Close();
            }
        });
    }

    private ReadyPayload BuildReadyPayload(nint hwnd, string title)
    {
        PInvoke.GetWindowRect((HWND)hwnd, out RECT rect);
        Point origin = default;
        PInvoke.ClientToScreen((HWND)hwnd, ref origin);
        int dpi = checked((int)PInvoke.GetDpiForWindow((HWND)hwnd));
        if (dpi <= 0)
        {
            dpi = 96;
        }

        return new ReadyPayload(
            Environment.ProcessId,
            hwnd.ToInt64(),
            title,
            new ReadyBounds(rect.left, rect.top, rect.right, rect.bottom),
            new ReadyPoint(origin.X, origin.Y),
            dpi,
            _options.Behavior.RawValue);
    }

    public void Dispose()
    {
        _behaviorRunner.Dispose();
        _stopWatcher.Dispose();
    }

    internal sealed class SentinelForm : Form
    {
        private readonly SentinelHost _host;
        private readonly FixtureOptions _options;
        private readonly Font _mainFont;
        private bool _paintedOnce;
        private bool _readyPosted;

        public SentinelForm(SentinelHost host, FixtureOptions options)
        {
            _host = host;
            _options = options;

            Text = options.Title;
            StartPosition = FormStartPosition.Manual;
            AutoScaleMode = AutoScaleMode.None;
            DoubleBuffered = true;
            TopMost = options.WindowState != FixtureWindowState.Offscreen;
            BackColor = Color.FromArgb(24, 30, 42);
            ForeColor = Color.White;
            _mainFont = new Font("Microsoft YaHei UI", 14f, FontStyle.Bold, GraphicsUnit.Point);
            Font = _mainFont;

            int virtualLeft = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
            int virtualWidth = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
            ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(options, virtualLeft, virtualWidth);
            Bounds = new Rectangle(target.Left, target.Top, target.Right - target.Left, target.Bottom - target.Top);

            if (options.WindowState == FixtureWindowState.Minimized)
            {
                WindowState = FormWindowState.Minimized;
            }
        }

        protected override bool ShowWithoutActivation => _options.WindowState != FixtureWindowState.Normal;

        protected override void Dispose(bool disposing)
        {
            if (disposing)
            {
                _mainFont.Dispose();
            }

            base.Dispose(disposing);
        }

        protected override unsafe void OnShown(EventArgs e)
        {
            base.OnShown(e);

            int virtualLeft = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_XVIRTUALSCREEN);
            int virtualWidth = PInvoke.GetSystemMetrics(SYSTEM_METRICS_INDEX.SM_CXVIRTUALSCREEN);
            ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(_options, virtualLeft, virtualWidth);

            if (_options.WindowState == FixtureWindowState.Minimized)
            {
                PInvoke.ShowWindow((HWND)Handle, SHOW_WINDOW_CMD.SW_SHOWMINNOACTIVE);
                BeginInvoke(NotifyReadyOnce);
                return;
            }

            HWND insertAfter = _options.WindowState == FixtureWindowState.Normal
                ? new HWND((nint)(-1))
                : new HWND(0);
            PInvoke.SetWindowPos(
                (HWND)Handle,
                insertAfter,
                target.Left,
                target.Top,
                target.Right - target.Left,
                target.Bottom - target.Top,
                SET_WINDOW_POS_FLAGS.SWP_SHOWWINDOW);

            Invalidate();
            Update();

            if (!_paintedOnce)
            {
                _paintedOnce = true;
            }

            BeginInvoke(NotifyReadyOnce);
        }

        protected override void OnPaint(PaintEventArgs e)
        {
            base.OnPaint(e);
            _paintedOnce = true;

            e.Graphics.TextRenderingHint = TextRenderingHint.ClearTypeGridFit;
            string statusText = $"Sentinel Foreground Cover (Deactivations: {_host.DeactivationCount})";
            using StringFormat sf = new()
            {
                Alignment = StringAlignment.Center,
                LineAlignment = StringAlignment.Center
            };
            using SolidBrush textBrush = new(Color.White);
            e.Graphics.DrawString(statusText, Font, textBrush, ClientRectangle, sf);

            using Font subFont = new("Consolas", 9.5f, FontStyle.Regular, GraphicsUnit.Point);
            using SolidBrush subBrush = new(Color.FromArgb(180, 198, 220));
            string detail = $"PID={Environment.ProcessId}  HWND=0x{Handle.ToInt64():X}  DPI={DeviceDpi}";
            Rectangle footerRect = new(0, ClientSize.Height - 40, ClientSize.Width, 32);
            e.Graphics.DrawString(detail, subFont, subBrush, footerRect, sf);
        }

        protected override void OnClick(EventArgs e)
        {
            base.OnClick(e);
            _host._behaviorRunner.TriggerOnPrimaryInvoke();
        }

        protected override void WndProc(ref Message m)
        {
            if (m.Msg == WmGetObject)
            {
                _host.MaybeHangProvider();
            }
            else if (m.Msg is WmActivate or WmKillFocus)
            {
                _host.OnFormDeactivatedMessage(Handle, m.Msg, m.WParam);
            }

            base.WndProc(ref m);
        }

        private void NotifyReadyOnce()
        {
            if (_readyPosted || IsDisposed)
            {
                return;
            }

            _readyPosted = true;
            _host.OnFormShownAndPainted(this);
        }
    }
}
