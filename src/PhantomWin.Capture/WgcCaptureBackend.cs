using System.Runtime.InteropServices;
using PhantomWin.Contracts.Geometry;
using PhantomWin.Contracts.Identity;
using Windows.Graphics.Capture;

namespace PhantomWin.Capture;

/// <summary>
/// 单个目标 HWND 抓屏会话的内部抽象，用于隔离 WinRT/D3D11 实机实现与受控测试替身。
/// </summary>
internal interface IWgcCaptureSession : IDisposable
{
    long Hwnd { get; }

    WindowIdentity Identity { get; }

    bool IsClosedOrDisposed { get; }

    Task<FrameReadbackData> CaptureFrameAsync(
        ScreenRect extBounds,
        ScreenRect? cropRegion,
        CancellationToken ct);
}

/// <summary>
/// WGC 会话池底层设备与会话创建后端接口；默认生产实现为 <see cref="ProductionWgcCaptureBackend"/>。
/// </summary>
internal interface IWgcCaptureBackend : IDisposable
{
    bool IsDeviceHealthy();

    void ResetDeviceIfUnused(Func<bool> isPoolEmpty);

    void ForceResetDevice();

    IWgcCaptureSession CreateSession(
        WindowIdentity target,
        CaptureOptions options,
        CaptureDiagnosticsTracker tracker,
        TimeProvider timeProvider,
        StalenessDetector stalenessDetector);
}

/// <summary>
/// 默认生产 WGC/D3D11 后端：管理共享 <see cref="D3D11DeviceHost"/> 与 <see cref="IGraphicsCaptureItemInterop"/>，
/// 为每个窗口创建真实 <see cref="FramePoolOwner"/>（绝不自动降级为 GDI 窗口重绘）。
/// </summary>
internal sealed class ProductionWgcCaptureBackend : IWgcCaptureBackend
{
    [ComImport]
    [System.Runtime.InteropServices.Guid("3628E81B-3CAC-4C60-B7F4-23CE0E0C3356")]
    [InterfaceType(ComInterfaceType.InterfaceIsIUnknown)]
    internal interface IGraphicsCaptureItemInterop
    {
        [PreserveSig]
        int CreateForWindow(nint window, in Guid iid, out nint result);
    }

    private readonly CaptureDiagnosticsTracker _tracker;
    private readonly object _backendLock = new();
    private D3D11DeviceHost? _deviceHost;
    private IGraphicsCaptureItemInterop? _itemInterop;
    private int _disposed;

    public ProductionWgcCaptureBackend(CaptureDiagnosticsTracker tracker)
    {
        _tracker = tracker ?? throw new ArgumentNullException(nameof(tracker));
    }

    public bool IsDeviceHealthy()
    {
        lock (_backendLock)
        {
            return _deviceHost is null || _deviceHost.IsDeviceHealthy();
        }
    }

    public void ResetDeviceIfUnused(Func<bool> isPoolEmpty)
    {
        ArgumentNullException.ThrowIfNull(isPoolEmpty);

        D3D11DeviceHost? toDispose = null;
        lock (_backendLock)
        {
            if (_deviceHost is not null && isPoolEmpty())
            {
                toDispose = _deviceHost;
                _deviceHost = null;
            }
        }

        toDispose?.Dispose();
    }

    public void ForceResetDevice()
    {
        D3D11DeviceHost? toDispose;
        lock (_backendLock)
        {
            toDispose = _deviceHost;
            _deviceHost = null;
        }

        toDispose?.Dispose();
    }

    public IWgcCaptureSession CreateSession(
        WindowIdentity target,
        CaptureOptions options,
        CaptureDiagnosticsTracker tracker,
        TimeProvider timeProvider,
        StalenessDetector stalenessDetector)
    {
        D3D11DeviceHost deviceHost;
        IGraphicsCaptureItemInterop interop;

        lock (_backendLock)
        {
            ObjectDisposedException.ThrowIf(Volatile.Read(ref _disposed) != 0, this);
            if (_deviceHost is not null && !_deviceHost.IsDeviceHealthy())
            {
                _deviceHost.Dispose();
                _deviceHost = null;
            }

            _deviceHost ??= D3D11DeviceHost.Create(_tracker);
            _itemInterop ??= GraphicsCaptureItem.As<IGraphicsCaptureItemInterop>();
            deviceHost = _deviceHost;
            interop = _itemInterop;
        }

        var owner = new FramePoolOwner(
            target.Hwnd,
            target,
            deviceHost,
            options,
            tracker,
            timeProvider,
            stalenessDetector);

        try
        {
            owner.Start(interop);
            return owner;
        }
        catch
        {
            owner.Dispose();
            throw;
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        D3D11DeviceHost? deviceToDispose;
        IGraphicsCaptureItemInterop? interopToRelease;

        lock (_backendLock)
        {
            deviceToDispose = _deviceHost;
            _deviceHost = null;

            interopToRelease = _itemInterop;
            _itemInterop = null;
        }

        deviceToDispose?.Dispose();

        if (interopToRelease is not null)
        {
            try
            {
                if (Marshal.IsComObject(interopToRelease))
                {
                    _ = Marshal.FinalReleaseComObject(interopToRelease);
                }
            }
            catch
            {
            }
        }
    }
}
