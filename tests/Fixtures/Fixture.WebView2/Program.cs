using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.Drawing;
using System.Globalization;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows.Forms;
using Fixture.Shared;
using Microsoft.Web.WebView2.Core;
using WebView2Control = Microsoft.Web.WebView2.WinForms.WebView2;

namespace Fixture.WebView2;

internal sealed record WebView2FixtureArgs(
    FixtureOptions Standard,
    int? CdpPort,
    string? InitialUrl,
    string? UserDataDir);

internal static class Program
{
    [STAThread]
    private static int Main(string[] args)
    {
        WebView2FixtureArgs parsed = ParseArgs(args);
        Win32SharedInterop.ApplyProcessDpiMode(parsed.Standard.DpiMode);

        Application.EnableVisualStyles();
        Application.SetCompatibleTextRenderingDefault(false);

        using var localServer = parsed.InitialUrl is null ? new LocalLoopbackSiteServer() : null;
        string initialUrl = parsed.InitialUrl ?? localServer!.BaseUri.AbsoluteUri;
        EventLogWriter eventLogger = new(parsed.Standard.EventsFile);

        using var host = new WebView2FixtureHost(parsed, initialUrl, eventLogger);
        return host.Run();
    }

    private static WebView2FixtureArgs ParseArgs(string[] args)
    {
        var standardArgs = new List<string>(args.Length);
        int? cdpPort = null;
        string? initialUrl = null;
        string? userDataDir = null;

        for (int i = 0; i < args.Length; i++)
        {
            string arg = args[i];
            if (string.IsNullOrWhiteSpace(arg))
            {
                continue;
            }

            string key;
            string? inlineValue = null;
            int eq = arg.IndexOf('=');
            if (eq > 0)
            {
                key = arg[..eq];
                inlineValue = arg[(eq + 1)..];
            }
            else
            {
                key = arg;
            }

            string ReadValue(string optionName)
            {
                if (inlineValue is not null)
                {
                    return inlineValue;
                }

                if (i + 1 >= args.Length)
                {
                    throw new ArgumentException($"Missing value for option '{optionName}'.");
                }

                return args[++i];
            }

            switch (key.ToLowerInvariant())
            {
                case "--cdp-port":
                    if (!int.TryParse(ReadValue("--cdp-port"), NumberStyles.Integer, CultureInfo.InvariantCulture, out int port) ||
                        port <= 0 ||
                        port > 65535)
                    {
                        throw new ArgumentException("Invalid --cdp-port value.");
                    }

                    cdpPort = port;
                    break;

                case "--url":
                    initialUrl = ReadValue("--url");
                    break;

                case "--user-data-dir":
                    userDataDir = ReadValue("--user-data-dir");
                    break;

                default:
                    standardArgs.Add(arg);
                    break;
            }
        }

        FixtureOptions standard = FixtureOptions.Parse(standardArgs.ToArray(), "Fixture.WebView2");
        return new WebView2FixtureArgs(standard, cdpPort, initialUrl, userDataDir);
    }
}

internal sealed class WebView2FixtureHost : IFixtureBehaviorHost, IDisposable
{
    private readonly WebView2FixtureArgs _args;
    private readonly string _initialUrl;
    private readonly EventLogWriter _eventLogger;
    private readonly StopFileWatcher _stopWatcher;
    private readonly FixtureBehaviorRunner _behaviorRunner;
    private readonly ApplicationContext _appContext;
    private readonly string _profileDirectory;
    private readonly bool _ownsProfileDirectory;

    private WebView2FixtureForm _form;
    private Form? _activeModal;
    private int _readyCompleted;
    private int _formShown;
    private int _webViewLoaded;
    private int _browserProcessId;
    private bool _isRecreating;

    public WebView2FixtureHost(
        WebView2FixtureArgs args,
        string initialUrl,
        EventLogWriter eventLogger)
    {
        _args = args;
        _initialUrl = initialUrl;
        _eventLogger = eventLogger;

        if (!string.IsNullOrWhiteSpace(args.UserDataDir))
        {
            _profileDirectory = Path.GetFullPath(args.UserDataDir);
            _ownsProfileDirectory = false;
        }
        else
        {
            _profileDirectory = Path.Combine(
                Path.GetTempPath(),
                "PhantomWin",
                "webview2-fixture-profiles",
                Guid.NewGuid().ToString("N"));
            _ownsProfileDirectory = true;
        }

        Directory.CreateDirectory(_profileDirectory);

        _stopWatcher = new StopFileWatcher(args.Standard.StopFile, RequestGracefulExit);
        _behaviorRunner = new FixtureBehaviorRunner(args.Standard, this, _stopWatcher);
        _form = CreateForm();
        _appContext = new ApplicationContext(_form);
    }

    public FixtureOptions Options => _args.Standard;

    public string InitialUrl => _initialUrl;

    public int? CdpPort => _args.CdpPort;

    public string ProfileDirectory => _profileDirectory;

