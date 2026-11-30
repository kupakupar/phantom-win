using System.Runtime.InteropServices;
using PhantomWin.Contracts.Errors;
using Windows.Graphics.DirectX.Direct3D11;
using Windows.Win32;
using Windows.Win32.Foundation;
using Windows.Win32.Graphics.Direct3D;
using Windows.Win32.Graphics.Direct3D11;
using Windows.Win32.Graphics.Dxgi;
using WinRT;

namespace PhantomWin.Capture;

/// <summary>
/// 管理共享的 Direct3D11 设备、立即上下文与 WinRT <see cref="IDirect3DDevice"/>，
/// 确保设备丢失可自愈且所有原生 COM 与 WinRT 引用按依赖反序精确释放。
/// </summary>
internal sealed unsafe class D3D11DeviceHost : IDisposable
{
    private const uint D3d11SdkVersion = 7;

    private readonly CaptureDiagnosticsTracker _tracker;
    private readonly object _deviceLock = new();
    private ID3D11Device? _d3dDevice;
    private ID3D11DeviceContext? _d3dContext;
    private IDirect3DDevice? _winrtDevice;
    private int _disposed;

    private D3D11DeviceHost(
        ID3D11Device d3dDevice,
        ID3D11DeviceContext d3dContext,
        IDirect3DDevice winrtDevice,
        string driverKind,
        CaptureDiagnosticsTracker tracker)
    {
        _d3dDevice = d3dDevice;
        _d3dContext = d3dContext;
        _winrtDevice = winrtDevice;
        DriverKind = driverKind;
        _tracker = tracker;
    }

    public object SyncRoot => _deviceLock;

    public string DriverKind { get; }

    public ID3D11Device D3dDevice => _d3dDevice ?? throw new ObjectDisposedException(nameof(D3D11DeviceHost));

    public ID3D11DeviceContext D3dContext => _d3dContext ?? throw new ObjectDisposedException(nameof(D3D11DeviceHost));

    public IDirect3DDevice WinrtDevice => _winrtDevice ?? throw new ObjectDisposedException(nameof(D3D11DeviceHost));

    [DllImport("d3d11.dll", ExactSpelling = true, PreserveSig = true)]
    private static extern int CreateDirect3D11DeviceFromDXGIDevice(nint dxgiDevice, out nint graphicsDevice);

    public static D3D11DeviceHost Create(CaptureDiagnosticsTracker tracker)
    {
        ArgumentNullException.ThrowIfNull(tracker);

        D3D_FEATURE_LEVEL[] levels =
        [
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_1,
            D3D_FEATURE_LEVEL.D3D_FEATURE_LEVEL_11_0
        ];

        string driverKind = "Hardware";
        HRESULT hr = PInvoke.D3D11CreateDevice(
            null,
            D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_HARDWARE,
            HMODULE.Null,
            D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
            levels,
            D3d11SdkVersion,
            out ID3D11Device? d3dDevice,
            out _,
            out ID3D11DeviceContext? d3dContext);

        if (hr.Failed || d3dDevice is null || d3dContext is null)
        {
            ReleaseComSafely(ref d3dContext);
            ReleaseComSafely(ref d3dDevice);

            driverKind = "Warp";
            hr = PInvoke.D3D11CreateDevice(
                null,
                D3D_DRIVER_TYPE.D3D_DRIVER_TYPE_WARP,
                HMODULE.Null,
                D3D11_CREATE_DEVICE_FLAG.D3D11_CREATE_DEVICE_BGRA_SUPPORT,
                levels,
                D3d11SdkVersion,
                out d3dDevice,
                out _,
                out d3dContext);

            if (hr.Failed || d3dDevice is null || d3dContext is null)
            {
                ReleaseComSafely(ref d3dContext);
                ReleaseComSafely(ref d3dDevice);
                throw new CaptureOperationException(
                    ErrorCode.ERR_INTERNAL,
                    $"D3D11CreateDevice(Hardware & Warp) 失败: 0x{hr.Value:X8}",
                    dispatched: false);
            }
        }

        Interlocked.Increment(ref tracker.CreatedD3dDevices);

        IDirect3DDevice? winrtDevice = null;
        nint dxgiPtr = 0;
        nint graphicsDevicePtr = 0;
        try
        {
            dxgiPtr = Marshal.GetComInterfaceForObject<ID3D11Device, IDXGIDevice>(d3dDevice);
            int hrWinrt = CreateDirect3D11DeviceFromDXGIDevice(dxgiPtr, out graphicsDevicePtr);
            if (hrWinrt < 0 || graphicsDevicePtr == 0)
            {
                throw new CaptureOperationException(
                    ErrorCode.ERR_INTERNAL,
                    $"CreateDirect3D11DeviceFromDXGIDevice 失败: 0x{hrWinrt:X8}",
                    dispatched: false);
            }

            winrtDevice = MarshalInterface<IDirect3DDevice>.FromAbi(graphicsDevicePtr);
            Interlocked.Increment(ref tracker.CreatedWinrtDevices);

            var host = new D3D11DeviceHost(d3dDevice, d3dContext, winrtDevice, driverKind, tracker);
            d3dDevice = null;
            d3dContext = null;
            winrtDevice = null;
            return host;
        }
        finally
        {
            if (graphicsDevicePtr != 0)
            {
                Marshal.Release(graphicsDevicePtr);
            }

            if (dxgiPtr != 0)
            {
                Marshal.Release(dxgiPtr);
            }

            if (winrtDevice is not null)
            {
                winrtDevice.Dispose();
                Interlocked.Increment(ref tracker.DisposedWinrtDevices);
            }

            if (d3dContext is not null)
            {
                ReleaseComSafely(ref d3dContext);
            }

            if (d3dDevice is not null)
            {
                ReleaseComSafely(ref d3dDevice);
                Interlocked.Increment(ref tracker.DisposedD3dDevices);
            }
        }
    }

    public bool IsDeviceHealthy()
    {
        if (Volatile.Read(ref _disposed) != 0)
        {
            return false;
        }

        lock (_deviceLock)
        {
            if (_disposed != 0 || _d3dDevice is null)
            {
                return false;
            }

            try
            {
                _d3dDevice.GetDeviceRemovedReason();
                return true;
            }
            catch
            {
                return false;
            }
        }
    }

    public void Dispose()
    {
        if (Interlocked.Exchange(ref _disposed, 1) != 0)
        {
            return;
        }

        lock (_deviceLock)
        {
            if (_winrtDevice is not null)
            {
                try
                {
                    _winrtDevice.Dispose();
                }
                catch
                {
                }
                finally
                {
                    _winrtDevice = null;
                    Interlocked.Increment(ref _tracker.DisposedWinrtDevices);
                }
            }

            ReleaseComSafely(ref _d3dContext);

            if (_d3dDevice is not null)
            {
                ReleaseComSafely(ref _d3dDevice);
                Interlocked.Increment(ref _tracker.DisposedD3dDevices);
            }
        }
    }

    private static void ReleaseComSafely<T>(ref T? comObject) where T : class
    {
        if (comObject is null)
        {
            return;
        }

        try
        {
            if (Marshal.IsComObject(comObject))
            {
                _ = Marshal.FinalReleaseComObject(comObject);
            }
        }
        catch
        {
        }
        finally
        {
            comObject = null;
        }
    }
}
