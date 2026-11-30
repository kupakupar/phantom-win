using System;
using System.Windows;
using System.Windows.Interop;
using System.Windows.Threading;
using Fixture.Shared;

namespace Fixture.Wpf;

public static class Program
{
    [STAThread]
    public static int Main(string[] args)
    {
        FixtureOptions options = FixtureOptions.Parse(args, "Fixture.Wpf");
        Win32SharedInterop.ApplyProcessDpiMode(options.DpiMode);

        App app = new();
        app.InitializeComponent();
        app.ShutdownMode = ShutdownMode.OnExplicitShutdown;

        EventLogWriter eventLogger = new(options.EventsFile);
        using WpfHost host = new(app, options, eventLogger);
        return host.Run();
    }
}

internal sealed class WpfHost : IFixtureBehaviorHost, IDisposable
{
    private readonly App _app;
    private readonly FixtureOptions _options;
    private readonly EventLogWriter _eventLogger;
    private readonly StopFileWatcher _stopWatcher;
    private readonly FixtureBehaviorRunner _behaviorRunner;
    private MainWindow _window;
    private Window? _activeModal;
    private int _readyCompleted;
    private bool _isRecreating;

    public WpfHost(App app, FixtureOptions options, EventLogWriter eventLogger)
    {
        _app = app;
        _options = options;
        _eventLogger = eventLogger;
        _stopWatcher = new StopFileWatcher(options.StopFile, RequestGracefulExit);
        _behaviorRunner = new FixtureBehaviorRunner(options, this, _stopWatcher);
        _window = CreateMainWindow();
        _app.MainWindow = _window;
    }

    public FixtureOptions Options => _options;

    public nint MainHwnd
    {
        get
        {
            WindowInteropHelper helper = new(_window);
            return helper.Handle;
        }
    }

    public int Run()
    {
        _window.Show();
        return _app.Run();
    }

    internal void TriggerPrimaryInvoke()
    {
        _behaviorRunner.TriggerOnPrimaryInvoke();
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

    internal void OnWindowMessage(nint hwnd, int msg, nint wParam)
    {
        if (Volatile.Read(ref _readyCompleted) == 0 || _stopWatcher.IsStopRequested || _isRecreating)
        {
            return;
        }

        if (msg == Win32SharedInterop.WmActivate)
        {
            int state = unchecked((int)(wParam.ToInt64() & 0xFFFF));
            if (state == Win32SharedInterop.WaInactive)
            {
                _eventLogger.Append("WM_ACTIVATE_INACTIVE", hwnd.ToInt64());
            }
        }
        else if (msg == Win32SharedInterop.WmKillFocus)
        {
            _eventLogger.Append("WM_KILLFOCUS", hwnd.ToInt64());
        }
    }

    internal void OnWindowReady(MainWindow window)
    {
        if (!ReferenceEquals(window, _window))
        {
            return;
        }

        if (Interlocked.Exchange(ref _readyCompleted, 1) != 0)
        {
            return;
        }

        nint hwnd = new WindowInteropHelper(window).Handle;
        ReadyPayload payload = Win32SharedInterop.BuildReadyPayload(hwnd, window.Title, _options);
        ReadyFileWriter.WriteAtomic(_options.ReadyFile, payload);
        _behaviorRunner.ScheduleAutoTriggerIfEnabled();
    }

    private MainWindow CreateMainWindow()
    {
        MainWindow window = new(this, _options);
        window.Closed += (_, _) =>
        {
            if (!_isRecreating)
            {
                _stopWatcher.NotifyExternalShutdown();
                _app.Shutdown();
            }
        };
        return window;
    }

    public void PostToUiThread(Action action)
    {
        if (_app.Dispatcher.HasShutdownStarted || _app.Dispatcher.HasShutdownFinished)
        {
            return;
        }

        _app.Dispatcher.BeginInvoke(action);
    }

    public nint GetForegroundHwnd() => Win32SharedInterop.GetForegroundWindow();

    public bool IsValidWindow(nint hwnd) => hwnd != 0 && Win32SharedInterop.IsWindow(hwnd);

    public void ForceForeground(nint hwnd) => Win32SharedInterop.ForceForeground(hwnd);

    public void ShowBounceHelperWindowAndBounceBack(Action onComplete)
    {
        if (_stopWatcher.IsStopRequested)
        {
            return;
        }

        Window helper = new()
        {
            Title = $"{_options.Title} - Bounce",
            Width = 260,
            Height = 120,
            WindowStartupLocation = WindowStartupLocation.Manual,
            Left = _options.Bounds.X + 40,
            Top = _options.Bounds.Y + 40,
            ShowInTaskbar = false,
            Owner = _window
        };

        DispatcherTimer timer = new() { Interval = TimeSpan.FromMilliseconds(60) };
        helper.Loaded += (_, _) =>
        {
            nint hwnd = new WindowInteropHelper(helper).Handle;
            ForceForeground(hwnd);
            timer.Start();
        };
        timer.Tick += (_, _) =>
        {
            timer.Stop();
            helper.Close();
        };

        helper.ShowDialog();
        onComplete();
    }

    public void ShowDelayedModal(string title, string message)
    {
        if (_stopWatcher.IsStopRequested)
        {
            return;
        }

        System.Windows.Controls.Button okButton = new()
        {
            Content = "确定",
            Width = 96,
            Height = 30,
            IsDefault = true,
            HorizontalAlignment = HorizontalAlignment.Center,
            Margin = new Thickness(0, 12, 0, 0)
        };

        System.Windows.Controls.StackPanel panel = new()
        {
            Margin = new Thickness(16),
            VerticalAlignment = VerticalAlignment.Center
        };
        panel.Children.Add(new System.Windows.Controls.TextBlock
        {
            Text = message,
            TextWrapping = TextWrapping.Wrap,
            HorizontalAlignment = HorizontalAlignment.Center
        });
        panel.Children.Add(okButton);

        Window modal = new()
        {
            Title = title,
            Width = 360,
            Height = 160,
            WindowStartupLocation = WindowStartupLocation.CenterOwner,
            ResizeMode = ResizeMode.NoResize,
            Topmost = true,
            Owner = _window,
            Content = panel
        };

        okButton.Click += (_, _) => modal.Close();
        modal.Loaded += (_, _) =>
        {
            nint modalHwnd = new WindowInteropHelper(modal).Handle;
            ForceForeground(modalHwnd);
        };

        _activeModal = modal;
        try
        {
            modal.ShowDialog();
        }
        finally
        {
            _activeModal = null;
        }

        if (_stopWatcher.IsStopRequested)
        {
            _window.Close();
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
                System.Threading.Thread.Sleep(10);
            }
        }
    }

    public void RecreateWindow()
    {
        if (_stopWatcher.IsStopRequested)
        {
            return;
        }

        MainWindow oldWindow = _window;
        _isRecreating = true;
        try
        {
            Interlocked.Exchange(ref _readyCompleted, 0);
            MainWindow newWindow = CreateMainWindow();
            _window = newWindow;
            _app.MainWindow = newWindow;
            newWindow.Show();
            oldWindow.Close();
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
            _activeModal?.Close();
            _window.Close();
        });
    }

    public void Dispose()
    {
        _behaviorRunner.Dispose();
        _stopWatcher.Dispose();
    }
}
