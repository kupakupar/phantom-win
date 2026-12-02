using System.Buffers;
using System.Buffers.Binary;
using System.Text.Json;
using System.Text.Json.Serialization.Metadata;

namespace PhantomWin.Contracts.Ipc;

/// <summary>
/// 长度前缀 JSON 二进制帧编解码器：[4 字节小端 int32 长度][UTF-8 JSON 负载]。
/// 单帧上限 16 MiB，用于 Host 与 Worker 之间的匿名管道通信。
/// </summary>
public static class FrameCodec
{
    public const int HeaderSize = 4;
    public const int MaxFrameBytes = 16 * 1024 * 1024;

    public static async Task WriteFrameAsync<T>(
        Stream stream,
        T value,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        byte[] payload = JsonSerializer.SerializeToUtf8Bytes(value, jsonTypeInfo);
        if (payload.Length == 0 || payload.Length > MaxFrameBytes)
        {
            throw new InvalidDataException(
                $"IPC frame length {payload.Length} exceeds valid bounds (1..{MaxFrameBytes}).");
        }

        int totalLen = HeaderSize + payload.Length;
        byte[] frameBuf = ArrayPool<byte>.Shared.Rent(totalLen);
        try
        {
            BinaryPrimitives.WriteInt32LittleEndian(frameBuf.AsSpan(0, HeaderSize), payload.Length);
            payload.AsSpan().CopyTo(frameBuf.AsSpan(HeaderSize, payload.Length));
            await stream.WriteAsync(frameBuf.AsMemory(0, totalLen), ct).ConfigureAwait(false);
            await stream.FlushAsync(ct).ConfigureAwait(false);
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(frameBuf);
        }
    }

    public static async Task<T?> ReadFrameAsync<T>(
        Stream stream,
        JsonTypeInfo<T> jsonTypeInfo,
        CancellationToken ct = default)
    {
        ArgumentNullException.ThrowIfNull(stream);
        ArgumentNullException.ThrowIfNull(jsonTypeInfo);

        byte[] header = ArrayPool<byte>.Shared.Rent(HeaderSize);
        int payloadLength;
        try
        {
            int headerRead = await ReadAtMostAsync(stream, header.AsMemory(0, HeaderSize), ct).ConfigureAwait(false);
            if (headerRead == 0)
            {
                return default;
            }

            if (headerRead < HeaderSize)
            {
                throw new EndOfStreamException(
                    $"Unexpected EOF while reading IPC frame header ({headerRead}/{HeaderSize} bytes).");
            }

            payloadLength = BinaryPrimitives.ReadInt32LittleEndian(header.AsSpan(0, HeaderSize));
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(header);
        }

        if (payloadLength <= 0 || payloadLength > MaxFrameBytes)
        {
            throw new InvalidDataException(
                $"Invalid IPC frame length {payloadLength} (allowed 1..{MaxFrameBytes}).");
        }

        byte[] payload = ArrayPool<byte>.Shared.Rent(payloadLength);
        try
        {
            await stream.ReadExactlyAsync(payload.AsMemory(0, payloadLength), ct).ConfigureAwait(false);
            T? decoded = JsonSerializer.Deserialize(payload.AsSpan(0, payloadLength), jsonTypeInfo);
            if (decoded is null)
            {
                throw new InvalidDataException($"Decoded null {typeof(T).Name} from IPC frame.");
            }

            return decoded;
        }
        finally
        {
            ArrayPool<byte>.Shared.Return(payload);
        }
    }

    public static string SerializePayload<T>(T value, JsonTypeInfo<T> jsonTypeInfo)
    {
        return JsonSerializer.Serialize(value, jsonTypeInfo);
    }

    public static T DeserializePayload<T>(string? payloadJson, JsonTypeInfo<T> jsonTypeInfo)
    {
        if (string.IsNullOrWhiteSpace(payloadJson))
        {
            throw new InvalidDataException($"Missing JSON payload for {typeof(T).Name}.");
        }

        T? value = JsonSerializer.Deserialize(payloadJson, jsonTypeInfo);
        return value ?? throw new InvalidDataException($"Failed to deserialize JSON payload as {typeof(T).Name}.");
    }

    private static async Task<int> ReadAtMostAsync(Stream stream, Memory<byte> buffer, CancellationToken ct)
    {
        int totalRead = 0;
        while (totalRead < buffer.Length)
        {
            int read = await stream.ReadAsync(buffer[totalRead..], ct).ConfigureAwait(false);
            if (read == 0)
            {
                break;
            }

            totalRead += read;
        }

        return totalRead;
    }
}
