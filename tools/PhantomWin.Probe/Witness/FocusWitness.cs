using System.ComponentModel;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.Accessibility;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Probe.Witness;

internal sealed class FocusWitness : IDisposable
{
    private readonly WitnessEventWriter _writer;
    private readonly ProcessNameResolver _processNames;
    private readonly WINEVENTPROC _winEventProc;
    private HWINEVENTHOOK _hook;

    public FocusWitness(WitnessEventWriter writer, ProcessNameResolver processNames)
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
            PInvoke.EVENT_OBJECT_FOCUS,
            PInvoke.EVENT_OBJECT_FOCUS,
            HMODULE.Null,
            _winEventProc,
            0,
            0,
            PInvoke.WINEVENT_OUTOFCONTEXT);

        if (_hook.IsNull)
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "SetWinEventHook(EVENT_OBJECT_FOCUS) failed.");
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
            if (hwnd.IsNull)
            {
                return;
            }

            if (idObject == (int)OBJECT_IDENTIFIER.OBJID_CARET ||
                idObject == (int)OBJECT_IDENTIFIER.OBJID_CURSOR)
            {
                return;
            }

            uint pid = 0;
            _ = PInvoke.GetWindowThreadProcessId(hwnd, &pid);
            string? processName = pid > 0 ? _processNames.Resolve((int)pid) : null;

            _writer.Emit(
                GuardEventKind.FocusChanged,
                pid: (int)pid,
                hwnd: ((IntPtr)hwnd).ToInt64(),
                processName: processName,
                detail: $"obj={idObject};child={idChild}");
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
