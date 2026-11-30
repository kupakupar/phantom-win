using System.Drawing;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Operations;
using Windows.Win32;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Probe.Witness;

internal sealed class CursorWitness
{
    private readonly WitnessEventWriter _writer;
    private bool _hasBaselinePos;
    private bool _hasBaselineCursor;
    private int _lastX;
    private int _lastY;
    private long _lastHCursor;

    public CursorWitness(WitnessEventWriter writer)
    {
        _writer = writer;
    }

    public (int X, int Y, long HCursor) CaptureBaseline()
    {
        if (PInvoke.GetCursorPos(out Point pt))
        {
            _lastX = pt.X;
            _lastY = pt.Y;
            _hasBaselinePos = true;
        }

        if (TryGetCursorInfo(out CURSORINFO ci))
        {
            _lastHCursor = ((IntPtr)ci.hCursor).ToInt64();
            _hasBaselineCursor = true;
        }

        return (_lastX, _lastY, _lastHCursor);
    }

    public (int X, int Y, long HCursor) Sample()
    {
        bool posOk = PInvoke.GetCursorPos(out Point pt);
        bool infoOk = TryGetCursorInfo(out CURSORINFO ci);

        int x = posOk ? pt.X : _lastX;
        int y = posOk ? pt.Y : _lastY;
        long hCursor = infoOk ? ((IntPtr)ci.hCursor).ToInt64() : _lastHCursor;

        if (posOk)
        {
            if (!_hasBaselinePos)
            {
                _lastX = x;
                _lastY = y;
                _hasBaselinePos = true;
            }
            else if (x != _lastX || y != _lastY)
            {
                int prevX = _lastX;
                int prevY = _lastY;
                _lastX = x;
                _lastY = y;
                _writer.Emit(
                    GuardEventKind.CursorMoved,
                    cursorX: x,
                    cursorY: y,
                    hCursor: hCursor,
                    detail: $"prev=({prevX},{prevY})");
            }
        }

        if (infoOk)
        {
            if (!_hasBaselineCursor)
            {
                _lastHCursor = hCursor;
                _hasBaselineCursor = true;
            }
            else if (hCursor != _lastHCursor)
            {
                long prevHCursor = _lastHCursor;
                _lastHCursor = hCursor;
                _writer.Emit(
                    GuardEventKind.CursorShapeChanged,
                    cursorX: x,
                    cursorY: y,
                    hCursor: hCursor,
                    detail: $"prev=0x{prevHCursor:X};flags={(uint)ci.flags}");
            }
        }

        return (_lastX, _lastY, _lastHCursor);
    }

    private static unsafe bool TryGetCursorInfo(out CURSORINFO cursorInfo)
    {
        cursorInfo = new CURSORINFO
        {
            cbSize = (uint)sizeof(CURSORINFO)
        };
        return PInvoke.GetCursorInfo(ref cursorInfo);
    }
}
