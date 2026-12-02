using System.Diagnostics;
using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using PhantomWin.Contracts.Operations;
using PhantomWin.Core.Identity;
using Windows.Foundation;
using Windows.Foundation.Metadata;
using Windows.Graphics;
using Windows.Graphics.Capture;
using Windows.Graphics.DirectX;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi.Common;
using WinRT;

namespace PhantomWin.Capture;

internal readonly record struct FrameReadbackData(
    byte[] BgraPixels,
    int Width,
    int Height,
    PixelSize FullFrameSize,
    FramePx CropOrigin,
    double Scale,
    BorderStatus Border,
    bool HasEverReceivedFrame,
    bool NewFrameArrived,
    bool DirtyRegionsSupported,
    int DirtyRegionsCount,
    bool HasNonEmptyDirtyRegion,
    TimeSpan TimeSinceLastFrame,
    string? PrecomputedFrameHash = null);

/// <summary>
/// 单个 HWND 对应的 WGC 帧池与会话所有者：
/// - 使用 CreateFreeThreaded 避免绑定 UI DispatcherQueue；
/// - 消费后立即 Dispose 每一帧 Direct3D11CaptureFrame；
/// - 监听 ContentSize 变化自动调用 Recreate 重建帧池；
/// - 设置 IsCursorCaptureEnabled=false，探测并尝试 IsBorderRequired=false（绝不弹授权 UI）；
/// - 按 Build 26100 配置 MinUpdateInterval 与 DirtyRegionMode.ReportOnly。
/// </summary>
internal sealed class FramePoolOwner : IWgcCaptureSession
{
    [ComImport]
    [System.Runtime.InteropServices.Guid("A9B3D012-3DF2-4EE3-B8D1-8695F457D3C1")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IDirect3DDxgiInterfaceAccess
    {
        [PreserveSig]
        int GetInterface(in Guid iid, out nint pInterface);
    }

    private static readonly Guid CaptureItemInterfaceId = new("79C3F95B-31F7-4EC2-A464-632EF5D30760");
    private static readonly Guid D3d11Texture2DInterfaceId = typeof(ID3D11Texture2D).GUID;

    private static readonly bool IsCursorPropertyPresent =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsCursorCaptureEnabled");

    private static readonly bool IsBorderPropertyPresent =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "IsBorderRequired");

