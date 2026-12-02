using System.Collections.Concurrent;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Interfaces;
using PhantomWin.Contracts.Ipc;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;

namespace PhantomWin.Capture;

/// <summary>
/// M2 Windows.Graphics.Capture 视觉抓屏引擎门面：
/// - 实现 <see cref="ICaptureEngine"/> 返回标准 <see cref="CaptureFrameResult"/>（含区域裁剪、PNG Base64 与 FrameHash）；
/// - 提供 <see cref="CaptureBgraAsync"/> 直连 Worker M2 -> OCR 管线避免二次编解码；
/// - 集成 <see cref="WgcSessionPool"/>、<see cref="FrameGeometryBuilder"/> 与 <see cref="StalenessDetector"/>。
/// </summary>
public sealed class WgcCaptureEngine : ICaptureEngine, IDisposable
{
    private readonly CaptureOptions _options;
    private readonly TimeProvider _timeProvider;
    private readonly CaptureDiagnosticsTracker _tracker;
    private readonly FrameGeometryBuilder _geometryBuilder;
    private readonly StalenessDetector _stalenessDetector;
    private readonly WgcSessionPool _sessionPool;
    private readonly ConcurrentDictionary<(long Hwnd, long Generation), WindowFramework> _frameworkCache = new();
    private int _disposed;

    public WgcCaptureEngine(
        CaptureOptions? options = null,
        int workerEpoch = 1,
        TimeProvider? timeProvider = null)
        : this(backend: null, options, workerEpoch, timeProvider)
    {
    }

    internal WgcCaptureEngine(
        IWgcCaptureBackend? backend,
        CaptureOptions? options = null,
        int workerEpoch = 1,
        TimeProvider? timeProvider = null)
    {
        _options = options ?? CaptureOptions.Default;
        _options.Validate();
        _timeProvider = timeProvider ?? TimeProvider.System;
        _tracker = new CaptureDiagnosticsTracker();
        _geometryBuilder = new FrameGeometryBuilder(
            workerEpoch,
            frameFreshnessTtl: null,
            _timeProvider);
        _stalenessDetector = new StalenessDetector(_options.FreezeStalenessThreshold);
        _sessionPool = new WgcSessionPool(
            _options,
            _timeProvider,
            _tracker,
            _stalenessDetector,
            backend,
            OnPoolWindowRemoved);
    }

    private void OnPoolWindowRemoved(long hwnd)
    {
        _geometryBuilder.InvalidateWindow(hwnd, 0);
        foreach ((long Hwnd, long Generation) key in _frameworkCache.Keys)
        {
            if (key.Hwnd == hwnd)
            {
                _frameworkCache.TryRemove(key, out _);
            }
        }
    }

    public FrameGeometryBuilder GeometryBuilder => _geometryBuilder;

    public StalenessDetector Staleness => _stalenessDetector;

    internal WgcSessionPool SessionPool => _sessionPool;

    public CapturePoolDiagnostics GetDiagnostics() => _tracker.Snapshot();

    public void SweepIdleSessions() => _sessionPool.SweepIdleSessions();

