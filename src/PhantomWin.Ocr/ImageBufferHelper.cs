using System.Buffers;
using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using WinRT;

namespace PhantomWin.Ocr;

/// <summary>
/// 高性能 BGRA 位图裁剪、2x Catmull-Rom 放大与多 ROI 合图 <see cref="SoftwareBitmap"/> 零额外拷贝填充辅助类。
/// </summary>
internal static unsafe class ImageBufferHelper
{
    [ComImport]
    [Guid("5B0D3235-4DBA-4D44-865E-8F1D0E4FD04D")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    private interface IMemoryBufferByteAccess
    {
        [PreserveSig]
        int GetBuffer(out byte* value, out uint capacity);
    }

    internal readonly record struct PixelRegion(int X, int Y, int Width, int Height);

    internal readonly record struct BgraColor(byte B, byte G, byte R, byte A)
    {
        public int Luminance => ((R * 77) + (G * 150) + (B * 29)) >> 8;
    }

    internal readonly record struct AtlasSlot(
        PixelRegion SourceRegion,
        int DestX,
        int DestY,
        int DestWidth,
        int DestHeight,
        int BandTop,
        int BandBottom,
        BgraColor BackgroundColor,
        bool FromInitialSmallLine);

    /// <summary>
    /// 采样 ROI 四角像素中值/均值作为背景填充色，避免合图边缘产生锐利伪边框干扰 WinRT OCR 二值化。
    /// </summary>
    internal static BgraColor SampleBorderColor(
        ReadOnlySpan<byte> bgraPixels,
        int fullWidth,
        int fullHeight,
        PixelRegion region)
    {
        ValidateRegion(bgraPixels.Length, fullWidth, fullHeight, region);

        int x0 = region.X;
        int x1 = region.X + region.Width - 1;
        int y0 = region.Y;
        int y1 = region.Y + region.Height - 1;
        int stride = fullWidth * 4;

        int i00 = (y0 * stride) + (x0 * 4);
        int i10 = (y0 * stride) + (x1 * 4);
        int i01 = (y1 * stride) + (x0 * 4);
        int i11 = (y1 * stride) + (x1 * 4);

        byte b = (byte)((bgraPixels[i00] + bgraPixels[i10] + bgraPixels[i01] + bgraPixels[i11] + 2) >> 2);
        byte g = (byte)((bgraPixels[i00 + 1] + bgraPixels[i10 + 1] + bgraPixels[i01 + 1] + bgraPixels[i11 + 1] + 2) >> 2);
        byte r = (byte)((bgraPixels[i00 + 2] + bgraPixels[i10 + 2] + bgraPixels[i01 + 2] + bgraPixels[i11 + 2] + 2) >> 2);
        return new BgraColor(b, g, r, 255);
    }

    /// <summary>
    /// 从原始 BGRA8 缓冲直接裁剪子矩形并写入新分配的 <see cref="SoftwareBitmap"/>。
    /// 调用方必须通过 <c>using</c> 确定性释放返回值。
    /// </summary>
    internal static SoftwareBitmap CreateSoftwareBitmapFromRegion(
        ReadOnlySpan<byte> bgraPixels,
        int fullWidth,
        int fullHeight,
        PixelRegion region,
        BitmapAlphaMode alphaMode = BitmapAlphaMode.Ignore)
    {
        ValidateRegion(bgraPixels.Length, fullWidth, fullHeight, region);

        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, region.Width, region.Height, alphaMode);
        try
        {
            using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Write);
            BitmapPlaneDescription plane = buffer.GetPlaneDescription(0);
            using IMemoryBufferReference reference = buffer.CreateReference();

            IMemoryBufferByteAccess byteAccess = reference.As<IMemoryBufferByteAccess>();
            int hr = byteAccess.GetBuffer(out byte* dstBase, out uint capacity);
            Marshal.ThrowExceptionForHR(hr);

            int srcStride = fullWidth * 4;
            int copyRowBytes = region.Width * 4;
            long requiredEnd = plane.StartIndex + ((long)(region.Height - 1) * plane.Stride) + copyRowBytes;
            if (dstBase == null || capacity < requiredEnd)
            {
                throw new InvalidOperationException("SoftwareBitmap 内存缓冲容量不足。");
            }

            fixed (byte* srcPinned = bgraPixels)
            {
                for (int y = 0; y < region.Height; y++)
                {
                    byte* srcRow = srcPinned + ((long)(region.Y + y) * srcStride) + ((long)region.X * 4);
                    byte* dstRow = dstBase + plane.StartIndex + ((long)y * plane.Stride);
                    Buffer.MemoryCopy(srcRow, dstRow, copyRowBytes, copyRowBytes);
                }
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 使用 2x Catmull-Rom 双三次插值放大指定 BGRA8 子区域并写入新的 <see cref="SoftwareBitmap"/>，
    /// 保留小字笔画锐度并抑制 2x 放大带来的边缘模糊。调用方必须通过 <c>using</c> 确定性释放返回值。
    /// </summary>
    internal static SoftwareBitmap CreateUpscaled2xSoftwareBitmap(
        ReadOnlySpan<byte> bgraPixels,
        int fullWidth,
        int fullHeight,
        PixelRegion region,
        BitmapAlphaMode alphaMode = BitmapAlphaMode.Ignore)
    {
        ValidateRegion(bgraPixels.Length, fullWidth, fullHeight, region);

        int dstWidth = checked(region.Width * 2);
        int dstHeight = checked(region.Height * 2);
        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, dstWidth, dstHeight, alphaMode);
        try
        {
            using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Write);
            BitmapPlaneDescription plane = buffer.GetPlaneDescription(0);
            using IMemoryBufferReference reference = buffer.CreateReference();

            IMemoryBufferByteAccess byteAccess = reference.As<IMemoryBufferByteAccess>();
            int hr = byteAccess.GetBuffer(out byte* dstBase, out uint capacity);
            Marshal.ThrowExceptionForHR(hr);

            int copyRowBytes = dstWidth * 4;
            long requiredEnd = plane.StartIndex + ((long)(dstHeight - 1) * plane.Stride) + copyRowBytes;
            if (dstBase == null || capacity < requiredEnd)
            {
                throw new InvalidOperationException("放大后的 SoftwareBitmap 内存缓冲容量不足。");
            }

            fixed (byte* srcPinned = bgraPixels)
            {
                Upscale2xCatmullRomInto(
                    srcPinned,
                    fullWidth * 4,
                    region,
                    dstBase,
                    plane.StartIndex,
                    plane.Stride,
                    dstOffsetX: 0,
                    dstOffsetY: 0,
                    ignoreAlpha: alphaMode == BitmapAlphaMode.Ignore);
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    /// <summary>
    /// 将多个小字 ROI 按 2x Catmull-Rom 放大并拼接为单张垂直条带合图 <see cref="SoftwareBitmap"/>，
    /// 每条带使用对应 ROI 四角采样背景色填充留白，使单次 WinRT OCR 即可完成多区域放大重识。
    /// </summary>
    internal static SoftwareBitmap CreateUpscaled2xAtlasSoftwareBitmap(
        ReadOnlySpan<byte> bgraPixels,
        int fullWidth,
        int fullHeight,
        IReadOnlyList<AtlasSlot> slots,
        int atlasWidth,
        int atlasHeight,
        BitmapAlphaMode alphaMode = BitmapAlphaMode.Ignore)
    {
        ArgumentNullException.ThrowIfNull(slots);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(atlasWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(atlasHeight);

        var bitmap = new SoftwareBitmap(BitmapPixelFormat.Bgra8, atlasWidth, atlasHeight, alphaMode);
        try
        {
            using BitmapBuffer buffer = bitmap.LockBuffer(BitmapBufferAccessMode.Write);
            BitmapPlaneDescription plane = buffer.GetPlaneDescription(0);
            using IMemoryBufferReference reference = buffer.CreateReference();

            IMemoryBufferByteAccess byteAccess = reference.As<IMemoryBufferByteAccess>();
            int hr = byteAccess.GetBuffer(out byte* dstBase, out uint capacity);
            Marshal.ThrowExceptionForHR(hr);

            int rowBytes = atlasWidth * 4;
            long requiredEnd = plane.StartIndex + ((long)(atlasHeight - 1) * plane.Stride) + rowBytes;
            if (dstBase == null || capacity < requiredEnd)
            {
                throw new InvalidOperationException("合图 SoftwareBitmap 内存缓冲容量不足。");
            }

            bool ignoreAlpha = alphaMode == BitmapAlphaMode.Ignore;
            fixed (byte* srcPinned = bgraPixels)
            {
                int srcStride = fullWidth * 4;
                for (int s = 0; s < slots.Count; s++)
                {
                    AtlasSlot slot = slots[s];
                    ValidateRegion(bgraPixels.Length, fullWidth, fullHeight, slot.SourceRegion);

                    // 以该 ROI 四角采样背景色填充整个水平条带 [BandTop .. BandBottom)，消除合图边界色差干扰
                    uint bgPacked = (uint)slot.BackgroundColor.B
                        | ((uint)slot.BackgroundColor.G << 8)
                        | ((uint)slot.BackgroundColor.R << 16)
                        | ((uint)(ignoreAlpha ? 255 : slot.BackgroundColor.A) << 24);

                    int bandTop = Math.Clamp(slot.BandTop, 0, atlasHeight);
                    int bandBottom = Math.Clamp(slot.BandBottom, bandTop, atlasHeight);
                    for (int y = bandTop; y < bandBottom; y++)
                    {
                        uint* dstRow = (uint*)(dstBase + plane.StartIndex + ((long)y * plane.Stride));
                        new Span<uint>(dstRow, atlasWidth).Fill(bgPacked);
                    }

                    Upscale2xCatmullRomInto(
                        srcPinned,
                        srcStride,
                        slot.SourceRegion,
                        dstBase,
                        plane.StartIndex,
                        plane.Stride,
                        slot.DestX,
                        slot.DestY,
                        ignoreAlpha);
                }
            }

            return bitmap;
        }
        catch
        {
            bitmap.Dispose();
            throw;
        }
    }

    private static void Upscale2xCatmullRomInto(
        byte* srcPinned,
        int srcStride,
        PixelRegion region,
        byte* dstBase,
        int dstStartIndex,
        int dstStride,
        int dstOffsetX,
        int dstOffsetY,
        bool ignoreAlpha)
    {
        int w = region.Width;
        int h = region.Height;
        int dstWidth = checked(w * 2);
        int dstHeight = checked(h * 2);
        int maxLocalX = w - 1;
        int maxLocalY = h - 1;
        int channels = ignoreAlpha ? 3 : 4;
        int bufStride = checked(dstWidth * channels);
        int requiredShorts = checked(h * bufStride);

        short[] horizBuffer = ArrayPool<short>.Shared.Rent(requiredShorts);
        try
        {
            fixed (short* hBuf = horizBuffer)
            {
                // 1. 水平 2x Catmull-Rom 滤波（a=-0.5 定点 1024 基底：t=0.25 -> [-72,888,248,-40], t=0.75 -> [-40,248,888,-72]）
                for (int sy = 0; sy < h; sy++)
                {
                    byte* srcRow = srcPinned + ((long)(region.Y + sy) * srcStride) + ((long)region.X * 4);
                    short* hRow = hBuf + ((long)sy * bufStride);

                    if (ignoreAlpha && w >= 4)
                    {
                        // dx = 0: 边界像素 0
                        hRow[0] = srcRow[0];
                        hRow[1] = srcRow[1];
                        hRow[2] = srcRow[2];

                        // dx = 1, 2 (k = 0 -> [0, 0, 1, 2])
                        WriteHorizPairRgb(srcRow, srcRow, srcRow + 4, srcRow + 8, hRow + 3);

                        // 内部像素 k = 1 .. w-3，每加载 4 源像素直接产出 2 个目标像素，零边界夹紧
                        int lastInner = w - 3;
                        for (int k = 1; k <= lastInner; k++)
                        {
                            byte* p0 = srcRow + ((k - 1) * 4);
                            WriteHorizPairRgb(p0, p0 + 4, p0 + 8, p0 + 12, hRow + (((k * 2) + 1) * 3));
                        }

                        // dx = 2w-3, 2w-2 (k = w-2 -> [w-3, w-2, w-1, w-1])
                        byte* tailBase = srcRow + ((w - 3) * 4);
                        WriteHorizPairRgb(tailBase, tailBase + 4, tailBase + 8, tailBase + 8, hRow + (((w * 2) - 3) * 3));

                        // dx = dstWidth - 1: 边界像素 w-1
                        byte* lastSrc = srcRow + (maxLocalX * 4);
                        short* lastDst = hRow + ((dstWidth - 1) * 3);
                        lastDst[0] = lastSrc[0];
                        lastDst[1] = lastSrc[1];
                        lastDst[2] = lastSrc[2];
                    }
                    else
                    {
                        for (int dx = 0; dx < dstWidth; dx++)
                        {
                            int ix = (dx - 1) >> 1;
                            int xm1 = Math.Clamp(ix - 1, 0, maxLocalX) * 4;
                            int x0 = Math.Clamp(ix, 0, maxLocalX) * 4;
                            int x1 = Math.Clamp(ix + 1, 0, maxLocalX) * 4;
                            int x2 = Math.Clamp(ix + 2, 0, maxLocalX) * 4;

                            int w0, w1, w2, w3;
                            if (dx == 0)
                            {
                                w0 = 0; w1 = 1024; w2 = 0; w3 = 0; x0 = 0;
                            }
                            else if (dx == dstWidth - 1)
                            {
                                w0 = 0; w1 = 1024; w2 = 0; w3 = 0; x0 = maxLocalX * 4;
                            }
                            else if ((dx & 1) == 1)
                            {
                                w0 = -72; w1 = 888; w2 = 248; w3 = -40;
                            }
                            else
                            {
                                w0 = -40; w1 = 248; w2 = 888; w3 = -72;
                            }

                            byte* p0 = srcRow + xm1;
                            byte* p1 = srcRow + x0;
                            byte* p2 = srcRow + x1;
                            byte* p3 = srcRow + x2;
                            short* outPx = hRow + (dx * channels);
                            for (int c = 0; c < channels; c++)
                            {
                                int val = (p0[c] * w0) + (p1[c] * w1) + (p2[c] * w2) + (p3[c] * w3);
                                outPx[c] = (short)((val + 512) >> 10);
                            }
                        }
                    }
                }

                // 2. 垂直 2x Catmull-Rom 滤波并直接写入 SoftwareBitmap 目标位置
                for (int dy = 0; dy < dstHeight; dy++)
                {
                    int iy = (dy - 1) >> 1;
                    int ym1 = Math.Clamp(iy - 1, 0, maxLocalY);
                    int y0 = Math.Clamp(iy, 0, maxLocalY);
                    int y1 = Math.Clamp(iy + 1, 0, maxLocalY);
                    int y2 = Math.Clamp(iy + 2, 0, maxLocalY);

                    int w0, w1, w2, w3;
                    if (dy == 0)
                    {
                        w0 = 0; w1 = 1024; w2 = 0; w3 = 0;
                        y0 = 0;
                    }
                    else if (dy == dstHeight - 1)
                    {
                        w0 = 0; w1 = 1024; w2 = 0; w3 = 0;
                        y0 = maxLocalY;
                    }
                    else if ((dy & 1) == 1)
                    {
                        w0 = -72; w1 = 888; w2 = 248; w3 = -40;
                    }
                    else
                    {
                        w0 = -40; w1 = 248; w2 = 888; w3 = -72;
                    }

                    short* r0 = hBuf + ((long)ym1 * bufStride);
                    short* r1 = hBuf + ((long)y0 * bufStride);
                    short* r2 = hBuf + ((long)y1 * bufStride);
                    short* r3 = hBuf + ((long)y2 * bufStride);
                    byte* dstRow = dstBase + dstStartIndex + ((long)(dstOffsetY + dy) * dstStride) + ((long)dstOffsetX * 4);

                    if (ignoreAlpha)
                    {
                        if (dy == 0 || dy == dstHeight - 1)
                        {
                            for (int dx = 0; dx < dstWidth; dx++)
                            {
                                int sIdx = dx * 3;
                                int dIdx = dx * 4;
                                dstRow[dIdx] = ClampByte(r1[sIdx]);
                                dstRow[dIdx + 1] = ClampByte(r1[sIdx + 1]);
                                dstRow[dIdx + 2] = ClampByte(r1[sIdx + 2]);
                                dstRow[dIdx + 3] = 255;
                            }
                        }
                        else
                        {
                            for (int dx = 0; dx < dstWidth; dx++)
                            {
                                int sIdx = dx * 3;
                                int dIdx = dx * 4;
                                int b = ((r0[sIdx] * w0) + (r1[sIdx] * w1) + (r2[sIdx] * w2) + (r3[sIdx] * w3) + 512) >> 10;
                                int g = ((r0[sIdx + 1] * w0) + (r1[sIdx + 1] * w1) + (r2[sIdx + 1] * w2) + (r3[sIdx + 1] * w3) + 512) >> 10;
                                int r = ((r0[sIdx + 2] * w0) + (r1[sIdx + 2] * w1) + (r2[sIdx + 2] * w2) + (r3[sIdx + 2] * w3) + 512) >> 10;
                                dstRow[dIdx] = ClampByte(b);
                                dstRow[dIdx + 1] = ClampByte(g);
                                dstRow[dIdx + 2] = ClampByte(r);
                                dstRow[dIdx + 3] = 255;
                            }
                        }
                    }
                    else
                    {
                        for (int i = 0; i < bufStride; i++)
                        {
                            int v = ((r0[i] * w0) + (r1[i] * w1) + (r2[i] * w2) + (r3[i] * w3) + 512) >> 10;
                            dstRow[i] = ClampByte(v);
                        }
                    }
                }
            }
        }
        finally
        {
            ArrayPool<short>.Shared.Return(horizBuffer);
        }
    }

    private static void WriteHorizPairRgb(byte* p0, byte* p1, byte* p2, byte* p3, short* dstPair)
    {
        int b0 = p0[0], b1 = p1[0], b2 = p2[0], b3 = p3[0];
        int g0 = p0[1], g1 = p1[1], g2 = p2[1], g3 = p3[1];
        int r0 = p0[2], r1 = p1[2], r2 = p2[2], r3 = p3[2];

        // 奇数目标像素 (t = 0.25): [-72, 888, 248, -40]
        dstPair[0] = (short)(((-72 * b0) + (888 * b1) + (248 * b2) - (40 * b3) + 512) >> 10);
        dstPair[1] = (short)(((-72 * g0) + (888 * g1) + (248 * g2) - (40 * g3) + 512) >> 10);
        dstPair[2] = (short)(((-72 * r0) + (888 * r1) + (248 * r2) - (40 * r3) + 512) >> 10);

        // 偶数目标像素 (t = 0.75): [-40, 248, 888, -72]
        dstPair[3] = (short)(((-40 * b0) + (248 * b1) + (888 * b2) - (72 * b3) + 512) >> 10);
        dstPair[4] = (short)(((-40 * g0) + (248 * g1) + (888 * g2) - (72 * g3) + 512) >> 10);
        dstPair[5] = (short)(((-40 * r0) + (248 * r1) + (888 * r2) - (72 * r3) + 512) >> 10);
    }

    private static byte ClampByte(int value) =>
        (uint)value <= 255u ? (byte)value : (value < 0 ? (byte)0 : (byte)255);

    /// <summary>
    /// 扫描图像水平高对比度边缘带并按水平空白间隙切分为紧凑文本块，
    /// 精准定位 1x OCR 漏识的小字号文本同时避免把整行空白/控件边框拼成超宽 2x ROI。
    /// </summary>
    internal static List<PixelRegion> FindMissedTextBands(
        ReadOnlySpan<byte> bgraPixels,
        int width,
        int height,
        IReadOnlyList<OcrLineHit> recognizedLines,
        int smallLineHeightThresholdPx)
    {
        if (width < 8 || height < 6)
        {
            return [];
        }

        const int edgeThreshold = 42;
        const int minRowTransitions = 3;
        const int sampleStepX = 2;

        bool[] rowCoveredByLargeLine = new bool[height];
        foreach (OcrLineHit line in recognizedLines)
        {
            if (line.Height >= smallLineHeightThresholdPx)
            {
                int top = Math.Clamp(line.TopLeft.Y, 0, height - 1);
                int bottom = Math.Clamp(line.BottomRight.Y, 0, height);
                for (int y = top; y < bottom; y++)
                {
                    rowCoveredByLargeLine[y] = true;
                }
            }
        }

        int stride = width * 4;
        bool[] rowActive = new bool[height];

        fixed (byte* srcPinned = bgraPixels)
        {
            for (int y = 0; y < height; y++)
            {
                if (rowCoveredByLargeLine[y])
                {
                    continue;
                }

                byte* row = srcPinned + ((long)y * stride);
                int transitions = 0;

                int prevB = row[0];
                int prevG = row[1];
                int prevR = row[2];

                for (int x = sampleStepX; x < width; x += sampleStepX)
                {
                    byte* px = row + (x * 4);
                    int diff = Math.Abs(px[0] - prevB) + Math.Abs(px[1] - prevG) + Math.Abs(px[2] - prevR);
                    if (diff >= edgeThreshold)
                    {
                        transitions++;
                    }

                    prevB = px[0];
                    prevG = px[1];
                    prevR = px[2];
                }

                if (transitions >= minRowTransitions)
                {
                    rowActive[y] = true;
                }
            }

            // 将相邻活跃行聚类成垂直条带（允许 <= 4px 垂直行间断裂），再对每条带做水平列投影拆出紧凑文本块
            int colCount = (width + sampleStepX - 1) / sampleStepX;
            int[] colTransitions = ArrayPool<int>.Shared.Rent(colCount);
            try
            {
                var bands = new List<PixelRegion>();
                int bandStart = -1;
                int bandEnd = -1;
                int gap = 0;

                for (int y = 0; y < height; y++)
                {
                    if (rowActive[y])
                    {
                        if (bandStart < 0)
                        {
                            bandStart = y;
                        }

                        bandEnd = y + 1;
                        gap = 0;
                    }
                    else if (bandStart >= 0)
                    {
                        gap++;
                        if (gap > 4)
                        {
                            EmitCompactSegmentsInBand(
                                bands,
                                srcPinned,
                                stride,
                                width,
                                height,
                                bandStart,
                                bandEnd,
                                colTransitions,
                                colCount,
                                recognizedLines,
                                smallLineHeightThresholdPx);
                            bandStart = -1;
                        }
                    }
                }

                if (bandStart >= 0)
                {
                    EmitCompactSegmentsInBand(
                        bands,
                        srcPinned,
                        stride,
                        width,
                        height,
                        bandStart,
                        bandEnd,
                        colTransitions,
                        colCount,
                        recognizedLines,
                        smallLineHeightThresholdPx);
                }

                return bands;
            }
            finally
            {
                ArrayPool<int>.Shared.Return(colTransitions);
            }
        }
    }

    private static void EmitCompactSegmentsInBand(
        List<PixelRegion> bands,
        byte* srcPinned,
        int stride,
        int width,
        int height,
        int startY,
        int endY,
        int[] colTransitions,
        int colCount,
        IReadOnlyList<OcrLineHit> recognizedLines,
        int smallLineHeightThresholdPx)
    {
        const int edgeThreshold = 42;
        const int sampleStepX = 2;
        const int maxHorizontalGapCols = 24; // 24 * 2 = 48px：超过 48px 的纯空白间隔拆为独立紧致 ROI

        int rawHeight = endY - startY;
        if (rawHeight < 4 || rawHeight > smallLineHeightThresholdPx + 10)
        {
            return;
        }

        Array.Clear(colTransitions, 0, colCount);

        for (int y = startY; y < endY; y++)
        {
            byte* row = srcPinned + ((long)y * stride);
            int prevB = row[0];
            int prevG = row[1];
            int prevR = row[2];

            for (int c = 1, x = sampleStepX; x < width; c++, x += sampleStepX)
            {
                byte* px = row + (x * 4);
                int diff = Math.Abs(px[0] - prevB) + Math.Abs(px[1] - prevG) + Math.Abs(px[2] - prevR);
                if (diff >= edgeThreshold)
                {
                    colTransitions[c]++;
                }

                prevB = px[0];
                prevG = px[1];
                prevR = px[2];
            }
        }

        int segStartCol = -1;
        int segEndCol = -1;
        int segTransitions = 0;
        int zeroGap = 0;

        for (int c = 0; c < colCount; c++)
        {
            int t = colTransitions[c];
            if (t > 0)
            {
                if (segStartCol < 0)
                {
                    segStartCol = c;
                    segTransitions = 0;
                }

                segEndCol = c;
                segTransitions += t;
                zeroGap = 0;
            }
            else if (segStartCol >= 0)
            {
                zeroGap++;
                if (zeroGap > maxHorizontalGapCols)
                {
                    TryEmitSegment(bands, startY, endY, segStartCol * sampleStepX, (segEndCol + 1) * sampleStepX, segTransitions, width, height, recognizedLines);
                    segStartCol = -1;
                }
            }
        }

        if (segStartCol >= 0)
        {
            TryEmitSegment(bands, startY, endY, segStartCol * sampleStepX, (segEndCol + 1) * sampleStepX, segTransitions, width, height, recognizedLines);
        }
    }

    private static void TryEmitSegment(
        List<PixelRegion> bands,
        int startY,
        int endY,
        int minX,
        int maxX,
        int totalTransitions,
        int width,
        int height,
        IReadOnlyList<OcrLineHit> recognizedLines)
    {
        int rawHeight = endY - startY;
        int segWidth = maxX - minX;
        // 过滤孤立 1~4px 垂直控件边框/滚动条噪声，同时保留任意短词/按钮（>= 6px 宽且至少 6 次笔画跳变）
        if (segWidth < 6 || totalTransitions < 6)
        {
            return;
        }

        // 若该紧凑文本块已被某条已识别行覆盖，则跳过（已识别小行将由小行放大分支精确处理，避免重复识别）
        int midY = (startY + endY) / 2;
        foreach (OcrLineHit line in recognizedLines)
        {
            if (midY >= line.TopLeft.Y - 2 && midY <= line.BottomRight.Y + 2 &&
                minX >= line.TopLeft.X - 10 && maxX <= line.BottomRight.X + 10)
            {
                return;
            }
        }

        int padX = 16;
        int padY = Math.Max(8, rawHeight / 2);
        int left = Math.Max(0, minX - padX);
        int top = Math.Max(0, startY - padY);
        int right = Math.Min(width, maxX + padX);
        int bottom = Math.Min(height, endY + padY);
        if (right > left && bottom > top)
        {
            bands.Add(new PixelRegion(left, top, right - left, bottom - top));
        }
    }

    private static void ValidateRegion(int bufferLength, int fullWidth, int fullHeight, PixelRegion region)
    {
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fullWidth);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(fullHeight);
        ArgumentOutOfRangeException.ThrowIfNegative(region.X);
        ArgumentOutOfRangeException.ThrowIfNegative(region.Y);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(region.Width);
        ArgumentOutOfRangeException.ThrowIfNegativeOrZero(region.Height);

        if (region.X + region.Width > fullWidth || region.Y + region.Height > fullHeight)
        {
            throw new ArgumentOutOfRangeException(nameof(region), "裁剪区域超出原图尺寸范围。");
        }

        long expectedBytes = (long)fullWidth * fullHeight * 4;
        if (bufferLength < expectedBytes)
        {
            throw new ArgumentException($"BGRA 像素数组长度不足: 期望至少 {expectedBytes} 字节，实际 {bufferLength} 字节。");
        }
    }
}
