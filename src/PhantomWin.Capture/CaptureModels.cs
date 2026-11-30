using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;

namespace PhantomWin.Capture;

/// <summary>
/// 视觉抓屏引擎内部与对外共享的结构化异常，携带规范 <see cref="ErrorCode"/>。
/// </summary>
public sealed class CaptureOperationException : Exception
{
    public CaptureOperationException(
        ErrorCode errorCode,
        string message,
        bool dispatched = true,
        Exception? innerException = null,
        long latestGeometryVersion = 0)
        : base(message, innerException)
    {
        ErrorCode = errorCode;
        Dispatched = dispatched;
        LatestGeometryVersion = latestGeometryVersion;
    }

    public ErrorCode ErrorCode { get; }

    public bool Dispatched { get; }

    public long LatestGeometryVersion { get; }
}

/// <summary>
/// WGC 会话池、帧池与过期检测配置项。
/// </summary>
public sealed record CaptureOptions
{
    public static CaptureOptions Default { get; } = new();

    public int MaxPoolSize { get; init; } = 4;

    public TimeSpan IdleTimeout { get; init; } = TimeSpan.FromSeconds(30);

    public TimeSpan SweepInterval { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan FirstFrameTimeout { get; init; } = TimeSpan.FromMilliseconds(1200);

    public TimeSpan MinUpdateInterval { get; init; } = TimeSpan.FromMilliseconds(16);

    public TimeSpan FreezeStalenessThreshold { get; init; } = TimeSpan.FromSeconds(5);

    public TimeSpan WarmFrameCoalesceWait { get; init; } = TimeSpan.Zero;

    public int FramePoolBufferCount { get; init; } = 2;

    public bool UseDirtyRegionReportOnly { get; init; } = true;

    public bool TryBorderlessCapture { get; init; } = true;

    internal void Validate()
    {
        if (MaxPoolSize <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(MaxPoolSize), MaxPoolSize, "MaxPoolSize 必须为正整数。");
        }

        if (IdleTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(IdleTimeout), IdleTimeout, "IdleTimeout 必须为正值。");
        }

        if (SweepInterval <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(SweepInterval), SweepInterval, "SweepInterval 必须为正值。");
        }

        if (FirstFrameTimeout <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(FirstFrameTimeout), FirstFrameTimeout, "FirstFrameTimeout 必须为正值。");
        }

        if (MinUpdateInterval < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(MinUpdateInterval), MinUpdateInterval, "MinUpdateInterval 不能为负。");
        }

        if (FreezeStalenessThreshold <= TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(FreezeStalenessThreshold), FreezeStalenessThreshold, "FreezeStalenessThreshold 必须为正值。");
        }

        if (WarmFrameCoalesceWait < TimeSpan.Zero)
        {
            throw new ArgumentOutOfRangeException(nameof(WarmFrameCoalesceWait), WarmFrameCoalesceWait, "WarmFrameCoalesceWait 不能为负。");
        }

        if (FramePoolBufferCount <= 0)
        {
            throw new ArgumentOutOfRangeException(nameof(FramePoolBufferCount), FramePoolBufferCount, "FramePoolBufferCount 必须为正整数。");
        }
    }
}

/// <summary>
/// 抓帧新鲜度与脏区域判定结果。
/// </summary>
public enum FrameFreshnessStatus
{
    FreshFrame = 0,
    NoNewFrameDirtyUnchanged = 1,
    Frozen = 2,
    FirstFrameTimeout = 3,
    InvalidTarget = 4
}

/// <summary>
/// 直连 OCR 管线的 BGRA32 原始像素抓帧结果（避免 PNG 二次编解码）。
/// </summary>
public sealed record CapturedBgraFrame(
    FrameGeometry Geometry,
    BorderStatus Border,
    FrameTrust Trust,
    byte[] BgraPixels,
    int Width,
    int Height,
    string FrameHash,
    FrameFreshnessStatus Freshness,
    int DirtyRegionCount);