    public nint MainHwnd => _form.IsHandleCreated ? _form.Handle : 0;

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
                Options.Behavior.Kind == FixtureBehaviorKind.HangProvider &&
                !_stopWatcher.IsStopRequested)
            {
                _stopWatcher.StopSignal.Wait(Math.Max(0, Options.Behavior.ParameterMs));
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
        form.Text = Options.Title;
        form.StartPosition = FormStartPosition.Manual;
        form.AutoScaleMode = AutoScaleMode.None;

        int virtualLeft = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmXVirtualScreen);
        int virtualWidth = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmCxVirtualScreen);
        ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(Options, virtualLeft, virtualWidth);
        form.Bounds = new Rectangle(target.Left, target.Top, target.Right - target.Left, target.Bottom - target.Top);

        if (Options.WindowState == FixtureWindowState.Minimized)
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

        if (Options.WindowState == FixtureWindowState.Minimized)
        {
            form.WindowState = FormWindowState.Minimized;
        }
        else
        {
            int virtualLeft = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmXVirtualScreen);
            int virtualWidth = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmCxVirtualScreen);
            ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(Options, virtualLeft, virtualWidth);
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
        }

        Interlocked.Exchange(ref _formShown, 1);
        TryPublishReady(form);
    }

    public void RecordBrowserProcessId(int browserProcessId)
    {
        if (browserProcessId > 0)
        {
            Volatile.Write(ref _browserProcessId, browserProcessId);
        }
    }

    public void NotifyWebViewContentLoaded(Form form)
    {
        if (!ReferenceEquals(form, _form))
        {
            return;
        }

        Interlocked.Exchange(ref _webViewLoaded, 1);
        TryPublishReady(form);
    }

    private void TryPublishReady(Form form)
    {
        if (!ReferenceEquals(form, _form) || form.IsDisposed)
        {
            return;
        }

        if (Volatile.Read(ref _formShown) == 0 || Volatile.Read(ref _webViewLoaded) == 0)
        {
            return;
        }

        if (Interlocked.Exchange(ref _readyCompleted, 1) != 0)
        {
            return;
        }

        ReadyPayload payload = Win32SharedInterop.BuildReadyPayload(
            form.Handle,
            form.Text,
            Options,
            new ReadySize(form.ClientSize.Width, form.ClientSize.Height));
        ReadyFileWriter.WriteAtomic(Options.ReadyFile, payload);
        _behaviorRunner.ScheduleAutoTriggerIfEnabled();
    }

    private WebView2FixtureForm CreateForm()
    {
        var form = new WebView2FixtureForm(this);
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
            Text = $"{Options.Title} - Bounce",
            StartPosition = FormStartPosition.Manual,
            Bounds = new Rectangle(Options.Bounds.X + 40, Options.Bounds.Y + 40, 260, 120),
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
            Interlocked.Exchange(ref _formShown, 0);
            Interlocked.Exchange(ref _webViewLoaded, 0);
            WebView2FixtureForm newForm = CreateForm();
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
        _appContext.Dispose();

        int browserPid = Volatile.Read(ref _browserProcessId);
        if (browserPid > 0)
        {
            try
            {
                using Process browserProc = Process.GetProcessById(browserPid);
                if (!browserProc.WaitForExit(1500))
                {
                    browserProc.Kill(entireProcessTree: true);
                    browserProc.WaitForExit(1500);
                }
            }
            catch
            {
            }
        }

        if (_ownsProfileDirectory && Directory.Exists(_profileDirectory))
        {
            for (int attempt = 0; attempt < 25; attempt++)
            {
                try
                {
                    Directory.Delete(_profileDirectory, recursive: true);
                    break;
                }
                catch
                {
                    Thread.Sleep(50);
                }
            }
        }
    }
}

internal sealed class WebView2FixtureForm : Form
{
    private readonly WebView2FixtureHost _host;
    private readonly WebView2Control _webView;
    private bool _initStarted;

    public WebView2FixtureForm(WebView2FixtureHost host)
    {
        _host = host;
        _host.ConfigureInitialGeometry(this);

        _webView = new WebView2Control
        {
            Dock = DockStyle.Fill,
            Name = "webViewContent",
            AccessibleName = "WebView2内容区"
        };

        Controls.Add(_webView);
    }

    protected override bool ShowWithoutActivation => true;

    protected override void OnShown(EventArgs e)
    {
        base.OnShown(e);
        _host.HandleShown(this);

        if (!_initStarted)
        {
            _initStarted = true;
            _ = InitializeWebViewAsync();
        }
    }

    protected override void WndProc(ref Message m)
    {
        _host.HandleWndProc(this, ref m);
        base.WndProc(ref m);
    }

    private async Task InitializeWebViewAsync()
    {
        try
        {
            var browserArgs = new List<string>
            {
                "--disable-features=CalculateNativeWinOcclusion"
            };
            if (_host.CdpPort is int port)
            {
                browserArgs.Add($"--remote-debugging-port={port}");
                browserArgs.Add("--remote-debugging-address=127.0.0.1");
            }

            var envOptions = new CoreWebView2EnvironmentOptions(string.Join(' ', browserArgs));
            CoreWebView2Environment environment = await CoreWebView2Environment.CreateAsync(
                browserExecutableFolder: null,
                userDataFolder: _host.ProfileDirectory,
                options: envOptions).ConfigureAwait(true);

            await _webView.EnsureCoreWebView2Async(environment).ConfigureAwait(true);

            if (_webView.CoreWebView2 is not null)
            {
                _host.RecordBrowserProcessId(checked((int)_webView.CoreWebView2.BrowserProcessId));
                _webView.CoreWebView2.WebMessageReceived += (_, e) =>
                {
                    if (string.Equals(e.TryGetWebMessageAsString(), "primary-invoke", StringComparison.Ordinal))
                    {
                        _host.TriggerPrimaryInvoke();
                    }
                };

                _webView.CoreWebView2.NavigationCompleted += (_, _) =>
                {
                    _host.NotifyWebViewContentLoaded(this);
                };

                _webView.CoreWebView2.Navigate(_host.InitialUrl);
            }
        }
        catch
        {
            if (!IsDisposed)
            {
                _host.NotifyWebViewContentLoaded(this);
            }
        }
    }

    protected override void Dispose(bool disposing)
    {
        if (disposing)
        {
            _webView.Dispose();
        }

        base.Dispose(disposing);
    }
}
