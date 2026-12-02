using System.Runtime.InteropServices;
using PhantomWin.Contracts.Identity;
using static PhantomWin.Worker.DirectInputNative;

namespace PhantomWin.Worker;

/// <summary>
/// A-10 加固版显式剪贴板粘贴守卫：
/// 1. 对异步处理剪贴板的 Chromium/Electron/Cef/WebView2 族禁用 paste，自动回退纯 Unicode 投递杜绝还原竞态与剪贴板泄露；
/// 2. 若用户剪贴板含图片/文件/RTF/HTML 等非纯文本格式，绝不清空破坏，直接返回 false 回退 Unicode；
/// 3. 写入临时文本时附加 ExcludeClipboardContentFromMonitorProcessing / CanIncludeInClipboardHistory=0 避免污染历史与云同步；
/// 4. 写入失败立即还原备份，粘贴后等待 120ms 再恢复原剪贴板内容。
/// </summary>
internal static class DirectClipboardGuard
{
    private static readonly Lazy<uint> ExcludeClipboardMonitorFormat =
        new(() => RegisterClipboardFormatW("ExcludeClipboardContentFromMonitorProcessing"));

    private static readonly Lazy<uint> CanIncludeInClipboardHistoryFormat =
        new(() => RegisterClipboardFormatW("CanIncludeInClipboardHistory"));

    internal static bool TryPasteUnicodeWithBackupRestore(string text, WindowFramework declaredFramework)
    {
        if (declaredFramework.IsChromiumEngine())
        {
            return false;
        }

        if (!TryBackupTextOnlyClipboard(out string? originalText, out bool hadText))
        {
            return false;
        }

        if (!TryWriteClipboardUnicodeText(text, excludeFromHistory: true))
        {
            RestoreBackedUpClipboard(originalText, hadText);
            return false;
        }

        try
        {
            DirectInputSynthesizer.SendKeyCombo([VkControl], (ushort)'V');
            Thread.Sleep(120);
            return true;
        }
        finally
        {
            RestoreBackedUpClipboard(originalText, hadText);
        }
    }

    private static void RestoreBackedUpClipboard(string? originalText, bool hadText)
    {
        if (hadText && originalText is not null)
        {
            if (!TryWriteClipboardUnicodeText(originalText, excludeFromHistory: false))
            {
                // 若原文本写回失败，尽力清空剪贴板防止刚粘贴的临时文本残留泄露。
                _ = TryClearClipboard();
            }
        }
        else if (!hadText)
        {
            _ = TryClearClipboard();
        }
    }

    private static bool TryOpenClipboardWithRetry()
    {
        for (int attempt = 0; attempt < 5; attempt++)
        {
            if (OpenClipboard(0))
            {
                return true;
            }

            Thread.Sleep(10);
        }

        return false;
    }

    private static bool TryBackupTextOnlyClipboard(out string? text, out bool hadText)
    {
        text = null;
        hadText = false;
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            // A-10：枚举全部剪贴板格式，只要存在任意非纯文本格式（图片、文件、RTF、HTML 等）就放弃 paste 保护用户内容。
            uint fmt = 0;
            while ((fmt = EnumClipboardFormats(fmt)) != 0)
            {
                if (fmt is not (CfText or CfOemText or CfUnicodeText or CfLocale))
                {
                    return false;
                }
            }

            if (!IsClipboardFormatAvailable(CfUnicodeText))
            {
                return true;
            }

            nint handle = GetClipboardData(CfUnicodeText);
            if (handle == 0)
            {
                return false;
            }

            nint ptr = GlobalLock(handle);
            if (ptr == 0)
            {
                return false;
            }

            try
            {
                text = Marshal.PtrToStringUni(ptr);
                hadText = text is not null;
                return true;
            }
            finally
            {
                _ = GlobalUnlock(handle);
            }
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    private static bool TryWriteClipboardUnicodeText(string text, bool excludeFromHistory)
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            if (!EmptyClipboard())
            {
                return false;
            }

            nuint bytes = (nuint)((text.Length + 1) * sizeof(char));
            nint hGlobal = GlobalAlloc(GmemMoveable, bytes);
            if (hGlobal == 0)
            {
                return false;
            }

            nint ptr = GlobalLock(hGlobal);
            if (ptr == 0)
            {
                _ = GlobalFree(hGlobal);
                return false;
            }

            try
            {
                Marshal.Copy(text.ToCharArray(), 0, ptr, text.Length);
                Marshal.WriteInt16(ptr, text.Length * sizeof(char), 0);
            }
            finally
            {
                _ = GlobalUnlock(hGlobal);
            }

            if (SetClipboardData(CfUnicodeText, hGlobal) == 0)
            {
                _ = GlobalFree(hGlobal);
                return false;
            }

            if (excludeFromHistory)
            {
                TryAttachZeroDwordClipboardFormat(ExcludeClipboardMonitorFormat.Value);
                TryAttachZeroDwordClipboardFormat(CanIncludeInClipboardHistoryFormat.Value);
            }

            return true;
        }
        finally
        {
            _ = CloseClipboard();
        }
    }

    private static void TryAttachZeroDwordClipboardFormat(uint format)
    {
        if (format == 0)
        {
            return;
        }

        nint hMem = GlobalAlloc(GmemMoveable, sizeof(uint));
        if (hMem == 0)
        {
            return;
        }

        nint p = GlobalLock(hMem);
        if (p == 0)
        {
            _ = GlobalFree(hMem);
            return;
        }

        try
        {
            Marshal.WriteInt32(p, 0);
        }
        finally
        {
            _ = GlobalUnlock(hMem);
        }

        if (SetClipboardData(format, hMem) == 0)
        {
            _ = GlobalFree(hMem);
        }
    }

    private static bool TryClearClipboard()
    {
        if (!TryOpenClipboardWithRetry())
        {
            return false;
        }

        try
        {
            return EmptyClipboard();
        }
        finally
        {
            _ = CloseClipboard();
        }
    }
}