    private static readonly bool IsMinUpdateIntervalPresent =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "MinUpdateInterval");

    private static readonly bool IsDirtyRegionModePresent =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.GraphicsCaptureSession", "DirtyRegionMode");

    private static readonly bool IsFrameDirtyRegionsPresent =
        ApiInformation.IsPropertyPresent("Windows.Graphics.Capture.Direct3D11CaptureFrame", "DirtyRegions");

    private readonly long _hwnd;
    private readonly WindowIdentity _identity;
    private readonly D3D11DeviceHost _deviceHost;
    private readonly CaptureOptions _options;
    private readonly CaptureDiagnosticsTracker _tracker;
    private readonly TimeProvider _timeProvider;
    private readonly StalenessDetector _stalenessDetector;
    private readonly SemaphoreSlim _captureGate = new(1, 1);
    private readonly object _sync = new();

    private GraphicsCaptureItem? _item;
    private Direct3D11CaptureFramePool? _framePool;
    private GraphicsCaptureSession? _session;
    private TypedEventHandler<Direct3D11CaptureFramePool, object>? _frameArrivedHandler;
    private TypedEventHandler<GraphicsCaptureItem, object>? _itemClosedHandler;

    private ID3D11Texture2D? _latestGpuTexture;
    private SizeInt32 _latestTextureSize;
    private ID3D11Texture2D? _stagingTexture;
    private SizeInt32 _stagingTextureSize;

    private SizeInt32 _poolSize;
    private SizeInt32 _latestFrameSize;
    private PixelSize _lastCapturedExtBoundsSize;
    private BorderStatus _borderStatus = BorderStatus.Unknown;

    private TaskCompletionSource<bool> _firstFrameTcs = new(TaskCreationOptions.RunContinuationsAsynchronously);
    private TaskCompletionSource<bool>? _nextFrameTcs;
    private bool _hasReceivedFirstFrame;
    private bool _itemClosed;
    private long _frameSequence;
    private long _lastReturnedSequence;
    private long _lastFrameArrivalTimestamp;
    private int _lastDirtyRegionCount;
    private bool _lastHasNonEmptyDirtyRegion;
    private long _cachedReadbackSequence = -1;
    private (int SrcX, int SrcY, int Width, int Height) _cachedReadbackCrop;
    private byte[]? _cachedReadbackPixels;
    private string? _cachedReadbackHash;
    private Exception? _asyncCaptureError;
    private int _disposed;

    public FramePoolOwner(
        long hwnd,
        WindowIdentity identity,
        D3D11DeviceHost deviceHost,
        CaptureOptions options,
        CaptureDiagnosticsTracker tracker,
        TimeProvider timeProvider,
        StalenessDetector stalenessDetector)
    {
        _hwnd = hwnd;
        _identity = identity;
        _deviceHost = deviceHost;
        _options = options;
        _tracker = tracker;
        _timeProvider = timeProvider;
        _stalenessDetector = stalenessDetector;
    }

    public long Hwnd => _hwnd;

    public WindowIdentity Identity => _identity;

    public BorderStatus BorderStatus => _borderStatus;

    public bool IsClosedOrDisposed => Volatile.Read(ref _disposed) != 0 || Volatile.Read(ref _itemClosed);

    internal void Start(ProductionWgcCaptureBackend.IGraphicsCaptureItemInterop interop)
    {
        if (!GraphicsCaptureSession.IsSupported())
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_INTERNAL,
                "当前环境不支持 Windows.Graphics.Capture (GraphicsCaptureSession.IsSupported() == false)。",
                dispatched: false);
        }

        int hrItem = interop.CreateForWindow((nint)_hwnd, in CaptureItemInterfaceId, out nint itemAbi);
        if (hrItem < 0 || itemAbi == 0)
        {
            throw _stalenessDetector.MapFailureException(
                _identity,
                timedOut: false,
                $"IGraphicsCaptureItemInterop.CreateForWindow(0x{_hwnd:X}) 失败: 0x{hrItem:X8}");
        }

        GraphicsCaptureItem item;
        try
        {
            item = MarshalInspectable<GraphicsCaptureItem>.FromAbi(itemAbi);
        }
        finally
        {
            Marshal.Release(itemAbi);
        }

        Interlocked.Increment(ref _tracker.CreatedCaptureItems);

        Direct3D11CaptureFramePool? framePool = null;
        GraphicsCaptureSession? session = null;
        bool registeredInOwner = false;

        try
        {
            SizeInt32 initialSize = item.Size;
            if (initialSize.Width <= 0 || initialSize.Height <= 0)
            {
                string desktopName = WindowEnumerator.GetCurrentDesktopName();
                string desktopNote = !string.Equals(desktopName, "Default", StringComparison.OrdinalIgnoreCase)
                    ? $"（当前位于隔离桌面 '{desktopName}'，非 WinSta0\\Default，DWM 未对窗口执行合成）"
                    : string.Empty;
                throw _stalenessDetector.MapFailureException(
                    _identity,
                    timedOut: false,
                    $"目标窗口 0x{_hwnd:X} 的 GraphicsCaptureItem 初始尺寸无效 ({initialSize.Width}x{initialSize.Height}){desktopNote}。");
            }

            framePool = Direct3D11CaptureFramePool.CreateFreeThreaded(
                _deviceHost.WinrtDevice,
                DirectXPixelFormat.B8G8R8A8UIntNormalized,
                _options.FramePoolBufferCount,
                initialSize);
            Interlocked.Increment(ref _tracker.CreatedFramePools);

            session = framePool.CreateCaptureSession(item);
            Interlocked.Increment(ref _tracker.CreatedWgcCaptureSessions);

            if (IsCursorPropertyPresent)
            {
                session.IsCursorCaptureEnabled = false;
            }

            BorderStatus borderStatus = ConfigureBorderlessSafely(session, _options.TryBorderlessCapture);

            if (IsMinUpdateIntervalPresent)
            {
                try
                {
                    session.MinUpdateInterval = _options.MinUpdateInterval;
                }
                catch
                {
                }
            }

            if (IsDirtyRegionModePresent && _options.UseDirtyRegionReportOnly)
            {
                try
                {
                    session.DirtyRegionMode = GraphicsCaptureDirtyRegionMode.ReportOnly;
                }
                catch
                {
                }
            }

            TypedEventHandler<Direct3D11CaptureFramePool, object> frameHandler = OnFrameArrived;
            TypedEventHandler<GraphicsCaptureItem, object> closedHandler = OnItemClosed;

            lock (_sync)
            {
                if (_disposed != 0)
                {
                    throw new ObjectDisposedException(nameof(FramePoolOwner));
                }

                _item = item;
                _framePool = framePool;
                _session = session;
                _poolSize = initialSize;
                _borderStatus = borderStatus;
                _frameArrivedHandler = frameHandler;
                _itemClosedHandler = closedHandler;
                registeredInOwner = true;

                item.Closed += closedHandler;
                framePool.FrameArrived += frameHandler;
            }

            session.StartCapture();
        }
        catch
        {
            if (!registeredInOwner)
            {
                if (session is not null)
                {
                    try { session.Dispose(); } catch { }
                    Interlocked.Increment(ref _tracker.DisposedWgcCaptureSessions);
                }

                if (framePool is not null)
                {
                    try { framePool.Dispose(); } catch { }
                    Interlocked.Increment(ref _tracker.DisposedFramePools);
                }

                ReleaseCaptureItem(ref item!);
            }

            throw;
        }
    }

    public async Task<FrameReadbackData> CaptureFrameAsync(
        ScreenRect extBounds,
        ScreenRect? cropRegion,
        CancellationToken ct)
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            throw new ObjectDisposedException(nameof(FramePoolOwner));
        }

        // 先校验裁剪区域有效性，避免对非法区域空等首帧。
        CropBounds precomputedCrop = ComputeCropBounds(extBounds, extBounds.Width, extBounds.Height, cropRegion);

        await _captureGate.WaitAsync(ct).ConfigureAwait(false);
        try
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);

            bool hasFirst;
            bool resizeDetected;
            long seqBeforeWait;
            TaskCompletionSource<bool>? waitTcs = null;

            lock (_sync)
            {
                hasFirst = _hasReceivedFirstFrame;
                seqBeforeWait = _frameSequence;
                SizeInt32 currentItemSize = _item is not null ? _item.Size : default;
                bool itemSizeDiffers =
                    hasFirst &&
                    currentItemSize.Width > 0 &&
                    currentItemSize.Height > 0 &&
                    (currentItemSize.Width != _latestFrameSize.Width ||
                     currentItemSize.Height != _latestFrameSize.Height);
                bool extBoundsSizeChanged =
                    hasFirst &&
                    _lastCapturedExtBoundsSize.Width > 0 &&
                    _lastCapturedExtBoundsSize.Height > 0 &&
                    (_lastCapturedExtBoundsSize.Width != extBounds.Width ||
                     _lastCapturedExtBoundsSize.Height != extBounds.Height);
                resizeDetected = itemSizeDiffers || extBoundsSizeChanged;

                if (!hasFirst)
                {
                    waitTcs = _firstFrameTcs;
                }
                else
                {
                    DrainPendingFramesLocked();
                    bool alreadyDeliveredNewFrame = _frameSequence > _lastReturnedSequence && !itemSizeDiffers;
                    if (!alreadyDeliveredNewFrame && _frameSequence == seqBeforeWait && resizeDetected)
                    {
                        _nextFrameTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        waitTcs = _nextFrameTcs;
                    }
                }
            }

            if (waitTcs is not null)
            {
                try
                {
                    await waitTcs.Task.WaitAsync(_options.FirstFrameTimeout, ct).ConfigureAwait(false);
                }
                catch (TimeoutException ex)
                {
                    throw _stalenessDetector.MapFailureException(
                        _identity,
                        timedOut: true,
                        resizeDetected
                            ? $"窗口 0x{_hwnd:X} 尺寸变化后在 {_options.FirstFrameTimeout.TotalMilliseconds:F0}ms 内未收到新帧。"
                            : $"窗口 0x{_hwnd:X} WGC 首帧超时 ({_options.FirstFrameTimeout.TotalMilliseconds:F0}ms)。",
                        ex);
                }
            }
            else if (_options.WarmFrameCoalesceWait > TimeSpan.Zero)
            {
                TaskCompletionSource<bool>? warmTcs = null;
                lock (_sync)
                {
                    if (_frameSequence == _lastReturnedSequence)
                    {
                        _nextFrameTcs ??= new TaskCompletionSource<bool>(TaskCreationOptions.RunContinuationsAsynchronously);
                        warmTcs = _nextFrameTcs;
                    }
                }

                if (warmTcs is not null)
                {
                    try
                    {
                        await warmTcs.Task.WaitAsync(_options.WarmFrameCoalesceWait, ct).ConfigureAwait(false);
                    }
                    catch (TimeoutException)
                    {
                        // 已建立会话无新帧到达属于静态画面正常情况，交由 DirtyRegion/StalenessDetector 判定。
                    }
                }
            }

            // 热会话复用或等待唤醒后，必须先复核目标仍可见、未最小化、未 Cloaked 且未启用显示保护，严禁返回旧纹理。
            _stalenessDetector.ValidateBeforeCapture(_identity);

            lock (_sync)
            {
                ObjectDisposedException.ThrowIf(_disposed != 0, this);

                // 读取前再同步排空一次队列，确保拿到最新到达帧并立即释放。
                DrainPendingFramesLocked();

                if (_asyncCaptureError is not null && !_hasReceivedFirstFrame)
                {
                    throw _stalenessDetector.MapFailureException(
                        _identity,
                        timedOut: false,
                        $"窗口 0x{_hwnd:X} WGC 捕获异常: {_asyncCaptureError.Message}",
                        _asyncCaptureError);
                }

                if (!_hasReceivedFirstFrame || _latestGpuTexture is null)
                {
                    throw _stalenessDetector.MapFailureException(
                        _identity,
                        timedOut: !_itemClosed,
                        $"窗口 0x{_hwnd:X} 未持有有效 WGC 帧缓冲。");
                }

                bool newFrameArrived = _frameSequence > _lastReturnedSequence;
                int dirtyCount = newFrameArrived ? _lastDirtyRegionCount : 0;
                bool hasNonEmptyDirty = newFrameArrived && _lastHasNonEmptyDirtyRegion;
                TimeSpan sinceLastFrame = _lastFrameArrivalTimestamp > 0
                    ? _timeProvider.GetElapsedTime(_lastFrameArrivalTimestamp)
                    : TimeSpan.Zero;

                (int fullW, int fullH, CropBounds crop) = ResolveFrameCropForReadback(
                    _hwnd,
                    extBounds,
                    _latestFrameSize.Width,
                    _latestFrameSize.Height,
                    _latestTextureSize.Width,
                    _latestTextureSize.Height,
                    cropRegion);

                var cropKey = (crop.SourceX, crop.SourceY, crop.Width, crop.Height);
                byte[] pixels;
                string frameHash;
                if (!newFrameArrived &&
                    _cachedReadbackSequence == _frameSequence &&
                    _cachedReadbackPixels is not null &&
                    _cachedReadbackHash is not null &&
                    _cachedReadbackCrop == cropKey)
                {
                    // 静态画面（帧序号与裁剪区均未变化）：零 GPU Staging 读回、零大数组分配、零 SHA-256 重算
                    pixels = _cachedReadbackPixels;
                    frameHash = _cachedReadbackHash;
                }
                else
                {
                    pixels = ReadCropFromLatestTextureLocked(crop.SourceX, crop.SourceY, crop.Width, crop.Height);
                    frameHash = PngFrameEncoder.ComputeFrameHash(pixels);
                    _cachedReadbackSequence = _frameSequence;
                    _cachedReadbackCrop = cropKey;
                    _cachedReadbackPixels = pixels;
                    _cachedReadbackHash = frameHash;
                }

                _lastReturnedSequence = _frameSequence;
                _lastCapturedExtBoundsSize = new PixelSize(extBounds.Width, extBounds.Height);

                return new FrameReadbackData(
                    BgraPixels: pixels,
                    Width: crop.Width,
                    Height: crop.Height,
                    FullFrameSize: new PixelSize(fullW, fullH),
                    CropOrigin: crop.CropOrigin,
                    Scale: crop.Scale,
                    Border: _borderStatus,
                    HasEverReceivedFrame: _hasReceivedFirstFrame,
                    NewFrameArrived: newFrameArrived,
                    DirtyRegionsSupported: IsDirtyRegionModePresent && IsFrameDirtyRegionsPresent,
                    DirtyRegionsCount: dirtyCount,
                    HasNonEmptyDirtyRegion: hasNonEmptyDirty,
                    TimeSinceLastFrame: sinceLastFrame,
                    PrecomputedFrameHash: frameHash);
            }
        }
        finally
        {
            if (Volatile.Read(ref _disposed) == 0)
            {
                try
                {
                    _captureGate.Release();
                }
                catch (ObjectDisposedException)
                {
                }
            }
        }
    }

    private void OnFrameArrived(Direct3D11CaptureFramePool sender, object args)
    {
        lock (_sync)
        {
            if (_disposed != 0)
            {
                DrainAndDiscardFrames(sender);
                return;
            }

            DrainPendingFramesLocked();
        }
    }

    private void OnItemClosed(GraphicsCaptureItem sender, object args)
    {
        lock (_sync)
        {
            _itemClosed = true;
            if (!_hasReceivedFirstFrame)
            {
                _firstFrameTcs.TrySetException(
                    _stalenessDetector.MapFailureException(
                        _identity,
                        timedOut: false,
                        $"GraphicsCaptureItem(0x{_hwnd:X}) 在首帧到达前已关闭。"));
            }

            _nextFrameTcs?.TrySetCanceled();
            _nextFrameTcs = null;
        }
    }

    private void DrainPendingFramesLocked()
    {
        if (_framePool is null || _disposed != 0)
        {
            return;
        }

        Direct3D11CaptureFrame? newestValidFrame = null;
        int accumulatedDirtyCount = 0;
        bool accumulatedNonEmptyDirty = false;
        bool sawAnyFrame = false;

        try
        {
            while (true)
            {
                Direct3D11CaptureFrame? candidate = _framePool.TryGetNextFrame();
                if (candidate is null)
                {
                    break;
                }

                sawAnyFrame = true;
                Interlocked.Increment(ref _tracker.FramesConsumedAndDisposed);

                if (IsFrameDirtyRegionsPresent)
                {
                    try
                    {
                        IReadOnlyList<RectInt32> dirtyRegions = candidate.DirtyRegions;
                        if (dirtyRegions is not null && dirtyRegions.Count > 0)
                        {
                            accumulatedDirtyCount += dirtyRegions.Count;
                            for (int i = 0; i < dirtyRegions.Count; i++)
                            {
                                RectInt32 rect = dirtyRegions[i];
                                if (rect.Width > 0 && rect.Height > 0)
                                {
                                    accumulatedNonEmptyDirty = true;
                                    break;
                                }
                            }
                        }
                    }
                    catch
                    {
                    }
                }
                else
                {
                    accumulatedDirtyCount = 1;
                    accumulatedNonEmptyDirty = true;
                }

                // 立即释放被更晚帧替代的中间帧，仅保留队列最后一帧用于 GPU 拷贝。
                newestValidFrame?.Dispose();
                newestValidFrame = candidate;
            }

            if (!sawAnyFrame || newestValidFrame is null)
            {
                return;
            }

            SizeInt32 contentSize = newestValidFrame.ContentSize;
            if (contentSize.Width <= 0 || contentSize.Height <= 0)
            {
                return;
            }

            bool poolRecreated = false;
            if (contentSize.Width != _poolSize.Width || contentSize.Height != _poolSize.Height)
            {
                _poolSize = contentSize;
                _framePool.Recreate(
                    _deviceHost.WinrtDevice,
                    DirectXPixelFormat.B8G8R8A8UIntNormalized,
                    _options.FramePoolBufferCount,
                    _poolSize);
                Interlocked.Increment(ref _tracker.FramePoolRecreateCount);
                poolRecreated = true;
            }

            bool copied = CopyFrameSurfaceToLatestGpuTextureLocked(newestValidFrame.Surface, contentSize, poolRecreated);
            if (!copied)
            {
                return;
            }

            bool isFirstFrame = !_hasReceivedFirstFrame;
            _hasReceivedFirstFrame = true;
            _latestFrameSize = contentSize;
            _frameSequence++;
            _cachedReadbackSequence = -1;
            _cachedReadbackPixels = null;
            _cachedReadbackHash = null;
            _lastFrameArrivalTimestamp = _timeProvider.GetTimestamp();
            _lastDirtyRegionCount = accumulatedDirtyCount;
            _lastHasNonEmptyDirtyRegion = isFirstFrame || accumulatedNonEmptyDirty || !IsFrameDirtyRegionsPresent;
            _asyncCaptureError = null;

            _firstFrameTcs.TrySetResult(true);
            _nextFrameTcs?.TrySetResult(true);
            _nextFrameTcs = null;
        }
        catch (Exception ex)
        {
            _asyncCaptureError = ex;
            if (!_hasReceivedFirstFrame)
            {
                _firstFrameTcs.TrySetException(ex);
            }

            _nextFrameTcs?.TrySetException(ex);
            _nextFrameTcs = null;
        }
        finally
        {
            newestValidFrame?.Dispose();
        }
    }

    private unsafe bool CopyFrameSurfaceToLatestGpuTextureLocked(
        IDirect3DSurface surface,
        SizeInt32 contentSize,
        bool poolJustRecreated)
    {
        IDirect3DDxgiInterfaceAccess? access = null;
        nint srcPtr = 0;
        ID3D11Texture2D? srcTex = null;

        try
        {
            access = surface.As<IDirect3DDxgiInterfaceAccess>();
            int hr = access.GetInterface(in D3d11Texture2DInterfaceId, out srcPtr);
            if (hr < 0 || srcPtr == 0)
            {
                throw Marshal.GetExceptionForHR(hr) ?? new COMException("GetInterface(ID3D11Texture2D) 失败", hr);
            }

            srcTex = (ID3D11Texture2D)Marshal.GetObjectForIUnknown(srcPtr);
            D3D11_TEXTURE2D_DESC srcDesc = default;
            srcTex.GetDesc(&srcDesc);

            // 若窗口放大导致帧池刚刚重建，旧池表面尺寸小于新 ContentSize，丢弃本次旧尺寸表面等待新帧。
            if (poolJustRecreated && ((int)srcDesc.Width < contentSize.Width || (int)srcDesc.Height < contentSize.Height))
            {
                return false;
            }

            int copyW = Math.Min(contentSize.Width, (int)srcDesc.Width);
            int copyH = Math.Min(contentSize.Height, (int)srcDesc.Height);
            if (copyW <= 0 || copyH <= 0)
            {
                return false;
            }

            lock (_deviceHost.SyncRoot)
            {
                EnsureLatestGpuTextureLocked(copyW, copyH, srcDesc.Format);
                var box = new D3D11_BOX
                {
                    left = 0,
                    top = 0,
                    front = 0,
                    right = (uint)copyW,
                    bottom = (uint)copyH,
                    back = 1
                };
                _deviceHost.D3dContext.CopySubresourceRegion(
                    (ID3D11Resource)_latestGpuTexture!,
                    0,
                    0,
                    0,
                    0,
                    (ID3D11Resource)srcTex,
                    0,
                    &box);
            }

            return true;
        }
        finally
        {
            if (srcTex is not null)
            {
                try
                {
                    if (Marshal.IsComObject(srcTex))
                    {
                        _ = Marshal.FinalReleaseComObject(srcTex);
                    }
                }
                catch
                {
                }
            }

            if (srcPtr != 0)
            {
                Marshal.Release(srcPtr);
            }

            if (access is not null)
            {
                try
                {
                    if (Marshal.IsComObject(access))
                    {
                        _ = Marshal.FinalReleaseComObject(access);
                    }
                }
                catch
                {
                }
            }
        }
    }

    private unsafe void EnsureLatestGpuTextureLocked(int width, int height, DXGI_FORMAT format)
    {
        if (_latestGpuTexture is not null &&
            _latestTextureSize.Width == width &&
            _latestTextureSize.Height == height)
        {
            return;
        }

        ReleaseGpuTexture(ref _latestGpuTexture);
        _latestTextureSize = default;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = format == DXGI_FORMAT.DXGI_FORMAT_UNKNOWN ? DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM : format,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_DEFAULT,
            BindFlags = 0,
            CPUAccessFlags = 0,
            MiscFlags = 0
        };

        ID3D11Texture2D_unmanaged* pTex = null;
        _deviceHost.D3dDevice.CreateTexture2D(&desc, null, &pTex);
        try
        {
            _latestGpuTexture = (ID3D11Texture2D)Marshal.GetObjectForIUnknown((nint)pTex);
            _latestTextureSize = new SizeInt32(width, height);
            Interlocked.Increment(ref _tracker.CreatedGpuTextures);
        }
        finally
        {
            if (pTex is not null)
            {
                _ = Marshal.Release((nint)pTex);
            }
        }
    }

    private unsafe void EnsureStagingTextureLocked(int width, int height)
    {
        if (_stagingTexture is not null &&
            _stagingTextureSize.Width == width &&
            _stagingTextureSize.Height == height)
        {
            return;
        }

        ReleaseGpuTexture(ref _stagingTexture);
        _stagingTextureSize = default;

        var desc = new D3D11_TEXTURE2D_DESC
        {
            Width = (uint)width,
            Height = (uint)height,
            MipLevels = 1,
            ArraySize = 1,
            Format = DXGI_FORMAT.DXGI_FORMAT_B8G8R8A8_UNORM,
            SampleDesc = new DXGI_SAMPLE_DESC { Count = 1, Quality = 0 },
            Usage = D3D11_USAGE.D3D11_USAGE_STAGING,
            BindFlags = 0,
            CPUAccessFlags = D3D11_CPU_ACCESS_FLAG.D3D11_CPU_ACCESS_READ,
            MiscFlags = 0
        };

        ID3D11Texture2D_unmanaged* pStaging = null;
        _deviceHost.D3dDevice.CreateTexture2D(&desc, null, &pStaging);
        try
        {
            _stagingTexture = (ID3D11Texture2D)Marshal.GetObjectForIUnknown((nint)pStaging);
            _stagingTextureSize = new SizeInt32(width, height);
            Interlocked.Increment(ref _tracker.CreatedGpuTextures);
        }
        finally
        {
            if (pStaging is not null)
            {
                _ = Marshal.Release((nint)pStaging);
            }
        }
    }

    private unsafe byte[] ReadCropFromLatestTextureLocked(int srcX, int srcY, int copyW, int copyH)
    {
        if (srcX < 0 ||
            srcY < 0 ||
            copyW <= 0 ||
            copyH <= 0 ||
            srcX + copyW > _latestTextureSize.Width ||
            srcY + copyH > _latestTextureSize.Height)
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_FRAME_STALE,
                $"纹理读回裁剪超出纹理实际尺寸: crop=({srcX},{srcY},{copyW}x{copyH}), tex={_latestTextureSize.Width}x{_latestTextureSize.Height}。",
                dispatched: true);
        }

        lock (_deviceHost.SyncRoot)
        {
            EnsureStagingTextureLocked(_latestTextureSize.Width, _latestTextureSize.Height);

            var stagingRes = (ID3D11Resource)_stagingTexture!;
            var latestRes = (ID3D11Resource)_latestGpuTexture!;
            _deviceHost.D3dContext.CopyResource(stagingRes, latestRes);

            D3D11_MAPPED_SUBRESOURCE mapped = default;
            _deviceHost.D3dContext.Map(stagingRes, 0, D3D11_MAP.D3D11_MAP_READ, 0, &mapped);
            try
            {
                int dstRowBytes = checked(copyW * 4);
                long srcByteOffset = (long)srcX * 4;
                if (mapped.pData == null ||
                    mapped.RowPitch < (uint)(srcByteOffset + dstRowBytes) ||
                    _stagingTextureSize.Height < srcY + copyH)
                {
                    throw new CaptureOperationException(
                        ErrorCode.ERR_FRAME_STALE,
                        $"Staging 纹理映射边界不足: rowPitch={mapped.RowPitch}, tex={_stagingTextureSize.Width}x{_stagingTextureSize.Height}, crop=({srcX},{srcY},{copyW}x{copyH})。",
                        dispatched: true);
                }

                byte[] output = new byte[checked(dstRowBytes * copyH)];
                byte* srcBase = (byte*)mapped.pData;

                for (int y = 0; y < copyH; y++)
                {
                    byte* rowPtr = srcBase + ((long)(srcY + y) * mapped.RowPitch) + srcByteOffset;
                    var srcSpan = new ReadOnlySpan<byte>(rowPtr, dstRowBytes);
                    srcSpan.CopyTo(output.AsSpan(y * dstRowBytes, dstRowBytes));
                }

                return output;
            }
            finally
            {
                _deviceHost.D3dContext.Unmap(stagingRes, 0);
            }
        }
    }

    private void ReleaseGpuTexture(ref ID3D11Texture2D? texture)
    {
        if (texture is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(texture))
            {
                _ = Marshal.FinalReleaseComObject(texture);
            }
        }
        catch
        {
        }
        finally
        {
            texture = null;
            Interlocked.Increment(ref _tracker.DisposedGpuTextures);
        }
    }

    private void ReleaseCaptureItem(ref GraphicsCaptureItem? item)
    {
        if (item is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(item))
            {
                _ = Marshal.FinalReleaseComObject(item);
            }
        }
        catch
        {
        }
        finally
        {
            item = null;
            Interlocked.Increment(ref _tracker.DisposedCaptureItems);
        }
    }

    private static BorderStatus ConfigureBorderlessSafely(GraphicsCaptureSession session, bool tryBorderless)
    {
        if (!IsBorderPropertyPresent)
        {
            return BorderStatus.Unknown;
        }

        if (!tryBorderless)
        {
            try
            {
                return session.IsBorderRequired ? BorderStatus.System : BorderStatus.None;
            }
            catch
            {
                return BorderStatus.Unknown;
            }
        }

        try
        {
            session.IsBorderRequired = false;
            return session.IsBorderRequired ? BorderStatus.System : BorderStatus.None;
        }
        catch (UnauthorizedAccessException)
        {
            return BorderStatus.System;
        }
        catch
        {
            return BorderStatus.Unknown;
        }
    }

    private static void DrainAndDiscardFrames(Direct3D11CaptureFramePool pool)
    {
        while (true)
        {
            try
            {
                using Direct3D11CaptureFrame? frame = pool.TryGetNextFrame();
                if (frame is null)
                {
                    break;
                }
            }
            catch
            {
                break;
            }
        }
    }

    internal static (int FullW, int FullH, CropBounds Crop) ResolveFrameCropForReadback(
        long hwnd,
        ScreenRect extBounds,
        int latestFrameWidth,
        int latestFrameHeight,
        int latestTextureWidth,
        int latestTextureHeight,
        ScreenRect? cropRegion)
    {
        int fullW = Math.Min(latestFrameWidth, latestTextureWidth);
        int fullH = Math.Min(latestFrameHeight, latestTextureHeight);
        if (fullW <= 0 || fullH <= 0)
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_FRAME_STALE,
                $"窗口 0x{hwnd:X} 当前纹理与帧尺寸未就绪: frame={latestFrameWidth}x{latestFrameHeight}, tex={latestTextureWidth}x{latestTextureHeight}。",
                dispatched: true);
        }

        CropBounds crop = ComputeCropBounds(extBounds, fullW, fullH, cropRegion);
        return (fullW, fullH, crop);
    }

    internal static CropBounds ComputeCropBounds(
        ScreenRect extBounds,
        int fullFrameWidth,
        int fullFrameHeight,
        ScreenRect? cropRegion)
    {
        if (extBounds.IsEmpty || fullFrameWidth <= 0 || fullFrameHeight <= 0)
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"窗口边界或帧尺寸无效: bounds={extBounds}, frame={fullFrameWidth}x{fullFrameHeight}。",
                dispatched: false);
        }

        // CoordinateConverter.FrameToScreen 对 X/Y 共用单 Scale（scaleX）及整数 CropOrigin：
        // 1) 比例差超过 5% 直接拒绝；
        // 2) 当 scaleX != scaleY 时，对整帧全高度 y in [0, fullFrameHeight] 执行精确离散反投影校验，
        //    确保任一物理纵坐标 RoundAway(y / scaleX) 与 RoundAway(y / scaleY) 误差均 <= 1 px。
        double scaleX = ComputeScale(fullFrameWidth, extBounds.Width);
        double scaleY = ComputeScale(fullFrameHeight, extBounds.Height);
        if (Math.Abs(scaleX - scaleY) > 0.05)
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_FRAME_STALE,
                $"捕获帧横向与纵向缩放比例不一致 (scaleX={scaleX:F4}, scaleY={scaleY:F4})，拒绝返回超出 1px 投影误差门限的失真几何。",
                dispatched: true);
        }

        if (scaleX != scaleY)
        {
            for (int y = 0; y <= fullFrameHeight; y++)
            {
                int relProjByX = RoundAway(y / scaleX);
                int relProjByY = RoundAway(y / scaleY);
                int screenProjByX = RoundAway(extBounds.Top + (y / scaleX));
                int screenProjByY = RoundAway(extBounds.Top + (y / scaleY));
                if (Math.Abs(relProjByX - relProjByY) > 1 ||
                    Math.Abs(screenProjByX - screenProjByY) > 1)
                {
                    throw new CaptureOperationException(
                        ErrorCode.ERR_FRAME_STALE,
                        $"捕获帧纵轴离散坐标投影偏差超过 1px (y={y}, top={extBounds.Top}, rel=({relProjByX},{relProjByY}), screen=({screenProjByX},{screenProjByY}), scaleX={scaleX:F4}, scaleY={scaleY:F4})，拒绝返回失真几何。",
                        dispatched: true);
                }
            }
        }

        if (cropRegion is null)
        {
            return new CropBounds(0, 0, fullFrameWidth, fullFrameHeight, new FramePx(0, 0), scaleX);
        }

        ScreenRect req = cropRegion.Value;
        if (req.IsEmpty)
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"请求裁剪区域为空矩形: {req}。",
                dispatched: false);
        }

        int left = Math.Max(req.Left, extBounds.Left);
        int top = Math.Max(req.Top, extBounds.Top);
        int right = Math.Min(req.Right, extBounds.Right);
        int bottom = Math.Min(req.Bottom, extBounds.Bottom);

        if (right <= left || bottom <= top)
        {
            throw new CaptureOperationException(
                ErrorCode.ERR_INVALID_ARGUMENT,
                $"请求裁剪区域 {req} 与窗口边界 {extBounds} 无有效交集。",
                dispatched: false);
        }

        var cropOrigin = new FramePx(left - extBounds.Left, top - extBounds.Top);
        // 裁剪起点与区域边界统一使用与 CoordinateConverter.FrameToScreen 同源的 scaleX。
        int srcX = Math.Clamp(RoundAway(cropOrigin.X * scaleX), 0, fullFrameWidth - 1);
        int srcY = Math.Clamp(RoundAway(cropOrigin.Y * scaleX), 0, fullFrameHeight - 1);
        int srcRight = Math.Clamp(RoundAway((right - extBounds.Left) * scaleX), srcX + 1, fullFrameWidth);
        int srcBottom = Math.Clamp(RoundAway((bottom - extBounds.Top) * scaleX), srcY + 1, fullFrameHeight);

        int cropWidth = srcRight - srcX;
        int cropHeight = srcBottom - srcY;

        if (scaleX != 1.0 || scaleY != 1.0)
        {
            for (int dx = 0; dx <= cropWidth; dx++)
            {
                int relCropX = cropOrigin.X + RoundAway(dx / scaleX);
                int relFullX = RoundAway((srcX + dx) / scaleX);
                int screenCropX = RoundAway(extBounds.Left + cropOrigin.X + (dx / scaleX));
                int screenFullX = RoundAway(extBounds.Left + ((srcX + dx) / scaleX));
                if (Math.Abs(relCropX - relFullX) > 1 ||
                    Math.Abs(screenCropX - screenFullX) > 1)
                {
                    throw new CaptureOperationException(
                        ErrorCode.ERR_FRAME_STALE,
                        $"裁剪帧横轴投影与整帧基准偏差超过 1px (dx={dx}, left={extBounds.Left}, screen=({screenCropX},{screenFullX}), scaleX={scaleX:F4})。",
                        dispatched: true);
                }
            }

            for (int dy = 0; dy <= cropHeight; dy++)
            {
                int relCropY = cropOrigin.Y + RoundAway(dy / scaleX);
                int relFullYByX = RoundAway((srcY + dy) / scaleX);
                int relFullYByY = RoundAway((srcY + dy) / scaleY);
                int screenCropY = RoundAway(extBounds.Top + cropOrigin.Y + (dy / scaleX));
                int screenFullYByX = RoundAway(extBounds.Top + ((srcY + dy) / scaleX));
                int screenFullYByY = RoundAway(extBounds.Top + ((srcY + dy) / scaleY));
                if (Math.Abs(relCropY - relFullYByX) > 1 ||
                    Math.Abs(relCropY - relFullYByY) > 1 ||
                    Math.Abs(screenCropY - screenFullYByX) > 1 ||
                    Math.Abs(screenCropY - screenFullYByY) > 1)
                {
                    throw new CaptureOperationException(
                        ErrorCode.ERR_FRAME_STALE,
                        $"裁剪帧纵轴投影偏差超过 1px (dy={dy}, top={extBounds.Top}, screenCropY={screenCropY}, screenFullYByX={screenFullYByX}, screenFullYByY={screenFullYByY}, scaleX={scaleX:F4}, scaleY={scaleY:F4})。",
                        dispatched: true);
                }
            }
        }

        return new CropBounds(
            SourceX: srcX,
            SourceY: srcY,
            Width: cropWidth,
            Height: cropHeight,
            CropOrigin: cropOrigin,
            Scale: scaleX);
    }

    private static double ComputeScale(int framePixels, int extWidthPixels)
    {
        if (extWidthPixels <= 0 || framePixels <= 0)
        {
            return 1.0;
        }

        double ratio = (double)framePixels / extWidthPixels;
        return Math.Abs(ratio - 1.0) < 1e-6 ? 1.0 : ratio;
    }

    private static int RoundAway(double value) =>
        (int)Math.Round(value, MidpointRounding.AwayFromZero);

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        GraphicsCaptureItem? item;
        Direct3D11CaptureFramePool? framePool;
        GraphicsCaptureSession? session;
        TypedEventHandler<Direct3D11CaptureFramePool, object>? frameHandler;
        TypedEventHandler<GraphicsCaptureItem, object>? closedHandler;

        lock (_sync)
        {
            item = _item;
            framePool = _framePool;
            session = _session;
            frameHandler = _frameArrivedHandler;
            closedHandler = _itemClosedHandler;

            _item = null;
            _framePool = null;
            _session = null;
            _frameArrivedHandler = null;
            _itemClosedHandler = null;

            _firstFrameTcs.TrySetCanceled();
            _nextFrameTcs?.TrySetCanceled();
            _nextFrameTcs = null;
            _cachedReadbackSequence = -1;
            _cachedReadbackPixels = null;
            _cachedReadbackHash = null;

            lock (_deviceHost.SyncRoot)
            {
                ReleaseGpuTexture(ref _stagingTexture);
                ReleaseGpuTexture(ref _latestGpuTexture);
            }
        }

        if (framePool is not null && frameHandler is not null)
        {
            try { framePool.FrameArrived -= frameHandler; } catch { }
        }

        if (item is not null && closedHandler is not null)
        {
            try { item.Closed -= closedHandler; } catch { }
        }

        if (session is not null)
        {
            try { session.Dispose(); } catch { }
            Interlocked.Increment(ref _tracker.DisposedWgcCaptureSessions);
        }

        if (framePool is not null)
        {
            try { framePool.Dispose(); } catch { }
            Interlocked.Increment(ref _tracker.DisposedFramePools);
        }

        if (item is not null)
        {
            ReleaseCaptureItem(ref item);
        }

        try { _captureGate.Dispose(); } catch { }
    }

    internal readonly record struct CropBounds(
        int SourceX,
        int SourceY,
        int Width,
        int Height,
        FramePx CropOrigin,
        double Scale);
}