/// <summary>
/// 抓屏会话池与 D3D11/WinRT 资源生命周期统计快照，用于零泄漏核验。
/// </summary>
public sealed record CapturePoolDiagnostics(
    int ActiveSessions,
    long TotalCreatedSessions,
    long LruEvictedSessions,
    long IdleReclaimedSessions,
    long InvalidatedSessions,
    long ActiveD3dDevices,
    long CreatedD3dDevices,
    long DisposedD3dDevices,
    long ActiveWinrtDevices,
    long CreatedWinrtDevices,
    long DisposedWinrtDevices,
    long ActiveCaptureItems,
    long CreatedCaptureItems,
    long DisposedCaptureItems,
    long ActiveFramePools,
    long CreatedFramePools,
    long DisposedFramePools,
    long FramePoolRecreateCount,
    long ActiveWgcCaptureSessions,
    long CreatedWgcCaptureSessions,
    long DisposedWgcCaptureSessions,
    long FramesConsumedAndDisposed,
    long ActiveGpuTextures,
    long CreatedGpuTextures,
    long DisposedGpuTextures);

internal sealed class CaptureDiagnosticsTracker
{
    public int ActiveSessions;
    public long TotalCreatedSessions;
    public long LruEvictedSessions;
    public long IdleReclaimedSessions;
    public long InvalidatedSessions;

    public long CreatedD3dDevices;
    public long DisposedD3dDevices;

    public long CreatedWinrtDevices;
    public long DisposedWinrtDevices;

    public long CreatedCaptureItems;
    public long DisposedCaptureItems;

    public long CreatedFramePools;
    public long DisposedFramePools;
    public long FramePoolRecreateCount;

    public long CreatedWgcCaptureSessions;
    public long DisposedWgcCaptureSessions;

    public long FramesConsumedAndDisposed;

    public long CreatedGpuTextures;
    public long DisposedGpuTextures;

    public CapturePoolDiagnostics Snapshot()
    {
        long createdD3d = Volatile.Read(ref CreatedD3dDevices);
        long disposedD3d = Volatile.Read(ref DisposedD3dDevices);
        long createdWinrt = Volatile.Read(ref CreatedWinrtDevices);
        long disposedWinrt = Volatile.Read(ref DisposedWinrtDevices);
        long createdItems = Volatile.Read(ref CreatedCaptureItems);
        long disposedItems = Volatile.Read(ref DisposedCaptureItems);
        long createdPools = Volatile.Read(ref CreatedFramePools);
        long disposedPools = Volatile.Read(ref DisposedFramePools);
        long createdSessions = Volatile.Read(ref CreatedWgcCaptureSessions);
        long disposedSessions = Volatile.Read(ref DisposedWgcCaptureSessions);
        long createdTextures = Volatile.Read(ref CreatedGpuTextures);
        long disposedTextures = Volatile.Read(ref DisposedGpuTextures);

        return new CapturePoolDiagnostics(
            ActiveSessions: Volatile.Read(ref ActiveSessions),
            TotalCreatedSessions: Volatile.Read(ref TotalCreatedSessions),
            LruEvictedSessions: Volatile.Read(ref LruEvictedSessions),
            IdleReclaimedSessions: Volatile.Read(ref IdleReclaimedSessions),
            InvalidatedSessions: Volatile.Read(ref InvalidatedSessions),
            ActiveD3dDevices: createdD3d - disposedD3d,
            CreatedD3dDevices: createdD3d,
            DisposedD3dDevices: disposedD3d,
            ActiveWinrtDevices: createdWinrt - disposedWinrt,
            CreatedWinrtDevices: createdWinrt,
            DisposedWinrtDevices: disposedWinrt,
            ActiveCaptureItems: createdItems - disposedItems,
            CreatedCaptureItems: createdItems,
            DisposedCaptureItems: disposedItems,
            ActiveFramePools: createdPools - disposedPools,
            CreatedFramePools: createdPools,
            DisposedFramePools: disposedPools,
            FramePoolRecreateCount: Volatile.Read(ref FramePoolRecreateCount),
            ActiveWgcCaptureSessions: createdSessions - disposedSessions,
            CreatedWgcCaptureSessions: createdSessions,
            DisposedWgcCaptureSessions: disposedSessions,
            FramesConsumedAndDisposed: Volatile.Read(ref FramesConsumedAndDisposed),
            ActiveGpuTextures: createdTextures - disposedTextures,
            CreatedGpuTextures: createdTextures,
            DisposedGpuTextures: disposedTextures);
    }
}
