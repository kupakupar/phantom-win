using System.Runtime.InteropServices;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Gdi;

namespace PhantomWin.Tests.Ocr;

/// <summary>
/// 离屏 GDI DIB 文本位图生成器（严格遵守 Wave 1 桌面零污染锁：不创建或显示任何可见窗口）。
/// </summary>
internal static unsafe class OffscreenBgraTextRenderer
{
    internal sealed record TextSpanSpec(
        string Text,
        int X,
        int Y,
        int FontHeightPx = 28,
        string FontFamily = "Microsoft YaHei UI",
        uint TextColorBgr = 0x00111111,
        int FontWeight = 400);

    public static byte[] Render(
        int width,
        int height,
        IReadOnlyList<TextSpanSpec> spans,
        bool setOpaqueAlpha = true,
        bool darkBackground = false,
        bool useClearType = true)
    {
        HDC screenDc = PInvoke.GetDC(HWND.Null);
        HDC memDc = PInvoke.CreateCompatibleDC(screenDc);
        DeleteObjectHBITMAPSafeHandle? hBitmap = null;

        try
        {
            var bmi = new BITMAPINFO();
            bmi.bmiHeader.biSize = (uint)sizeof(BITMAPINFOHEADER);
            bmi.bmiHeader.biWidth = width;
            bmi.bmiHeader.biHeight = -height; // top-down DIB
            bmi.bmiHeader.biPlanes = 1;
            bmi.bmiHeader.biBitCount = 32;
            bmi.bmiHeader.biCompression = 0; // BI_RGB

            void* pBits = null;
            hBitmap = PInvoke.CreateDIBSection(memDc, &bmi, DIB_USAGE.DIB_RGB_COLORS, out pBits, null, 0);
            HGDIOBJ oldBmp = PInvoke.SelectObject(memDc, new HGDIOBJ(hBitmap.DangerousGetHandle()));

            HGDIOBJ bgBrush = PInvoke.GetStockObject(
                darkBackground ? GET_STOCK_OBJECT_FLAGS.BLACK_BRUSH : GET_STOCK_OBJECT_FLAGS.WHITE_BRUSH);
            RECT full = new() { left = 0, top = 0, right = width, bottom = height };
            _ = PInvoke.FillRect(memDc, &full, new HBRUSH(bgBrush.Value));
            _ = PInvoke.SetBkMode(memDc, BACKGROUND_MODE.TRANSPARENT);

            foreach (TextSpanSpec span in spans)
            {
                LOGFONTW lf = new()
                {
                    lfHeight = -Math.Abs(span.FontHeightPx),
                    lfWeight = span.FontWeight,
                    lfCharSet = FONT_CHARSET.DEFAULT_CHARSET,
                    lfOutPrecision = FONT_OUTPUT_PRECISION.OUT_DEFAULT_PRECIS,
                    lfClipPrecision = FONT_CLIP_PRECISION.CLIP_DEFAULT_PRECIS,
                    lfQuality = useClearType ? FONT_QUALITY.CLEARTYPE_QUALITY : FONT_QUALITY.ANTIALIASED_QUALITY,
                    lfFaceName = span.FontFamily
                };

                using DeleteObjectHFONTSafeHandle hFont = PInvoke.CreateFontIndirect(in lf);
                HGDIOBJ oldFont = PInvoke.SelectObject(memDc, new HGDIOBJ(hFont.DangerousGetHandle()));
                try
                {
                    _ = PInvoke.SetTextColor(memDc, new COLORREF(span.TextColorBgr));
                    RECT rect = new()
                    {
                        left = span.X,
                        top = span.Y,
                        right = width - 4,
                        bottom = Math.Min(height, span.Y + Math.Max(40, span.FontHeightPx * 3))
                    };

                    fixed (char* pText = span.Text)
                    {
                        _ = PInvoke.DrawText(
                            memDc,
                            new PCWSTR(pText),
                            span.Text.Length,
                            ref rect,
                            DRAW_TEXT_FORMAT.DT_LEFT | DRAW_TEXT_FORMAT.DT_SINGLELINE | DRAW_TEXT_FORMAT.DT_NOPREFIX);
                    }
                }
                finally
                {
                    _ = PInvoke.SelectObject(memDc, oldFont);
                }
            }

            _ = PInvoke.SelectObject(memDc, oldBmp);
            GC.KeepAlive(hBitmap);

            byte[] bytes = new byte[width * height * 4];
            Marshal.Copy((nint)pBits, bytes, 0, bytes.Length);
            if (setOpaqueAlpha)
            {
                for (int i = 3; i < bytes.Length; i += 4)
                {
                    bytes[i] = 255;
                }
            }

            return bytes;
        }
        finally
        {
            hBitmap?.Dispose();
            _ = PInvoke.DeleteDC(memDc);
            _ = PInvoke.ReleaseDC(HWND.Null, screenDc);
        }
    }
}
