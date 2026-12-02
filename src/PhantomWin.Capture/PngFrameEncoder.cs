using System.Buffers;
using System.Buffers.Binary;
using System.IO.Compression;
using System.Runtime.Intrinsics;
using System.Runtime.Intrinsics.X86;
using System.Security.Cryptography;

namespace PhantomWin.Capture;

/// <summary>
/// BGRA32 帧哈希与零 COM 高速无损 PNG Base64 编码器（RFC 2083）：
/// 使用全透明探测（不透明帧自动输出 24-bit RGB 减少 25% 压缩输入）、多核并行 Sub 滤波与 .NET 原生 SIMD ZLib Fastest 压缩，
/// 彻底消除 WIC COM 冷启动与 5 路自适应滤波开销，保证像素 100% 无损往返。
/// </summary>
internal static unsafe class PngFrameEncoder
{
    private static readonly byte[] PngSignature = [137, 80, 78, 71, 13, 10, 26, 10];
    private static readonly byte[] IendChunk = [0, 0, 0, 0, (byte)'I', (byte)'E', (byte)'N', (byte)'D', 0xAE, 0x42, 0x60, 0x82];
    private static readonly uint[] Crc32Table = BuildCrc32Table();

    public static string ComputeFrameHash(ReadOnlySpan<byte> bgraPixels)
    {
        Span<byte> digest = stackalloc byte[32];
        SHA256.HashData(bgraPixels, digest);
        return $"sha256-{Convert.ToHexStringLower(digest)}";
    }

    public static Task<string> EncodePngBase64Async(
        byte[] bgraPixels,
        int width,
        int height,
        int dpi,
        CancellationToken ct)
    {
        ct.ThrowIfCancellationRequested();
        string base64 = EncodePngBase64(bgraPixels, width, height, dpi);
        return Task.FromResult(base64);
    }

    internal static string EncodePngBase64(
        byte[] bgraPixels,
        int width,
        int height,
        int dpi)
    {
        ArgumentNullException.ThrowIfNull(bgraPixels);
        if (width <= 0 || height <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(width), $"无效图像尺寸: {width}x{height}");
        }

        int expectedBytes = checked(width * height * 4);
        if (bgraPixels.Length < expectedBytes)
        {
            throw new ArgumentException($"BGRA 像素数组长度不足: 期望至少 {expectedBytes} 字节，实际 {bgraPixels.Length} 字节。", nameof(bgraPixels));
        }

        bool isOpaque = IsAllOpaque(bgraPixels, expectedBytes);
        byte colorType = isOpaque ? (byte)2 : (byte)6;
        int bytesPerPixel = isOpaque ? 3 : 4;
        int scanlineBytes = checked(1 + (width * bytesPerPixel));
        int totalFilteredBytes = checked(height * scanlineBytes);

        byte[] filtered = ArrayPool<byte>.Shared.Rent(totalFilteredBytes);
        try
        {
            FilterRowsSub(bgraPixels, filtered, width, height, isOpaque, scanlineBytes);

            int initialCapacity = Math.Clamp(totalFilteredBytes / 16, 4096, 512 * 1024);
            using var ms = new MemoryStream(initialCapacity);
            ms.Write(PngSignature, 0, PngSignature.Length);

            // IHDR (13 bytes)
            Span<byte> ihdr = stackalloc byte[13];
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[0..4], (uint)width);
            BinaryPrimitives.WriteUInt32BigEndian(ihdr[4..8], (uint)height);
            ihdr[8] = 8;         // bit depth
            ihdr[9] = colorType; // 2 = RGB, 6 = RGBA
            ihdr[10] = 0;        // deflate
            ihdr[11] = 0;        // adaptive filtering
            ihdr[12] = 0;        // non-interlaced
            WriteChunk(ms, "IHDR"u8, ihdr);

