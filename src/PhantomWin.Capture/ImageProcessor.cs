using System.Buffers;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;

namespace PhantomWin.Capture;

/// <summary>
/// 缩放后的 BGRA32 图像缓冲及相对原始抓屏帧的比例信息。
/// </summary>
public sealed record ScaledBgraImage(
    byte[] BgraPixels,
    int Width,
    int Height,
    double Scale);

/// <summary>
/// 纯托管 BGRA32 图像处理器（零外部依赖、零 GDI 句柄泄漏）：
/// 提供长边自适应双线性缩放（定点整数 + 预计算查表 + 多核条带并行）、ROI 局部裁剪、动作前后帧差异率计算与 PNG 编码。
/// </summary>
public static unsafe class ImageProcessor
{
    /// <summary>
    /// 按最大长边等比缩小 BGRA32 图像；当 <paramref name="maxEdge"/> &lt;= 0 或原图未超限时原样返回（Scale = 1.0）。
    /// </summary>
    public static ScaledBgraImage DownscaleBgra(
        byte[] bgraPixels,
        int width,
        int height,
        int maxEdge)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"无效图像尺寸: {width}x{height}");
        }

        int longEdge = Math.Max(width, height);
        if (maxEdge <= 0 || longEdge <= maxEdge)
        {
            return new ScaledBgraImage(bgraPixels, width, height, 1.0);
        }

        double scale = (double)maxEdge / longEdge;
        int outW = Math.Max(1, (int)Math.Round(width * scale, MidpointRounding.AwayFromZero));
        int outH = Math.Max(1, (int)Math.Round(height * scale, MidpointRounding.AwayFromZero));
        double effectiveScale = (double)outW / width;

        byte[] dst = new byte[checked(outW * outH * 4)];
        double xRatio = (double)width / outW;
        double yRatio = (double)height / outH;
        int srcStride = width * 4;
        int dstStride = outW * 4;

        // 预计算水平采样查表（11-bit 定点数，基底 2048；max(255 * 2048 * 2048) < 1.08e9 永不溢出 int32）
        int[] x0Offsets = ArrayPool<int>.Shared.Rent(outW);
        int[] x1Offsets = ArrayPool<int>.Shared.Rent(outW);
        int[] fxWeights = ArrayPool<int>.Shared.Rent(outW);
        try
        {
            int maxSrcX = width - 1;
            for (int x = 0; x < outW; x++)
            {
                double sx = ((x + 0.5) * xRatio) - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, maxSrcX);
                int x1 = x0 < maxSrcX ? x0 + 1 : maxSrcX;
                double fx = Math.Clamp(sx - x0, 0.0, 1.0);
                x0Offsets[x] = x0 * 4;
                x1Offsets[x] = x1 * 4;
                fxWeights[x] = (int)Math.Round(fx * 2048.0);
            }

            if (outH >= 128 && (long)outW * outH >= 131_072)
            {
                int strips = Math.Clamp(Environment.ProcessorCount, 2, 8);
                int rowsPerStrip = (outH + strips - 1) / strips;
                Parallel.For(0, strips, stripIdx =>
                {
                    int yStart = stripIdx * rowsPerStrip;
                    int yEnd = Math.Min(outH, yStart + rowsPerStrip);
                    if (yStart < yEnd)
                    {
                        DownscaleRowRange(
                            bgraPixels,
                            dst,
                            height,
                            outW,
                            srcStride,
                            dstStride,
                            yRatio,
                            x0Offsets,
                            x1Offsets,
                            fxWeights,
                            yStart,
                            yEnd);
                    }
                });
            }
            else
            {
                DownscaleRowRange(
                    bgraPixels,
                    dst,
                    height,
                    outW,
                    srcStride,
                    dstStride,
                    yRatio,
                    x0Offsets,
                    x1Offsets,
                    fxWeights,
                    0,
                    outH);
            }
        }
        finally
        {
            ArrayPool<int>.Shared.Return(x0Offsets);
            ArrayPool<int>.Shared.Return(x1Offsets);
            ArrayPool<int>.Shared.Return(fxWeights);
        }

        return new ScaledBgraImage(dst, outW, outH, effectiveScale);
    }

    private static void DownscaleRowRange(
        byte[] bgraPixels,
        byte[] dst,
        int srcHeight,
        int outW,
        int srcStride,
        int dstStride,
        double yRatio,
        int[] x0Offsets,
        int[] x1Offsets,
        int[] fxWeights,
        int yStart,
        int yEnd)
    {
        int maxSrcY = srcHeight - 1;
        fixed (byte* srcBase = bgraPixels)
        fixed (byte* dstBase = dst)
        fixed (int* pX0 = x0Offsets)
        fixed (int* pX1 = x1Offsets)
        fixed (int* pFx = fxWeights)
        {
            for (int y = yStart; y < yEnd; y++)
            {
                double sy = ((y + 0.5) * yRatio) - 0.5;
                int y0 = Math.Clamp((int)Math.Floor(sy), 0, maxSrcY);
                int y1 = y0 < maxSrcY ? y0 + 1 : maxSrcY;
                double fy = Math.Clamp(sy - y0, 0.0, 1.0);
                int fy11 = (int)Math.Round(fy * 2048.0);

                byte* row0 = srcBase + ((long)y0 * srcStride);
                byte* row1 = srcBase + ((long)y1 * srcStride);
                byte* dstRow = dstBase + ((long)y * dstStride);

                for (int x = 0; x < outW; x++)
                {
                    int off0 = pX0[x];
                    int off1 = pX1[x];
                    int fx11 = pFx[x];

                    byte* p00 = row0 + off0;
                    byte* p10 = row0 + off1;
                    byte* p01 = row1 + off0;
                    byte* p11 = row1 + off1;

                    // 可分离定点双线性插值：每通道仅 2 次整数乘法，精度误差 <= 1 LSB
                    int bTop = (p00[0] << 11) + ((p10[0] - p00[0]) * fx11);
                    int bBot = (p01[0] << 11) + ((p11[0] - p01[0]) * fx11);
                    int gTop = (p00[1] << 11) + ((p10[1] - p00[1]) * fx11);
                    int gBot = (p01[1] << 11) + ((p11[1] - p01[1]) * fx11);
                    int rTop = (p00[2] << 11) + ((p10[2] - p00[2]) * fx11);
                    int rBot = (p01[2] << 11) + ((p11[2] - p01[2]) * fx11);
                    int aTop = (p00[3] << 11) + ((p10[3] - p00[3]) * fx11);
                    int aBot = (p01[3] << 11) + ((p11[3] - p01[3]) * fx11);

                    byte* d = dstRow + (x * 4);
                    d[0] = (byte)(((bTop << 11) + ((bBot - bTop) * fy11) + (1 << 21)) >> 22);
                    d[1] = (byte)(((gTop << 11) + ((gBot - gTop) * fy11) + (1 << 21)) >> 22);
                    d[2] = (byte)(((rTop << 11) + ((rBot - rTop) * fy11) + (1 << 21)) >> 22);
                    d[3] = (byte)(((aTop << 11) + ((aBot - aTop) * fy11) + (1 << 21)) >> 22);
                }
            }
        }
    }

    /// <summary>
    /// 从 BGRA32 帧中安全裁剪局部 ROI 区域。
    /// </summary>
    public static (byte[] BgraPixels, int Left, int Top, int Width, int Height) CropBgra(
        byte[] bgraPixels,
        int width,
        int height,
        int left,
        int top,
        int cropWidth,
        int cropHeight)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"无效图像尺寸: {width}x{height}");
        }

        int clampedLeft = Math.Clamp(left, 0, width - 1);
        int clampedTop = Math.Clamp(top, 0, height - 1);
        int right = Math.Clamp(clampedLeft + Math.Max(1, cropWidth), clampedLeft + 1, width);
        int bottom = Math.Clamp(clampedTop + Math.Max(1, cropHeight), clampedTop + 1, height);
        int outW = right - clampedLeft;
        int outH = bottom - clampedTop;

        if (clampedLeft == 0 && clampedTop == 0 && outW == width && outH == height)
        {
            return (bgraPixels, 0, 0, width, height);
        }

        byte[] cropped = new byte[outW * outH * 4];
        int srcStride = width * 4;
        int dstStride = outW * 4;
        for (int y = 0; y < outH; y++)
        {
            Buffer.BlockCopy(
                bgraPixels,
                ((clampedTop + y) * srcStride) + (clampedLeft * 4),
                cropped,
                y * dstStride,
                dstStride);
        }

        return (cropped, clampedLeft, clampedTop, outW, outH);
    }

    /// <summary>
    /// 计算两帧 BGRA32 图像的像素变化占比（0.0 = 完全相同，1.0 = 全部改变或尺寸改变）。
    /// </summary>
    public static double ComputePixelDiffRatio(
        byte[] beforeBgra,
        int beforeWidth,
        int beforeHeight,
        byte[] afterBgra,
        int afterWidth,
        int afterHeight,
        int channelSumThreshold = 24)
    {
        ArgumentNullException.ThrowIfNull(beforeBgra);
        ArgumentNullException.ThrowIfNull(afterBgra);

        if (beforeWidth <= 0 || beforeHeight <= 0 || afterWidth <= 0 || afterHeight <= 0)
        {
            return 1.0;
        }

        if (beforeWidth != afterWidth || beforeHeight != afterHeight)
        {
            return 1.0;
        }

        int expectedBytes = beforeWidth * beforeHeight * 4;
        if (beforeBgra.Length < expectedBytes || afterBgra.Length < expectedBytes)
        {
            return 1.0;
        }

        ReadOnlySpan<byte> beforeSpan = beforeBgra.AsSpan(0, expectedBytes);
        ReadOnlySpan<byte> afterSpan = afterBgra.AsSpan(0, expectedBytes);
        if (beforeSpan.SequenceEqual(afterSpan))
        {
            return 0.0;
        }

        int totalPixels = beforeWidth * beforeHeight;
        int step = totalPixels > 1_000_000 ? 2 : 1;
        int sampled = 0;
        int changed = 0;
        int threshold = Math.Max(1, channelSumThreshold);
        int rowStride = beforeWidth * 4;

        fixed (byte* pBefore = beforeBgra)
        fixed (byte* pAfter = afterBgra)
        {
            for (int y = 0; y < beforeHeight; y += step)
            {
                byte* bRow = pBefore + ((long)y * rowStride);
                byte* aRow = pAfter + ((long)y * rowStride);
                int x = 0;

                if (step == 1 && Avx2.IsSupported && beforeWidth >= 8)
                {
                    int vecEnd = beforeWidth & ~7;
                    for (; x < vecEnd; x += 8)
                    {
                        byte* bPtr = bRow + (x * 4);
                        byte* aPtr = aRow + (x * 4);
                        Vector256<byte> vb = Avx.LoadVector256(bPtr);
                        Vector256<byte> va = Avx.LoadVector256(aPtr);
                        // 若整组 8 像素（32 字节）完全相同，直接零分支跳过
                        if (Avx2.MoveMask(Avx2.CompareEqual(vb, va)) == -1)
                        {
                            sampled += 8;
                            continue;
                        }

                        for (int k = 0; k < 32; k += 4)
                        {
                            int diff = Math.Abs(bPtr[k] - aPtr[k])
                                     + Math.Abs(bPtr[k + 1] - aPtr[k + 1])
                                     + Math.Abs(bPtr[k + 2] - aPtr[k + 2]);
                            if (diff >= threshold)
                            {
                                changed++;
                            }
                        }

                        sampled += 8;
                    }
                }

                for (; x < beforeWidth; x += step)
                {
                    int idx = x * 4;
                    int diff = Math.Abs(bRow[idx] - aRow[idx])
                             + Math.Abs(bRow[idx + 1] - aRow[idx + 1])
                             + Math.Abs(bRow[idx + 2] - aRow[idx + 2]);
                    if (diff >= threshold)
                    {
                        changed++;
                    }

                    sampled++;
                }
            }
        }

        return sampled > 0 ? (double)changed / sampled : 0.0;
    }

    public static string ComputeFrameHash(ReadOnlySpan<byte> bgraPixels) =>
        PngFrameEncoder.ComputeFrameHash(bgraPixels);

    public static Task<string> EncodePngBase64Async(
        byte[] bgraPixels,
        int width,
        int height,
        int dpi,
        CancellationToken ct) =>
        PngFrameEncoder.EncodePngBase64Async(bgraPixels, width, height, dpi, ct);
}
