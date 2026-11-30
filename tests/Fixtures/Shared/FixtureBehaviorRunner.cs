using System;
using System.Threading;

namespace Fixture.Shared;

internal interface IFixtureBehaviorHost
{
    nint MainHwnd { get; }
    void PostToUiThread(Action action);
    nint GetForegroundHwnd();
    bool IsValidWindow(nint hwnd);
    void ForceForeground(nint hwnd);
    void ShowBounceHelperWindowAndBounceBack(Action onComplete);
    void ShowDelayedModal(string title, string message);
    void WriteClipboard(string text);
    void RecreateWindow();
}

internal sealed class FixtureBehaviorRunner : IDisposable
{
    private readonly FixtureOptions _options;
    private readonly IFixtureBehaviorHost _host;
    private readonly StopFileWatcher _stopWatcher;
    private System.Threading.Timer? _autoTriggerTimer;
    private System.Threading.Timer? _pendingActionTimer;
    private int _autoTriggerFired;
    private int _disposed;

    public FixtureBehaviorRunner(FixtureOptions options, IFixtureBehaviorHost host, StopFileWatcher stopWatcher)
    {
        _options = options;
        _host = host;
        _stopWatcher = stopWatcher;
    }

    public void ScheduleAutoTriggerIfEnabled()
    {
        if (!_options.AutoTrigger)
        {
            return;
        }

        if (_options.Behavior.Kind is FixtureBehaviorKind.None or FixtureBehaviorKind.HangProvider)
        {
            return;
        }

        if (Interlocked.Exchange(ref _autoTriggerFired, 1) != 0)
        {
            return;
        }

        _autoTriggerTimer?.Dispose();
        _autoTriggerTimer = new System.Threading.Timer(_ =>
        {
            if (Volatile.Read(ref _disposed) != 0 || _stopWatcher.IsStopRequested)
            {
                return;
            }

            _host.PostToUiThread(TriggerNow);
        }, null, 250, Timeout.Infinite);
    }

    public void TriggerOnPrimaryInvoke()
    {
        if (_options.Behavior.Kind is FixtureBehaviorKind.None or FixtureBehaviorKind.HangProvider)
        {
            return;
        }

        TriggerNow();
    }

    public void TriggerNow()
    {
        if (Volatile.Read(ref _disposed) != 0 || _stopWatcher.IsStopRequested)
        {
            return;
        }

        switch (_options.Behavior.Kind)
        {
            case FixtureBehaviorKind.StealFocusOnInvoke:
                nint mainHwnd = _host.MainHwnd;
                if (mainHwnd != 0)
                {
                    _host.ForceForeground(mainHwnd);
                }
                break;

            case FixtureBehaviorKind.FocusBounce:
                ExecuteFocusBounce();
                break;

            case FixtureBehaviorKind.DelayedModal:
                int delayMs = Math.Max(0, _options.Behavior.ParameterMs);
                _pendingActionTimer?.Dispose();
                _pendingActionTimer = new System.Threading.Timer(_ =>
                {
                    if (Volatile.Read(ref _disposed) != 0 || _stopWatcher.IsStopRequested)
                    {
                        return;
                    }

                    _host.PostToUiThread(() =>
                    {
                        if (!_stopWatcher.IsStopRequested)
                        {
                            _host.ShowDelayedModal(
                                $"{_options.Title} - Modal",
                                "Delayed modal triggered for PhantomWin negative control verification.");
                        }
                    });
                }, null, delayMs, Timeout.Infinite);
                break;

            case FixtureBehaviorKind.RecreateWindow:
                _host.RecreateWindow();
                break;

            case FixtureBehaviorKind.ClipboardWrite:
                _host.WriteClipboard($"PhantomWin-Clipboard-{Environment.ProcessId}-{EventLogWriter.GetMonotonicMicroseconds()}");
                break;
        }
    }

    private void ExecuteFocusBounce()
    {
        nint selfHwnd = _host.MainHwnd;
        if (selfHwnd == 0)
        {
            return;
        }

        nint previousFg = _host.GetForegroundHwnd();
        if (previousFg != 0 && previousFg != selfHwnd && _host.IsValidWindow(previousFg))
        {
            _host.ForceForeground(selfHwnd);
            _pendingActionTimer?.Dispose();
            _pendingActionTimer = new System.Threading.Timer(_ =>
            {
                if (Volatile.Read(ref _disposed) != 0 || _stopWatcher.IsStopRequested)
                {
                    return;
                }

                _host.PostToUiThread(() =>
                {
                    if (_host.IsValidWindow(previousFg))
                    {
                        _host.ForceForeground(previousFg);
                    }
                });
            }, null, 60, Timeout.Infinite);
        }
        else
        {
            _host.ShowBounceHelperWindowAndBounceBack(() =>
            {
                if (_host.IsValidWindow(selfHwnd))
                {
                    _host.ForceForeground(selfHwnd);
                }
            });
        }
    }

    public static ReadyBounds ComputeTargetBounds(FixtureOptions options, int virtualLeft, int virtualWidth)
    {
        FixtureBounds b = options.Bounds;
        if (options.WindowState == FixtureWindowState.Offscreen)
        {
            int x = Math.Min(-2400, virtualLeft - b.Width - 400);
            int y = 100;
            return new ReadyBounds(x, y, x + b.Width, y + b.Height);
        }

        return new ReadyBounds(b.X, b.Y, b.X + b.Width, b.Y + b.Height);
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _autoTriggerTimer?.Dispose();
        _pendingActionTimer?.Dispose();
    }
}
