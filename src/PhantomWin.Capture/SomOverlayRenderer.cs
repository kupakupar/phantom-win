using System.Globalization;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Capture;

/// <summary>
/// 纯托管 BGRA32 Set-of-Mark (SoM) 视觉编号标注渲染器：
/// 直接在缩放后的图像像素缓冲上绘制高对比度元素边框与清晰像素字体编号徽章（[1]、[2]...），
/// 零 GDI+ / Python / GPU 依赖，单帧耗时通常低于 3ms。
/// </summary>
public static class SomOverlayRenderer
{
    // 5x7 清晰像素数字字模（0..9），每行 5 bit（MSB 在左）
    private static readonly byte[][] DigitGlyphs5x7 =
    [
        [0b01110, 0b10001, 0b10011, 0b10101, 0b11001, 0b10001, 0b01110], // 0
        [0b00100, 0b01100, 0b00100, 0b00100, 0b00100, 0b00100, 0b01110], // 1
        [0b01110, 0b10001, 0b00001, 0b00110, 0b01000, 0b10000, 0b11111], // 2
        [0b01110, 0b10001, 0b00001, 0b00110, 0b00001, 0b10001, 0b01110], // 3
        [0b00010, 0b00110, 0b01010, 0b10010, 0b11111, 0b00010, 0b00010], // 4
        [0b11111, 0b10000, 0b11110, 0b00001, 0b00001, 0b10001, 0b01110], // 5
        [0b00110, 0b01000, 0b10000, 0b11110, 0b10001, 0b10001, 0b01110], // 6
        [0b11111, 0b00001, 0b00010, 0b00100, 0b01000, 0b01000, 0b01000], // 7
        [0b01110, 0b10001, 0b10001, 0b01110, 0b10001, 0b10001, 0b01110], // 8
        [0b01110, 0b10001, 0b10001, 0b01111, 0b00001, 0b00010, 0b01100]  // 9
    ];

    private readonly record struct RectI(int Left, int Top, int Right, int Bottom)
    {
        public bool Intersects(RectI other) =>
            Left < other.Right && Right > other.Left && Top < other.Bottom && Bottom > other.Top;
    }