            // pHYs (9 bytes) — 写入真实显示器 DPI
            double effectiveDpi = dpi > 0 ? dpi : 96.0;
            uint ppm = (uint)Math.Max(1.0, Math.Round(effectiveDpi / 0.0254, MidpointRounding.AwayFromZero));
            Span<byte> phys = stackalloc byte[9];
            BinaryPrimitives.WriteUInt32BigEndian(phys[0..4], ppm);
            BinaryPrimitives.WriteUInt32BigEndian(phys[4..8], ppm);
            phys[8] = 1; // pixels per meter
            WriteChunk(ms, "pHYs"u8, phys);

            // IDAT — 直接流式写入主 MemoryStream 避免二次拷贝
            int idatLenPos = (int)ms.Position;
            Span<byte> idatHeader = stackalloc byte[8];
            idatHeader[4] = (byte)'I';
            idatHeader[5] = (byte)'D';
            idatHeader[6] = (byte)'A';
            idatHeader[7] = (byte)'T';
            ms.Write(idatHeader);

            using (var zlib = new ZLibStream(ms, CompressionLevel.Fastest, leaveOpen: true))
            {
                zlib.Write(filtered, 0, totalFilteredBytes);
            }

            int idatEndPos = (int)ms.Position;
            int idatDataLen = idatEndPos - (idatLenPos + 8);
            byte[] rawBuf = ms.GetBuffer();
            BinaryPrimitives.WriteUInt32BigEndian(rawBuf.AsSpan(idatLenPos, 4), (uint)idatDataLen);
            uint idatCrc = ComputeCrc32(rawBuf.AsSpan(idatLenPos + 4, 4 + idatDataLen));
            Span<byte> crcBytes = stackalloc byte[4];
            BinaryPrimitives.WriteUInt32BigEndian(crcBytes, idatCrc);
            ms.Write(crcBytes);

            // IEND
            ms.Write(IendChunk, 0, IendChunk.Length);

