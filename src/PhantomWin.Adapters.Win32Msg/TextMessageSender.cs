using System.Buffers;
using System.Text;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.UI.WindowsAndMessaging;

namespace PhantomWin.Adapters.Win32Msg;

/// <summary>拆解后的 UTF-16 码点投递单元（完整保留代理对边界）。</summary>
public readonly record struct CodePointDeliveryUnit(
    Rune Scalar,
    char HighOrBmpChar,
    char? LowSurrogate)
{
    public bool IsSurrogatePair => LowSurrogate.HasValue;
}

/// <summary>
/// Win32 <c>EDIT</c> 控件纯后台文本投递器：
/// 支持 <c>EM_REPLACESEL</c> 与 <c>WM_CHAR</c> 逐码点投递（完整处理 UTF-16 代理对），
/// 全程不改变窗口激活态、不访问系统剪贴板、不发送任何伪焦点消息。
/// </summary>
public sealed unsafe class TextMessageSender
{
    private const uint WmGetText = 0x000D;
    private const uint WmGetTextLength = 0x000E;
    private const uint WmChar = 0x0102;
    private const uint EmSetSel = 0x00B1;
    private const uint EmReplaceSel = 0x00C2;
    private const uint EmGetPasswordChar = 0x00D2;
    private const uint EsReadOnly = 0x0800;
    private const nint WmCharKeyDataLParam = 0x00000001; // repeat=1, scanCode=0, extended=0, prev=0, transition=0

    /// <summary>
    /// 将输入字符串严格拆解为码点单元，确保 UTF-16 代理对成对绑定、绝不被截断；
    /// 若存在孤立无效代理项则拒绝并返回 false。
    /// </summary>
    public static bool TryDecomposeCodePoints(string text, out List<CodePointDeliveryUnit> units)
    {
        ArgumentNullException.ThrowIfNull(text);

        units = new List<CodePointDeliveryUnit>(text.Length);
        ReadOnlySpan<char> span = text.AsSpan();
        Span<char> pair = stackalloc char[2];
        int offset = 0;

        while (offset < span.Length)
        {
            OperationStatus status = Rune.DecodeFromUtf16(span[offset..], out Rune rune, out int consumed);
            if (status != OperationStatus.Done || consumed <= 0)
            {
                units.Clear();
                return false;
            }

            if (rune.Value == '\0')
            {
                units.Clear();
                return false;
            }

            if (rune.Utf16SequenceLength == 1)
            {
                units.Add(new CodePointDeliveryUnit(rune, span[offset], null));
            }
            else
            {
                rune.EncodeToUtf16(pair);
                units.Add(new CodePointDeliveryUnit(rune, pair[0], pair[1]));
            }

            offset += consumed;
        }

        return true;
    }

