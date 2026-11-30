using System.ComponentModel;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Probe.Witness;

internal sealed class ForegroundWitness : IDisposable
{
    private readonly WitnessEventWriter _writer;
    private readonly ProcessNameResolver _processNames;
    private readonly WINEVENTPROC _winEventProc;
    private HWINEVENTHOOK _hook;

    public ForegroundWitness(WitnessEventWriter writer, ProcessNameResolver processNames)
    {
        _writer = writer;
        _processNames = processNames;
        _winEventProc = OnWinEvent;
    }

    public void Install()
    {
        if (!_hook.IsNull)
        {
            return;
        }

        _hook = PInvoke.SetWinEventHook(
            PInvoke.EVENT_SYSTEM_FOREGROUND,
            PInvoke.EVENT_SYSTEM_FOREGROUND,
            HMODULE.Null,
            _winEventProc,
            0,
            0,
            PInvoke.WINEVENT_OUTOFCONTEXT);

        if (_hook.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWinEventHook(EVENT_SYSTEM_FOREGROUND) failed.");
        }
    }

    private unsafe void OnWinEvent(
        HWINEVENTHOOK hWinEventHook,
        uint eventType,
        HWND hwnd,
        int idObject,
        int idChild,
        uint idEventThread,
        uint dwmsEventTime)
    {
        try
        {
            uint pid = 0;
            if (!hwnd.IsNull)
            {
                _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            }

            string? processName = pid > 0 ? _processNames.Resolve((int)pid) : null;
            _writer.Emit(
                GuardEventKind.ForegroundChanged,
                pid: (int)pid,
                hwnd: ((IntPtr)hwnd).ToInt64(),
                processName: processName,
                detail: $"thread={idEventThread}");
        }
        catch
        {
            // Never let managed exceptions unwind across Win32 hook callbacks.
        }
    }

    public void Dispose()
    {
        if (!_hook.IsNull)
        {
            _ = PInvoke.UnhookWinEvent(_hook);
            _hook = HWINEVENTHOOK.Null;
        }
    }
}