    public void InvalidateWindow(WindowIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);
        _sessionPool.InvalidateWindow(target.Hwnd);
        _geometryBuilder.InvalidateWindow(target.Hwnd, target.Generation);
        _frameworkCache.TryRemove((target.Hwnd, target.Generation), out _);
    }

    public long GetCurrentGeometryVersion(WindowIdentity target)
    {
        ArgumentNullException.ThrowIfNull(target);
        return _geometryBuilder.GetCurrentVersion(target.Hwnd, target.Generation);
    }

    public void EnsureFrameFresh(FrameGeometry geometry, WindowIdentity target) =>
        _geometryBuilder.EnsureFrameFresh(geometry, target);

    public bool TryValidateFrameFreshness(
        FrameGeometry geometry,
        WindowIdentity target,
        out ErrorCode error,
        out string? reason) =>
        _geometryBuilder.TryValidateFrameFreshness(geometry, target, out error, out reason);

    public Task<CaptureFrameResult> CaptureAsync(WindowIdentity target, ScreenRect? region, CancellationToken ct) =>
        CaptureAsync(target, region, windowRef: null, knownFramework: null, isManagedBrowser: false, ct);

    public async Task<CaptureFrameResult> CaptureAsync(
        WindowIdentity target,
        ScreenRect? region,
        WindowRef? windowRef,
        WindowFramework? knownFramework = null,
        bool isManagedBrowser = false,
        CancellationToken ct = default)
    {
        CapturedBgraFrame bgraFrame = await CaptureBgraAsync(
            target,
            region,
            windowRef,
            knownFramework,
            isManagedBrowser,
            ct).ConfigureAwait(false);

        string base64Png = await PngFrameEncoder.EncodePngBase64Async(
            bgraFrame.BgraPixels,
            bgraFrame.Width,
            bgraFrame.Height,
            bgraFrame.Geometry.MonitorDpi,
            ct).ConfigureAwait(false);

        return new CaptureFrameResult(
            Geometry: bgraFrame.Geometry,
            Border: bgraFrame.Border,
            Trust: bgraFrame.Trust,
            ImageBase64Png: base64Png,
            FrameHash: bgraFrame.FrameHash);
    }

    /// <summary>
    /// 抓取并返回未经过 PNG 编码的 BGRA32 字节缓冲与完整 <see cref="FrameGeometry"/>，
    /// 供 Worker M2 视觉管线直连 <see cref="IOcrEngine"/> 消除二次编解码开销。
    /// </summary>
    public async Task<CapturedBgraFrame> CaptureBgraAsync(
        WindowIdentity target,
        ScreenRect? region = null,
        WindowRef? windowRef = null,
        WindowFramework? knownFramework = null,
        bool isManagedBrowser = false,
        CancellationToken ct = default)
    {
        ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
        ArgumentNullException.ThrowIfNull(target);

        _stalenessDetector.ValidateBeforeCapture(target);

        WindowRef effectiveRef = windowRef ?? new WindowRef($"w_gen_{target.Generation}");
        WindowFramework framework = ResolveFrameworkCached(target, knownFramework);

        ScreenRect preExtBounds = WindowIdentityResolver.GetExtendedFrameBounds(target.Hwnd);
        ScreenPx preClientOrigin = WindowIdentityResolver.GetClientOrigin(target.Hwnd);
        DpiInfo preDpi = WindowIdentityResolver.GetDpiInfo(target.Hwnd);
        if (preExtBounds.IsEmpty)
        {
            throw _stalenessDetector.MapFailureException(
                target,
                timedOut: false,
                $"目标窗口扩展边界为空: {preExtBounds}。");
        }

        FrameReadbackData readback = await _sessionPool.ExecuteWithSessionAsync(
            target,
            owner => owner.CaptureFrameAsync(preExtBounds, region, ct),
            ct).ConfigureAwait(false);

        // 抓帧读回后再次核验目标窗口仍有效、可见且未最小化/Cloaked/开启保护。
        _stalenessDetector.ValidateBeforeCapture(target);

        ScreenRect postExtBounds = WindowIdentityResolver.GetExtendedFrameBounds(target.Hwnd);
        ScreenPx postClientOrigin = WindowIdentityResolver.GetClientOrigin(target.Hwnd);
        DpiInfo postDpi = WindowIdentityResolver.GetDpiInfo(target.Hwnd);

        // 任何位移（含等尺寸平移）、缩放、客户区原点或 DPI 改变均会使抓取前采集的裁剪区域与几何不再对齐，须立即递增几何版本并抛 ERR_FRAME_STALE。
        if (!postExtBounds.IsEmpty &&
            (postExtBounds != preExtBounds ||
             postClientOrigin != preClientOrigin ||
             postDpi != preDpi))
        {
            FrameGeometry bumped = _geometryBuilder.BuildFromSnapshot(
                target,
                effectiveRef,
                postExtBounds,
                postClientOrigin,
                postDpi,
                readback.FullFrameSize,
                new PixelSize(readback.Width, readback.Height),
                readback.CropOrigin,
                readback.Scale);

            throw new CaptureOperationException(
                ErrorCode.ERR_FRAME_STALE,
                $"目标窗口在抓取过程中发生位置/尺寸或 DPI 变更 ({preExtBounds} -> {postExtBounds})，请重新采集。",
                dispatched: true,
                latestGeometryVersion: bumped.GeometryVersion);
        }

        FrameGeometry geometry = _geometryBuilder.BuildFromSnapshot(
            target,
            effectiveRef,
            postExtBounds.IsEmpty ? preExtBounds : postExtBounds,
            postClientOrigin,
            postDpi,
            readback.FullFrameSize,
            new PixelSize(readback.Width, readback.Height),
            readback.CropOrigin,
            readback.Scale);

        StalenessEvaluation evaluation = _stalenessDetector.Evaluate(new FrameStalenessInput(
            IsWindowValid: true,
            IsMinimized: false,
            IsCaptureProtected: false,
            HasEverReceivedFrame: readback.HasEverReceivedFrame,
            NewFrameArrived: readback.NewFrameArrived,
            FirstFrameTimedOut: false,
            DirtyRegionsSupported: readback.DirtyRegionsSupported,
            DirtyRegionsCount: readback.DirtyRegionsCount,
            HasNonEmptyDirtyRegion: readback.HasNonEmptyDirtyRegion,
            IsHungWindow: StalenessDetector.IsHungWindow(target.Hwnd),
            WindowResizedSinceLastFrame: false,
            ResizeWaitTimedOut: false,
            TimeSinceLastFrame: readback.TimeSinceLastFrame,
            ExpectingVisualChange: false,
            Framework: framework,
            IsManagedBrowser: isManagedBrowser));

        if (evaluation.Error != ErrorCode.None)
        {
            throw new CaptureOperationException(
                evaluation.Error,
                evaluation.Reason,
                dispatched: true,
                latestGeometryVersion: geometry.GeometryVersion);
        }

        string frameHash = readback.PrecomputedFrameHash ?? PngFrameEncoder.ComputeFrameHash(readback.BgraPixels);

        return new CapturedBgraFrame(
            Geometry: geometry,
            Border: readback.Border,
            Trust: evaluation.Trust,
            BgraPixels: readback.BgraPixels,
            Width: readback.Width,
            Height: readback.Height,
            FrameHash: frameHash,
            Freshness: evaluation.Status,
            DirtyRegionCount: readback.DirtyRegionsCount);
    }

    private WindowFramework ResolveFrameworkCached(WindowIdentity target, WindowFramework? knownFramework)
    {
        if (knownFramework.HasValue)
        {
            _frameworkCache[(target.Hwnd, target.Generation)] = knownFramework.Value;
            return knownFramework.Value;
        }

        var key = (target.Hwnd, target.Generation);
        if (_frameworkCache.TryGetValue(key, out WindowFramework cached))
        {
            return cached;
        }

        int effectivePid = target.ContentPid > 0 ? target.ContentPid : target.Pid;
        long effectiveHwnd = target.ContentHwnd != 0 ? target.ContentHwnd : target.Hwnd;
        WindowFramework detected = WindowIdentityResolver.DetectFramework(effectiveHwnd, effectivePid, string.Empty);
        _frameworkCache[key] = detected;
        return detected;
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        _sessionPool.Dispose();
        _frameworkCache.Clear();
    }
}
