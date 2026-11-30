using System;
using System.Collections.Generic;
using System.Threading;
using System.Windows;
using System.Windows.Automation.Peers;
using System.Windows.Controls;
using System.Windows.Interop;
using System.Windows.Threading;
using Fixture.Shared;

namespace Fixture.Wpf;

public partial class MainWindow : Window
{
    private readonly WpfHost _host;
    private readonly FixtureOptions _options;
    private readonly ManualResetEventSlim _hangCancelEvent = new(false);
    private int _clickCount;
    private bool _readyPosted;
    private volatile bool _hangTriggered;
    private int _postTriggerChildrenCalls;

    internal MainWindow(WpfHost host, FixtureOptions options)
    {
        _host = host;
        _options = options;

        InitializeComponent();

        Title = options.Title;
        if (options.Title.Contains("SyncLabelOnInput", StringComparison.Ordinal))
        {
            TxtInput.TextChanged += (_, _) => TxtActionStatus.Text = $"input:{TxtInput.Text}";
        }

        const string gateHoldMarker = "GateHold:";
        int gateHoldIdx = options.Title.IndexOf(gateHoldMarker, StringComparison.Ordinal);
        if (gateHoldIdx >= 0)
        {
            string token = options.Title[(gateHoldIdx + gateHoldMarker.Length)..].Split(' ', '|')[0].Trim();
            if (!string.IsNullOrEmpty(token))
            {
                TxtInput.TextChanged += (_, _) =>
                {
                    if (!string.Equals(TxtInput.Text, "gate-hold-alpha", StringComparison.Ordinal))
                    {
                        return;
                    }

                    try
                    {
                        if (EventWaitHandle.TryOpenExisting($"PhantomWin_GateHold_Entered_{token}", out EventWaitHandle? entered))
                        {
                            using (entered)
                            {
                                entered.Set();
                            }
                        }

                        if (EventWaitHandle.TryOpenExisting($"PhantomWin_GateHold_Release_{token}", out EventWaitHandle? release))
                        {
                            using (release)
                            {
                                WaitHandle.WaitAny([release, _hangCancelEvent.WaitHandle], 2500);
                            }
                        }
                    }
                    catch
                    {
                    }
                };
            }
        }

        if (options.Title.Contains("HangAfterTrigger", StringComparison.Ordinal))
        {
            TxtInput.TextChanged += (_, _) =>
            {
                if (string.Equals(TxtInput.Text, "trigger-hang", StringComparison.Ordinal))
                {
                    Volatile.Write(ref _postTriggerChildrenCalls, 0);
                    _hangTriggered = true;
                }
            };
        }

        Closed += (_, _) => _hangCancelEvent.Set();

        PwdInput.Password = "P@ssw0rd";

        for (int i = 1; i <= 15; i++)
        {
            int index = i;
            Button itemBtn = new()
            {
                Content = $"滚动项{index}",
                Height = 28,
                Margin = new Thickness(4, 2, 4, 2)
            };
            itemBtn.Click += (_, _) => TxtActionStatus.Text = $"action:scroll-item-{index}";
            ScrollItemsPanel.Children.Add(itemBtn);
        }

        int virtualLeft = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmXVirtualScreen);
        int virtualWidth = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmCxVirtualScreen);
        ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(_options, virtualLeft, virtualWidth);
        Left = target.Left;
        Top = target.Top;
        Width = target.Right - target.Left;
        Height = target.Bottom - target.Top;

        if (_options.WindowState == FixtureWindowState.Minimized)
        {
            WindowState = WindowState.Minimized;
        }

        Loaded += (_, _) =>
        {
            if (_options.WindowState == FixtureWindowState.Minimized)
            {
                MainWindow_LoadedOrRendered();
            }
        };
        ContentRendered += (_, _) => MainWindow_LoadedOrRendered();
    }

    protected override AutomationPeer OnCreateAutomationPeer() => new FixtureWindowAutomationPeer(this);

    protected override void OnSourceInitialized(EventArgs e)
    {
        base.OnSourceInitialized(e);

        nint hwnd = new WindowInteropHelper(this).Handle;
        if (HwndSource.FromHwnd(hwnd) is HwndSource source)
        {
            source.AddHook(WndProcHook);
        }

        if (_options.Behavior.Kind == FixtureBehaviorKind.CaptureProtected)
        {
            _ = Win32SharedInterop.SetWindowDisplayAffinity(hwnd, Win32SharedInterop.WdaExcludeFromCapture);
        }

        if (_options.WindowState == FixtureWindowState.Minimized)
        {
            WindowState = WindowState.Minimized;
            return;
        }

        int virtualLeft = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmXVirtualScreen);
        int virtualWidth = Win32SharedInterop.GetSystemMetrics(Win32SharedInterop.SmCxVirtualScreen);
        ReadyBounds target = FixtureBehaviorRunner.ComputeTargetBounds(_options, virtualLeft, virtualWidth);
        Win32SharedInterop.SetWindowPos(
            hwnd,
            0,
            target.Left,
            target.Top,
            target.Right - target.Left,
            target.Bottom - target.Top,
            Win32SharedInterop.SwpNoZOrder | Win32SharedInterop.SwpNoActivate);
    }

    protected override void OnActivated(EventArgs e)
    {
        base.OnActivated(e);
    }

    private void MainWindow_LoadedOrRendered()
    {
        if (_readyPosted)
        {
            return;
        }

        _readyPosted = true;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => _host.OnWindowReady(this));
    }

    private nint WndProcHook(nint hwnd, int msg, nint wParam, nint lParam, ref bool handled)
    {
        if (msg is Win32SharedInterop.WmActivate or Win32SharedInterop.WmKillFocus)
        {
            _host.OnWindowMessage(hwnd, msg, wParam);
        }

        return 0;
    }

    private void BtnSubmit_Click(object sender, RoutedEventArgs e)
    {
        _clickCount++;
        TxtCount.Text = $"count:{_clickCount}";
        _host.TriggerPrimaryInvoke();
    }

    private void BtnDelete_Click(object sender, RoutedEventArgs e)
    {
        TxtActionStatus.Text = "action:deleted";
    }

    internal void MaybeHangProvider()
    {
        _host.MaybeHangProvider();
        if (_hangTriggered && Interlocked.Increment(ref _postTriggerChildrenCalls) >= 2)
        {
            _hangCancelEvent.Wait(2500);
        }
    }

    private sealed class FixtureWindowAutomationPeer(MainWindow owner) : WindowAutomationPeer(owner)
    {
        protected override List<AutomationPeer> GetChildrenCore()
        {
            owner.MaybeHangProvider();
            return base.GetChildrenCore();
        }
    }
}
