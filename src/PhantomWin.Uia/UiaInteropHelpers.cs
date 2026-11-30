using System.Runtime.InteropServices;
using System.Security.Cryptography;
using System.Text;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.System.Com;
using Windows.Win32.UI.Accessibility;

namespace PhantomWin.Uia;

/// <summary>
/// UIA 引擎内部与对外共享的结构化异常，携带规范 <see cref="ErrorCode"/> 与派发标记。
/// </summary>
public sealed class UiaOperationException : Exception
{
    public UiaOperationException(ErrorCode errorCode, string message, bool dispatched = true, Exception? innerException = null)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        Dispatched = dispatched;
    }

    public ErrorCode ErrorCode { get; }

    public bool Dispatched { get; }
}

internal static unsafe class UiaInteropHelpers
{
    internal const int UiaElementNotEnabledHr = unchecked((int)0x80040200);
    internal const int UiaElementNotAvailableHr = unchecked((int)0x80040201);
    internal const int UiaNotSupportedHr = unchecked((int)0x80040204);
    internal const int UiaTimeoutHr = unchecked((int)0x80131505);
    internal const int UiaInvalidOperationHr = unchecked((int)0x80131509);
    internal const int Win32TimeoutHr = unchecked((int)0x800705B4);
    internal const int RpcTimeoutHr = unchecked((int)0x8001011F);
    internal const int RpcServerUnavailableHr = unchecked((int)0x800706BA);
    internal const int RpcCallFailedHr = unchecked((int)0x800706BE);
    internal const int NoInterfaceHr = unchecked((int)0x80004002);

    internal static IUIAutomationElement? TryGetAliveRootElement(IUIAutomation2 uia, WindowIdentity target)
    {
        long hwnd = ResolveEffectiveHwnd(target);
        if (hwnd == 0 || !IsTargetWindowAlive(target))
        {
            return null;
        }

        try
        {
            return uia.ElementFromHandle(new HWND((nint)hwnd));
        }
        catch (COMException)
        {
            return null;
        }
    }

    /// <summary>
    /// 读取 CsWin32 返回的 BSTR 并确保通过 SysFreeString 释放原生内存。
    /// </summary>
    internal static string ReadAndFreeBstr(BSTR bstr)
    {
        if (bstr.Value == null)
        {
            return string.Empty;
        }

        try
        {
            return bstr.ToString();
        }
        finally
        {
            PInvoke.SysFreeString(bstr);
        }
    }

    /// <summary>
    /// 将托管字符串分配为原生 BSTR 并在作用域结束时严格释放。
    /// </summary>
    internal static void WithBstr(string? value, Action<BSTR> action)
    {
        ArgumentNullException.ThrowIfNull(action);
        string safeValue = value ?? string.Empty;
        fixed (char* pChars = safeValue)
        {
            BSTR bstr = PInvoke.SysAllocString(new PCWSTR(pChars));
            if (bstr.Value == null && safeValue.Length > 0)
            {
                throw new OutOfMemoryException("SysAllocString 分配 BSTR 失败。");
            }

            try
            {
                action(bstr);
            }
            finally
            {
                if (bstr.Value != null)
                {
                    PInvoke.SysFreeString(bstr);
                }
            }
        }
    }

    /// <summary>
    /// 读取元素 RuntimeId SAFEARRAY 并在 finally 中释放原生数组（兼容旧调用返回空数组）。
    /// </summary>
    internal static int[] ReadAndDestroyRuntimeId(IUIAutomationElement element) =>
        TryReadAndDestroyRuntimeId(element, out int[] runtimeId) ? runtimeId : [];

    /// <summary>
    /// 读取元素 RuntimeId SAFEARRAY 并在 finally 中释放原生数组；
    /// 严格区分“合法无 RuntimeId / 零元素空数组（返回 true + []）”与“原生 SAFEARRAY 状态失败 / 空数据指针 / 异常边界（返回 false）”。
    /// </summary>
    internal static bool TryReadAndDestroyRuntimeId(IUIAutomationElement element, out int[] runtimeId) =>
        TryExtractAndDestroySafeArray(element.GetRuntimeId(), out runtimeId);

