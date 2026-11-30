using System.ComponentModel;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>
/// 受控跨进程 Win32 消息投递辅助类：统一使用 <c>SendMessageTimeoutW</c>（<c>SMTO_ABORTIFHUNG</c>）
/// 避免目标消息泵挂起导致调用线程死锁。
/// </summary>
internal static unsafe class Win32SafeMessenger
{
    public const int DefaultTimeoutMs = 2000;
    private const int ErrorTimeout = 1460;
    private const int ErrorAccessDenied = 5;

    public static bool TrySendTimeout(
        HWND hwnd,
        uint message,
        WPARAM wParam,
        LPARAM lParam,
        int timeoutMs,
        out nuint result,
        out ErrorCode error,
        out string errorDetail)
    {
        uint effectiveTimeout = timeoutMs > 0 ? (uint)timeoutMs : DefaultTimeoutMs;
        nuint rawResult = 0;

        LRESULT ret = PInvoke.SendMessageTimeout(
            hwnd,
            message,
            wParam,
            lParam,
            SEND_MESSAGE_TIMEOUT_FLAGS.SMTO_ABORTIFHUNG,
            effectiveTimeout,
            &rawResult);

        if (ret != 0)
        {
            result = rawResult;
            error = ErrorCode.None;
            errorDetail = string.Empty;
            return true;
        }

        int win32Err = Marshal.GetLastWin32Error();
        result = 0;
        error = win32Err switch
        {
            ErrorAccessDenied => ErrorCode.ERR_UIPI_ELEVATED,
            ErrorTimeout => ErrorCode.ERR_TARGET_HUNG,
            _ when !PInvoke.IsWindow(hwnd) => ErrorCode.ERR_STALE_TARGET,
            _ => ErrorCode.ERR_TARGET_HUNG
        };

        errorDetail = $"SendMessageTimeout(msg=0x{message:X4}) 失败 (Win32Error={win32Err}: {new Win32Exception(win32Err).Message})";
        return false;
    }

    public static LPARAM PackSignedCoordinates(int x, int y)
    {
        int packed = ((y & 0xFFFF) << 16) | (x & 0xFFFF);
        return new LPARAM((nint)packed);
    }

    public static WPARAM MakeWordParam(ushort low, ushort high) =>
        new((nuint)(((uint)high << 16) | low));
}
