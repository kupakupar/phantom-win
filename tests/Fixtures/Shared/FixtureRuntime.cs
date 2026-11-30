using System;
using System.Collections.Generic;
using System.Diagnostics;
using System.IO;
using System.Text;
using System.Text.Json;
using System.Text.Json.Serialization;
using System.Threading;

namespace Fixture.Shared;

internal sealed record ReadyBounds(int Left, int Top, int Right, int Bottom);

internal sealed record ReadyPoint(int X, int Y);

internal sealed record ReadySize(int Width, int Height);

internal sealed record ReadyRect(int X, int Y, int Width, int Height);

internal sealed record CanvasTargetMarker(string Name, ReadyRect ClientRect, ReadyRect ScreenRect);

internal sealed record CanvasExpectedText(string Text, ReadyRect ClientRect, ReadyRect ScreenRect);

internal sealed record ReadyPayload(
    int Pid,
    long Hwnd,
    string Title,
    ReadyBounds Bounds,
    ReadyPoint ClientOrigin,
    int Dpi,
    string Behavior,
    ReadySize? ClientSize = null,
    IReadOnlyList<CanvasTargetMarker>? Markers = null,
    IReadOnlyList<CanvasExpectedText>? ExpectedTexts = null);

internal sealed record FixtureEventRecord(
    string TsUtc,
    long MonoUs,
    string Msg,
    long Hwnd);

internal static class ReadyFileWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase,
        DefaultIgnoreCondition = JsonIgnoreCondition.WhenWritingNull
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    public static void WriteAtomic(string? readyFilePath, ReadyPayload payload)
    {
        if (string.IsNullOrWhiteSpace(readyFilePath))
        {
            return;
        }

        string fullPath = Path.GetFullPath(readyFilePath);
        string? directory = Path.GetDirectoryName(fullPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        string tmpPath = fullPath + ".tmp";
        string json = JsonSerializer.Serialize(payload, JsonOptions);
        File.WriteAllText(tmpPath, json, Utf8NoBom);
        File.Move(tmpPath, fullPath, overwrite: true);
    }
}

internal sealed class EventLogWriter
{
    private static readonly JsonSerializerOptions JsonOptions = new()
    {
        PropertyNamingPolicy = JsonNamingPolicy.CamelCase
    };

    private static readonly UTF8Encoding Utf8NoBom = new(encoderShouldEmitUTF8Identifier: false);

    private readonly string? _eventsFilePath;
    private readonly Lock _sync = new();

    public EventLogWriter(string? eventsFilePath)
    {
        if (!string.IsNullOrWhiteSpace(eventsFilePath))
        {
            _eventsFilePath = Path.GetFullPath(eventsFilePath);
            string? directory = Path.GetDirectoryName(_eventsFilePath);
            if (!string.IsNullOrEmpty(directory))
            {
                Directory.CreateDirectory(directory);
            }
        }
    }

    public static long GetMonotonicMicroseconds()
    {
        return (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
    }

    public void Append(string msg, long hwnd)
    {
        if (_eventsFilePath is null)
        {
            return;
        }

        FixtureEventRecord record = new(
            DateTimeOffset.UtcNow.ToString("O"),
            GetMonotonicMicroseconds(),
            msg,
            hwnd);

        string line = JsonSerializer.Serialize(record, JsonOptions) + Environment.NewLine;

        lock (_sync)
        {
            using FileStream stream = new(_eventsFilePath, FileMode.Append, FileAccess.Write, FileShare.ReadWrite);
            using StreamWriter writer = new(stream, Utf8NoBom);
            writer.Write(line);
        }
    }
}

internal sealed class StopFileWatcher : IDisposable
{
    private readonly string? _stopFilePath;
    private readonly Action _onStopRequested;
    private readonly System.Threading.Timer? _timer;
    private int _triggered;

    public StopFileWatcher(string? stopFilePath, Action onStopRequested, int pollIntervalMs = 40)
    {
        _onStopRequested = onStopRequested;
        if (!string.IsNullOrWhiteSpace(stopFilePath))
        {
            _stopFilePath = Path.GetFullPath(stopFilePath);
            _timer = new System.Threading.Timer(OnTick, null, pollIntervalMs, pollIntervalMs);
        }
    }

    public ManualResetEventSlim StopSignal { get; } = new(false);

    public bool IsStopRequested => Volatile.Read(ref _triggered) != 0;

    public void NotifyExternalShutdown()
    {
        if (Interlocked.Exchange(ref _triggered, 1) == 0)
        {
            StopSignal.Set();
        }
    }

    private void OnTick(object? state)
    {
        if (_stopFilePath is null || Volatile.Read(ref _triggered) != 0)
        {
            return;
        }

        if (File.Exists(_stopFilePath))
        {
            if (Interlocked.Exchange(ref _triggered, 1) == 0)
            {
                StopSignal.Set();
                _timer?.Change(Timeout.Infinite, Timeout.Infinite);
                try
                {
                    _onStopRequested();
                }
                catch
                {
                    // Shutdown callback may race with window teardown.
                }
            }
        }
    }

    public void Dispose()
    {
        _timer?.Dispose();
        StopSignal.Dispose();
    }
}
