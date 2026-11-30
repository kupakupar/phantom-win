using System.Diagnostics;
using System.Text;
using System.Text.Json;
using System.Threading.Channels;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Probe.Witness;

internal sealed class WitnessEventWriter : IDisposable
{
    private readonly Lock _enqueueLock = new();
    private readonly Channel<GuardEventRecord> _channel;
    private readonly FileStream _fileStream;
    private readonly StreamWriter _streamWriter;
    private readonly Thread _writerThread;

    private long _sequence;
    private long _lastMonotonicMicroseconds;
    private bool _completed;
    private bool _disposed;
    private Exception? _writerException;

    public WitnessEventWriter(string outputPath)
    {
        string? directory = Path.GetDirectoryName(outputPath);
        if (!string.IsNullOrEmpty(directory))
        {
            Directory.CreateDirectory(directory);
        }

        _fileStream = new FileStream(outputPath, FileMode.Create, FileAccess.Write, FileShare.Read, bufferSize: 4096);
        _streamWriter = new StreamWriter(_fileStream, new UTF8Encoding(encoderShouldEmitUTF8Identifier: false), bufferSize: 4096);

        _channel = Channel.CreateUnbounded<GuardEventRecord>(new UnboundedChannelOptions
        {
            SingleReader = true,
            SingleWriter = false,
            AllowSynchronousContinuations = false
        });

        _writerThread = new Thread(WriterLoop)
        {
            IsBackground = true,
            Name = "PhantomWin.Witness.Writer"
        };
        _writerThread.Start();
    }

    public static long GetMonotonicMicroseconds()
    {
        return (long)((Int128)Stopwatch.GetTimestamp() * 1_000_000 / Stopwatch.Frequency);
    }

    public void Emit(
        GuardEventKind kind,
        int pid = 0,
        long hwnd = 0,
        string? processName = null,
        int cursorX = 0,
        int cursorY = 0,
        long hCursor = 0,
        string? detail = null)
    {
        lock (_enqueueLock)
        {
            if (_completed)
            {
                return;
            }

            long seq = ++_sequence;
            long monoUs = GetMonotonicMicroseconds();
            if (monoUs < _lastMonotonicMicroseconds)
            {
                monoUs = _lastMonotonicMicroseconds;
            }
            else
            {
                _lastMonotonicMicroseconds = monoUs;
            }

            var record = new GuardEventRecord(
                Sequence: seq,
                TimestampUtc: DateTimeOffset.UtcNow,
                MonotonicMicroseconds: monoUs,
                Kind: kind,
                Pid: pid,
                Hwnd: hwnd,
                ProcessName: processName,
                CursorX: cursorX,
                CursorY: cursorY,
                HCursor: hCursor,
                Detail: detail);

            _channel.Writer.TryWrite(record);
        }
    }

    public void CompleteAndWait()
    {
        lock (_enqueueLock)
        {
            if (!_completed)
            {
                _completed = true;
                _channel.Writer.TryComplete();
            }
        }

        if (_writerThread.IsAlive)
        {
            _writerThread.Join();
        }

        if (_writerException is not null)
        {
            throw new IOException("Witness JSONL writer encountered an I/O failure.", _writerException);
        }
    }

    private void WriterLoop()
    {
        try
        {
            while (_channel.Reader.WaitToReadAsync().AsTask().GetAwaiter().GetResult())
            {
                int batchCount = 0;
                while (_channel.Reader.TryRead(out GuardEventRecord? record))
                {
                    string jsonLine = JsonSerializer.Serialize(record, PhantomWinJsonContext.Default.GuardEventRecord);
                    _streamWriter.WriteLine(jsonLine);
                    batchCount++;

                    if (batchCount >= 64)
                    {
                        _streamWriter.Flush();
                        batchCount = 0;
                    }
                }

                _streamWriter.Flush();
            }

            _streamWriter.Flush();
        }
        catch (Exception ex)
        {
            _writerException = ex;
        }
    }

    public void Dispose()
    {
        if (_disposed)
        {
            return;
        }

        _disposed = true;
        try
        {
            lock (_enqueueLock)
            {
                if (!_completed)
                {
                    _completed = true;
                    _channel.Writer.TryComplete();
                }
            }

            if (_writerThread.IsAlive)
            {
                _writerThread.Join(TimeSpan.FromSeconds(5));
            }
        }
        finally
        {
            _streamWriter.Dispose();
            _fileStream.Dispose();
        }
    }
}
