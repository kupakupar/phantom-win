using PhantomWin.Contracts.Geometry;

namespace PhantomWin.Worker;

/// <summary>
/// 供视觉增量对比（VisualDelta）复用的原始 BGRA 帧缓存条目。
/// </summary>
internal sealed record CachedRawBgra(string FrameHash, int Width, int Height, byte[] BgraPixels);

/// <summary>
/// 静态帧缩放与 PNG Base64 编码复用缓存键（严格绑定帧哈希、裁剪区域、长边缩放与显示器 DPI）。
/// </summary>
internal readonly record struct EncodedPngCacheKey(
    string FrameHash,
    int MaxImageEdge,
    int MonitorDpi,
    ScreenRect? RoiCropInFrame);

internal sealed record CachedEncodedPng(
    string Base64Png,
    int Width,
    int Height,
    double Scale);

/// <summary>
/// 有界内存 BGRA 与静态帧 PNG 编码缓存：同时受条数上限（默认 4 帧）与总字节预算上限（默认 64 MiB）约束，
/// 防止多张 4K 帧常驻 Worker 内存导致高水位膨胀。
/// </summary>
internal sealed class WorkerBgraDeltaCache(
    int maxEntries = 4,
    long maxTotalBytes = WorkerBgraDeltaCache.DefaultMaxTotalBytes)
{
    public const long DefaultMaxTotalBytes = 64L * 1024 * 1024;
    private const int MaxEncodedPngEntries = 4;
    private const long MaxEncodedPngBytes = 8L * 1024 * 1024;

    private readonly int _maxEntries = Math.Max(1, maxEntries);
    private readonly long _maxTotalBytes = Math.Max(1, maxTotalBytes);
    private readonly Lock _sync = new();
    private readonly LinkedList<string> _fifo = new();
    private readonly Dictionary<string, (CachedRawBgra Frame, LinkedListNode<string> Node)> _byHash = new(StringComparer.Ordinal);
    private readonly LinkedList<EncodedPngCacheKey> _pngFifo = new();
    private readonly Dictionary<EncodedPngCacheKey, (CachedEncodedPng Entry, LinkedListNode<EncodedPngCacheKey> Node)> _pngByKey = new();
    private long _totalBytes;
    private long _totalPngBytes;

    public long CurrentTotalBytes
    {
        get
        {
            lock (_sync)
            {
                return _totalBytes;
            }
        }
    }

    public int Count
    {
        get
        {
            lock (_sync)
            {
                return _byHash.Count;
            }
        }
    }

    public void Store(string frameHash, int width, int height, byte[] bgraPixels)
    {
        if (string.IsNullOrWhiteSpace(frameHash) || bgraPixels.Length == 0)
        {
            return;
        }

        // 单帧超过总字节预算上限时直接跳过缓存，避免淘汰全部历史帧后仍超出内存预算
        if (bgraPixels.LongLength > _maxTotalBytes)
        {
            return;
        }

        lock (_sync)
        {
            if (_byHash.TryGetValue(frameHash, out (CachedRawBgra Frame, LinkedListNode<string> Node) existing))
            {
                _totalBytes -= existing.Frame.BgraPixels.LongLength;
                _fifo.Remove(existing.Node);
            }

            LinkedListNode<string> node = _fifo.AddLast(frameHash);
            var entry = new CachedRawBgra(frameHash, width, height, bgraPixels);
            _byHash[frameHash] = (entry, node);
            _totalBytes += bgraPixels.LongLength;

            while (_fifo.Count > _maxEntries || _totalBytes > _maxTotalBytes)
            {
                LinkedListNode<string>? oldest = _fifo.First;
                if (oldest is null)
                {
                    break;
                }

                string oldestHash = oldest.Value;
                _fifo.RemoveFirst();
                if (_byHash.Remove(oldestHash, out (CachedRawBgra Frame, LinkedListNode<string> Node) removed))
                {
                    _totalBytes -= removed.Frame.BgraPixels.LongLength;
                }
            }
        }
    }

    public bool TryGet(string frameHash, out CachedRawBgra? cached)
    {
        cached = null;
        if (string.IsNullOrWhiteSpace(frameHash))
        {
            return false;
        }

        lock (_sync)
        {
            if (_byHash.TryGetValue(frameHash, out (CachedRawBgra Frame, LinkedListNode<string> Node) entry))
            {
                cached = entry.Frame;
                return true;
            }

            return false;
        }
    }

    public bool TryGetEncodedPng(EncodedPngCacheKey key, out CachedEncodedPng? cached)
    {
        cached = null;
        if (string.IsNullOrWhiteSpace(key.FrameHash))
        {
            return false;
        }

        lock (_sync)
        {
            if (_pngByKey.TryGetValue(key, out var item))
            {
                cached = item.Entry;
                return true;
            }

            return false;
        }
    }

    public void StoreEncodedPng(EncodedPngCacheKey key, CachedEncodedPng entry)
    {
        if (string.IsNullOrWhiteSpace(key.FrameHash) || string.IsNullOrEmpty(entry.Base64Png))
        {
            return;
        }

        long entryBytes = (long)entry.Base64Png.Length * sizeof(char);
        if (entryBytes > MaxEncodedPngBytes)
        {
            return;
        }

        lock (_sync)
        {
            if (_pngByKey.TryGetValue(key, out var existing))
            {
                _totalPngBytes -= (long)existing.Entry.Base64Png.Length * sizeof(char);
                _pngFifo.Remove(existing.Node);
            }

            LinkedListNode<EncodedPngCacheKey> node = _pngFifo.AddLast(key);
            _pngByKey[key] = (entry, node);
            _totalPngBytes += entryBytes;

            while (_pngFifo.Count > MaxEncodedPngEntries || _totalPngBytes > MaxEncodedPngBytes)
            {
                LinkedListNode<EncodedPngCacheKey>? oldest = _pngFifo.First;
                if (oldest is null)
                {
                    break;
                }

                EncodedPngCacheKey oldestKey = oldest.Value;
                _pngFifo.RemoveFirst();
                if (_pngByKey.Remove(oldestKey, out var removed))
                {
                    _totalPngBytes -= (long)removed.Entry.Base64Png.Length * sizeof(char);
                }
            }
        }
    }
}