    internal static bool TryExtractAndDestroySafeArrayForTest(nint psaPtr, out int[] runtimeId) =>
        TryExtractAndDestroySafeArray((SAFEARRAY*)psaPtr, out runtimeId);

    internal static bool TryExtractAndDestroySafeArray(SAFEARRAY* psa, out int[] runtimeId)
    {
        if (psa == null)
        {
            runtimeId = [];
            return true;
        }

        try
        {
            if (PInvoke.SafeArrayGetLBound(psa, 1, out int lbound).Failed ||
                PInvoke.SafeArrayGetUBound(psa, 1, out int ubound).Failed ||
                ubound < lbound - 1)
            {
                runtimeId = [];
                return false;
            }

            int count = ubound - lbound + 1;
            if (count == 0)
            {
                runtimeId = [];
                return true;
            }

            void* pData = null;
            if (PInvoke.SafeArrayAccessData(psa, &pData).Failed || pData == null)
            {
                runtimeId = [];
                return false;
            }

            try
            {
                runtimeId = new ReadOnlySpan<int>(pData, count).ToArray();
                return true;
            }
            finally
            {
                _ = PInvoke.SafeArrayUnaccessData(psa);
            }
        }
        finally
        {
            _ = PInvoke.SafeArrayDestroy(psa);
        }
    }

    internal static bool TryGetCachedBool(IUIAutomationElement element, UIA_PROPERTY_ID propertyId)
    {
        try
        {
            object? raw = element.GetCachedPropertyValue(propertyId);
            return raw is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    internal static bool TryGetCurrentBool(IUIAutomationElement element, UIA_PROPERTY_ID propertyId)
    {
        try
        {
            object? raw = element.GetCurrentPropertyValue(propertyId);
            return raw is bool b && b;
        }
        catch
        {
            return false;
        }
    }

    internal static void ReleaseCom(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                _ = Marshal.FinalReleaseComObject(obj);
            }
            catch
            {
            }
        }
    }

    internal static void ReleaseComReference(object? obj)
    {
        if (obj is not null && Marshal.IsComObject(obj))
        {
            try
            {
                _ = Marshal.ReleaseComObject(obj);
            }
            catch
            {
            }
        }
    }

    internal static void ReleaseAllComReferences(List<object>? comObjects)
    {
        if (comObjects is null || comObjects.Count == 0)
        {
            return;
        }

        for (int i = comObjects.Count - 1; i >= 0; i--)
        {
            ReleaseComReference(comObjects[i]);
        }

        comObjects.Clear();
    }

    internal static void ReleaseAllCom(List<object>? comObjects)
    {
        if (comObjects is null || comObjects.Count == 0)
        {
            return;
        }

        for (int i = comObjects.Count - 1; i >= 0; i--)
        {
            ReleaseCom(comObjects[i]);
        }

        comObjects.Clear();
    }

    internal static int[] TryGetCachedRuntimeId(IUIAutomationElement element) =>
        TryReadCachedRuntimeId(element, out int[] runtimeId) ? runtimeId : [];

    /// <summary>
    /// 读取元素缓存或实时 RuntimeId；严格区分“元素合法无 RuntimeId（返回 true + 空数组）”与“读取过程抛出异常/被拒绝（返回 false）”。
    /// </summary>
    internal static bool TryReadCachedRuntimeId(IUIAutomationElement element, out int[] runtimeId)
    {
        try
        {
            object? raw = element.GetCachedPropertyValue(UIA_PROPERTY_ID.UIA_RuntimeIdPropertyId);
            if (raw is int[] rid)
            {
                runtimeId = rid;
                return true;
            }

            if (raw is Array array)
            {
                var copy = new int[array.Length];
                for (int i = 0; i < array.Length; i++)
                {
                    copy[i] = Convert.ToInt32(array.GetValue(i));
                }

                runtimeId = copy;
                return true;
            }
        }
        catch
        {
        }

        try
        {
            return TryReadAndDestroyRuntimeId(element, out runtimeId);
        }
        catch
        {
            runtimeId = [];
            return false;
        }
    }

    internal static ScreenRect ToScreenRect(RECT rect) =>
        new(rect.left, rect.top, rect.right, rect.bottom);

