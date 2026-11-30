using System;
using System.Drawing;
using System.Threading;
using System.Windows.Forms;

namespace Fixture.Shared;

internal sealed class WinFormsLifecycleHost : IFixtureBehaviorHost, IDisposable
{
    private readonly FixtureOptions _options;
    private readonly EventLogWriter _eventLogger;
    private readonly StopFileWatcher _stopWatcher;
    private readonly FixtureBehaviorRunner _behaviorRunner;
    private readonly Func<WinFormsLifecycleHost, Form> _formFactory;
    private readonly Func<Form, ReadyPayload> _payloadFactory;
    private readonly ApplicationContext _appContext;
    private Form _form;
    private Form? _activeModal;
    private int _readyCompleted;
    private bool _isRecreating;

    public WinFormsLifecycleHost(
        FixtureOptions options,
        EventLogWriter eventLogger,
        Func<WinFormsLifecycleHost, Form> formFactory,
        Func<Form, ReadyPayload>? payloadFactory = null)
    {
        _options = options;
        _eventLogger = eventLogger;
        _formFactory = formFactory;
        _payloadFactory = payloadFactory ?? (f => Win32SharedInterop.BuildReadyPayload(f.Handle, f.Text, _options));
        _stopWatcher = new StopFileWatcher(options.StopFile, RequestGracefulExit);
        _behaviorRunner = new FixtureBehaviorRunner(options, this, _stopWatcher);
        _form = CreateForm();
        _appContext = new ApplicationContext(_form);
    }

    public nint MainHwnd => _form.IsHandleCreated ? _form.Handle : 0;

    public FixtureOptions Options => _options;

    public int Run()
    {
        Application.Run(_appContext);
        return 0;
    }

    public void TriggerPrimaryInvoke()
    {
        _behaviorRunner.TriggerOnPrimaryInvoke();
    }

    public void HandleWndProc(Form form, ref Message m)
    {
        if (!ReferenceEquals(form, _form))
        {
            return;
        }

        if (m.Msg == Win32SharedInterop.WmGetObject)
        {
            if (Volatile.Read(ref _readyCompleted) != 0 &&
                _options.Behavior.Kind == FixtureBehaviorKind.HangProvider &&
                !_stopWatcher.IsStopRequested)
            {
                _stopWatcher.StopSignal.Wait(Math.Max(0, _options.Behavior.ParameterMs));
            }
            return;
        }

        if (Volatile.Read(ref _readyCompleted) == 0 || _stopWatcher.IsStopRequested || _isRecreating)
        {
            return;
        }

        if (m.Msg == Win32SharedInterop.WmActivate)
        {
            int state = unchecked((int)(m.WParam.ToInt64() & 0xFFFF));
            if (state == Win32SharedInterop.WaInactive)
            {
                _eventLogger.Append("WM_ACTIVATE_INACTIVE", form.Handle.ToInt64());
            }
        }
        else if (m.Msg == Win32SharedInterop.WmKillFocus)
        {
            _eventLogger.Append("WM_KILLFOCUS", form.Handle.ToInt64());
        }
    }

    public void ConfigureInitialGeometry(Form form)
    {
        form.Text = _options.Title;
        form.StartPosition = FormStartPosition.Manual;
        form.AutoScaleMode = AutoScaleMode.None;

        int virtualLeft = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmXVirtualScreen);
        int virtualWidth = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmCxVirtualScreen);
        ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(_options, virtualLeft, virtualWidth);
        form.Bounds = new Rectangle(target.Left, target.Top, target.Right - target.Left, target.Bottom - target.Top);

        if (_options.WindowState == FixtureWindowState.Minimized)
        {
            form.WindowState = FormWindowState.Minimized;
        }
    }

    public void HandleShown(Form form)
    {
        if (!ReferenceEquals(form, _form))
        {
            return;
        }

        if (_options.WindowState == FixtureWindowState.Minimized)
        {
            form.WindowState = FormWindowState.Minimized;
            form.BeginInvoke(() => NotifyReadyOnce(form));
            return;
        }

        int virtualLeft = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmXVirtualScreen);
        int virtualWidth = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmCxVirtualScreen);
        ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(_options, virtualLeft, virtualWidth);
        Win32SharedInterop.SetWindowPos(
            form.Handle,
            0,
            target.Left,
            target.Top,
            target.Right - target.Left,
            target.Bottom - target.Top,
            Win32SharedInterop.SwpNoZOrder | Win32SharedInterop.SwpNoActivate | Win32SharedInterop.SwpShowWindow);

        form.Invalidate(true);
        form.Update();
        form.BeginInvoke(() => NotifyReadyOnce(form));
    }

    private void NotifyReadyOnce(Form form)
    {
        if (!ReferenceEquals(form, _form) || form.IsDisposed)
        {
            return;
        }

        if (Interlocked.Exchange(ref _readyCompleted, 1) != 0)
        {
            return;
        }

        ReadyPayload payload = _payloadFactory(form);
        ReadyFileWriter.WriteAtomic(_options.ReadyFile, payload);
        _behaviorRunner.ScheduleAutoTriggerIfEnabled();
    }

    private Form CreateForm()
    {
        Form form = _formFactory(this);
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

    public void PostToUiThread(Action action)
    {
        Form form = _form;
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

    public nint GetForegroundHwnd() => Win32SharedInterop.GetForegroundWindow();

    public bool IsValidWindow(nint hwnd) => hwnd != 0 && Win32SharedInterop.IsWindow(hwnd);

    public void ForceForeground(nint hwnd) => Win32SharedInterop.ForceForeground(hwnd);

    public void ShowBounceHelperWindowAndBounceBack(Action onComplete)
    {
        if (_form.IsDisposed || _stopWatcher.IsStopRequested)
        {
            return;
        }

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

        Form oldForm = _form;
        _isRecreating = true;
        try
        {
            Interlocked.Exchange(ref _readyCompleted, 0);
            Form newForm = CreateForm();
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

    public void Dispose()
    {
        _behaviorRunner.Dispose();
        _stopWatcher.Dispose();
    }
}