    /// <summary>
    /// 向已通过白名单校验的标准 Win32 <c>EDIT</c> 控件投递文本。
    /// </summary>
    public Win32MessageDispatchResult SendText(
        WindowFramework declaredFramework,
        long editHwnd,
        string text,
        TextDeliveryMode mode = TextDeliveryMode.EmReplaceSel,
        bool replaceAll = true,
        WindowIdentity? expectedWindowIdentity = null,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        ArgumentNullException.ThrowIfNull(text);

        Win32AllowlistDecision decision = Win32MessageAllowlist.Validate(
            declaredFramework,
            editHwnd,
            requiredKind: Win32ControlKind.Edit,
            expectedWindowIdentity: expectedWindowIdentity,
            requireEnabled: true);

        if (!decision.Allowed || decision.Target is null)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: decision.Error,
                Dispatched: false,
                Confirmed: false,
                Detail: decision.Detail,
                Target: decision.Target);
        }

        var handle = new HWND((nint)editHwnd);
        Win32AllowlistDecision? editSafety = ValidateEditControlSafety(handle, messageTimeoutMs);
        if (editSafety is not null)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: editSafety.Error,
                Dispatched: false,
                Confirmed: false,
                Detail: editSafety.Detail,
                Target: decision.Target);
        }

        if (!TryDecomposeCodePoints(text, out List<CodePointDeliveryUnit> units))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_INVALID_ARGUMENT,
                Dispatched: false,
                Confirmed: false,
                Detail: "输入文本包含无效 UTF-16 孤立代理项或空字符 NUL，拒绝投递。",
                Target: decision.Target);
        }

        return mode switch
        {
            TextDeliveryMode.EmReplaceSel => ExecuteReplaceSel(
                handle,
                decision.Target,
                text,
                replaceAll,
                messageTimeoutMs),

            TextDeliveryMode.WmChar => ExecuteWmChar(
                handle,
                decision.Target,
                text,
                units,
                replaceAll,
                messageTimeoutMs),

            _ => new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_INVALID_ARGUMENT,
                Dispatched: false,
                Confirmed: false,
                Detail: $"不支持的文本投递模式: {mode}",
                Target: decision.Target)
        };
    }

    /// <summary>从标准 Win32 <c>EDIT</c> 控件跨进程安全读取文本内容。</summary>
    public bool TryReadEditText(
        long editHwnd,
        out string text,
        out ErrorCode error,
        out string errorDetail,
        int messageTimeoutMs = Win32SafeMessenger.DefaultTimeoutMs)
    {
        text = string.Empty;
        var handle = new HWND((nint)editHwnd);
        if (handle.IsNull || !PInvoke.IsWindow(handle))
        {
            error = ErrorCode.ERR_STALE_TARGET;
            errorDetail = "目标编辑控件句柄无效。";
            return false;
        }

        if (!Win32SafeMessenger.TrySendTimeout(
                handle,
                WmGetTextLength,
                default,
                default,
                messageTimeoutMs,
                out nuint rawLen,
                out error,
                out errorDetail))
        {
            return false;
        }

        int charLength = checked((int)Math.Min(rawLen, 1_048_576u));
        if (charLength == 0)
        {
            text = string.Empty;
            error = ErrorCode.None;
            errorDetail = string.Empty;
            return true;
        }

        char[] buffer = new char[charLength + 1];
        fixed (char* pBuffer = buffer)
        {
            if (!Win32SafeMessenger.TrySendTimeout(
                    handle,
                    WmGetText,
                    new WPARAM((nuint)buffer.Length),
                    new LPARAM((nint)pBuffer),
                    messageTimeoutMs,
                    out nuint copied,
                    out error,
                    out errorDetail))
            {
                return false;
            }

            int actualChars = checked((int)Math.Min(copied, (nuint)charLength));
            text = new string(buffer, 0, actualChars);
            return true;
        }
    }

    private Win32MessageDispatchResult ExecuteReplaceSel(
        HWND handle,
        Win32ControlTarget target,
        string text,
        bool replaceAll,
        int messageTimeoutMs)
    {
        if (replaceAll)
        {
            if (!Win32SafeMessenger.TrySendTimeout(
                    handle,
                    EmSetSel,
                    new WPARAM(0),
                    new LPARAM(-1),
                    messageTimeoutMs,
                    out _,
                    out ErrorCode selErr,
                    out string selErrDetail))
            {
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: selErr,
                    Dispatched: false,
                    Confirmed: false,
                    Detail: $"EM_SETSEL(0, -1) 失败: {selErrDetail}",
                    Target: target);
            }
        }

        fixed (char* pText = text)
        {
            if (!Win32SafeMessenger.TrySendTimeout(
                    handle,
                    EmReplaceSel,
                    new WPARAM(1), // canUndo=TRUE
                    new LPARAM((nint)pText),
                    messageTimeoutMs,
                    out _,
                    out ErrorCode replaceErr,
                    out string replaceDetail))
            {
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: replaceErr,
                    Dispatched: replaceAll,
                    Confirmed: false,
                    Detail: $"EM_REPLACESEL 失败: {replaceDetail}",
                    Target: target);
            }
        }

        return BuildReadbackResult(target, text, replaceAll, "EM_REPLACESEL", messageTimeoutMs);
    }

    private Win32MessageDispatchResult ExecuteWmChar(
        HWND handle,
        Win32ControlTarget target,
        string text,
        List<CodePointDeliveryUnit> units,
        bool replaceAll,
        int messageTimeoutMs)
    {
        if (replaceAll)
        {
            if (!Win32SafeMessenger.TrySendTimeout(
                    handle,
                    EmSetSel,
                    new WPARAM(0),
                    new LPARAM(-1),
                    messageTimeoutMs,
                    out _,
                    out ErrorCode selErr,
                    out string selDetail))
            {
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: selErr,
                    Dispatched: false,
                    Confirmed: false,
                    Detail: $"WM_CHAR 前置 EM_SETSEL 失败: {selDetail}",
                    Target: target);
            }

            fixed (char* pEmpty = string.Empty)
            {
                if (!Win32SafeMessenger.TrySendTimeout(
                        handle,
                        EmReplaceSel,
                        new WPARAM(0),
                        new LPARAM((nint)pEmpty),
                        messageTimeoutMs,
                        out _,
                        out ErrorCode clrErr,
                        out string clrDetail))
                {
                    return new Win32MessageDispatchResult(
                        Success: false,
                        Error: clrErr,
                        Dispatched: true,
                        Confirmed: false,
                        Detail: $"WM_CHAR 前置清空失败: {clrDetail}",
                        Target: target);
                }
            }
        }

        bool anySent = false;
        foreach (CodePointDeliveryUnit unit in units)
        {
            if (!Win32SafeMessenger.TrySendTimeout(
                    handle,
                    WmChar,
                    new WPARAM(unit.HighOrBmpChar),
                    new LPARAM(WmCharKeyDataLParam),
                    messageTimeoutMs,
                    out _,
                    out ErrorCode charErr,
                    out string charDetail))
            {
                return new Win32MessageDispatchResult(
                    Success: false,
                    Error: charErr,
                    Dispatched: anySent,
                    Confirmed: false,
                    Detail: $"WM_CHAR(U+{unit.Scalar.Value:X}) 投递失败: {charDetail}",
                    Target: target);
            }

            anySent = true;

            if (unit.LowSurrogate.HasValue)
            {
                if (!Win32SafeMessenger.TrySendTimeout(
                        handle,
                        WmChar,
                        new WPARAM(unit.LowSurrogate.Value),
                        new LPARAM(WmCharKeyDataLParam),
                        messageTimeoutMs,
                        out _,
                        out ErrorCode lowErr,
                        out string lowDetail))
                {
                    return new Win32MessageDispatchResult(
                        Success: false,
                        Error: lowErr,
                        Dispatched: true,
                        Confirmed: false,
                        Detail: $"WM_CHAR 代理对低位(U+{unit.Scalar.Value:X}) 投递失败: {lowDetail}",
                        Target: target);
                }
            }
        }

        return BuildReadbackResult(target, text, replaceAll, $"WM_CHAR({units.Count} 码点)", messageTimeoutMs);
    }

    private Win32MessageDispatchResult BuildReadbackResult(
        Win32ControlTarget target,
        string expectedText,
        bool replaceAll,
        string modeLabel,
        int messageTimeoutMs)
    {
        if (!TryReadEditText(target.ControlHwnd, out string readback, out ErrorCode readErr, out string readDetail, messageTimeoutMs))
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: readErr,
                Dispatched: true,
                Confirmed: false,
                Detail: $"{modeLabel} 已派发但读回校验失败: {readDetail}",
                Target: target);
        }

        bool confirmed = replaceAll
            ? string.Equals(readback, expectedText, StringComparison.Ordinal)
            : readback.Contains(expectedText, StringComparison.Ordinal);

        if (!confirmed)
        {
            return new Win32MessageDispatchResult(
                Success: false,
                Error: ErrorCode.ERR_POSTCONDITION_FAILED,
                Dispatched: true,
                Confirmed: false,
                Detail: $"{modeLabel} 回读文本与预期不符 (期望长度={expectedText.Length}，实测长度={readback.Length})。",
                Target: target,
                ReadbackText: readback);
        }

        return new Win32MessageDispatchResult(
            Success: true,
            Error: ErrorCode.None,
            Dispatched: true,
            Confirmed: true,
            Detail: $"{modeLabel} 投递成功并通过读回核验 (长度={readback.Length})。",
            Target: target,
            ReadbackText: readback);
    }

    private static Win32AllowlistDecision? ValidateEditControlSafety(HWND handle, int timeoutMs)
    {
        uint style = unchecked((uint)PInvoke.GetWindowLongPtr(handle, WINDOW_LONG_PTR_INDEX.GWL_STYLE));
        if (SecurityPrimitives.HasPasswordWindowStyle(style))
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_SENSITIVE_TARGET,
                Detail: "目标 EDIT 控件带有 ES_PASSWORD 样式，拒绝文本读取与投递。");
        }

        if (Win32SafeMessenger.TrySendTimeout(
                handle,
                EmGetPasswordChar,
                default,
                default,
                timeoutMs,
                out nuint pwdChar,
                out _,
                out _) &&
            pwdChar != 0)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_SENSITIVE_TARGET,
                Detail: "目标 EDIT 控件已启用掩码字符 (EM_GETPASSWORDCHAR != 0)，拒绝文本投递。");
        }

        if ((style & EsReadOnly) != 0)
        {
            return new Win32AllowlistDecision(
                Allowed: false,
                Error: ErrorCode.ERR_PATTERN_UNAVAILABLE,
                Detail: "目标 EDIT 控件为只读 (ES_READONLY)。");
        }

        return null;
    }
}
