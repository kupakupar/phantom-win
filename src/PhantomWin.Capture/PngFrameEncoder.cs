using System.Security.Cryptography;
using Windows.Graphics.Imaging;
using Windows.Storage.Streams;

namespace PhantomWin.Capture;

/// <summary>
/// BGRA32 帧哈希与 PNG Base64 编码器。
/// </summary>
internal static class PngFrameEncoder
{
    public static string ComputeFrameHash(ReadOnlySpan<byte> bgraPixels)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bgraPixels, digest);
        return $"sha256-{Convert.ToHexStringLower(digest)}";
    }

    public static async Task<string> EncodePngBase64Async(
        byte[] bgraPixels,
        int width,
        int height,
        int dpi,
        CancellationToken ct)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"无效图像尺寸: {width}x{height}");
        }

        double effectiveDpi = dpi > 0 ? dpi : 96.0;
        using var memoryStream = new InMemoryRandomAccessStream();
        BitmapEncoder encoder = await BitmapEncoder
            .CreateAsync(BitmapEncoder.PngEncoderId, memoryStream)
            .AsTask(ct)
            .ConfigureAwait(false);

        encoder.SetPixelData(
            BitmapPixelFormat.Bgra8,
            BitmapAlphaMode.Premultiplied,
            (uint)width,
            (uint)height,
            effectiveDpi,
            effectiveDpi,
            bgraPixels);

        await encoder.FlushAsync().AsTask(ct).ConfigureAwait(false);

        ulong encodedLength = memoryStream.Size;
        if (encodedLength == 0 || encodedLength > int.MaxValue)
        {
            throw new InvalidOperationException($"PNG 编码字节长度异常: {encodedLength}");
        }

        byte[] pngBytes = new byte[(int)encodedLength];
        using Stream readStream = memoryStream.AsStreamForRead();
        readStream.Position = 0;
        await readStream.ReadExactlyAsync(pngBytes, ct).ConfigureAwait(false);
        return Convert.ToBase64String(pngBytes);
    }
}
