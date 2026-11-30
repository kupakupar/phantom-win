using System.ComponentModel;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.Foundation;

namespace PhantomWin.Probe.Witness;

internal sealed class ClipboardWitness : IDisposable
{
    private readonly WitnessEventWriter _writer;
    private readonly ProcessNameResolver _processNames;
    private HWND _messageHwnd;
    private bool _installed;

    public ClipboardWitness(WitnessEventWriter writer, ProcessNameResolver processNames)
    {
        _writer = writer;
        _processNames = processNames;
    }

    public void Install(HWND messageHwnd)
    {
        if (_installed)
        {
            return;
        }

        if (!PInvoke.AddClipboardFormatListener(messageHwnd))
        {
            throw new Win32Exception(Marshal.GetLastWin32Error(), "AddClipboardFormatListener failed.");
        }

        _messageHwnd = messageHwnd;
        _installed = true;
    }

    public unsafe void OnClipboardUpdate()
    {
        HWND owner = PInvoke.GetClipboardOwner();
        uint pid = 0;
        string? processName = null;
        string? detail = null;

        if (!owner.IsNull)
        {
            _ = PInvoke.GetWindowThreadProcessId(owner, &pid);
            if (pid > 0)
            {
                processName = _processNames.Resolve((int)pid);
            }
        }
        else
        {
            detail = "owner=none";
        }

        _writer.Emit(
            GuardEventKind.ClipboardUpdated,
            pid: (int)pid,
            hwnd: ((IntPtr)owner).ToInt64(),
            processName: processName,
            detail: detail);
    }

    public void Dispose()
    {
        if (_installed && !_messageHwnd.IsNull)
        {
            _ = PInvoke.RemoveClipboardFormatListener(_messageHwnd);
            _installed = false;
            _messageHwnd = HWND.Null;
        }
    }
}
