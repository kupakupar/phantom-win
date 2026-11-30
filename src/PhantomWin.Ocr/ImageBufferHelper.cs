using System.Runtime.InteropServices;
using Windows.Foundation;
using Windows.Graphics.Imaging;
using WinRT;

namespace PhantomWin.Ocr;

/// <summary>
/// 高性能 BGRA 位图裁剪、2x 双线性放大与 <see cref="SoftwareBitmap"/> 零额外拷贝填充辅助类。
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

            int srcStride = fullWidth * 4;
            int maxLocalX = region.Width - 1;
            int maxLocalY = region.Height - 1;

            // 预计算 Catmull-Rom 1D 核（固定 2x 采样点 t = 0.25 与 t = 0.75，以 1024 为定点数基底）
            // a = -0.5：t=0.25 -> [-72, 888, 248, -40] / 1024; t=0.75 -> [-40, 248, 888, -72] / 1024
            int[] xBase = new int[dstWidth];
            int[] xEvenFlag = new int[dstWidth];
            for (int dx = 0; dx < dstWidth; dx++)
            {
                double sx = ((dx + 0.5) * 0.5) - 0.5;
                int ix = (int)Math.Floor(sx);
                xBase[dx] = ix;
                xEvenFlag[dx] = (dx & 1) == 0 ? 1 : 0;
            }

            // 中间行缓冲（按 16-bit 有符号存储水平插值结果，避免垂直重复计算）
            int bufStride = checked(dstWidth * 4);
            short[] horizBuffer = new short[checked(region.Height * bufStride)];

            fixed (byte* srcPinned = bgraPixels)
            fixed (short* hBuf = horizBuffer)
            {
                for (int sy = 0; sy < region.Height; sy++)
                {
                    byte* srcRow = srcPinned + ((long)(region.Y + sy) * srcStride) + ((long)region.X * 4);
                    short* hRow = hBuf + ((long)sy * bufStride);

                    for (int dx = 0; dx < dstWidth; dx++)
                    {
                        int ix = xBase[dx];
                        int xm1 = Math.Clamp(ix - 1, 0, maxLocalX) * 4;
                        int x0 = Math.Clamp(ix, 0, maxLocalX) * 4;
                        int x1 = Math.Clamp(ix + 1, 0, maxLocalX) * 4;
                        int x2 = Math.Clamp(ix + 2, 0, maxLocalX) * 4;

                        // dx==0 时 sx=-0.25 落在边界外，使用边界像素；其余内部点对应 t=0.75 (dx=1,3..) 或 t=0.25 (dx=2,4..)
                        int w0, w1, w2, w3;
                        if (dx == 0 || dx == dstWidth - 1)
                        {
                            w0 = 0; w1 = 1024; w2 = 0; w3 = 0;
                            if (dx == dstWidth - 1)
                            {
                                x0 = maxLocalX * 4;
                            }
                            else
                            {
                                x0 = 0;
                            }
                        }
                        else if (xEvenFlag[dx] == 0)
                        {
                            // sx = ix + 0.25
                            w0 = -72; w1 = 888; w2 = 248; w3 = -40;
                        }
                        else
                        {
                            // sx = ix + 0.75
                            w0 = -40; w1 = 248; w2 = 888; w3 = -72;
                        }

                        byte* p0 = srcRow + xm1;
                        byte* p1 = srcRow + x0;
                        byte* p2 = srcRow + x1;
                        byte* p3 = srcRow + x2;
                        short* outPx = hRow + (dx * 4);

                        for (int c = 0; c < 4; c++)
                        {
                            int val = (p0[c] * w0) + (p1[c] * w1) + (p2[c] * w2) + (p3[c] * w3);
                            outPx[c] = (short)((val + 512) >> 10);
                        }
                    }
                }

                for (int dy = 0; dy < dstHeight; dy++)
                {
                    double sy = ((dy + 0.5) * 0.5) - 0.5;
                    int iy = (int)Math.Floor(sy);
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
                    byte* dstRow = dstBase + plane.StartIndex + ((long)dy * plane.Stride);

                    for (int i = 0; i < bufStride; i++)
                    {
                        int v = ((r0[i] * w0) + (r1[i] * w1) + (r2[i] * w2) + (r3[i] * w3) + 512) >> 10;
                        dstRow[i] = (byte)Math.Clamp(v, 0, 255);
                    }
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
    /// 扫描图像水平高对比度边缘带，定位在 1x OCR 中被遗漏的小字号高密度文本区域（不依赖纯白背景假设）。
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
        int[] rowMinX = new int[height];
        int[] rowMaxX = new int[height];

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
                int minX = width;
                int maxX = -1;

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
                        if (x < minX) minX = Math.Max(0, x - sampleStepX);
                        if (x > maxX) maxX = x;
                    }

                    prevB = px[0];
                    prevG = px[1];
                    prevR = px[2];
                }

                if (transitions >= minRowTransitions && maxX > minX)
                {
                    rowActive[y] = true;
                    rowMinX[y] = minX;
                    rowMaxX[y] = maxX;
                }
            }
        }

        // 将相邻活跃行聚类成条带（允许 <= 4px 垂直行间断裂）
        var bands = new List<PixelRegion>();
        int bandStart = -1;
        int bandEnd = -1;
        int gap = 0;
        int bandMinX = width;
        int bandMaxX = 0;

        for (int y = 0; y < height; y++)
        {
            if (rowActive[y])
            {
                if (bandStart < 0)
                {
                    bandStart = y;
                    bandMinX = rowMinX[y];
                    bandMaxX = rowMaxX[y];
                }
                else
                {
                    bandMinX = Math.Min(bandMinX, rowMinX[y]);
                    bandMaxX = Math.Max(bandMaxX, rowMaxX[y]);
                }

                bandEnd = y + 1;
                gap = 0;
            }
            else if (bandStart >= 0)
            {
                gap++;
                if (gap > 4)
                {
                    TryEmitBand(bands, bandStart, bandEnd, bandMinX, bandMaxX, width, height, recognizedLines, smallLineHeightThresholdPx);
                    bandStart = -1;
                }
            }
        }

        if (bandStart >= 0)
        {
            TryEmitBand(bands, bandStart, bandEnd, bandMinX, bandMaxX, width, height, recognizedLines, smallLineHeightThresholdPx);
        }

        return bands;
    }

    private static void TryEmitBand(
        List<PixelRegion> bands,
        int startY,
        int endY,
        int minX,
        int maxX,
        int width,
        int height,
        IReadOnlyList<OcrLineHit> recognizedLines,
        int smallLineHeightThresholdPx)
    {
        int rawHeight = endY - startY;
        if (rawHeight < 4 || rawHeight > smallLineHeightThresholdPx + 10)
        {
            return;
        }

        // 如果该条带已完全被某条已识别的小行覆盖，交由小行放大逻辑统一处理，避免重复识别。
        int midY = (startY + endY) / 2;
        foreach (OcrLineHit line in recognizedLines)
        {
            if (midY >= line.TopLeft.Y && midY <= line.BottomRight.Y &&
                minX >= line.TopLeft.X - 8 && maxX <= line.BottomRight.X + 8)
            {
                return;
            }
        }

        int padX = 20;
        int padY = Math.Max(10, rawHeight / 2);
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