    /// <summary>
    /// 复制 BGRA32 缓冲并在其上绘制 SoM 边框与编号徽章。
    /// </summary>
    public static byte[] RenderAnnotations(
        byte[] bgraPixels,
        int width,
        int height,
        IReadOnlyList<SomMarkEntry> marks,
        double imageScale = 1.0)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        ArgumentNullException.ThrowIfNull(marks);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"无效图像尺寸: {width}x{height}");
        }

        byte[] output = new byte[bgraPixels.Length];
        Buffer.BlockCopy(bgraPixels, 0, output, 0, bgraPixels.Length);

        if (marks.Count == 0)
        {
            return output;
        }

        double effectiveScale = imageScale > 0 && double.IsFinite(imageScale) ? imageScale : 1.0;
        var placedBadges = new List<RectI>(marks.Count);

        // 先画全部元素边框，再画编号徽章，防止后续边框遮挡已放置的数字编号。
        foreach (SomMarkEntry mark in marks)
        {
            (byte b, byte g, byte r) = PickMarkColorBgr(mark);
            int left = Math.Clamp((int)Math.Round(mark.FrameTopLeft.X * effectiveScale), 0, width - 1);
            int top = Math.Clamp((int)Math.Round(mark.FrameTopLeft.Y * effectiveScale), 0, height - 1);
            int right = Math.Clamp((int)Math.Round(mark.FrameBottomRight.X * effectiveScale), left + 1, width);
            int bottom = Math.Clamp((int)Math.Round(mark.FrameBottomRight.Y * effectiveScale), top + 1, height);

            DrawRectOutline(output, width, height, left, top, right, bottom, b, g, r, thickness: 2);
        }

        int glyphScale = Math.Max(width, height) >= 900 ? 2 : 1;
        int padX = glyphScale == 2 ? 4 : 3;
        int padY = glyphScale == 2 ? 3 : 2;
        int charSpacing = glyphScale == 2 ? 2 : 1;
        int charW = 5 * glyphScale;
        int charH = 7 * glyphScale;

        foreach (SomMarkEntry mark in marks)
        {
            (byte b, byte g, byte r) = PickMarkColorBgr(mark);
            string digits = mark.MarkId.ToString(CultureInfo.InvariantCulture);
            int badgeW = (padX * 2) + (digits.Length * charW) + (Math.Max(0, digits.Length - 1) * charSpacing);
            int badgeH = (padY * 2) + charH;

            int anchorLeft = Math.Clamp((int)Math.Round(mark.FrameTopLeft.X * effectiveScale), 0, Math.Max(0, width - badgeW));
            int anchorTop = Math.Clamp((int)Math.Round(mark.FrameTopLeft.Y * effectiveScale) - badgeH + 2, 0, Math.Max(0, height - badgeH));
            if (anchorTop == 0 && mark.FrameTopLeft.Y * effectiveScale > badgeH)
            {
                anchorTop = Math.Clamp((int)Math.Round(mark.FrameTopLeft.Y * effectiveScale), 0, Math.Max(0, height - badgeH));
            }

            RectI badgeRect = PlaceBadgeAvoidingOverlap(anchorLeft, anchorTop, badgeW, badgeH, width, height, placedBadges);
            placedBadges.Add(badgeRect);

            // 外描边（纯白 1px）提升暗色背景上的可读性
            FillRect(output, width, height, badgeRect.Left - 1, badgeRect.Top - 1, badgeRect.Right + 1, badgeRect.Bottom + 1, 255, 255, 255);
            FillRect(output, width, height, badgeRect.Left, badgeRect.Top, badgeRect.Right, badgeRect.Bottom, b, g, r);

            int cursorX = badgeRect.Left + padX;
            int cursorY = badgeRect.Top + padY;
            for (int i = 0; i < digits.Length; i++)
            {
                char ch = digits[i];
                if (ch is >= '0' and <= '9')
                {
                    DrawDigit(output, width, height, cursorX, cursorY, ch - '0', glyphScale, 255, 255, 255);
                }

                cursorX += charW + charSpacing;
            }
        }

        return output;
    }

    private static RectI PlaceBadgeAvoidingOverlap(
        int anchorLeft,
        int anchorTop,
        int badgeW,
        int badgeH,
        int width,
        int height,
        List<RectI> placed)
    {
        int maxLeft = Math.Max(0, width - badgeW);
        int maxTop = Math.Max(0, height - badgeH);
        (int dx, int dy)[] offsets =
        [
            (0, 0),
            (0, badgeH + 2),
            (badgeW + 2, 0),
            (-(badgeW + 2), 0),
            (0, -(badgeH + 2)),
            (badgeW + 2, badgeH + 2)
        ];

        foreach ((int dx, int dy) in offsets)
        {
            int l = Math.Clamp(anchorLeft + dx, 0, maxLeft);
            int t = Math.Clamp(anchorTop + dy, 0, maxTop);
            var candidate = new RectI(l, t, l + badgeW, t + badgeH);
            bool overlaps = false;
            for (int i = 0; i < placed.Count; i++)
            {
                if (placed[i].Intersects(candidate))
                {
                    overlaps = true;
                    break;
                }
            }

            if (!overlaps)
            {
                return candidate;
            }
        }

        int fallbackL = Math.Clamp(anchorLeft, 0, maxLeft);
        int fallbackT = Math.Clamp(anchorTop, 0, maxTop);
        return new RectI(fallbackL, fallbackT, fallbackL + badgeW, fallbackT + badgeH);
    }

    private static (byte B, byte G, byte R) PickMarkColorBgr(SomMarkEntry mark)
    {
        if (string.Equals(mark.Source, "ocr", StringComparison.OrdinalIgnoreCase))
        {
            return (0x00, 0x6C, 0xEF); // 醒目橙 #EF6C00
        }

        return mark.ControlType.ToLowerInvariant() switch
        {
            "edit" or "document" => (0xE5, 0x88, 0x1E), // 蓝色 #1E88E5
            "checkbox" or "radiobutton" or "slider" => (0x32, 0x7D, 0x2E), // 绿色 #2E7D32
            "tabitem" or "menuitem" or "listitem" or "treeitem" or "combobox" => (0xAA, 0x24, 0x8E), // 紫色 #8E24AA
            _ => (0x35, 0x39, 0xE5) // 红色 #E53935（Button / Hyperlink / 其他可交互控件）
        };
    }

    private static void DrawRectOutline(
        byte[] bgra,
        int width,
        int height,
        int left,
        int top,
        int right,
        int bottom,
        byte b,
        byte g,
        byte r,
        int thickness)
    {
        int t = Math.Max(1, thickness);
        FillRect(bgra, width, height, left, top, right, top + t, b, g, r);
        FillRect(bgra, width, height, left, bottom - t, right, bottom, b, g, r);
        FillRect(bgra, width, height, left, top, left + t, bottom, b, g, r);
        FillRect(bgra, width, height, right - t, top, right, bottom, b, g, r);
    }

    private static void FillRect(
        byte[] bgra,
        int width,
        int height,
        int left,
        int top,
        int right,
        int bottom,
        byte b,
        byte g,
        byte r)
    {
        int x0 = Math.Clamp(left, 0, width);
        int y0 = Math.Clamp(top, 0, height);
        int x1 = Math.Clamp(right, 0, width);
        int y1 = Math.Clamp(bottom, 0, height);
        if (x1 <= x0 || y1 <= y0)
        {
            return;
        }

        int stride = width * 4;
        for (int y = y0; y < y1; y++)
        {
            int row = y * stride;
            for (int x = x0; x < x1; x++)
            {
                int idx = row + (x * 4);
                bgra[idx] = b;
                bgra[idx + 1] = g;
                bgra[idx + 2] = r;
                bgra[idx + 3] = 255;
            }
        }
    }

    private static void DrawDigit(
        byte[] bgra,
        int width,
        int height,
        int startX,
        int startY,
        int digit,
        int scale,
        byte b,
        byte g,
        byte r)
    {
        byte[] glyph = DigitGlyphs5x7[digit];
        for (int row = 0; row < 7; row++)
        {
            byte bits = glyph[row];
            for (int col = 0; col < 5; col++)
            {
                if (((bits >> (4 - col)) & 1) == 0)
                {
                    continue;
                }

                int px = startX + (col * scale);
                int py = startY + (row * scale);
                FillRect(bgra, width, height, px, py, px + scale, py + scale, b, g, r);
            }
        }
    }
}
