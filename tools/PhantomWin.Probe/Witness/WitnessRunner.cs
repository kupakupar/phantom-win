using System.ComponentModel;
using System.Diagnostics;
using System.Runtime.InteropServices;
using Microsoft.Win32.SafeHandles;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Probe.Witness;

public sealed class WitnessRunner
{
    private const uint TimerModifyStateAndSynchronize = 0x00100002u;
    private static int _classSequence;

    public static void Run(WitnessOptions options, CancellationToken cancellationToken = default)
    {
        ArgumentNullException.ThrowIfNull(options);

        if (options.HeartbeatMs <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "HeartbeatMs must be positive.");
        }

        if (options.TailMs < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "TailMs cannot be negative.");
        }

        if (options.DurationMs is < 0)
        {
            throw new ArgumentOutOfRangeException(nameof(options), "DurationMs cannot be negative.");
        }

        using var writer = new WitnessEventWriter(options.OutputPath);
        var processNames = new ProcessNameResolver();
        var cursorWitness = new CursorWitness(writer);
        var hardwareInputDetector = new HardwareInputDetector(writer);

        using var messageLoopReady = new ManualResetEventSlim(false);
        using var stopSamplerEvent = new ManualResetEventSlim(false);

        uint messageThreadId = 0;
        Exception? messageLoopError = null;
        Exception? samplerError = null;
        int inTailWindow = 0;

        var messageLoopThread = new Thread(() =>
        {
            RunMessageLoop(
                writer,
                processNames,
                messageLoopReady,
                ref messageThreadId,
                ref messageLoopError);
        })
        {
            IsBackground = true,
            Name = "PhantomWin.Witness.MsgLoop"
        };
        messageLoopThread.SetApartmentState(ApartmentState.STA);
        messageLoopThread.Start();

        messageLoopReady.Wait(cancellationToken);
        if (messageLoopError is not null)
        {
            messageLoopThread.Join(TimeSpan.FromSeconds(2));
            throw new InvalidOperationException("Witness Win32 message loop failed to initialize.", messageLoopError);
        }

        EmitBaselineHeartbeat(writer, processNames, cursorWitness, hardwareInputDetector);

        var samplerThread = new Thread(() =>
        {
            try
            {
                RunSamplerLoop(
                    options.HeartbeatMs,
                    writer,
                    cursorWitness,
                    hardwareInputDetector,
                    stopSamplerEvent,
                    () => Volatile.Read(ref inTailWindow) != 0);
            }
            catch (Exception ex)
            {
                samplerError = ex;
            }
        })
        {
            IsBackground = true,
            Priority = ThreadPriority.AboveNormal,
            Name = "PhantomWin.Witness.Sampler"
        };
        samplerThread.Start();

        try
        {
            WaitForCompletion(
                options,
                messageLoopThread,
                samplerThread,
                () => messageLoopError ?? samplerError,
                () => Volatile.Write(ref inTailWindow, 1),
                cancellationToken);
        }
        finally
        {
            stopSamplerEvent.Set();
            if (samplerThread.IsAlive)
            {
                samplerThread.Join(TimeSpan.FromSeconds(3));
            }

            if (messageThreadId != 0 && messageLoopThread.IsAlive)
            {
                _ = PInvoke.PostThreadMessage(messageThreadId, PInvoke.WM_QUIT, default, default);
                messageLoopThread.Join(TimeSpan.FromSeconds(3));
            }

            writer.CompleteAndWait();
        }

        Exception? fatalError = messageLoopError ?? samplerError;
        if (fatalError is not null)
        {
            throw new InvalidOperationException("Witness execution failed.", fatalError);
        }
    }

    private static unsafe void RunMessageLoop(
        WitnessEventWriter writer,
        ProcessNameResolver processNames,
        ManualResetEventSlim readyEvent,
        ref uint messageThreadId,
        ref Exception? startupOrLoopError)
    {
        string className = $"PhantomWin_Witness_{Environment.ProcessId}_{Interlocked.Increment(ref _classSequence)}";
        HWND msgHwnd = HWND.Null;
        bool classRegistered = false;

        using var foregroundWitness = new ForegroundWitness(writer, processNames);
        using var focusWitness = new FocusWitness(writer, processNames);
        using var clipboardWitness = new ClipboardWitness(writer, processNames);
        using FreeLibrarySafeHandle moduleHandle = PInvoke.GetModuleHandle((string?)null);
        var hInstance = new HINSTANCE(moduleHandle.DangerousGetHandle());

        WNDPROC wndProc = (HWND hwnd, uint msg, WPARAM wParam, LPARAM lParam) =>
        {
            if (msg == PInvoke.WM_CLIPBOARDUPDATE)
            {
                try
                {
                    clipboardWitness.OnClipboardUpdate();
                }
                catch
                {
                    // Keep Win32 message loop alive even if a single lookup throws unexpectedly.
                }

                return default;
            }

            return PInvoke.DefWindowProc(hwnd, msg, wParam, lParam);
        };

        try
        {
            messageThreadId = PInvoke.GetCurrentThreadId();

            fixed (char* pClassName = className)
            {
                var wc = new WNDCLASSEXW
                {
                    cbSize = (uint)Marshal.SizeOf<WNDCLASSEXW>(),
                    lpfnWndProc = wndProc,
                    hInstance = hInstance,
                    lpszClassName = new PCWSTR(pClassName)
                };

                ushort atom = PInvoke.RegisterClassEx(in wc);
                if (atom == 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "RegisterClassExW failed for witness message window.");
                }

                classRegistered = true;
            }

            msgHwnd = PInvoke.CreateWindowEx(
                0,
                className,
                "PhantomWin.Witness",
                0,
                0,
                0,
                0,
                0,
                HWND.HWND_MESSAGE,
                null,
                moduleHandle,
                null);

            if (msgHwnd.IsNull)
            {
                throw new Win32Exception(Marshal.GetLastWin32Error(), "CreateWindowExW(HWND_MESSAGE) failed.");
            }

            clipboardWitness.Install(msgHwnd);
            foregroundWitness.Install();
            focusWitness.Install();

            readyEvent.Set();

            while (true)
            {
                int msgResult = PInvoke.GetMessage(out MSG msg, HWND.Null, 0, 0).Value;
                if (msgResult == 0)
                {
                    break;
                }

                if (msgResult < 0)
                {
                    throw new Win32Exception(Marshal.GetLastWin32Error(), "GetMessageW failed in witness loop.");
                }

                _ = PInvoke.TranslateMessage(in msg);
                _ = PInvoke.DispatchMessage(in msg);
            }
        }
        catch (Exception ex)
        {
            startupOrLoopError = ex;
            readyEvent.Set();
        }
        finally
        {
            focusWitness.Dispose();
            foregroundWitness.Dispose();
            clipboardWitness.Dispose();

            if (!msgHwnd.IsNull)
            {
                _ = PInvoke.DestroyWindow(msgHwnd);
            }

            if (classRegistered)
            {
                _ = PInvoke.UnregisterClass(className, moduleHandle);
            }

            GC.KeepAlive(wndProc);
        }
    }

    private static unsafe void EmitBaselineHeartbeat(
        WitnessEventWriter writer,
        ProcessNameResolver processNames,
        CursorWitness cursorWitness,
        HardwareInputDetector hardwareInputDetector)
    {
        var (cursorX, cursorY, hCursor) = cursorWitness.CaptureBaseline();
        uint lastInputDwTime = hardwareInputDetector.CaptureBaseline();

        HWND fgHwnd = PInvoke.GetForegroundWindow();
        uint fgPid = 0;
        if (!fgHwnd.IsNull)
        {
            _ = PInvoke.GetWindowThreadProcessId(fgHwnd, &fgPid);
        }

        string? fgProc = fgPid > 0 ? processNames.Resolve((int)fgPid) : null;
        string detail = $"baseline fgPid={fgPid} fgHwnd=0x{((IntPtr)fgHwnd).ToInt64():X} fgProc={fgProc ?? ""} lastInput={lastInputDwTime}";

        writer.Emit(
            GuardEventKind.Heartbeat,
            cursorX: cursorX,
            cursorY: cursorY,
            hCursor: hCursor,
            detail: detail);
    }

    private static void RunSamplerLoop(
        int heartbeatMs,
        WitnessEventWriter writer,
        CursorWitness cursorWitness,
        HardwareInputDetector hardwareInputDetector,
        ManualResetEventSlim stopEvent,
        Func<bool> isInTailWindow)
    {
        long frequency = Stopwatch.Frequency;
        long sampleIntervalTicks = Math.Max(1L, frequency / 1000L);
        long heartbeatIntervalTicks = Math.Max(1L, (long)((Int128)heartbeatMs * frequency / 1000));
        long spinMarginTicks = Math.Max(1L, frequency / 2500L); // ~400 microseconds spin window

        using SafeFileHandle highResTimer = PInvoke.CreateWaitableTimerEx(
            null,
            (string?)null,
            PInvoke.CREATE_WAITABLE_TIMER_HIGH_RESOLUTION,
            TimerModifyStateAndSynchronize);
        bool useHighResTimer = !highResTimer.IsInvalid;

        long nowTicks = Stopwatch.GetTimestamp();
        long nextSampleTicks = nowTicks + sampleIntervalTicks;
        long nextHeartbeatTicks = nowTicks + heartbeatIntervalTicks;

        while (!stopEvent.IsSet)
        {
            var (cursorX, cursorY, hCursor) = cursorWitness.Sample();
            hardwareInputDetector.Sample(cursorX, cursorY, hCursor);

            nowTicks = Stopwatch.GetTimestamp();
            if (nowTicks >= nextHeartbeatTicks)
            {
                writer.Emit(
                    GuardEventKind.Heartbeat,
                    cursorX: cursorX,
                    cursorY: cursorY,
                    hCursor: hCursor,
                    detail: isInTailWindow() ? "tail" : null);

                while (nextHeartbeatTicks <= nowTicks)
                {
                    nextHeartbeatTicks += heartbeatIntervalTicks;
                }
            }

            if (stopEvent.IsSet)
            {
                break;
            }

            if (nowTicks - nextSampleTicks > sampleIntervalTicks * 10)
            {
                nextSampleTicks = nowTicks + sampleIntervalTicks;
            }

            WaitUntilTargetTick(nextSampleTicks, spinMarginTicks, useHighResTimer ? highResTimer : null, stopEvent);
            nextSampleTicks += sampleIntervalTicks;
        }
    }

    private static unsafe void WaitUntilTargetTick(
        long targetTicks,
        long spinMarginTicks,
        SafeFileHandle? highResTimer,
        ManualResetEventSlim stopEvent)
    {
        long remainingTicks = targetTicks - Stopwatch.GetTimestamp();
        if (remainingTicks <= 0)
        {
            return;
        }

        if (highResTimer is not null)
        {
            if (remainingTicks > spinMarginTicks)
            {
                long waitTicks = remainingTicks - spinMarginTicks;
                long wait100ns = (long)((Int128)waitTicks * 10_000_000 / Stopwatch.Frequency);
                if (wait100ns > 0)
                {
                    long dueTime = -wait100ns;
                    if (PInvoke.SetWaitableTimer(highResTimer, in dueTime, 0, null, null, false))
                    {
                        _ = PInvoke.WaitForSingleObject(highResTimer, 20);
                    }
                }
            }
        }
        else if (remainingTicks > (Stopwatch.Frequency / 500))
        {
            Thread.Sleep(1);
        }

        while (!stopEvent.IsSet && Stopwatch.GetTimestamp() < targetTicks)
        {
            Thread.SpinWait(16);
        }
    }

    private static void WaitForCompletion(
        WitnessOptions options,
        Thread messageLoopThread,
        Thread samplerThread,
        Func<Exception?> getBackgroundError,
        Action enterTailWindow,
        CancellationToken cancellationToken)
    {
        long frequency = Stopwatch.Frequency;
        long startTicks = Stopwatch.GetTimestamp();
        long? durationDeadlineTicks = options.DurationMs.HasValue
            ? startTicks + (long)((Int128)options.DurationMs.Value * frequency / 1000)
            : null;
        long tailDurationTicks = (long)((Int128)options.TailMs * frequency / 1000);

        bool inTail = false;
        long tailDeadlineTicks = 0;

        while (!cancellationToken.IsCancellationRequested)
        {
            Exception? bgError = getBackgroundError();
            if (bgError is not null)
            {
                throw new InvalidOperationException("Witness background worker failed.", bgError);
            }

            if (!messageLoopThread.IsAlive)
            {
                throw new InvalidOperationException("Witness Win32 message loop exited unexpectedly.");
            }

            if (!samplerThread.IsAlive)
            {
                throw new InvalidOperationException("Witness 1 kHz sampler thread exited unexpectedly.");
            }

            long nowTicks = Stopwatch.GetTimestamp();

            if (!inTail)
            {
                bool stopFileSeen = !string.IsNullOrEmpty(options.StopFilePath) && File.Exists(options.StopFilePath);
                bool durationElapsed = durationDeadlineTicks.HasValue && nowTicks >= durationDeadlineTicks.Value;

                if (stopFileSeen || durationElapsed)
                {
                    inTail = true;
                    enterTailWindow();
                    tailDeadlineTicks = nowTicks + tailDurationTicks;
                    if (tailDurationTicks <= 0)
                    {
                        break;
                    }
                }
            }
            else if (nowTicks >= tailDeadlineTicks)
            {
                break;
            }

            cancellationToken.WaitHandle.WaitOne(5);
        }
    }
}