            return Convert.ToBase64String(ms.GetBuffer().AsSpan(0, (int)ms.Length));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(filtered);
        }
    }

    private static bool IsAllOpaque(byte[] bgraPixels, int byteLength)
    {
        fixed (byte* pBase = bgraPixels)
        {
            int offset = 0;
            if (Avx2.IsSupported && byteLength >= 32)
            {
                Vector256<uint> alphaMask = Vector256.Create(0xFF000000u);
                int vecEnd = byteLength & ~31;
                for (; offset < vecEnd; offset += 32)
                {
                    Vector256<uint> v = Avx.LoadVector256((uint*)(pBase + offset));
                    Vector256<uint> masked = Avx2.And(v, alphaMask);
                    Vector256<uint> eq = Avx2.CompareEqual(masked, alphaMask);
                    if (Avx2.MoveMask(eq.AsByte()) != -1)
                    {
                        return false;
                    }
                }
            }

            for (int i = offset + 3; i < byteLength; i += 4)
            {
                if (pBase[i] != 255)
                {
                    return false;
                }
            }
        }

        return true;
    }

    private static void FilterRowsSub(
        byte[] bgraPixels,
        byte[] filtered,
        int width,
        int height,
        bool isOpaque,
        int scanlineBytes)
    {
        int srcStride = width * 4;
        if (height >= 128 && (long)width * height >= 131_072)
        {
            int strips = Math.Clamp(Environment.ProcessorCount, 2, 8);
            int rowsPerStrip = (height + strips - 1) / strips;
            Parallel.For(0, strips, stripIdx =>
            {
                int yStart = stripIdx * rowsPerStrip;
                int yEnd = Math.Min(height, yStart + rowsPerStrip);
                if (yStart < yEnd)
                {
                    FilterRowRangeSub(bgraPixels, filtered, width, srcStride, scanlineBytes, isOpaque, yStart, yEnd);
                }
            });
        }
        else
        {
            FilterRowRangeSub(bgraPixels, filtered, width, srcStride, scanlineBytes, isOpaque, 0, height);
        }
    }

    private static void FilterRowRangeSub(
        byte[] bgraPixels,
        byte[] filtered,
        int width,
        int srcStride,
        int scanlineBytes,
        bool isOpaque,
        int yStart,
        int yEnd)
    {
        fixed (byte* srcBase = bgraPixels)
        fixed (byte* dstBase = filtered)
        {
            if (isOpaque)
            {
                for (int y = yStart; y < yEnd; y++)
                {
                    byte* src = srcBase + ((long)y * srcStride);
                    byte* dst = dstBase + ((long)y * scanlineBytes);
                    dst[0] = 1; // Filter type = Sub

                    byte prevB = src[0];
                    byte prevG = src[1];
                    byte prevR = src[2];
                    dst[1] = prevR;
                    dst[2] = prevG;
                    dst[3] = prevB;

                    byte* s = src + 4;
                    byte* d = dst + 4;
                    byte* sEnd = src + srcStride;
                    while (s < sEnd)
                    {
                        byte b = s[0];
                        byte g = s[1];
                        byte r = s[2];
                        d[0] = (byte)(r - prevR);
                        d[1] = (byte)(g - prevG);
                        d[2] = (byte)(b - prevB);
                        prevR = r;
                        prevG = g;
                        prevB = b;
                        s += 4;
                        d += 3;
                    }
                }
            }
            else
            {
                for (int y = yStart; y < yEnd; y++)
                {
                    byte* src = srcBase + ((long)y * srcStride);
                    byte* dst = dstBase + ((long)y * scanlineBytes);
                    dst[0] = 1; // Filter type = Sub

                    byte prevR = 0, prevG = 0, prevB = 0, prevA = 0;
                    byte* d = dst + 1;
                    for (int x = 0; x < width; x++)
                    {
                        int si = x * 4;
                        byte b = src[si];
                        byte g = src[si + 1];
                        byte r = src[si + 2];
                        byte a = src[si + 3];

                        // Premultiplied BGRA -> Straight RGBA，确保 WIC BitmapDecoder 解码往返无损
                        if (a == 0)
                        {
                            r = 0; g = 0; b = 0;
                        }
                        else if (a < 255)
                        {
                            int half = a >> 1;
                            r = (byte)Math.Min(255, ((r * 255) + half) / a);
                            g = (byte)Math.Min(255, ((g * 255) + half) / a);
                            b = (byte)Math.Min(255, ((b * 255) + half) / a);
                        }

                        d[0] = (byte)(r - prevR);
                        d[1] = (byte)(g - prevG);
                        d[2] = (byte)(b - prevB);
                        d[3] = (byte)(a - prevA);
                        prevR = r;
                        prevG = g;
                        prevB = b;
                        prevA = a;
                        d += 4;
                    }
                }
            }
        }
    }

    private static void WriteChunk(MemoryStream ms, ReadOnlySpan<byte> chunkType, ReadOnlySpan<byte> data)
    {
        Span<byte> header = stackalloc byte[8];
        BinaryPrimitives.WriteUInt32BigEndian(header[0..4], (uint)data.Length);
        chunkType.CopyTo(header[4..8]);
        ms.Write(header);
        if (!data.IsEmpty)
        {
            ms.Write(data);
        }

        uint crc = UpdateCrc32(0xFFFFFFFFu, chunkType);
        crc = UpdateCrc32(crc, data) ^ 0xFFFFFFFFu;
        Span<byte> crcBytes = stackalloc byte[4];
        BinaryPrimitives.WriteUInt32BigEndian(crcBytes, crc);
        ms.Write(crcBytes);
    }

    private static uint ComputeCrc32(ReadOnlySpan<byte> data) =>
        UpdateCrc32(0xFFFFFFFFu, data) ^ 0xFFFFFFFFu;

    private static uint UpdateCrc32(uint crc, ReadOnlySpan<byte> data)
    {
        uint[] table = Crc32Table;
        for (int i = 0; i < data.Length; i++)
        {
            crc = table[(crc ^ data[i]) & 0xFF] ^ (crc >> 8);
        }

        return crc;
    }

    private static uint[] BuildCrc32Table()
    {
        var table = new uint[256];
        for (uint n = 0; n < 256; n++)
        {
            uint c = n;
            for (int k = 0; k < 8; k++)
            {
                c = (c & 1) != 0 ? 0xEDB88320u ^ (c >> 1) : (c >> 1);
            }

            table[n] = c;
        }

        return table;
    }
}