    internal static bool IsTargetWindowAlive(WindowIdentity target)
    {
        if (target.Hwnd == 0 || !WindowIdentityResolver.IsWindowValid(target.Hwnd))
        {
            return false;
        }

        if (target.ContentHwnd != 0 && !WindowIdentityResolver.IsWindowValid(target.ContentHwnd))
        {
            return false;
        }

        if (target.Pid <= 0)
        {
            return true;
        }

        WindowIdentity? live = WindowIdentityResolver.ResolveIdentity(
            target.Hwnd,
            target.HostEpoch,
            target.Generation);

        if (live is null ||
            live.Pid != target.Pid ||
            live.SessionId != target.SessionId ||
            !string.Equals(live.DesktopName, target.DesktopName, StringComparison.OrdinalIgnoreCase) ||
            live.ContentPid != target.ContentPid ||
            live.ContentHwnd != target.ContentHwnd)
        {
            return false;
        }

        if (target.ProcessStartTimeUtcTicks > 0 &&
            live.ProcessStartTimeUtcTicks > 0 &&
            live.ProcessStartTimeUtcTicks != target.ProcessStartTimeUtcTicks)
        {
            return false;
        }

        if (target.ContentHwnd != 0 &&
            target.ContentPid > 0 &&
            WindowIdentityResolver.GetWindowProcessId(target.ContentHwnd) != target.ContentPid)
        {
            return false;
        }

        return true;
    }

    internal static long ResolveEffectiveHwnd(WindowIdentity target) =>
        target.ContentHwnd != 0 ? target.ContentHwnd : target.Hwnd;

    internal static string ComputeAncestorPathHash(IReadOnlyList<AncestorStep> chain)
    {
        if (chain.Count == 0)
        {
            return string.Empty;
        }

        var sb = new StringBuilder(chain.Count * 24);
        for (int i = 0; i < chain.Count; i++)
        {
            if (i > 0)
            {
                sb.Append('/');
            }

            AncestorStep step = chain[i];
            sb.Append(step.ControlType);
            sb.Append('[');
            sb.Append(step.AutomationId);
            sb.Append('|');
            sb.Append(step.Name);
            sb.Append("]#");
            sb.Append(step.SiblingIndex);
        }

        byte[] hash = SHA256.HashData(Encoding.UTF8.GetBytes(sb.ToString()));
        return Convert.ToHexStringLower(hash.AsSpan(0, 8));
    }

