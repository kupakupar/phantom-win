using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.UI.Input.KeyboardAndMouse;

namespace PhantomWin.Probe.Witness;

internal sealed class HardwareInputDetector
{
    private readonly WitnessEventWriter _writer;
    private bool _hasBaseline;
    private uint _lastDwTime;

    public HardwareInputDetector(WitnessEventWriter writer)
    {
        _writer = writer;
    }

    public uint CaptureBaseline()
    {
        if (TryGetLastInput(out uint dwTime))
        {
            _lastDwTime = dwTime;
            _hasBaseline = true;
        }

        return _lastDwTime;
    }

    public void Sample(int cursorX, int cursorY, long hCursor)
    {
        if (!TryGetLastInput(out uint dwTime))
        {
            return;
        }

        if (!_hasBaseline)
        {
            _lastDwTime = dwTime;
            _hasBaseline = true;
            return;
        }

        if (dwTime != _lastDwTime)
        {
            uint prev = _lastDwTime;
            _lastDwTime = dwTime;
            _writer.Emit(
                GuardEventKind.HardwareInputDetected,
                cursorX: cursorX,
                cursorY: cursorY,
                hCursor: hCursor,
                detail: $"dwTime={dwTime};prev={prev}");
        }
    }

    private static unsafe bool TryGetLastInput(out uint dwTime)
    {
        var lii = new LASTINPUTINFO
        {
            cbSize = (uint)sizeof(LASTINPUTINFO)
        };

        if (PInvoke.GetLastInputInfo(ref lii))
        {
            dwTime = lii.dwTime;
            return true;
        }

        dwTime = 0;
        return false;
    }
}
