using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Core.Identity;

namespace PhantomWin.Capture;

/// <summary>
/// 采集并维护每帧完整的 <see cref="FrameGeometry"/>，在窗口移动、缩放、换屏或 DPI 变化时
/// 严格递增 <c>GeometryVersion</c>，并提供 <see cref="ErrorCode.ERR_FRAME_STALE"/> 时效校验接口。
/// </summary>
public sealed class FrameGeometryBuilder
{
    private const int MaxIssuedFrames = 512;
    private const int MaxTrackedGenerations = 4096;

    private readonly int _workerEpoch;
    private readonly TimeProvider _timeProvider;
    private readonly TimeSpan _frameFreshnessTtl;
    private readonly object _sync = new();
    private readonly Dictionary<(long Hwnd, long Generation), WindowGeometryState> _windowStates = [];
    private readonly Dictionary<(long Hwnd, long Generation), long> _highestVersions = [];
    private readonly Dictionary<string, IssuedFrameRecord> _issuedFrames = new(StringComparer.Ordinal);
    private readonly Queue<string> _issuedOrder = new();
    private long _frameSequence;

    public FrameGeometryBuilder(
        int workerEpoch = 1,
        TimeSpan? frameFreshnessTtl = null,
        TimeProvider? timeProvider = null)
    {
        _workerEpoch = workerEpoch > 0 ? workerEpoch : 1;
        _frameFreshnessTtl = frameFreshnessTtl ?? TimeSpan.FromSeconds(30);
        _timeProvider = timeProvider ?? TimeProvider.System;
    }