    internal static string MapControlTypeName(UIA_CONTROLTYPE_ID controlType) => controlType switch
    {
        UIA_CONTROLTYPE_ID.UIA_ButtonControlTypeId => "Button",
        UIA_CONTROLTYPE_ID.UIA_CalendarControlTypeId => "Calendar",
        UIA_CONTROLTYPE_ID.UIA_CheckBoxControlTypeId => "CheckBox",
        UIA_CONTROLTYPE_ID.UIA_ComboBoxControlTypeId => "ComboBox",
        UIA_CONTROLTYPE_ID.UIA_EditControlTypeId => "Edit",
        UIA_CONTROLTYPE_ID.UIA_HyperlinkControlTypeId => "Hyperlink",
        UIA_CONTROLTYPE_ID.UIA_ImageControlTypeId => "Image",
        UIA_CONTROLTYPE_ID.UIA_ListItemControlTypeId => "ListItem",
        UIA_CONTROLTYPE_ID.UIA_ListControlTypeId => "List",
        UIA_CONTROLTYPE_ID.UIA_MenuControlTypeId => "Menu",
        UIA_CONTROLTYPE_ID.UIA_MenuBarControlTypeId => "MenuBar",
        UIA_CONTROLTYPE_ID.UIA_MenuItemControlTypeId => "MenuItem",
        UIA_CONTROLTYPE_ID.UIA_ProgressBarControlTypeId => "ProgressBar",
        UIA_CONTROLTYPE_ID.UIA_RadioButtonControlTypeId => "RadioButton",
        UIA_CONTROLTYPE_ID.UIA_ScrollBarControlTypeId => "ScrollBar",
        UIA_CONTROLTYPE_ID.UIA_SliderControlTypeId => "Slider",
        UIA_CONTROLTYPE_ID.UIA_SpinnerControlTypeId => "Spinner",
        UIA_CONTROLTYPE_ID.UIA_StatusBarControlTypeId => "StatusBar",
        UIA_CONTROLTYPE_ID.UIA_TabControlTypeId => "Tab",
        UIA_CONTROLTYPE_ID.UIA_TabItemControlTypeId => "TabItem",
        UIA_CONTROLTYPE_ID.UIA_TextControlTypeId => "Text",
        UIA_CONTROLTYPE_ID.UIA_ToolBarControlTypeId => "ToolBar",
        UIA_CONTROLTYPE_ID.UIA_ToolTipControlTypeId => "ToolTip",
        UIA_CONTROLTYPE_ID.UIA_TreeControlTypeId => "Tree",
        UIA_CONTROLTYPE_ID.UIA_TreeItemControlTypeId => "TreeItem",
        UIA_CONTROLTYPE_ID.UIA_CustomControlTypeId => "Custom",
        UIA_CONTROLTYPE_ID.UIA_GroupControlTypeId => "Group",
        UIA_CONTROLTYPE_ID.UIA_ThumbControlTypeId => "Thumb",
        UIA_CONTROLTYPE_ID.UIA_DataGridControlTypeId => "DataGrid",
        UIA_CONTROLTYPE_ID.UIA_DataItemControlTypeId => "DataItem",
        UIA_CONTROLTYPE_ID.UIA_DocumentControlTypeId => "Document",
        UIA_CONTROLTYPE_ID.UIA_SplitButtonControlTypeId => "SplitButton",
        UIA_CONTROLTYPE_ID.UIA_WindowControlTypeId => "Window",
        UIA_CONTROLTYPE_ID.UIA_PaneControlTypeId => "Pane",
        UIA_CONTROLTYPE_ID.UIA_HeaderControlTypeId => "Header",
        UIA_CONTROLTYPE_ID.UIA_HeaderItemControlTypeId => "HeaderItem",
        UIA_CONTROLTYPE_ID.UIA_TableControlTypeId => "Table",
        UIA_CONTROLTYPE_ID.UIA_TitleBarControlTypeId => "TitleBar",
        UIA_CONTROLTYPE_ID.UIA_SeparatorControlTypeId => "Separator",
        UIA_CONTROLTYPE_ID.UIA_SemanticZoomControlTypeId => "SemanticZoom",
        UIA_CONTROLTYPE_ID.UIA_AppBarControlTypeId => "AppBar",
        _ => $"Unknown({(int)controlType})"
    };

    internal static string? TruncateSafeValuePreview(string? value, int maxLength = 120)
    {
        if (value is null)
        {
            return null;
        }

        if (value.Length <= maxLength)
        {
            return value;
        }

        return string.Concat(value.AsSpan(0, maxLength - 3), "...");
    }

    internal static bool IsElementNotAvailable(COMException ex) =>
        ex.HResult == UiaElementNotAvailableHr ||
        ex.HResult == RpcServerUnavailableHr ||
        ex.HResult == RpcCallFailedHr;

    internal static bool IsTimeout(COMException ex) =>
        ex.HResult == UiaTimeoutHr ||
        ex.HResult == Win32TimeoutHr ||
        ex.HResult == RpcTimeoutHr;

    internal static ErrorCode MapComException(COMException ex, ErrorCode fallback = ErrorCode.ERR_INTERNAL) =>
        ex.HResult switch
        {
            UiaElementNotAvailableHr => ErrorCode.ERR_STALE_TARGET,
            UiaElementNotEnabledHr => ErrorCode.ERR_ELEMENT_DISABLED,
            UiaNotSupportedHr or NoInterfaceHr => ErrorCode.ERR_PATTERN_UNAVAILABLE,
            UiaTimeoutHr or Win32TimeoutHr or RpcTimeoutHr => ErrorCode.ERR_TARGET_HUNG,
            RpcServerUnavailableHr or RpcCallFailedHr => ErrorCode.ERR_STALE_WINDOW,
            _ => fallback
        };
}
