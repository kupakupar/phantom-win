using System.Runtime.CompilerServices;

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
/// 提供长边自适应双线性缩放、ROI 局部裁剪、动作前后帧差异率计算与 PNG 编码。
/// </summary>
public static class ImageProcessor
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

        byte[] dst = new byte[outW * outH * 4];
        double xRatio = (double)width / outW;
        double yRatio = (double)height / outH;
        int srcStride = width * 4;
        int dstStride = outW * 4;

        for (int y = 0; y < outH; y++)
        {
            double sy = ((y + 0.5) * yRatio) - 0.5;
            int y0 = Math.Clamp((int)Math.Floor(sy), 0, height - 1);
            int y1 = Math.Min(y0 + 1, height - 1);
            double fy = Math.Clamp(sy - y0, 0.0, 1.0);
            double invFy = 1.0 - fy;

            int row0 = y0 * srcStride;
            int row1 = y1 * srcStride;
            int dstRow = y * dstStride;

            for (int x = 0; x < outW; x++)
            {
                double sx = ((x + 0.5) * xRatio) - 0.5;
                int x0 = Math.Clamp((int)Math.Floor(sx), 0, width - 1);
                int x1 = Math.Min(x0 + 1, width - 1);
                double fx = Math.Clamp(sx - x0, 0.0, 1.0);
                double invFx = 1.0 - fx;

                double w00 = invFx * invFy;
                double w10 = fx * invFy;
                double w01 = invFx * fy;
                double w11 = fx * fy;

                int i00 = row0 + (x0 * 4);
                int i10 = row0 + (x1 * 4);
                int i01 = row1 + (x0 * 4);
                int i11 = row1 + (x1 * 4);
                int d = dstRow + (x * 4);

                dst[d] = ClampByte((bgraPixels[i00] * w00) + (bgraPixels[i10] * w10) + (bgraPixels[i01] * w01) + (bgraPixels[i11] * w11));
                dst[d + 1] = ClampByte((bgraPixels[i00 + 1] * w00) + (bgraPixels[i10 + 1] * w10) + (bgraPixels[i01 + 1] * w01) + (bgraPixels[i11 + 1] * w11));
                dst[d + 2] = ClampByte((bgraPixels[i00 + 2] * w00) + (bgraPixels[i10 + 2] * w10) + (bgraPixels[i01 + 2] * w01) + (bgraPixels[i11 + 2] * w11));
                dst[d + 3] = ClampByte((bgraPixels[i00 + 3] * w00) + (bgraPixels[i10 + 3] * w10) + (bgraPixels[i01 + 3] * w01) + (bgraPixels[i11 + 3] * w11));
            }
        }

        return new ScaledBgraImage(dst, outW, outH, effectiveScale);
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

        for (int y = 0; y < beforeHeight; y += step)
        {
            int rowOffset = y * beforeWidth * 4;
            for (int x = 0; x < beforeWidth; x += step)
            {
                int idx = rowOffset + (x * 4);
                int diff = Math.Abs(beforeSpan[idx] - afterSpan[idx])
                         + Math.Abs(beforeSpan[idx + 1] - afterSpan[idx + 1])
                         + Math.Abs(beforeSpan[idx + 2] - afterSpan[idx + 2]);
                if (diff >= threshold)
                {
                    changed++;
                }

                sampled++;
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

    [MethodImpl(MethodImplOptions.AggressiveInlining)]
    private static byte ClampByte(double value)
    {
        if (value <= 0.0)
        {
            return 0;
        }

        if (value >= 255.0)
        {
            return 255;
        }

        return (byte)(value + 0.5);
    }
}