    /// <summary>
    /// 实时采集目标窗口的扩展边框、客户区原点、显示器 DPI 与感知模式并构建 <see cref="FrameGeometry"/>。
    /// </summary>
    public FrameGeometry BuildLive(
        WindowIdentity target,
        WindowRef windowRef,
        PixelSize fullFrameSize,
        PixelSize outputContentSize,
        FramePx cropOrigin,
        double scale,
        string? frameId = null)
    {
        ArgumentNullException.ThrowIfNull(target);
        if (!WindowIdentityResolver.IsWindowValid(target.Hwnd))
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_STALE_WINDOW,
                "目标窗口句柄已失效，无法采集帧几何信息。");
        }

        ScreenRect extBounds = WindowIdentityResolver.GetExtendedFrameBounds(target.Hwnd);
        ScreenPx clientOrigin = WindowIdentityResolver.GetClientOrigin(target.Hwnd);
        DpiInfo dpiInfo = WindowIdentityResolver.GetDpiInfo(target.Hwnd);

        return BuildFromSnapshot(
            target,
            windowRef,
            extBounds,
            clientOrigin,
            dpiInfo,
            fullFrameSize,
            outputContentSize,
            cropOrigin,
            scale,
            frameId);
    }

    /// <summary>
    /// 使用已采样的边界与 DPI 快照构建 <see cref="FrameGeometry"/>，并在状态变化时严格递增版本。
    /// </summary>
    public FrameGeometry BuildFromSnapshot(
        WindowIdentity target,
        WindowRef windowRef,
        ScreenRect extFrameBounds,
        ScreenPx clientOrigin,
        DpiInfo dpiInfo,
        PixelSize fullFrameSize,
        PixelSize outputContentSize,
        FramePx cropOrigin,
        double scale,
        string? frameId = null)
    {
        ArgumentNullException.ThrowIfNull(target);

        double normalizedScale = double.IsFinite(scale) && scale > 0.0 ? scale : 1.0;
        var key = (target.Hwnd, target.Generation);

        lock (_sync)
        {
            long prevHighest = _highestVersions.GetValueOrDefault(key, 0);
            long version;
            if (_windowStates.TryGetValue(key, out WindowGeometryState? existing))
            {
                bool geometryChanged =
                    existing.ExtFrameBounds != extFrameBounds ||
                    existing.ClientOrigin != clientOrigin ||
                    existing.MonitorDpi != dpiInfo.MonitorDpi ||
                    existing.SystemDpi != dpiInfo.SystemDpi ||
                    existing.TargetAwareness != dpiInfo.Awareness ||
                    existing.FullFrameSize != fullFrameSize;

                version = geometryChanged
                    ? Math.Max(existing.Version, prevHighest) + 1
                    : Math.Max(existing.Version, prevHighest);
            }
            else
            {
                version = prevHighest + 1;
            }

            if (_highestVersions.Count >= MaxTrackedGenerations && !_highestVersions.ContainsKey(key))
            {
                PruneTrackedHighestVersionsLocked();
            }

            _highestVersions[key] = version;

            _windowStates[key] = new WindowGeometryState(
                version,
                extFrameBounds,
                clientOrigin,
                dpiInfo.MonitorDpi,
                dpiInfo.SystemDpi,
                dpiInfo.Awareness,
                fullFrameSize);

            long seq = Interlocked.Increment(ref _frameSequence);
            string resolvedFrameId = string.IsNullOrWhiteSpace(frameId)
                ? $"f{_workerEpoch}-{seq}"
                : frameId;

            var geometry = new FrameGeometry(
                FrameId: resolvedFrameId,
                WindowRef: windowRef,
                GeometryVersion: version,
                ExtFrameBounds: extFrameBounds,
                ClientOrigin: clientOrigin,
                ContentSize: outputContentSize,
                CropOrigin: cropOrigin,
                Scale: normalizedScale,
                MonitorDpi: dpiInfo.MonitorDpi,
                SystemDpi: dpiInfo.SystemDpi,
                TargetAwareness: dpiInfo.Awareness);

            RecordIssuedFrameLocked(target, geometry, dpiInfo);
            return geometry;
        }
    }

    /// <summary>
    /// 获取指定窗口当前记录的最新几何版本号（若尚未采集则返回 0）。
    /// </summary>
    public long GetCurrentVersion(long hwnd, long generation)
    {
        lock (_sync)
        {
            return _windowStates.TryGetValue((hwnd, generation), out WindowGeometryState? state)
                ? state.Version
                : 0;
        }
    }

    /// <summary>
    /// 校验历史 <see cref="FrameGeometry"/> 相对于当前真实窗口状态是否仍然新鲜；
    /// 若窗口已移动、缩放、换屏、DPI 变更或帧已过期则抛出 <see cref="ErrorCode.ERR_FRAME_STALE"/>。
    /// </summary>
    public void EnsureFrameFresh(FrameGeometry geometry, WindowIdentity target)
    {
        if (!TryValidateFrameFreshness(geometry, target, out ErrorCode error, out string? reason))
        {
            long latestVersion = target is not null ? GetCurrentVersion(target.Hwnd, target.Generation) : 0;
            throw new CaptureOperationException(
                error,
                reason ?? $"帧 {geometry?.FrameId} 已过期。",
                dispatched: true,
                latestGeometryVersion: latestVersion);
        }
    }

    /// <summary>
    /// 非抛异常方式检验帧几何与实时窗口是否一致。
    /// </summary>
    public bool TryValidateFrameFreshness(
        FrameGeometry geometry,
        WindowIdentity target,
        out ErrorCode error,
        out string? reason)
    {
        ArgumentNullException.ThrowIfNull(geometry);
        ArgumentNullException.ThrowIfNull(target);

        if (!StalenessDetector.TryValidateLiveWindowIdentity(target, out error, out reason))
        {
            return false;
        }

        if (StalenessDetector.IsMinimized(target.Hwnd))
        {
            error = ErrorCode.ERR_WINDOW_MINIMIZED;
            reason = $"目标窗口已最小化，帧 {geometry.FrameId} 不可用。";
            return false;
        }

        if (SecurityPrimitives.IsEffectiveCaptureProtected(target))
        {
            error = ErrorCode.ERR_CAPTURE_PROTECTED;
            reason = $"目标窗口已开启防截屏保护，帧 {geometry.FrameId} 不可用。";
            return false;
        }

        if (!StalenessDetector.IsWindowVisibleAndUncloaked(target.Hwnd) ||
            (target.ContentHwnd != 0 && !StalenessDetector.IsWindowVisibleAndUncloaked(target.ContentHwnd)))
        {
            error = ErrorCode.ERR_UNSUPPORTED_BACKGROUND;
            reason = $"目标窗口当前处于隐藏 (!IsWindowVisible) 或 DWM Cloaked 状态，帧 {geometry.FrameId} 不可用。";
            return false;
        }

        ScreenRect liveBounds = WindowIdentityResolver.GetExtendedFrameBounds(target.Hwnd);
        ScreenPx liveClientOrigin = WindowIdentityResolver.GetClientOrigin(target.Hwnd);
        DpiInfo liveDpi = WindowIdentityResolver.GetDpiInfo(target.Hwnd);

        return TryValidateFrameFreshnessAgainstSnapshot(
            geometry,
            target,
            liveBounds,
            liveClientOrigin,
            liveDpi,
            out error,
            out reason);
    }

    internal bool TryValidateFrameFreshnessAgainstSnapshot(
        FrameGeometry geometry,
        WindowIdentity target,
        ScreenRect liveBounds,
        ScreenPx liveClientOrigin,
        DpiInfo liveDpi,
        out ErrorCode error,
        out string? reason)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        lock (_sync)
        {
            if (!_issuedFrames.TryGetValue(geometry.FrameId, out IssuedFrameRecord? issued))
            {
                error = ErrorCode.ERR_FRAME_STALE;
                reason = $"帧标识 '{geometry.FrameId}' 不存在或已被淘汰。";
                return false;
            }

            if (issued.Hwnd != target.Hwnd || issued.Generation != target.Generation)
            {
                error = ErrorCode.ERR_FRAME_STALE;
                reason = $"帧 '{geometry.FrameId}' 不属于当前目标窗口 (gen={target.Generation})。";
                return false;
            }

            if (now - issued.IssuedAtUtc > _frameFreshnessTtl)
            {
                error = ErrorCode.ERR_FRAME_STALE;
                reason = $"帧 '{geometry.FrameId}' 已超过 TTL ({_frameFreshnessTtl.TotalSeconds:F1}s)。";
                return false;
            }

            if (_windowStates.TryGetValue((target.Hwnd, target.Generation), out WindowGeometryState? latestState) &&
                geometry.GeometryVersion != latestState.Version)
            {
                error = ErrorCode.ERR_FRAME_STALE;
                reason = $"帧 '{geometry.FrameId}' 版本 {geometry.GeometryVersion} 已落后于当前几何版本 {latestState.Version}。";
                return false;
            }

            bool movedOrResized =
                geometry.ExtFrameBounds != liveBounds ||
                geometry.ClientOrigin != liveClientOrigin ||
                geometry.MonitorDpi != liveDpi.MonitorDpi ||
                geometry.SystemDpi != liveDpi.SystemDpi ||
                geometry.TargetAwareness != liveDpi.Awareness;

            if (movedOrResized)
            {
                if (_windowStates.TryGetValue((target.Hwnd, target.Generation), out WindowGeometryState? state))
                {
                    _windowStates[(target.Hwnd, target.Generation)] = state with
                    {
                        Version = state.Version + 1,
                        ExtFrameBounds = liveBounds,
                        ClientOrigin = liveClientOrigin,
                        MonitorDpi = liveDpi.MonitorDpi,
                        SystemDpi = liveDpi.SystemDpi,
                        TargetAwareness = liveDpi.Awareness
                    };
                }

                error = ErrorCode.ERR_FRAME_STALE;
                reason = $"目标窗口在帧 '{geometry.FrameId}' 之后发生移动/缩放/换屏，几何状态已失效。";
                return false;
            }
        }

        error = ErrorCode.None;
        reason = null;
        return true;
    }

    public void InvalidateWindow(long hwnd, long generation)
    {
        lock (_sync)
        {
            if (generation <= 0)
            {
                List<(long Hwnd, long Generation)>? stateKeys = null;
                foreach ((long Hwnd, long Generation) key in _windowStates.Keys)
                {
                    if (key.Hwnd == hwnd)
                    {
                        stateKeys ??= [];
                        stateKeys.Add(key);
                    }
                }

                if (stateKeys is not null)
                {
                    foreach ((long Hwnd, long Generation) key in stateKeys)
                    {
                        _windowStates.Remove(key);
                    }
                }
            }
            else
            {
                _windowStates.Remove((hwnd, generation));
            }

            List<string>? frameKeys = null;
            foreach (KeyValuePair<string, IssuedFrameRecord> kvp in _issuedFrames)
            {
                if (kvp.Value.Hwnd == hwnd &&
                    (generation <= 0 || kvp.Value.Generation <= generation))
                {
                    frameKeys ??= [];
                    frameKeys.Add(kvp.Key);
                }
            }

            if (frameKeys is not null)
            {
                foreach (string frameId in frameKeys)
                {
                    _issuedFrames.Remove(frameId);
                }
            }
        }
    }

    private void RecordIssuedFrameLocked(WindowIdentity target, FrameGeometry geometry, DpiInfo dpiInfo)
    {
        DateTimeOffset now = _timeProvider.GetUtcNow();
        if (_issuedFrames.ContainsKey(geometry.FrameId))
        {
            _issuedFrames[geometry.FrameId] = new IssuedFrameRecord(
                geometry.FrameId,
                target.Hwnd,
                target.Generation,
                geometry.GeometryVersion,
                geometry.ExtFrameBounds,
                geometry.ClientOrigin,
                dpiInfo.MonitorDpi,
                dpiInfo.Awareness,
                now);
            return;
        }

        while (_issuedOrder.Count >= MaxIssuedFrames)
        {
            string oldest = _issuedOrder.Dequeue();
            _issuedFrames.Remove(oldest);
        }

        _issuedOrder.Enqueue(geometry.FrameId);
        _issuedFrames[geometry.FrameId] = new IssuedFrameRecord(
            geometry.FrameId,
            target.Hwnd,
            target.Generation,
            geometry.GeometryVersion,
            geometry.ExtFrameBounds,
            geometry.ClientOrigin,
            dpiInfo.MonitorDpi,
            dpiInfo.Awareness,
            now);
    }

    internal int TrackedHighestVersionCountForTest
    {
        get
        {
            lock (_sync)
            {
                return _highestVersions.Count;
            }
        }
    }

    private void PruneTrackedHighestVersionsLocked()
    {
        List<(long Hwnd, long Generation)>? toRemove = null;
        foreach ((long Hwnd, long Generation) trackedKey in _highestVersions.Keys)
        {
            if (_windowStates.ContainsKey(trackedKey))
            {
                continue;
            }

            if (!WindowIdentityResolver.IsWindowValid(trackedKey.Hwnd))
            {
                toRemove ??= [];
                toRemove.Add(trackedKey);
            }
        }

        if (toRemove is not null)
        {
            foreach ((long Hwnd, long Generation) k in toRemove)
            {
                _highestVersions.Remove(k);
            }
        }

        if (_highestVersions.Count < MaxTrackedGenerations)
        {
            return;
        }

        toRemove = null;
        int excess = _highestVersions.Count - MaxTrackedGenerations + 1;
        foreach ((long Hwnd, long Generation) trackedKey in _highestVersions.Keys)
        {
            if (_windowStates.ContainsKey(trackedKey))
            {
                continue;
            }

            toRemove ??= new List<(long Hwnd, long Generation)>(excess);
            toRemove.Add(trackedKey);
            if (toRemove.Count >= excess)
            {
                break;
            }
        }

        if (toRemove is not null)
        {
            foreach ((long Hwnd, long Generation) k in toRemove)
            {
                _highestVersions.Remove(k);
            }
        }
    }

    private sealed record WindowGeometryState(
        long Version,
        ScreenRect ExtFrameBounds,
        ScreenPx ClientOrigin,
        int MonitorDpi,
        int SystemDpi,
        DpiAwarenessKind TargetAwareness,
        PixelSize FullFrameSize);

    private sealed record IssuedFrameRecord(
        string FrameId,
        long Hwnd,
        long Generation,
        long GeometryVersion,
        ScreenRect ExtFrameBounds,
        ScreenPx ClientOrigin,
        int MonitorDpi,
        DpiAwarenessKind Awareness,
        DateTimeOffset IssuedAtUtc);
}
